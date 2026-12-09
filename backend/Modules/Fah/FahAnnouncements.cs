using System.Text;
using System.Text.Json;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Announcements;
using AltomateHR.Api.Modules.Announcements.Dtos;
using AltomateHR.Api.Modules.Announcements.Entities;
using AltomateHR.Api.Modules.Auth;

namespace AltomateHR.Api.Modules.Fah;

// Only companies the admin administers (Admin or Owner there, not former):
// any other company named is refused, never looked in. Each company's part
// runs in that company as the admin there — the signed-in one with this
// request's own services, another through ICompanyScopes — so their role
// and employee limit THERE decide who they can reach.
public class FahAnnouncements : IFahAnnouncements
{
    public const int MaxTitle = 120;
    public const int MaxMessage = 4000;

    // Names listed per company in what FAH hears and on the card.
    private const int NamesShown = 100;
    private const string All = "all";

    private readonly ICompanyScopes _scopes;
    private readonly IAuthService _auth;
    private readonly ICurrentUser _currentUser;
    private readonly IServiceProvider _services;

    public FahAnnouncements(ICompanyScopes scopes, IAuthService auth, ICurrentUser currentUser, IServiceProvider services)
    {
        _scopes = scopes;
        _auth = auth;
        _currentUser = currentUser;
        _services = services;
    }

    public IReadOnlyList<FahTool> Tools(IReadOnlyList<UserOrgDto> companies)
    {
        if (_currentUser.IsSupport || _currentUser.IsFormer || companies.Count == 0) return [];
        var several = companies.Count > 1;

        var audience = new Dictionary<string, object>
        {
            ["everyone"] = new { type = "boolean", description = "Every current employee of each company." },
            ["policies"] = new
            {
                type = "array",
                items = new { type = "string" },
                description = "Only the current employees on these policies (by name; someone with no policy counts as on the company's default).",
            },
            ["people"] = new
            {
                type = "array",
                items = new { type = "string" },
                description = "Named people, by name, email or employee number — added to everyone above.",
            },
        };
        if (several)
            audience["companies"] = new
            {
                type = "array",
                items = new { type = "string" },
                description = "Which of the admin's companies, by name (or id, where two share a name), or [\"all\"]. "
                    + "Default: the signed-in company. Only companies where they're an admin.",
            };

        var send = new Dictionary<string, object>(audience)
        {
            ["title"] = new { type = "string", description = $"A short title, shown in bold in the bell and as the email subject (up to {MaxTitle} characters)." },
            ["message"] = new
            {
                type = "string",
                description = $"The full message (up to {MaxMessage} characters). {AnnouncementService.NameToken} becomes each person's name. "
                    + "No salary, IC, bank or other private details.",
            },
            ["email"] = new
            {
                type = "boolean",
                description = "false = bell only; true = bell and email. Ask the admin every time; never choose for them.",
            },
        };

        return
        [
            new FahTool(IFahAnnouncements.PreviewTool,
                "Who an announcement would reach: current employees (people who have left are never included), by company. "
                + "Read-only; nothing is sent. Pick people with everyone, policies and/or people (combined).",
                Schema(audience)),
            new FahTool(IFahAnnouncements.SendTool,
                "Send an announcement to employees: a bell notification in AltomateHR (and their phone if they turned on "
                + "notifications), plus an email copy if email is true. The admin sees a card with the recipients by company, "
                + "the channels and the full message, with Confirm and Cancel; nothing is sent until they press Confirm. "
                + "To change anything on it, call this again.",
                Schema(send, "title", "message", "email")),
            new FahTool(IFahAnnouncements.ReadStatusTool,
                "Past announcements and who has read them. With announcement (words from its title or message, or its id), "
                + "lists who has read it (and when) and who hasn't. Without, lists the recent ones.",
                Schema(new Dictionary<string, object>
                {
                    ["announcement"] = new { type = "string", description = "Words from its title or message, or its id. Leave out to list recent ones." },
                })),
        ];
    }

    // ─── Audience ────────────────────────────────────────────────────────

    private sealed record Ask(
        IReadOnlyList<UserOrgDto> Companies, bool Everyone, IReadOnlyList<string> Policies, IReadOnlyList<string> People);

    private sealed record Found(UserOrgDto Company, AnnouncementAudience Audience);

