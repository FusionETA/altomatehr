using AltomateHR.Api.Modules.Leave.Dtos;
using AltomateHR.Api.Modules.Leave.Entities;

namespace AltomateHR.Api.Modules.Leave;

public class LeaveTypeService : ILeaveTypeService
{
    private readonly ILeaveTypeRepository _repo;
    private readonly TimeProvider _clock;

    public LeaveTypeService(ILeaveTypeRepository repo, TimeProvider? clock = null)
    {
        _repo = repo;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IEnumerable<LeaveTypeDto>> GetAllAsync() =>
        (await _repo.GetAllAsync()).Select(ToDto);

    public async Task<int> CountActiveTypesAsync() =>
        (await _repo.GetAllAsync()).Count(t => !t.IsArchived);

    public async Task<int> EnsureDefaultsAsync()
    {
        var existing = (await _repo.GetAllAsync())
            .Select(t => t.Code.Trim().ToUpperInvariant())
            .ToHashSet();

        var now = DateTime.UtcNow;
        var added = 0;
        foreach (var seed in LeaveDefaults.All)
        {
            if (existing.Contains(seed.Code)) continue;
            await _repo.AddAsync(new LeaveType
            {
                Code = seed.Code,
                Name = seed.Name,
                Paid = seed.Paid,
                DefaultDays = seed.DefaultDays,
                EligibleGender = seed.EligibleGender,
                AccrualMethod = LeaveAccrualMethod.LUMP_SUM,
                CreatedAt = now,
                UpdatedAt = now,
            });
            added++;
        }
        return added;
    }

    public async Task<int> EnsureDefaultsForOrganizationAsync(string organizationId)
    {
        // A brand-new org has no leave types yet, so unlike EnsureDefaultsAsync
        // there's nothing to dedupe against — every default gets added.
        // OrganizationId is set explicitly: AppDbContext's tenant stamp only
        // fills in a BLANK OrganizationId, and at org-creation time the
        // caller's ambient org (if any) is the OLD one, not this new one.
        var now = DateTime.UtcNow;
        foreach (var seed in LeaveDefaults.All)
        {
            await _repo.AddAsync(new LeaveType
            {
                OrganizationId = organizationId,
                Code = seed.Code,
                Name = seed.Name,
                Paid = seed.Paid,
                DefaultDays = seed.DefaultDays,
                EligibleGender = seed.EligibleGender,
                AccrualMethod = LeaveAccrualMethod.LUMP_SUM,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        return LeaveDefaults.All.Count;
    }

    public async Task<LeaveTypeSaveResult> CreateAsync(SaveLeaveTypeDto dto)
    {
        if (Validate(dto, dto.DaysSource ?? LeaveDaysSource.YEARLY) is { } invalid)
            return new LeaveTypeSaveResult(false, null, invalid);

        var code = dto.Code.Trim();
        if (await _repo.GetByCodeAsync(code) is not null)
            return new LeaveTypeSaveResult(false, null, $"A leave type with code \"{code}\" already exists.");
        // A new type has no history: changes of any year are allowed.
        if (ChangesProblem(dto, null) is { } changesProblem)
            return new LeaveTypeSaveResult(false, null, changesProblem);

        var now = DateTime.UtcNow;
        var type = new LeaveType
        {
            Code = code,
            Name = dto.Name.Trim(),
            Paid = dto.Paid,
            DefaultDays = dto.DefaultDays,
            AccrualMethod = dto.AccrualMethod,
            CarryForward = dto.CarryForward,
            CarryExpiryMonth = dto.CarryExpiryMonth,
            MaxCarryForwardDays = dto.MaxCarryForwardDays,
            ProrateFirstYear = dto.ProrateFirstYear,
            EligibleGender = dto.EligibleGender,
            DaysSource = dto.DaysSource ?? LeaveDaysSource.YEARLY,
            CreatedAt = now,
            UpdatedAt = now,
        };
        ApplyGrantSettings(type, dto);
        await _repo.AddAsync(type);
        if (dto.DefaultDaysChanges is { Count: > 0 } changes)
            await _repo.ReplaceDaysChangesAsync(type, ToEntities(changes, [], now));
        return new LeaveTypeSaveResult(true, ToDto(type), null);
    }

    public async Task<LeaveTypeSaveResult> UpdateAsync(string id, SaveLeaveTypeDto dto)
    {
        var type = await _repo.GetByIdAsync(id);
        if (type is null)
            return new LeaveTypeSaveResult(false, null, null);   // → 404 in the controller

        if (Validate(dto, dto.DaysSource ?? type.DaysSource) is { } invalid)
            return new LeaveTypeSaveResult(false, null, invalid);

        if (dto.DaysSource is { } source && source != type.DaysSource)
            return new LeaveTypeSaveResult(false, null,
                "A leave type can't switch between yearly and earned days once it exists. "
                + "Create a new leave type instead.");

        var code = dto.Code.Trim();
        var clash = await _repo.GetByCodeAsync(code);
        if (clash is not null && clash.Id != id)
            return new LeaveTypeSaveResult(false, null, $"A leave type with code \"{code}\" already exists.");
        // Made unpaid by a client that didn't send the changes: unpaid leave
        // gives no days, so future changes go and started ones drop to 0
        // (they can't be removed) — as the Leave → Types screen does.
        if (!dto.Paid && dto.DefaultDaysChanges is null && type.DaysChanges.Any(c => c.Days != 0))
        {
            var thisYear = LeaveDaysSchedule.CurrentYear(_clock.GetUtcNow());
            dto.DefaultDaysChanges = [.. type.DaysChanges
                .Where(c => c.FromYear <= thisYear)
                .Select(c => new LeaveDaysChangeDto { FromYear = c.FromYear, DefaultDays = 0 })];
        }
        if (await ChangesProblemAsync(dto, type) is { } changesProblem)
            return new LeaveTypeSaveResult(false, null, changesProblem);

        type.Code = code;
        type.Name = dto.Name.Trim();
        type.Paid = dto.Paid;
        type.DefaultDays = dto.DefaultDays;
        type.AccrualMethod = dto.AccrualMethod;
        type.CarryForward = dto.CarryForward;
        type.CarryExpiryMonth = dto.CarryExpiryMonth;
        type.MaxCarryForwardDays = dto.MaxCarryForwardDays;
        type.ProrateFirstYear = dto.ProrateFirstYear;
        type.EligibleGender = dto.EligibleGender;
        // Sent without a source: the grant settings stay as stored.
        if (dto.DaysSource is not null) ApplyGrantSettings(type, dto);
        type.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(type);
        // Null = the caller said nothing about them: left as they are.
        if (dto.DefaultDaysChanges is { } changes)
            await _repo.ReplaceDaysChangesAsync(type, ToEntities(changes, type.DaysChanges, type.UpdatedAt));
        return new LeaveTypeSaveResult(true, ToDto(type), null);
    }

    public async Task<LeaveTypeSaveResult> SetArchivedAsync(string id, bool archived)
    {
        var type = await _repo.GetByIdAsync(id);
        if (type is null) return new LeaveTypeSaveResult(false, null, null);   // → 404

        if (archived && IsProtected(type.Code))
            return new LeaveTypeSaveResult(false, null, "UNPAID leave cannot be archived");

        type.IsArchived = archived;
        type.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(type);
        return new LeaveTypeSaveResult(true, ToDto(type), null);
    }


    // Only ANNUAL leave accrues monthly or carries forward. Ported verbatim
    // from production's validateLeaveTypeInput — the ANNUAL restriction is a
    // business rule, not an oversight: statutory leave types (medical,
    // maternity…) are granted in full and don't roll over.
    private static bool IsAnnualCode(string? code) =>
        (code ?? string.Empty).Trim().ToUpperInvariant() == LeaveDefaults.AnnualCode;

    private static string? Validate(SaveLeaveTypeDto dto, LeaveDaysSource source)
    {
        if (string.IsNullOrWhiteSpace(dto.Code)) return "Code is required";
        if (string.IsNullOrWhiteSpace(dto.Name)) return "Name is required";

        var isAnnual = IsAnnualCode(dto.Code);

        if (dto.AccrualMethod == LeaveAccrualMethod.PRO_RATED && !isAnnual)
            return "Pro-rated accrual is only allowed for ANNUAL leave";

        if (dto.CarryForward && !isAnnual)
            return "Carry-forward is only allowed for ANNUAL leave";

        if (dto.CarryForward &&
            (dto.CarryExpiryMonth is null || dto.CarryExpiryMonth < 1 || dto.CarryExpiryMonth > 12))
            return "Carry-forward requires an expiry month (1-12)";

        if (!dto.Paid && dto.DefaultDays != 0)
            return "Unpaid leave cannot have entitlement days";

        if (dto.DefaultDays < 0) return "Default days cannot be negative";

        if (!dto.Paid && dto.DefaultDaysChanges?.Any(c => c.DefaultDays != 0) == true)
            return "Unpaid leave cannot have entitlement days";

        if (dto.MaxCarryForwardDays is < 0) return "Max carry-forward days cannot be negative";

        if (source == LeaveDaysSource.EARNED && EarnedProblem(dto) is { } earned)
            return earned;

        return null;
    }

    // The rules for a type whose days are earned by request.
    private static string? EarnedProblem(SaveLeaveTypeDto dto)
    {
        if (IsAnnualCode(dto.Code) || IsProtected(dto.Code))
            return "Annual and unpaid leave can't have earned days";
        if (!dto.Paid)
            return "Earned leave must be paid";
        if (dto.DefaultDays != 0 || dto.DefaultDaysChanges?.Any(c => c.DefaultDays != 0) == true)
            return "Earned leave has no yearly days: its days come from approved requests";
        if (dto.AccrualMethod == LeaveAccrualMethod.PRO_RATED || dto.CarryForward || dto.ProrateFirstYear)
            return "Earned leave can't accrue, carry forward or be prorated";
        if (dto.GrantDays is { } days && (days <= 0 || Math.Abs(days * 2 - Math.Round(days * 2)) > 1e-9))
            return "Days per grant must be in half days (0.5, 1, 1.5 …)";
        if (dto.GrantRule == LeaveGrantRule.WORKED_OFF_DAY && dto.GrantDays is > 1)
            return "Replacement leave gives at most 1 day for each day worked";
        if (dto.GrantLimit == LeaveGrantLimit.PER_YEAR && dto.MaxGrantsPerYear is null or < 1)
            return "Enter how many times a year days can be granted";
        return null;
    }

    // Grant settings are stored for EARNED types only; a YEARLY type keeps the
    // defaults, so nothing reads a stray value off it.
    private static void ApplyGrantSettings(LeaveType type, SaveLeaveTypeDto dto)
    {
        var earned = type.DaysSource == LeaveDaysSource.EARNED;
        type.GrantDays = earned ? dto.GrantDays : null;
        type.GrantExpiryDays = earned ? dto.GrantExpiryDays : null;
        type.GrantLimit = earned ? dto.GrantLimit : LeaveGrantLimit.NONE;
        type.MaxGrantsPerYear = earned && dto.GrantLimit == LeaveGrantLimit.PER_YEAR ? dto.MaxGrantsPerYear : null;
        type.GrantNeedsAttachment = earned && dto.GrantNeedsAttachment;
        type.GrantAdminOnly = earned && dto.GrantAdminOnly;
        type.GrantRule = earned ? dto.GrantRule : LeaveGrantRule.NONE;
    }

    // The dated-change rules (LeaveDaysSchedule.ChangesProblem) against what is
    // stored. Null changes = left as they are, nothing to check.
    // An existing type: its own stored changes, plus the years the company's
    // set already has (another paid type has a row for), which it may join.
    private async Task<string?> ChangesProblemAsync(SaveLeaveTypeDto dto, LeaveType type)
    {
        if (dto.DefaultDaysChanges is null) return null;
        var companyYears = (await _repo.GetAllAsync())
            .Where(t => t.Paid && t.Id != type.Id)
            .SelectMany(t => t.DaysChanges.Select(c => c.FromYear))
            .ToHashSet();
        return ChangesProblem(dto, type.DaysChanges, companyYears);
    }

    // `stored` null = a type being created: nothing to protect.
    private string? ChangesProblem(
        SaveLeaveTypeDto dto, IEnumerable<LeaveTypeDaysChange>? stored, IReadOnlySet<int>? companyYears = null)
    {
        if (dto.DefaultDaysChanges is null) return null;
        var name = string.IsNullOrWhiteSpace(dto.Name) ? dto.Code.Trim() : dto.Name.Trim();
        return LeaveDaysSchedule.ChangesProblem(
            [.. dto.DefaultDaysChanges.Select(c => (name, c.FromYear, c.DefaultDays))],
            stored is null
                ? [.. dto.DefaultDaysChanges.Select(c => (name, c.FromYear))]
                : [.. stored.Select(c => (name, c.FromYear))],
            LeaveDaysSchedule.CurrentYear(_clock.GetUtcNow()),
            key => key,
            companySetYears: companyYears);
    }

    // Keeps the stored row's CreatedAt for a change that was already there.
    private static List<LeaveTypeDaysChange> ToEntities(
        IEnumerable<LeaveDaysChangeDto> changes, IEnumerable<LeaveTypeDaysChange> stored, DateTime now)
    {
        var created = stored.ToDictionary(c => c.FromYear, c => c.CreatedAt);
        return [.. changes.OrderBy(c => c.FromYear).Select(c => new LeaveTypeDaysChange
        {
            FromYear = c.FromYear,
            Days = c.DefaultDays,
            CreatedAt = created.TryGetValue(c.FromYear, out var at) ? at : now,
            UpdatedAt = now,
        })];
    }

    // UNPAID is structural: the apply path exempts unpaid types from the
    // balance check, so removing it would strip that escape hatch.
    private static bool IsProtected(string? code) => LeaveDefaults.IsProtected(code);

    private static LeaveTypeDto ToDto(LeaveType t) => new()
    {
        Id = t.Id,
        Code = t.Code,
        Name = t.Name,
        Paid = t.Paid,
        DefaultDays = t.DefaultDays,
        DefaultDaysChanges = [.. t.DaysChanges
            .OrderBy(c => c.FromYear)
            .Select(c => new LeaveDaysChangeDto { FromYear = c.FromYear, DefaultDays = c.Days })],
        IsArchived = t.IsArchived,
        AccrualMethod = t.AccrualMethod,
        CarryForward = t.CarryForward,
        CarryExpiryMonth = t.CarryExpiryMonth,
        MaxCarryForwardDays = t.MaxCarryForwardDays,
        ProrateFirstYear = t.ProrateFirstYear,
        EligibleGender = t.EligibleGender,
        DaysSource = t.DaysSource,
        GrantDays = t.GrantDays,
        GrantExpiryDays = t.GrantExpiryDays,
        GrantLimit = t.GrantLimit,
        MaxGrantsPerYear = t.MaxGrantsPerYear,
        GrantNeedsAttachment = t.GrantNeedsAttachment,
        GrantAdminOnly = t.GrantAdminOnly,
        GrantRule = t.GrantRule,
    };
}
