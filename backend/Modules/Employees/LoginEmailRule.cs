using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Organizations;

namespace AltomateHR.Api.Modules.Employees;

// A login email is global: it signs that person in to EVERY company they
// belong to. Changing it from one company could hand another company's access
// to whoever owns the new address. So beyond the company the caller is
// working in (where the caller of this rule has already checked they manage
// this person), the caller must be able to manage the person in EVERY other
// company the login opens — the same bar as editing them there:
//
//   · its Owner; or
//   · an Admin there with Employees at Manage whose employee scope covers
//     the person (a staff member only — an Admin's login is the Owner's to
//     change, and an Owner's only support's, as on the edit form).
//
// No exception for your own login: for an admin of several companies, a
// stolen session (or an acting key) changing it would take over all of them.
// Altomate support may always.
public static class LoginEmailRule
{
    public const string SharedLoginRefusal =
        "This person's login also opens another company where you can't manage them, so its "
        + "email can't be changed from here. Ask that company's owner or Altomate support to change it.";

    // Null when the change is allowed; otherwise the refusal to show.
    // `scopes` resolves a policy-limited admin's people; without it such an
    // admin is refused rather than guessed at.
    public static async Task<string?> RefusalAsync(
        IOrganizationMembershipRepository memberships, ICurrentUser? caller, string userId,
        IEmployeeScopeResolver? scopes = null)
    {
        if (caller?.IsSupport ?? false) return null;

        var callerId = caller?.UserId;
        if (callerId is null || caller!.OrganizationId is null) return SharedLoginRefusal;

        var mine = (await memberships.GetByUserAsync(callerId))
            .GroupBy(m => m.OrganizationId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var theirs in await memberships.GetByUserAsync(userId))
        {
            if (theirs.OrganizationId == caller.OrganizationId) continue;
            if (!mine.TryGetValue(theirs.OrganizationId, out var me)
                || !await ManagesThereAsync(me, theirs, scopes))
                return SharedLoginRefusal;
        }
        return null;
    }

    private static async Task<bool> ManagesThereAsync(
        OrganizationMembership me, OrganizationMembership them, IEmployeeScopeResolver? scopes)
    {
        if (IsOwner(them)) return false;
        if (IsOwner(me)) return true;
        if (!string.Equals(me.Role, OrgRoles.Admin, StringComparison.OrdinalIgnoreCase)) return false;
        if (OrgRoles.IsAdministrative(them.Role)) return false;

        var employees = me.Modules is null
            ? ModuleLevel.Manage
            : OrgModules.ParseGrant(me.Modules).GetValueOrDefault(OrgModules.Employees, ModuleLevel.None);
        if (employees != ModuleLevel.Manage) return false;

        if (me.PolicyScope is null) return true;
        if (scopes is null) return false;

        var covered = await scopes.ResolveAsync(me.OrganizationId, me.UserId, OrgModules.Split(me.PolicyScope));
        return covered.UserIds.Contains(them.UserId, StringComparer.Ordinal);
    }

    private static bool IsOwner(OrganizationMembership m) =>
        string.Equals(m.Role, OrgRoles.Owner, StringComparison.OrdinalIgnoreCase);
}