    private static (Ask? Ask, string? Error) Read(JsonElement input, IReadOnlyList<UserOrgDto> companies, string signedIn)
    {
        var everyone = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("everyone", out var e) && e.ValueKind == JsonValueKind.True;
        var policies = List(input, "policies");
        var people = List(input, "people");
        if (!everyone && policies.Count == 0 && people.Count == 0)
            return (null, "Say who it's for: everyone, some policies, and/or named people.");

        var asked = List(input, "companies");
        var targets = new List<UserOrgDto>();
        if (asked.Count == 0)
        {
            if (companies.FirstOrDefault(c => c.OrganizationId == signedIn) is not { } here)
                return (null, "You're not an admin of the company you're signed into, so FAH can't send announcements from here.");
            targets.Add(here);
        }
        foreach (var name in asked)
        {
            if (Same(name, All))
            {
                targets.AddRange(companies);
                continue;
            }
            var company = FahCompanyList.Find(companies, name);
            if (company is null)
                return (null, $"\"{name}\" isn't one of the companies the admin administers, or more than one has that name. "
                    + $"Theirs: {string.Join(", ", companies.Select(c => FahCompanyList.Label(companies, c)))}. "
                    + "Announcements go only to companies where they're an admin.");
            targets.Add(company);
        }
        return (new Ask([.. targets.DistinctBy(t => t.OrganizationId)], everyone, policies, people), null);
    }

    // Each company's audience, and anything that stops the send outright:
    // a named person found nowhere or matching several, a policy no company has.
    private async Task<(List<Found> Found, string? Error)> FindAsync(Ask ask, bool needEmail, IReadOnlyList<UserOrgDto> companies)
    {
        var query = new AnnouncementAudienceQuery(ask.Everyone, ask.Policies, ask.People, needEmail);
        var found = new List<Found>();
        foreach (var company in ask.Companies)
            found.Add(new Found(company, await InAsync(company, sp => sp.GetRequiredService<IAnnouncementService>().FindAudienceAsync(query))));

        var problems = new List<string>();
        var usable = found.Where(f => f.Audience.Refusal is null).ToList();
        if (usable.Count == 0) return (found, string.Join(" ", found.Select(f => $"{f.Company.Name}: {f.Audience.Refusal}")));

        foreach (var asked in ask.People)
        {
            var outcomes = usable.SelectMany(f => f.Audience.Named.Where(n => Same(n.Asked, asked)).Select(n => (f.Company, n))).ToList();
            if (outcomes.Any(o => o.n.Outcome == NamedOutcome.Found)) continue;
            if (outcomes.FirstOrDefault(o => o.n.Outcome == NamedOutcome.Ambiguous) is { n: not null } several)
                problems.Add($"\"{asked}\" matches more than one person in {several.Company.Name}: {several.n.Detail}. Ask which one (an email is surest).");
            else if (!outcomes.Any(o => o.n.Outcome == NamedOutcome.Former))
                problems.Add($"No current employee matches \"{asked}\" in {string.Join(", ", usable.Select(f => f.Company.Name))}.");
        }
        foreach (var policy in ask.Policies)
        {
            if (usable.Any(f => !f.Audience.UnknownPolicies.Contains(policy.Trim(), StringComparer.OrdinalIgnoreCase))) continue;
            problems.Add($"No company has a policy named \"{policy}\". Their policies: "
                + string.Join("; ", usable.Select(f => $"{f.Company.Name}: {string.Join(", ", f.Audience.CompanyPolicies)}")) + ".");
        }
        return (found, problems.Count == 0 ? null : string.Join("\n", problems));
    }

    // What a company's line says besides its people.
    private static List<string> Notes(AnnouncementAudience audience)
    {
        var notes = new List<string>();
        if (audience.Refusal is { } refusal) notes.Add(refusal);
        foreach (var policy in audience.UnknownPolicies) notes.Add($"No policy named \"{policy}\" here.");
        foreach (var n in audience.Named.Where(n => n.Outcome == NamedOutcome.Former))
            notes.Add($"{n.Detail} has left — not included.");
        return notes;
    }

    // ─── Lookups ─────────────────────────────────────────────────────────

    public async Task<(string Text, bool IsError)> LookAsync(string tool, JsonElement input, IReadOnlyList<UserOrgDto> companies)
    {
        if (Tools(companies).Count == 0) return ("Announcements are for admins of a company.", true);
        return tool == IFahAnnouncements.ReadStatusTool
            ? await ReadStatusAsync(input, companies)
            : await PreviewAsync(input, companies);
    }

    private async Task<(string, bool)> PreviewAsync(JsonElement input, IReadOnlyList<UserOrgDto> companies)
    {
        var (ask, error) = Read(input, companies, _currentUser.OrganizationId!);
        if (ask is null) return (error!, true);
        var needEmail = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.True;
        var (found, problem) = await FindAsync(ask, needEmail, companies);

        var text = new StringBuilder();
        var people = found.SelectMany(f => f.Audience.People).Select(p => p.UserId).Distinct().Count();
        text.Append($"It would reach {people} {(people == 1 ? "person" : "people")} (current employees only; nothing sent).");
        foreach (var f in found)
        {
            text.Append($"\n\n{f.Company.Name}: {f.Audience.People.Count}");
            foreach (var note in Notes(f.Audience)) text.Append($"\n- {note}");
            if (f.Audience.People.Count > 0) text.Append("\n" + Names(f.Audience.People.Select(p => p.Name)));
            var noEmail = f.Audience.People.Where(p => !p.CanEmail).Select(p => p.Name).ToList();
            if (noEmail.Count > 0) text.Append($"\nNo email address (bell only): {Names(noEmail)}");
        }
        if (problem is not null) text.Append($"\n\nBefore sending: {problem}");
        return (text.ToString(), false);
    }

