using System.Net;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Announcements.Dtos;
using AltomateHR.Api.Modules.Announcements.Entities;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Email;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Notifications;
using AltomateHR.Api.Modules.Notifications.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Policies;

namespace AltomateHR.Api.Modules.Announcements;

public class AnnouncementService : IAnnouncementService
{
    // The one placeholder a message may use: each person's own name.
    public const string NameToken = "{name}";

    private const string NotAdmin =
        "Only an admin or the owner of this company with access to Employees can send announcements here.";

    private readonly IAnnouncementRepository _announcements;
    private readonly IDirectoryService _directory;
    private readonly IPolicyService _policies;
    private readonly IModuleAccessService _access;
    private readonly IEmployeeScopeResolver _scopeResolver;
    private readonly INotificationService _notifications;
    private readonly IEmailSender _email;
    private readonly IAuditService _audit;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger<AnnouncementService> _log;

    public AnnouncementService(
        IAnnouncementRepository announcements,
        IDirectoryService directory,
        IPolicyService policies,
        IModuleAccessService access,
        IEmployeeScopeResolver scopeResolver,
        INotificationService notifications,
        IEmailSender email,
        IAuditService audit,
        ICurrentUser currentUser,
        ILogger<AnnouncementService> log)
    {
        _announcements = announcements;
        _directory = directory;
        _policies = policies;
        _access = access;
        _scopeResolver = scopeResolver;
        _notifications = notifications;
        _email = email;
        _audit = audit;
        _currentUser = currentUser;
        _log = log;
    }

    public async Task<AnnouncementAudience> FindAudienceAsync(AnnouncementAudienceQuery query)
    {
        if (!await IsAdminAsync()) return AnnouncementAudience.Refused(NotAdmin);

        var roster = await RosterAsync();
        var picked = new Dictionary<string, Member>(StringComparer.Ordinal);

        // Everyone, or everyone on the asked policies — current staff only.
        var policies = (await _policies.GetAllAsync()).ToList();
        var unknownPolicies = new List<string>();
        var staff = roster.Where(m => m.Employed && !m.Former).ToList();
        if (query.Everyone)
        {
            foreach (var m in staff) picked[m.UserId] = m;
        }
        else if (query.Policies.Count > 0)
        {
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var asked in query.Policies)
            {
                var match = policies.FirstOrDefault(p => Same(p.Name, asked));
                if (match is null) unknownPolicies.Add(asked.Trim());
                else wanted.Add(match.Id);
            }
            foreach (var m in staff.Where(m => m.PolicyId is { } id && wanted.Contains(id))) picked[m.UserId] = m;
        }

        // Named people: anyone current here the admin may see.
        var named = new List<AnnouncementNamed>();
        foreach (var asked in query.People.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Current people first; someone who has left only explains a
            // name that matches nobody current.
            var found = Find([.. roster.Where(m => !m.Former)], asked);
            if (found.Count == 0)
            {
                var left = Find([.. roster.Where(m => m.Former)], asked);
                named.Add(left.Count == 0
                    ? new AnnouncementNamed(asked, NamedOutcome.NotFound)
                    : new AnnouncementNamed(asked, NamedOutcome.Former, string.Join(", ", left.Select(m => m.Name).Distinct())));
            }
            else if (found.Count > 1)
            {
                named.Add(new AnnouncementNamed(asked, NamedOutcome.Ambiguous,
                    string.Join("; ", found.Select(m => $"{m.Name} ({m.Email})"))));
            }
            else
            {
                named.Add(new AnnouncementNamed(asked, NamedOutcome.Found, found[0].Name));
                picked[found[0].UserId] = found[0];
            }
        }

