using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Leave;
using AltomateHR.Api.Modules.Policies.Dtos;
using AltomateHR.Api.Modules.Policies.Entities;

namespace AltomateHR.Api.Modules.Policies;

// Owns policy CRUD and resolves an employee's effective policy for other
// modules. Reads the employee's PolicyId from their active-org membership
// (a deliberate cross-module read — policy resolution is a Policy concern).
public class PolicyService : IPolicyService
{
    private readonly IDirectoryService _directory;
    private readonly IEmployeePolicyRepository _policies;
    private readonly IPolicyLeaveEntitlementRepository _entitlements;

    // Optional like _access: a hand-built instance in a test needs neither.
    private readonly IPolicyOvertimeRateRepository? _overtimeRates;
    private readonly Overtime.IOvertimeTypeRepository? _overtimeTypes;

    // Optional so hand-built instances in tests need not supply it; without
    // it every caller is treated as unrestricted (as an Owner is).
    private readonly Organizations.IModuleAccessService? _access;

    // "This year" for the dated leave-day rules.
    private readonly TimeProvider _clock;

    public PolicyService(
        IEmployeePolicyRepository policies,
        IPolicyLeaveEntitlementRepository entitlements,
        IDirectoryService directory,
        Organizations.IModuleAccessService? access = null,
        IPolicyOvertimeRateRepository? overtimeRates = null,
        Overtime.IOvertimeTypeRepository? overtimeTypes = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _access = access;
        _overtimeRates = overtimeRates;
        _overtimeTypes = overtimeTypes;
        _policies = policies;
        _entitlements = entitlements;
        _directory = directory;
    }

    public async Task<IEnumerable<PolicyDto>> GetAllAsync()
    {
        var policies = await _policies.GetAllAsync();
        var rates = _overtimeRates is null
            ? Enumerable.Empty<PolicyOvertimeRate>().ToLookup(r => r.PolicyId)
            : (await _overtimeRates.GetAllAsync()).ToLookup(r => r.PolicyId);
        var result = new List<PolicyDto>(policies.Count);
        foreach (var policy in policies)
            result.Add(ToDto(policy, await _entitlements.GetByPolicyAsync(policy.Id), rates[policy.Id]));
        return result;
    }

    public async Task<IEnumerable<PolicyDto>> GetVisibleAsync()
    {
        var access = await AccessAsync();
        var all = await GetAllAsync();
        if (access?.PolicyScope is null) return all;

        var visible = all.Where(p => access.CanEditPolicy(p.Id)).ToList();
        foreach (var policy in visible) policy.CanEdit = !await CoversAdministratorsAsync(policy.Id);
        return visible;
    }

    // Whether any of the company's admins or its owner resolves to this policy.
    private async Task<bool> CoversAdministratorsAsync(string policyId)
    {
        var administrators = (await _directory.GetMembershipsForCurrentOrgAsync())
            .Where(m => Common.OrgRoles.IsAdministrative(m.Role))
            .Select(m => m.UserId);
        return (await GetEffectivePoliciesForEmployeesAsync(administrators))
            .Values.Any(p => p.Id == policyId);
    }

    private async Task<Organizations.AdminAccess?> AccessAsync() =>
        _access is null ? null : await _access.GetAccessAsync();

    // Creating, archiving and choosing the default reach the whole company —
    // the Owner's call. Admins edit the policies they're given instead.
    private async Task<PolicySaveResult?> RefuseUnlessCompanyWideAsync(string what) =>
        await AccessAsync() is { ManagesAllPolicies: false }
            ? new PolicySaveResult(false, null,
                $"Only the organization's owner can {what}. You can edit the policies your admin access covers.",
                Forbidden: true)
            : null;