    private async Task<(string, bool)> ReadStatusAsync(JsonElement input, IReadOnlyList<UserOrgDto> companies)
    {
        var asked = Text(input, "announcement");
        var sent = new List<(UserOrgDto Company, AnnouncementSummary Summary)>();
        foreach (var company in companies)
            foreach (var a in await InAsync(company, sp => sp.GetRequiredService<IAnnouncementService>().ListAsync(null, 50)))
                sent.Add((company, a));

        if (sent.Count == 0) return ("No announcements have been sent in the admin's companies yet.", false);

        var groups = sent.GroupBy(s => s.Summary.GroupId).ToList();
        var matching = asked is null
            ? groups
            : groups.Where(g => g.Key == asked || g.Any(s => s.Summary.Id == asked)).ToList() is { Count: > 0 } byId
                ? byId
                : groups.Where(g => Words(asked).All(w => g.Any(s =>
                    s.Summary.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
                    || s.Summary.Body.Contains(w, StringComparison.OrdinalIgnoreCase)))).ToList();

        if (matching.Count == 0)
            return ($"No announcement matches \"{asked}\". Recent ones:\n{Listing(groups.Take(10))}", false);
        if (asked is null || matching.Count > 1)
            return ((asked is null ? "Recent announcements, newest first:\n" : $"More than one matches \"{asked}\" — which one?\n")
                + Listing(matching.Take(15)), false);

        var group = matching[0];
        var first = group.First().Summary;
        var text = new StringBuilder($"\"{first.Title}\" — {Heading(group)}");
        foreach (var (company, _) in group)
        {
            var status = await InAsync(company, sp => sp.GetRequiredService<IAnnouncementService>().ReadStatusAsync(group.Key));
            if (status is null) continue;
            text.Append($"\n\n{company.Name}: {status.Read.Count} read, {status.Unread.Count} not yet.");
            if (status.Unread.Count > 0) text.Append($"\nNot read yet: {Names(status.Unread)}");
            if (status.Read.Count > 0)
                text.Append($"\nRead: {Names(status.Read.Select(r => $"{r.Name} ({Local(r.ReadAt):d MMM, h:mm tt})"))}");
        }
        return (text.ToString(), false);
    }

    private static string Listing(IEnumerable<IGrouping<string, (UserOrgDto Company, AnnouncementSummary Summary)>> groups) =>
        string.Join("\n", groups.Select(g => $"- \"{g.First().Summary.Title}\" (id {g.Key}) — {Heading(g)}"));

    private static string Heading(IEnumerable<(UserOrgDto Company, AnnouncementSummary Summary)> group)
    {
        var rows = group.ToList();
        var s = rows[0].Summary;
        var channels = s.Channels == AnnouncementChannels.BELL_AND_EMAIL ? "bell and email" : "bell";
        return $"sent {Local(rows.Min(r => r.Summary.CreatedAt)):d MMM yyyy, h:mm tt} by {channels} to "
            + string.Join(", ", rows.Select(r => $"{r.Summary.RecipientCount} in {r.Company.Name}"));
    }

    // ─── Send ────────────────────────────────────────────────────────────

