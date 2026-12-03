using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Auth;

namespace AltomateHR.Api.Modules.Employees;

// Public read surface over the supervisor relationship, so other modules
// (leave, claims, …) can route approvals without touching the repositories
// directly. The supervisor is per active-org membership — someone can supervise
// in one org and be a plain employee in another.
public interface ISupervisionService
{
    // Email lookup so approver views can label a request by who filed it.
    Task<IReadOnlyDictionary<string, string>> GetEmailsAsync(IEnumerable<string> userIds);

    // The person's real name, for the same views. Only people who HAVE one are
    // in the result: a blank name is left for the client to fall back to the
    // email, rather than sent as "" and shown as nobody.
    Task<IReadOnlyDictionary<string, string>> GetNamesAsync(IEnumerable<string> userIds);

    // True when `role` is an administrative (Admin/Owner) seat.
    //
    // Named for approval for historical reasons, but every caller uses it as a
    // VISIBILITY check — "may this person see another employee's data" — which
    // is what an oversight seat is for. It grants no power to decide a request:
    // approval routing goes through IApprovalRouter, which excludes these roles
    // outright. See OrgRoles.
    bool IsOrgApprover(string? role);

    // Everyone in the current org holding an administrative seat. Approval
    // routing subtracts these, so an admin sitting in a team never becomes
    // somebody's approver.
    Task<IReadOnlySet<string>> GetAdministrativeUserIdsAsync();

    // This person's role in the current org, or null when they aren't a member
    // here. Teams reads it to tell whether a placement above the bottom layer
    // has to make them a Supervisor first.
    Task<string?> GetRoleAsync(string userId);

    // Make a plain Employee a Supervisor in the current org. Teams calls this
    // when an admin puts them above the bottom layer: that layer IS an
    // approver seat, and the approvals screens open on the role. True when
    // the role changed; false for anyone who isn't a plain Employee here
    // (a Supervisor already, an admin seat, or not a member).
    Task<bool> PromoteToSupervisorAsync(string userId);
}

public class SupervisionService : ISupervisionService
{
    private readonly IDirectoryService _directory;
    private readonly IOrganizationMembershipRepository _memberships;

    public SupervisionService(IOrganizationMembershipRepository memberships, IDirectoryService directory)
    {
        _memberships = memberships;
        _directory = directory;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetEmailsAsync(IEnumerable<string> userIds)
    {
        var wanted = userIds.ToHashSet();
        if (wanted.Count == 0) return new Dictionary<string, string>();
        var users = await _directory.GetUsersAsync();
        return users.Where(u => wanted.Contains(u.Id)).ToDictionary(u => u.Id, u => u.Email);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetNamesAsync(IEnumerable<string> userIds)
    {
        var wanted = userIds.ToHashSet();
        if (wanted.Count == 0) return new Dictionary<string, string>();
        var users = await _directory.GetUsersAsync();
        // Shown on screens (lists, approvals, notifications), so the nickname
        // rides along: "Ahmad bin Ali (Mat)".
        var nicknames = (await _directory.GetMembershipsForCurrentOrgAsync())
            .Where(m => !string.IsNullOrWhiteSpace(m.Nickname))
            // A background job has no current org, so one person can appear
            // once per company — never let that throw.
            .GroupBy(m => m.UserId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Nickname, StringComparer.Ordinal);
        return users
            .Where(u => wanted.Contains(u.Id) && !string.IsNullOrWhiteSpace(u.Name))
            .ToDictionary(u => u.Id, u => PersonName.WithNickname(u.Name.Trim(), nicknames.GetValueOrDefault(u.Id)));
    }

    public bool IsOrgApprover(string? role) => OrgRoles.IsAdministrative(role);

    // Admins and owners never approve — except one who also works here as a
    // Supervisor: in their employee-portal session they are that team's
    // supervisor like any other (see MembershipRoles).
    public async Task<IReadOnlySet<string>> GetAdministrativeUserIdsAsync() =>
        (await _directory.GetMembershipsForCurrentOrgAsync())
            .Where(m => OrgRoles.IsAdministrative(m.Role)
                        && !string.Equals(m.EmploymentRole(), OrgRoles.Supervisor, StringComparison.Ordinal))
            .Select(m => m.UserId)
            .ToHashSet();

    public async Task<string?> GetRoleAsync(string userId) =>
        (await _directory.GetMembershipForUserAsync(userId))?.Role;

    public async Task<bool> PromoteToSupervisorAsync(string userId)
    {
        var membership = await _directory.GetMembershipForUserAsync(userId);
        if (membership is null
            || !string.Equals(membership.Role, OrgRoles.Employee, StringComparison.OrdinalIgnoreCase))
            return false;

        // Through SetRole, as every Role write is, so Role and EmploymentRole
        // never disagree.
        membership.SetRole(OrgRoles.Supervisor);
        await _memberships.UpdateAsync(membership);
        return true;
    }
}
