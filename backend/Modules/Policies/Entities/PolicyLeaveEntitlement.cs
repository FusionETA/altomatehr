using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Leave.Entities;

namespace AltomateHR.Api.Modules.Policies.Entities;

// Per-policy override of a leave type's yearly entitlement. When present, it
// wins over the type's own figure for employees on that policy; when absent,
// the type's figure applies.
//
// Dated: a row with EffectiveFromYear null is the BASE figure; a row with a
// year is a change "from that year on". For year Y the policy gives the row
// with the greatest EffectiveFromYear <= Y (the base counting as the earliest),
// and only falls back to the type when it has no row reaching Y
// (LeaveDaysSchedule.PolicyDaysForYear). Unique per (policy, leave type, year);
// MySQL lets NULLs repeat in a unique index, so "one base row" is kept by
// PolicyService, which writes a policy's rows as one set.
public class PolicyLeaveEntitlement : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;

    [MaxLength(40)]
    public string PolicyId { get; set; } = string.Empty;

    [MaxLength(40)]
    public string LeaveTypeId { get; set; } = string.Empty;

    public double DefaultDays { get; set; }

    // Null = the base figure; a year = this figure applies from that leave year on.
    public int? EffectiveFromYear { get; set; }

    // Per-policy override of the leave type's accrual method. Null = inherit
    // from the type. Sits between the type and the employee row in the
    // narrowest-wins chain: LeaveEntitlement → this → LeaveType.
    // NOT dated: only the base row's value counts; dated rows leave it null.
    public LeaveAccrualMethod? AccrualMethod { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