    public async Task<(FahAnnouncementPlan? Plan, string? Error)> PrepareAsync(JsonElement input, IReadOnlyList<UserOrgDto> companies)
    {
        if (Tools(companies).Count == 0) return (null, "Announcements are for admins of a company.");

        var title = Text(input, "title");
        var message = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString()!.Trim() : null;
        if (title is null) return (null, "Give the announcement a short title.");
        if (title.Length > MaxTitle) return (null, $"The title is {title.Length} characters; keep it to {MaxTitle}.");
        if (string.IsNullOrEmpty(message)) return (null, "Write the message.");
        if (message.Length > MaxMessage) return (null, $"The message is {message.Length} characters; keep it to {MaxMessage}.");
        if (!input.TryGetProperty("email", out var email) || email.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return (null, "Ask the admin first: bell only, or bell and email? Don't choose for them.");
        var withEmail = email.ValueKind == JsonValueKind.True;

        var (ask, error) = Read(input, companies, _currentUser.OrganizationId!);
        if (ask is null) return (null, error);
        var (found, problem) = await FindAsync(ask, withEmail, companies);
        if (problem is not null) return (null, problem);

        var emailed = new HashSet<string>(StringComparer.Ordinal);
        var lines = found.Select(f => new FahAnnouncementCompany(
            f.Company.OrganizationId,
            FahCompanyList.Label(companies, f.Company),
            [.. f.Audience.People.Select(p =>
            {
                var send = withEmail && p.CanEmail && emailed.Add(p.UserId);
                return new FahAnnouncementPerson(p.UserId, p.Name, send, withEmail && !p.CanEmail);
            })],
            Notes(f.Audience))).ToList();

        if (lines.All(l => l.People.Count == 0))
            return (null, "Nobody matches: no current employee is on that list."
                + string.Concat(lines.Where(l => l.Notes.Count > 0).Select(l => $" {l.Company}: {string.Join(" ", l.Notes)}")));

        var filter = JsonSerializer.Serialize(new
        {
            companies = ask.Companies.Select(c => c.Name),
            everyone = ask.Everyone,
            policies = ask.Policies,
            people = ask.People,
        });
        return (new FahAnnouncementPlan(Guid.NewGuid().ToString(), title, message, withEmail, filter, lines), null);
    }

    public async Task<(string Text, bool Sent)> RunAsync(FahAnnouncementPlan plan)
    {
        // Their companies now, not when the card was made.
        var current = (await _auth.GetOrgsAsync(_currentUser.UserId!))
            .Where(o => !o.IsFormer && OrgRoles.IsAdministrative(o.Role)).ToList();
        var text = new StringBuilder($"Announcement \"{plan.Title}\":");
        var any = false;
        // One email per person, wherever it lands: if the line meant to carry
        // someone's email doesn't send it (they left that company, or the
        // admin lost access there), the next line that reaches them does.
        var wantEmail = plan.Companies.SelectMany(c => c.People).Where(p => p.Email)
            .Select(p => p.UserId).ToHashSet(StringComparer.Ordinal);
        var emailed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in plan.Companies)
        {
            if (line.People.Count == 0) continue;
            if (current.FirstOrDefault(c => c.OrganizationId == line.OrganizationId) is not { } company)
            {
                text.Append($"\n- {line.Company}: not sent — the admin is no longer an admin there.");
                continue;
            }
            var request = new AnnouncementSendRequest(
                plan.GroupId, company.Name, plan.Title, plan.Message,
                plan.Email ? AnnouncementChannels.BELL_AND_EMAIL : AnnouncementChannels.BELL,
                plan.FilterJson,
                [.. line.People.Select(p => new AnnouncementRecipient(p.UserId, wantEmail.Contains(p.UserId) && !emailed.Contains(p.UserId)))]);
            var result = await InAsync(company, sp => sp.GetRequiredService<IAnnouncementService>().SendAsync(request));
            if (result.Refusal is { } refusal)
            {
                text.Append($"\n- {line.Company}: not sent — {refusal}");
                continue;
            }
            emailed.UnionWith(result.EmailTried);
            any |= result.Bell > 0;
            text.Append($"\n- {line.Company}: sent to {result.Bell} in the bell");
            if (plan.Email) text.Append($", {result.Emailed} emailed" + (result.EmailFailed > 0 ? $" ({result.EmailFailed} emails failed)" : ""));
            text.Append('.');
            if (result.NotSent.Count > 0) text.Append($" Not sent to {Names(result.NotSent)} — no longer current here.");
        }
        return (text.ToString(), any);
    }

    // ─── Helpers ─────────────────────────────────────────────────────────

    // Work in a company: the signed-in one as the admin themselves, another
    // as the admin there.
    private Task<T> InAsync<T>(UserOrgDto company, Func<IServiceProvider, Task<T>> work) =>
        company.OrganizationId == _currentUser.OrganizationId
            ? work(_services)
            : _scopes.RunAsync(company.OrganizationId, company.Role, work);

    private static string Names(IEnumerable<string> names)
    {
        var all = names.ToList();
        return all.Count <= NamesShown
            ? string.Join(", ", all)
            : string.Join(", ", all.Take(NamesShown)) + $" and {all.Count - NamesShown} more";
    }

    private static List<string> List(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? [.. v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)]
            : [];

    private static string? Text(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString()?.Trim() is { Length: > 0 } s ? s : null;

    private static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static JsonElement Schema(Dictionary<string, object> properties, params string[] required) =>
        JsonSerializer.SerializeToElement(new { type = "object", properties, required });

    private static DateTime Local(DateTime utc)
    {
        try
        {
            return TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.SpecifyKind(utc, DateTimeKind.Utc), "Asia/Kuala_Lumpur");
        }
        catch (TimeZoneNotFoundException)
        {
            return utc.AddHours(8);
        }
    }
}