    public async Task<PolicySaveResult> CreateAsync(SavePolicyDto dto)
    {
        if (await RefuseUnlessCompanyWideAsync("create a policy") is { } refused) return refused;

        var name = dto.Name.Trim();
        if (await _policies.GetByNameAsync(name) is not null)
            return new PolicySaveResult(false, null, $"A policy named \"{name}\" already exists.");

        if (await OvertimeRatesProblemAsync(dto.OvertimeRates) is { } overtimeProblem)
            return new PolicySaveResult(false, null, overtimeProblem);
        // A new policy has no history: changes of any year are allowed.
        if (LeaveChangesProblem(dto.LeaveEntitlementChanges, null) is { } leaveProblem)
            return new PolicySaveResult(false, null, leaveProblem);

        var now = DateTime.UtcNow;
        var policy = Apply(new EmployeePolicy { CreatedAt = now }, dto, name);
        policy.UpdatedAt = now;
        // First policy in the org becomes the default automatically.
        policy.IsDefault = await _policies.GetDefaultAsync() is null;

        await _policies.AddAsync(policy);
        var entitlements = await SaveEntitlementsAsync(policy.Id, dto, []);
        var rates = await SaveOvertimeRatesAsync(policy.Id, dto.OvertimeRates);

        return new PolicySaveResult(true, ToDto(policy, entitlements, rates), null);
    }

    public async Task<PolicySaveResult> UpdateAsync(string id, SavePolicyDto dto)
    {
        var policy = await _policies.GetByIdAsync(id);
        var access = await AccessAsync();
        // A policy outside an admin's scope is one they can't see — a 404,
        // not a 403 that would confirm it exists.
        if (policy is null || access is not null && !access.CanEditPolicy(id))
            return new PolicySaveResult(false, null, null);   // → 404

        // An admin limited to some policies covers only the STAFF on them.
        // The company's admins and owner sit on a policy too — explicitly, or
        // through the default — and a limited admin mustn't change their leave
        // or clock-in rules, so such a policy stays the Owner's.
        if (access?.PolicyScope is not null && await CoversAdministratorsAsync(id))
        {
            return new PolicySaveResult(false, null,
                "This policy also applies to the company's admins or owner, so only the owner can change it.",
                Forbidden: true);
        }

        var name = dto.Name.Trim();
        var clash = await _policies.GetByNameAsync(name);
        if (clash is not null && clash.Id != id)
        {
            // Don't name a policy the caller can't see.
            return new PolicySaveResult(false, null, access is null || access.CanEditPolicy(clash.Id)
                ? $"A policy named \"{name}\" already exists."
                : $"The name \"{name}\" isn't available. Choose another.");
        }

        if (await OvertimeRatesProblemAsync(dto.OvertimeRates) is { } overtimeProblem)
            return new PolicySaveResult(false, null, overtimeProblem);
        var stored = await _entitlements.GetByPolicyAsync(policy.Id);
        if (LeaveChangesProblem(dto.LeaveEntitlementChanges, stored) is { } leaveProblem)
            return new PolicySaveResult(false, null, leaveProblem);

        Apply(policy, dto, name);
        policy.UpdatedAt = DateTime.UtcNow;
        await _policies.UpdateAsync(policy);
        var entitlements = await SaveEntitlementsAsync(policy.Id, dto, stored);
        var rates = await SaveOvertimeRatesAsync(policy.Id, dto.OvertimeRates);

        return new PolicySaveResult(true, ToDto(policy, entitlements, rates), null);
    }

    public async Task<PolicySaveResult> SetArchivedAsync(string id, bool archived)
    {
        if (await RefuseUnlessCompanyWideAsync(archived ? "archive a policy" : "restore a policy") is { } refused)
            return refused;

        var policy = await _policies.GetByIdAsync(id);
        if (policy is null) return new PolicySaveResult(false, null, null);

        policy.IsArchived = archived;
        if (archived) policy.IsDefault = false;   // an archived policy can't be the default
        policy.UpdatedAt = DateTime.UtcNow;
        await _policies.UpdateAsync(policy);
        return new PolicySaveResult(true, ToDto(policy, await _entitlements.GetByPolicyAsync(policy.Id), await RatesOfAsync(policy.Id)), null);
    }

