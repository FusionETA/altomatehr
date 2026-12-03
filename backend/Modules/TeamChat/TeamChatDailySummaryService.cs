using System.Globalization;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Modules.TeamChat;

public interface ITeamChatDailySummaryService
{
    // Posts the 24 hours up to 18:00 on `today` (Malaysian time) to the daily
    // chat, and to each WhatsApp group that chose the summary, its own
    // companies' part (one message for a group serving several).
    // Returns how many messages were queued: 0 when neither is set up, or
    // `today` was already posted.
    Task<int> PostAsync(DateOnly today, DateTime utcNow);
}

// The 18:00 message in the daily chat: what each company did in the 24 hours
// since 18:00 the day before — so an evening's activity lands in the next
// summary rather than being missed. Attendance counts clock-ins in that window.
// Companies with nothing to say are counted in one line, not listed.
public class TeamChatDailySummaryService : ITeamChatDailySummaryService
{
    private static readonly TimeZoneInfo Myt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kuala_Lumpur");

    // Bitrix takes long messages, but a chat reads better in pieces.
    public const int MaxMessageLength = 3_500;

    private readonly ITeamChatActivityRepository _activity;
    private readonly ITeamChatQueue _queue;
    private readonly TeamChatOptions _options;
    private readonly ILogger<TeamChatDailySummaryService> _logger;
    private readonly IWhatsAppGroupDirectory? _whatsApp;

    public TeamChatDailySummaryService(
        ITeamChatActivityRepository activity,
        ITeamChatQueue queue,
        IOptions<TeamChatOptions> options,
        ILogger<TeamChatDailySummaryService> logger,
        IWhatsAppGroupDirectory? whatsApp = null)
    {
        _whatsApp = whatsApp;
        _activity = activity;
        _queue = queue;
        _options = options.Value;
        _logger = logger;
    }

    // The hour (Malaysian time) the summary is posted at and its window ends.
    public const int CutOffHourMyt = 18;

