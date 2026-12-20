using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Employees.Entities;

namespace AltomateHR.Api.Modules.Leave.Entities;

// An org-defined kind of leave (Annual, Medical, Unpaid…). Employees apply
// against a type. The yearly balance comes from the employee's LeaveEntitlement
// row; the fields here are the org-wide CONFIG those rows are created from.
public class LeaveType : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant — auto-stamped + auto-filtered

    [MaxLength(20)]
    public string Code { get; set; } = string.Empty;             // unique per org (e.g. "AL", "MC")

    [MaxLength(80)]
    public string Name { get; set; } = string.Empty;

    public bool Paid { get; set; } = true;

    // Annual entitlement in days. Typically 0 for unpaid types. The BASE
    // figure: DaysChanges can change it from a given year on, so read it
    // through LeaveDaysSchedule.ForYear(type, year), never directly.
    public double DefaultDays { get; set; }

    // Dated changes to DefaultDays ("14 days from 2027"). Loaded with the type
    // by LeaveTypeRepository; empty when there are none.
    public List<LeaveTypeDaysChange> DaysChanges { get; set; } = [];

    // --- Accrual + carry-forward config ---

    // Org default; overridable per policy and per employee. LUMP_SUM means the
    // whole entitlement is available immediately, which is the common case.
    public LeaveAccrualMethod AccrualMethod { get; set; } = LeaveAccrualMethod.LUMP_SUM;

    // When true, unused days roll into next year at rollover.
    public bool CarryForward { get; set; }

    // Month (1-12) the carried days lapse. Required when CarryForward is true.
    public int? CarryExpiryMonth { get; set; }

    // Ceiling on how many days may carry. Null = uncapped.
    public double? MaxCarryForwardDays { get; set; }

    // When true AND AccrualMethod is LUMP_SUM, a mid-year hire gets a prorated
    // slice of DefaultDays in their hire year only.
    public bool ProrateFirstYear { get; set; }

    // Who may take it: null = everyone; FEMALE for maternity, MALE for
    // paternity by default. See LeaveEligibility for how it's applied.
    public Gender? EligibleGender { get; set; }

    // --- Where the days come from ---

    // YEARLY: the fields above. EARNED: they don't apply (DefaultDays is 0,
    // no accrual, no carry-forward) and the days are the person's unexpired
    // LeaveCredits instead. Fixed once the type exists — see LeaveTypeService.
    public LeaveDaysSource DaysSource { get; set; } = LeaveDaysSource.YEARLY;

    // EARNED only. Days one grant gives. Null = the person says how many
    // and the approver may lower it.
    public double? GrantDays { get; set; }

    // EARNED only. A grant lapses this many days after it was earned (the
    // date worked, for WORKED_OFF_DAY; the approval date otherwise). Leave
    // starting after that can't use it. Null = never lapses.
    public int? GrantExpiryDays { get; set; }

    // EARNED only. How often one person may be granted days.
    public LeaveGrantLimit GrantLimit { get; set; } = LeaveGrantLimit.NONE;

    // EARNED only, with GrantLimit PER_YEAR: grants allowed per calendar year.
    public int? MaxGrantsPerYear { get; set; }

    // EARNED only. A request for days must carry a document.
    public bool GrantNeedsAttachment { get; set; }

    // EARNED only. Staff can't ask for days; only an admin adds them.
    public bool GrantAdminOnly { get; set; }

    // EARNED only. An extra check on each request (replacement leave).
    public LeaveGrantRule GrantRule { get; set; } = LeaveGrantRule.NONE;

    public bool IsArchived { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