    public async Task<PolicySaveResult> SetDefaultAsync(string id)
    {
        if (await RefuseUnlessCompanyWideAsync("choose the default policy") is { } refused) return refused;

        var policy = await _policies.GetByIdAsync(id);
        if (policy is null || policy.IsArchived) return new PolicySaveResult(false, null, null);

        policy.IsDefault = true;
        policy.UpdatedAt = DateTime.UtcNow;
        await _policies.UpdateAsync(policy);
        await _policies.ClearDefaultExceptAsync(policy.Id);   // exactly one default
        return new PolicySaveResult(true, ToDto(policy, await _entitlements.GetByPolicyAsync(policy.Id), await RatesOfAsync(policy.Id)), null);
    }

    public async Task<PolicyModuleAccess> GetModuleAccessAsync(string employeeId)
    {
        var policy = await GetEffectivePolicyAsync(employeeId);

        // No policy resolved — an org that never set one up, or an employee not
        // assigned one. Full access rather than none: locking someone out of
        // the whole app because config is missing is the worse failure.
        if (policy is null) return PolicyModuleAccess.All;

        return new PolicyModuleAccess(
            policy.CanAccessAttendance, policy.CanAccessClaims, policy.CanAccessLeave);
    }

    public async Task<EmployeePolicy?> GetEffectivePolicyAsync(string employeeId)
    {
        var membership = await _directory.GetMembershipForUserAsync(employeeId);
        var policy = membership?.PolicyId is not null ? await _policies.GetByIdAsync(membership.PolicyId) : null;
        return policy ?? await _policies.GetDefaultAsync();
    }

    public async Task<IReadOnlyDictionary<string, EmployeePolicy>>
        GetEffectivePoliciesForEmployeesAsync(IEnumerable<string> employeeIds)
    {
        var ids = employeeIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new Dictionary<string, EmployeePolicy>(StringComparer.Ordinal);

        var memberships = await _directory.GetMembershipsForCurrentOrgAsync();

        // The org's policies are a handful of rows, so one read beats a lookup
        // per distinct id and keeps the default resolution in the same pass.
        return Resolve(ids, memberships, await _policies.GetAllAsync());
    }

    public async Task<IReadOnlyDictionary<string, EmployeePolicy>> GetEffectivePoliciesForOrgAsync(
        string organizationId)
    {
        var memberships = await _directory.GetMembershipsForOrgAsync(organizationId);
        return Resolve(
            memberships.Select(m => m.UserId),
            memberships,
            await _policies.GetForOrgAsync(organizationId));
    }

    // One resolution, whichever way the org was reached: the person's assigned
    // policy, else the org default. Mirrors GetDefaultAsync — an archived
    // policy is never the fallback, though an explicitly ASSIGNED one still
    // resolves (same as GetEffectivePolicyAsync, which looks the assignment up
    // by id). Employees with no policy and no org default are absent.
    private static IReadOnlyDictionary<string, EmployeePolicy> Resolve(
        IEnumerable<string> employeeIds,
        IEnumerable<OrganizationMembership> memberships,
        List<EmployeePolicy> orgPolicies)
    {
        var policyByUser = memberships.ToDictionary(m => m.UserId, m => m.PolicyId, StringComparer.Ordinal);
        var byId = orgPolicies.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var fallback = orgPolicies.FirstOrDefault(p => p.IsDefault && !p.IsArchived);

        var result = new Dictionary<string, EmployeePolicy>(StringComparer.Ordinal);
        foreach (var id in employeeIds.Distinct(StringComparer.Ordinal))
        {
            var assigned = policyByUser.GetValueOrDefault(id);
            var policy = assigned is not null ? byId.GetValueOrDefault(assigned) : null;
            policy ??= fallback;
            if (policy is not null) result[id] = policy;
        }

        return result;
    }