    public async Task<int> PostAsync(DateOnly today, DateTime utcNow)
    {
        var toBitrix = _options.IsConfigured(TeamChatChannel.Daily);
        var groups = _whatsApp is not null
            ? await _whatsApp.DailySummaryTargetsAsync()
            : [];
        if (!toBitrix && groups.Count == 0) return 0;

        var endLocal = today.ToDateTime(new TimeOnly(CutOffHourMyt, 0), DateTimeKind.Unspecified);
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(endLocal.AddDays(-1), Myt);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(endLocal, Myt);
        var monthStartUtc = TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Unspecified), Myt);
        var companies = await _activity.GetAsync(fromUtc, toUtc, monthStartUtc);

        var messages = new List<TeamChatMessage>();
        if (toBitrix)
            messages.AddRange(SummaryMessages(today, companies).Select(t => new TeamChatMessage(TeamChatChannel.Daily, t)));
        foreach (var (group, organizationIds) in groups)
        {
            // Not in the list = deactivated since; it hears nothing.
            var mine = companies
                .Where(c => organizationIds.Contains(c.OrganizationId, StringComparer.Ordinal))
                .OrderBy(c => c.Company, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (mine.Count > 0)
                messages.AddRange(GroupSummaryMessages(today, mine)
                    .Select(t => new TeamChatMessage(TeamChatChannel.Daily, t, group)));
        }
        if (messages.Count == 0) return 0;

        // Claimed only once there's something to post, so a failed read
        // retries on the next tick rather than losing the day.
        if (!await _activity.TryClaimDayAsync(today, toUtc, utcNow)) return 0;
        foreach (var message in messages)
        {
            if (!_queue.TryEnqueue(message))
                _logger.LogWarning("Team chat queue is full; part of the daily summary was dropped.");
        }
        return messages.Count;
    }

    // One company's day, for its WhatsApp group: the same lines as its block
    // in the team's summary, or a line saying it was quiet.
    public static string CompanySummaryMessage(DateOnly day, CompanyActivity company) =>
        $"{Heading(day)}\n\n{GroupBlock(company)}";

    // A group serving several companies (Globe's three) gets their days in
    // one message, whole company blocks per message if it has to split.
    public static IReadOnlyList<string> GroupSummaryMessages(DateOnly day, IReadOnlyList<CompanyActivity> companies) =>
        Pack([Heading(day), .. companies.Select(GroupBlock)]);

    private static string GroupBlock(CompanyActivity company)
    {
        var block = CompanyBlock(company);
        if (company.IsQuiet) block += "\n• Quiet: no sign-ins, payroll, leave, claims or clock-ins";
        return block;
    }

    private static string Heading(DateOnly day) =>
        $"📊 Daily summary · {day.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture)}"
        + $" (6pm {day.AddDays(-1).ToString("ddd", CultureInfo.InvariantCulture)} – 6pm {day.ToString("ddd", CultureInfo.InvariantCulture)})";

    public static IReadOnlyList<string> SummaryMessages(DateOnly day, IReadOnlyList<CompanyActivity> companies)
    {
        var active = companies.Where(c => !c.IsQuiet).ToList();
        var quiet = companies.Count - active.Count;

        var blocks = new List<string>
        {
            Heading(day) + $"\n{Count(active.Count, "company", "companies")} active · {quiet} quiet",
        };
        if (active.Count > 0)
        {
            blocks.Add(TotalsBlock(active));
            blocks.AddRange(active.Select(CompanyBlock));
        }

        return Pack(blocks);
    }

    // Whole blocks per message, never one cut in half.
    private static IReadOnlyList<string> Pack(IReadOnlyList<string> blocks)
    {
        var messages = new List<string>();
        var current = "";
        foreach (var block in blocks)
        {
            if (current.Length > 0 && current.Length + 2 + block.Length > MaxMessageLength)
            {
                messages.Add(current);
                current = "";
            }
            current = current.Length == 0 ? block : $"{current}\n\n{block}";
        }
        if (current.Length > 0) messages.Add(current);
        return messages;
    }

    private static string TotalsBlock(IReadOnlyList<CompanyActivity> active)
    {
        var all = new CompanyActivity(
            "", "All companies",
            active.Sum(c => c.SignIns), active.Sum(c => c.PeopleSignedIn),
            active.Sum(c => c.RunsApproved), active.Sum(c => c.RunsSentForApproval),
            active.Sum(c => c.LeaveApplied), active.Sum(c => c.LeaveApproved), active.Sum(c => c.LeaveWaiting),
            active.Sum(c => c.ClaimsSubmitted), active.Sum(c => c.ClaimsWaiting),
            active.Sum(c => c.PeopleClockedIn),
            active.Sum(c => c.AttendanceWaitingThisMonth), active.Sum(c => c.AttendanceWaitingOlder));
        return CompanyBlock(all);
    }

    private static string CompanyBlock(CompanyActivity c)
    {
        var lines = new List<string> { $"🏢 {TeamChatAlerts.Clean(c.Company)}" };
        if (c.SignIns > 0)
            lines.Add($"• Sign-ins: {c.SignIns} ({Count(c.PeopleSignedIn, "person", "people")})");
        if (c.RunsApproved > 0 || c.RunsSentForApproval > 0)
            lines.Add($"• Payroll: {Join(Part(c.RunsApproved, "run approved", "runs approved"), Part(c.RunsSentForApproval, "sent for approval", "sent for approval"))}");
        if (c.LeaveApplied > 0 || c.LeaveApproved > 0)
            lines.Add($"• Leave: {Join(Part(c.LeaveApplied, "applied", "applied"), Part(c.LeaveApproved, "approved", "approved"), Part(c.LeaveWaiting, "waiting", "waiting"))}");
        if (c.ClaimsSubmitted > 0)
            lines.Add($"• Claims: {Join(Part(c.ClaimsSubmitted, "submitted", "submitted"), Part(c.ClaimsWaiting, "waiting", "waiting"))}");
        if (c.PeopleClockedIn > 0)
            lines.Add($"• Attendance: {Join($"{Count(c.PeopleClockedIn, "person", "people")} clocked in", AttendanceWaiting(c))}");
        return string.Join("\n", lines);
    }

    // "452 waiting approval this month · 1898 older" — a months-old backlog
    // kept apart from what came in lately, so the total doesn't read as today's.
    private static string? AttendanceWaiting(CompanyActivity c) =>
        (c.AttendanceWaitingThisMonth, c.AttendanceWaitingOlder) switch
        {
            (0, 0) => null,
            (var month, 0) => $"{month} waiting approval this month",
            (0, var older) => $"{older} waiting approval from before this month",
            var (month, older) => $"{month} waiting approval this month · {older} older",
        };

    private static string? Part(int n, string one, string many) => n == 0 ? null : $"{n} {(n == 1 ? one : many)}";

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => p is not null));

    private static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
}