        var policyNames = policies.ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        var people = picked.Values
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => new AnnouncementPerson(m.UserId, m.Name, m.Email, CanEmail(m.Email),
                m.PolicyId is { } id ? policyNames.GetValueOrDefault(id) : null))
            .ToList();
        return new AnnouncementAudience(null, people, named, unknownPolicies,
            [.. policies.Where(p => !p.IsArchived).Select(p => p.Name)]);
    }

    public async Task<AnnouncementSendResult> SendAsync(AnnouncementSendRequest request)
    {
        if (!await IsAdminAsync()) return new AnnouncementSendResult(NotAdmin, null, 0, 0, 0, [], []);

        // Still here, still current, still within the admin's limit — checked
        // now, not when the card was made.
        var roster = (await RosterAsync()).Where(m => !m.Former).ToDictionary(m => m.UserId, StringComparer.Ordinal);
        var notSent = new List<string>();
        var sending = new List<(Member Member, bool Email)>();
        foreach (var r in request.Recipients.DistinctBy(r => r.UserId))
        {
            if (roster.TryGetValue(r.UserId, out var m)) sending.Add((m, r.Email));
            else notSent.Add((await _directory.GetUserAsync(r.UserId))?.Name ?? r.UserId);
        }

        var announcement = new Announcement
        {
            OrganizationId = _currentUser.OrganizationId!,
            GroupId = request.GroupId,
            Title = request.Title,
            Body = request.Body,
            Channels = request.Channels,
            FilterJson = request.FilterJson,
            CreatedByUserId = _currentUser.UserId!,
            CreatedAt = DateTime.UtcNow,
            CreatedVia = AnnouncementSource.FAH,
        };
        await _announcements.AddAsync(announcement);

        int bell = 0, emailed = 0, emailFailed = 0;
        var emailTried = new List<string>();
        foreach (var (member, email) in sending)
        {
            var body = Personalise(request.Body, member.Name);
            if (await _notifications.NotifyAsync(announcement.OrganizationId, member.UserId,
                    NotificationType.ANNOUNCEMENT, request.Title, body, url: null, announcementId: announcement.Id) is not null)
                bell++;

            if (request.Channels != AnnouncementChannels.BELL_AND_EMAIL || !email || !CanEmail(member.Email)) continue;
            emailTried.Add(member.UserId);
            bool sent;
            try
            {
                sent = await _email.SendAsync(member.Email!, request.Title, EmailHtml(request, body));
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Announcement email failed for {UserId}", member.UserId);
                sent = false;
            }
            if (sent) emailed++;
            else emailFailed++;
        }

        announcement.RecipientCount = bell;
        announcement.EmailCount = emailed;
        await _announcements.UpdateAsync(announcement);

        await _audit.WriteAsync(new AuditEvent(
            AuditActions.AnnouncementSend,
            $"Sent the announcement \"{request.Title}\" to {bell} {(bell == 1 ? "person" : "people")}"
                + (request.Channels == AnnouncementChannels.BELL_AND_EMAIL ? $" (bell and email; {emailed} emailed)" : " (bell)")
                + " through FAH",
            TargetType: "Announcement",
            TargetId: announcement.Id,
            Metadata: new { announcement.GroupId, bell, emailed, emailFailed, notSent = notSent.Count, request.Channels }));

        return new AnnouncementSendResult(null, announcement.Id, bell, emailed, emailFailed, notSent, emailTried);
    }

    public async Task<IReadOnlyList<AnnouncementSummary>> ListAsync(string? search, int take = 20)
    {
        if (!await IsAdminAsync()) return [];
        var words = (search ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matching = (await _announcements.ListRecentAsync(200))
            .Where(a => words.All(w => a.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
                                      || a.Body.Contains(w, StringComparison.OrdinalIgnoreCase)));

        var scope = await ScopeAsync();
        if (scope is null) return [.. matching.Take(take).Select(a => Summary(a))];

        // A policy-limited admin sees only sends that reached their people,
        // counted by their people: not the company's headcount, nor a
        // message to someone they don't cover.
        var shown = new List<AnnouncementSummary>();
        foreach (var a in matching)
        {
            if (shown.Count == take) break;
            var mine = (await _notifications.GetAnnouncementReceiptsAsync(a.Id)).Count(r => scope.Contains(r.UserId));
            if (mine > 0) shown.Add(Summary(a, mine));
        }
        return shown;
    }

    public async Task<AnnouncementReadStatus?> ReadStatusAsync(string groupId)
    {
        if (!await IsAdminAsync()) return null;
        var announcement = await _announcements.GetByGroupAsync(groupId);
        if (announcement is null) return null;

        var scope = await ScopeAsync();
        var receipts = (await _notifications.GetAnnouncementReceiptsAsync(announcement.Id))
            .Where(r => scope is null || scope.Contains(r.UserId))
            .ToList();
        if (scope is not null && receipts.Count == 0) return null;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in receipts.DistinctBy(r => r.UserId))
            names[r.UserId] = (await _directory.GetUserAsync(r.UserId))?.Name ?? r.UserId;

        return new AnnouncementReadStatus(
            scope is null ? Summary(announcement) : Summary(announcement, receipts.Select(r => r.UserId).Distinct().Count()),
            [.. receipts.Where(r => r.ReadAt is not null).OrderBy(r => r.ReadAt).Select(r => new AnnouncementReader(names[r.UserId], r.ReadAt!.Value))],
            [.. receipts.Where(r => r.ReadAt is null).Select(r => names[r.UserId]).Order(StringComparer.OrdinalIgnoreCase)]);
    }

    // ─── Who's who ───────────────────────────────────────────────────────

    private sealed record Member(
        string UserId, string Name, string? Nickname, string? Email, string? EmployeeNumber,
        bool Employed, bool Former, string? PolicyId);

    // Everyone in this company the admin may reach, with what decides whether
    // they count: employed here, former, and their policy (assigned, or the
    // company default).
    private async Task<List<Member>> RosterAsync()
    {
        var scope = await ScopeAsync();
        var memberships = (await _directory.GetMembershipsForCurrentOrgAsync())
            .Where(m => scope is null || scope.Contains(m.UserId))
            .ToList();
        var profiles = (await _directory.GetProfilesForCurrentOrgAsync())
            .GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ids = memberships.Select(m => m.UserId).ToHashSet(StringComparer.Ordinal);
        var users = (await _directory.GetUsersAsync()).Where(u => ids.Contains(u.Id)).ToDictionary(u => u.Id, StringComparer.Ordinal);
        var effective = await _policies.GetEffectivePoliciesForEmployeesAsync(ids);
        var today = MalaysiaToday();

        return [.. memberships
            .Where(m => users.ContainsKey(m.UserId))
            .Select(m => new Member(
                m.UserId,
                users[m.UserId].Name,
                m.Nickname,
                users[m.UserId].Email,
                m.EmployeeNumber,
                m.IsEmployed(),
                IsFormer(m, profiles.GetValueOrDefault(m.UserId), today),
                effective.TryGetValue(m.UserId, out var policy) ? policy.Id : null))];
    }

    // The app's "former employee": archived (left, or transferred out), as
    // Auth decides it — plus a leave date already passed, and someone who
    // removed the company from their account.
    public static bool IsFormer(OrganizationMembership membership, EmployeeProfile? profile, DateTime today) =>
        membership.HiddenByEmployeeAt is not null
        || (profile is not null && (profile.IsArchived || (profile.LeaveDate is { } left && left.Date < today)));

    // An exact email, employee number, name or nickname first; else a name
    // that contains what was asked, if only one does.
    private static List<Member> Find(List<Member> roster, string asked)
    {
        var exact = roster.Where(m => Same(m.Email, asked) || Same(m.EmployeeNumber, asked)
                                      || Same(m.Name, asked) || Same(m.Nickname, asked)).ToList();
        if (exact.Count > 0) return exact;
        return [.. roster.Where(m => m.Name.Contains(asked, StringComparison.OrdinalIgnoreCase))];
    }

    // The people a policy-limited admin covers; null = everyone.
    private async Task<HashSet<string>?> ScopeAsync()
    {
        if (!string.Equals(_currentUser.Role, OrgRoles.Admin, StringComparison.OrdinalIgnoreCase)) return null;
        if ((await _access.GetAccessAsync()).PolicyScope is not { } policyIds) return null;
        var resolved = await _scopeResolver.ResolveAsync(_currentUser.OrganizationId!, _currentUser.UserId!, policyIds);
        return resolved.UserIds.ToHashSet(StringComparer.Ordinal);
    }

    // An admin or the owner here — not Fusioneta support — who may see the
    // company's employees: announcing to people means listing them, so the
    // Employees grant (View is enough) applies, as on the Employees screen.
    private async Task<bool> IsAdminAsync() =>
        !_currentUser.IsSupport && _currentUser.OrganizationId is not null && OrgRoles.IsAdministrative(_currentUser.Role)
        && await _access.GetCallerLevelAsync(OrgModules.Employees) >= ModuleLevel.View;

    // ─── Message ─────────────────────────────────────────────────────────

    public static string Personalise(string body, string name) =>
        body.Replace(NameToken, name, StringComparison.OrdinalIgnoreCase);

    public static bool CanEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email) && email.Contains('@') && !email.Trim().EndsWith('@');

    private static string EmailHtml(AnnouncementSendRequest request, string body)
    {
        var paragraphs = body.Replace("\r\n", "\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => EmailTemplate.Paragraph(WebUtility.HtmlEncode(p).Replace("\n", "<br>")));
        return EmailTemplate.Wrap(
            request.Title,
            string.Concat(paragraphs)
                + EmailTemplate.Paragraph(
                    $"From {WebUtility.HtmlEncode(request.CompanyName)}. You can also find this under the bell in AltomateHR.",
                    muted: true),
            preheader: request.Title);
    }

    // `reached`: for a policy-limited admin, how many of their people it went to
    // (the company-wide counts stay hidden).
    private static AnnouncementSummary Summary(Announcement a, int? reached = null) =>
        new(a.Id, a.GroupId, a.Title, a.Body, a.Channels, a.CreatedAt, reached ?? a.RecipientCount, reached is null ? a.EmailCount : 0);

    private static bool Same(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static DateTime MalaysiaToday()
    {
        try
        {
            return TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "Asia/Kuala_Lumpur").Date;
        }
        catch (TimeZoneNotFoundException)
        {
            return DateTime.UtcNow.AddHours(8).Date;
        }
    }
}