    public async Task<bool> RequiresGeofenceAsync(string employeeId) =>
        (await GetEffectivePolicyAsync(employeeId))?.RequireGeofence ?? true;

    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>
        GetLeaveEntitlementsForEmployeesAsync(IEnumerable<string> employeeIds, int year)
    {
        var ids = employeeIds.Distinct().ToList();
        var memberships = await _directory.GetMembershipsForCurrentOrgAsync();
        var policyByUser = memberships.ToDictionary(m => m.UserId, m => m.PolicyId);
        var fallback = await _policies.GetDefaultAsync();

        // Load each DISTINCT policy's entitlements once.
        var neededPolicyIds = ids
            .Select(id => policyByUser.GetValueOrDefault(id) ?? fallback?.Id)
            .Where(pid => pid is not null)
            .Distinct()
            .ToList();

        var byPolicy = new Dictionary<string, IReadOnlyDictionary<string, double>>();
        foreach (var pid in neededPolicyIds)
        {
            var rows = await _entitlements.GetByPolicyAsync(pid!);
            byPolicy[pid!] = LeaveDaysSchedule.PolicyDaysForYear(rows, year);
        }

        var empty = new Dictionary<string, double>();
        return ids.ToDictionary(
            id => id,
            id =>
            {
                var pid = policyByUser.GetValueOrDefault(id) ?? fallback?.Id;
                return pid is not null && byPolicy.TryGetValue(pid, out var e)
                    ? e
                    : (IReadOnlyDictionary<string, double>)empty;
            });
    }

    public async Task<IReadOnlyDictionary<string, double>> GetLeaveEntitlementsAsync(string employeeId, int year)
    {
        var policy = await GetEffectivePolicyAsync(employeeId);
        if (policy is null) return new Dictionary<string, double>();
        var entitlements = await _entitlements.GetByPolicyAsync(policy.Id);
        return LeaveDaysSchedule.PolicyDaysForYear(entitlements, year);
    }

    // Each must be one of the company's own (custom) overtime types; the
    // built-in ones have their own fields.
    private async Task<string?> OvertimeRatesProblemAsync(List<PolicyOvertimeRateDto>? rates)
    {
        if (rates is null || rates.Count == 0 || _overtimeTypes is null) return null;
        var custom = (await _overtimeTypes.GetAllAsync())
            .Where(t => t.Kind == Overtime.Entities.OvertimeTypeKind.CUSTOM)
            .Select(t => t.Id)
            .ToHashSet(StringComparer.Ordinal);
        var unknown = rates.FirstOrDefault(r => !custom.Contains(r.OvertimeTypeId));
        if (unknown is not null)
            return $"\"{unknown.OvertimeTypeId}\" isn't one of the company's own overtime types.";
        return rates.GroupBy(r => r.OvertimeTypeId).Any(g => g.Count() > 1)
            ? "Each overtime type can be listed once."
            : null;
    }

    // Null = the caller said nothing about them: left as they are.
    private async Task<List<PolicyOvertimeRate>> SaveOvertimeRatesAsync(string policyId, List<PolicyOvertimeRateDto>? dtos)
    {
        if (_overtimeRates is null) return [];
        if (dtos is null) return await _overtimeRates.GetByPolicyAsync(policyId);

        // Only what differs from "on, at the company's rate" is stored.
        var rows = dtos
            .Where(d => d.Multiplier is not null || !d.Enabled)
            .Select(d => new PolicyOvertimeRate
            {
                PolicyId = policyId,
                OvertimeTypeId = d.OvertimeTypeId,
                Multiplier = d.Multiplier,
                Enabled = d.Enabled,
            })
            .ToList();
        await _overtimeRates.ReplaceForPolicyAsync(policyId, rows);
        return rows;
    }

    private async Task<List<PolicyOvertimeRate>> RatesOfAsync(string policyId) =>
        _overtimeRates is null ? [] : await _overtimeRates.GetByPolicyAsync(policyId);

    // The dated-change rules (LeaveDaysSchedule.ChangesProblem) against the
    // policy's stored changes. Null = left as they are, nothing to check.
    // `stored` null = a policy being created: nothing to protect.
    private string? LeaveChangesProblem(
        List<PolicyLeaveEntitlementChangeDto>? changes, IEnumerable<PolicyLeaveEntitlement>? stored)
    {
        if (changes is null) return null;
        if (changes.Any(c => string.IsNullOrWhiteSpace(c.LeaveTypeId)))
            return "Each leave-day change needs a leave type.";
        return LeaveDaysSchedule.ChangesProblem(
            [.. changes.Select(c => (c.LeaveTypeId, c.FromYear, c.DefaultDays))],
            stored is null
                ? [.. changes.Select(c => (c.LeaveTypeId, c.FromYear))]
                : [.. stored.Where(e => e.EffectiveFromYear is not null)
                            .Select(e => (e.LeaveTypeId, e.EffectiveFromYear!.Value))],
            LeaveDaysSchedule.CurrentYear(_clock.GetUtcNow()),
            _ => "this leave type",
            bySet: true);
    }

