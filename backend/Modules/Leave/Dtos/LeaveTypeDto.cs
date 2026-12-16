using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Leave.Entities;

namespace AltomateHR.Api.Modules.Leave.Dtos;

// A dated change to a leave type's default days: DefaultDays from FromYear on.
public class LeaveDaysChangeDto
{
    [Range(2000, 2100)]
    public int FromYear { get; set; }

    [Range(0, 365)]
    public double DefaultDays { get; set; }
}

public class LeaveTypeDto
{
    public string Id { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Paid { get; set; }
    // The BASE figure: every year before the earliest of DefaultDaysChanges.
    public double DefaultDays { get; set; }
    // "From year Y: N days", oldest first. Empty when the figure never changes.
    public List<LeaveDaysChangeDto> DefaultDaysChanges { get; set; } = [];
    public bool IsArchived { get; set; }
    public LeaveAccrualMethod AccrualMethod { get; set; }
    public bool CarryForward { get; set; }
    public int? CarryExpiryMonth { get; set; }
    public double? MaxCarryForwardDays { get; set; }
    public bool ProrateFirstYear { get; set; }
    public Gender? EligibleGender { get; set; }
}

// Used for both create and update. (Id / IsArchived / org are server-controlled.)
public class SaveLeaveTypeDto
{
    [Required, MaxLength(20)]
    public string Code { get; set; } = string.Empty;

    [Required, MaxLength(80)]
    public string Name { get; set; } = string.Empty;

    public bool Paid { get; set; } = true;

    // The base figure. Applies to every year not yet opened for an employee
    // that no DefaultDaysChanges entry covers — this year included.
    [Range(0, 365)]
    public double DefaultDays { get; set; }

    // Dated changes. Null (or left out) = keep the type's changes as they are;
    // a list replaces them. A new change must start next year or later; one
    // whose year has started can have its days edited but not be removed.
    public List<LeaveDaysChangeDto>? DefaultDaysChanges { get; set; }

    // --- Accrual + carry-forward config ---
    // Both are restricted to the ANNUAL code by LeaveTypeService, matching
    // production: only annual leave accrues monthly or carries forward.
    public LeaveAccrualMethod AccrualMethod { get; set; } = LeaveAccrualMethod.LUMP_SUM;

    public bool CarryForward { get; set; }

    // Required (1-12) when CarryForward is true.
    public int? CarryExpiryMonth { get; set; }

    public double? MaxCarryForwardDays { get; set; }

    public bool ProrateFirstYear { get; set; }

    // Who may take it: null = everyone, FEMALE or MALE = only them.
    public Gender? EligibleGender { get; set; }
}
