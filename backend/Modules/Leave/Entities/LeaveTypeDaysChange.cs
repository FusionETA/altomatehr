using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.Leave.Entities;

// A dated change to a leave type's default days: "14 days from 2027".
//
// LeaveType.DefaultDays stays the BASE figure, used for every year before the
// earliest change. For a year Y the type gives the change with the greatest
// FromYear <= Y, else the base (LeaveDaysSchedule.ForYear). Only the figure an
// entitlement row is opened with is dated; rows already stored never move.
//
// A policy's own figure (PolicyLeaveEntitlement) wins over this, and has dated
// changes of its own.
public class LeaveTypeDaysChange : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant — auto-stamped + auto-filtered

    [MaxLength(40)]
    public string LeaveTypeId { get; set; } = string.Empty;

    // First leave year the figure applies to. Unique per leave type.
    public int FromYear { get; set; }

    public double Days { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