    // Writes the policy's whole leave-day set: base figures from
    // dto.LeaveEntitlements (one per type), dated changes from
    // dto.LeaveEntitlementChanges — or, when that is null, the stored ones as
    // they are. A base row keeps the accrual-method override it had.
    private async Task<List<PolicyLeaveEntitlement>> SaveEntitlementsAsync(
        string policyId, SavePolicyDto dto, IReadOnlyCollection<PolicyLeaveEntitlement> stored)
    {
        var now = DateTime.UtcNow;
        var storedBase = stored.Where(e => e.EffectiveFromYear is null)
            .GroupBy(e => e.LeaveTypeId)
            .ToDictionary(g => g.Key, g => g.First());

        var rows = dto.LeaveEntitlements
            .Where(e => !string.IsNullOrEmpty(e.LeaveTypeId))
            .GroupBy(e => e.LeaveTypeId)
            .Select(g => g.Last())
            .Select(e => new PolicyLeaveEntitlement
            {
                PolicyId = policyId,
                LeaveTypeId = e.LeaveTypeId,
                DefaultDays = e.DefaultDays,
                AccrualMethod = storedBase.GetValueOrDefault(e.LeaveTypeId)?.AccrualMethod,
                CreatedAt = storedBase.GetValueOrDefault(e.LeaveTypeId)?.CreatedAt ?? now,
                UpdatedAt = now,
            })
            .ToList();

        if (dto.LeaveEntitlementChanges is { } changes)
        {
            var storedChanges = stored.Where(e => e.EffectiveFromYear is not null)
                .ToDictionary(e => (e.LeaveTypeId, e.EffectiveFromYear!.Value));
            rows.AddRange(changes.Select(c => new PolicyLeaveEntitlement
            {
                PolicyId = policyId,
                LeaveTypeId = c.LeaveTypeId,
                EffectiveFromYear = c.FromYear,
                DefaultDays = c.DefaultDays,
                CreatedAt = storedChanges.GetValueOrDefault((c.LeaveTypeId, c.FromYear))?.CreatedAt ?? now,
                UpdatedAt = now,
            }));
        }
        else
        {
            rows.AddRange(stored.Where(e => e.EffectiveFromYear is not null).Select(e => new PolicyLeaveEntitlement
            {
                PolicyId = policyId,
                LeaveTypeId = e.LeaveTypeId,
                EffectiveFromYear = e.EffectiveFromYear,
                DefaultDays = e.DefaultDays,
                CreatedAt = e.CreatedAt,
                UpdatedAt = e.UpdatedAt,
            }));
        }

        await _entitlements.ReplaceForPolicyAsync(policyId, rows);
        return rows;
    }

    private static EmployeePolicy Apply(EmployeePolicy policy, SavePolicyDto dto, string name)
    {
        policy.Name = name;
        policy.Description = dto.Description;
        policy.CanAccessAttendance = dto.CanAccessAttendance;
        policy.CanAccessClaims = dto.CanAccessClaims;
        policy.CanAccessLeave = dto.CanAccessLeave;
        policy.RequireGeofence = dto.RequireGeofence;
        policy.RequireSelfie = dto.RequireSelfie;
        policy.RequireClockOutSelfie = dto.RequireClockOutSelfie;
        policy.CaptureLocationOnBreakStart = dto.CaptureLocationOnBreakStart;
        policy.CaptureLocationOnBreakEnd = dto.CaptureLocationOnBreakEnd;
        policy.RequireIpWhitelist = dto.RequireIpWhitelist;
        policy.GeolocationEnabled = dto.GeolocationEnabled;
        policy.CaptureLocationOnClockIn = dto.CaptureLocationOnClockIn;
        policy.CaptureLocationOnClockOut = dto.CaptureLocationOnClockOut;
        policy.AutoClockOutEnabled = dto.AutoClockOutEnabled;
        policy.AutoClockOutAfterMinutes = dto.AutoClockOutAfterMinutes;
        policy.SalaryType = dto.SalaryType;
        policy.OtEnabled = dto.OtEnabled;
        policy.OtDailyThresholdMinutes = dto.OtDailyThresholdMinutes;
        policy.OtMethod = dto.OtMethod;
        policy.OtRateNormalDay = dto.OtRateNormalDay;
        policy.OtRatePublicHoliday = dto.OtRatePublicHoliday;
        policy.OtRateRestDay = dto.OtRateRestDay;
        policy.OtSalaryThreshold = dto.OtSalaryThreshold;
        policy.Temporary = dto.Temporary;
        return policy;
    }

    private static PolicyDto ToDto(
        EmployeePolicy p, IEnumerable<PolicyLeaveEntitlement> entitlements, IEnumerable<PolicyOvertimeRate> overtimeRates) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Description = p.Description,
        IsDefault = p.IsDefault,
        IsArchived = p.IsArchived,
        CanAccessAttendance = p.CanAccessAttendance,
        CanAccessClaims = p.CanAccessClaims,
        CanAccessLeave = p.CanAccessLeave,
        RequireGeofence = p.RequireGeofence,
        RequireSelfie = p.RequireSelfie,
        RequireClockOutSelfie = p.RequireClockOutSelfie,
        CaptureLocationOnBreakStart = p.CaptureLocationOnBreakStart,
        CaptureLocationOnBreakEnd = p.CaptureLocationOnBreakEnd,
        RequireIpWhitelist = p.RequireIpWhitelist,
        GeolocationEnabled = p.GeolocationEnabled,
        CaptureLocationOnClockIn = p.CaptureLocationOnClockIn,
        CaptureLocationOnClockOut = p.CaptureLocationOnClockOut,
        AutoClockOutEnabled = p.AutoClockOutEnabled,
        AutoClockOutAfterMinutes = p.AutoClockOutAfterMinutes,
        SalaryType = p.SalaryType,
        OtEnabled = p.OtEnabled,
        OtDailyThresholdMinutes = p.OtDailyThresholdMinutes,
        OtMethod = p.OtMethod,
        OtRateNormalDay = p.OtRateNormalDay,
        OtRatePublicHoliday = p.OtRatePublicHoliday,
        OtRateRestDay = p.OtRateRestDay,
        OvertimeRates = overtimeRates
            .Select(r => new PolicyOvertimeRateDto { OvertimeTypeId = r.OvertimeTypeId, Multiplier = r.Multiplier, Enabled = r.Enabled })
            .ToList(),
        OtSalaryThreshold = p.OtSalaryThreshold,
        Temporary = p.Temporary,
        LeaveEntitlements = entitlements
            .Where(e => e.EffectiveFromYear is null)
            .Select(e => new PolicyLeaveEntitlementDto { LeaveTypeId = e.LeaveTypeId, DefaultDays = e.DefaultDays })
            .ToList(),
        LeaveEntitlementChanges = entitlements
            .Where(e => e.EffectiveFromYear is not null)
            .OrderBy(e => e.LeaveTypeId, StringComparer.Ordinal).ThenBy(e => e.EffectiveFromYear)
            .Select(e => new PolicyLeaveEntitlementChangeDto
            {
                LeaveTypeId = e.LeaveTypeId,
                FromYear = e.EffectiveFromYear!.Value,
                DefaultDays = e.DefaultDays,
            })
            .ToList(),
    };

    public async Task<IReadOnlyList<EmployeePolicy>> GetAllAcrossOrgsAsync() =>
        await _policies.GetAllAcrossOrgsAsync();

    public async Task<IReadOnlyList<PolicyLeaveEntitlement>> GetAllPolicyEntitlementsAsync() =>
        await _entitlements.GetAllAsync();
}
