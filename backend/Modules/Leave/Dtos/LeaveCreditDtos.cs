using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Modules.Leave.Entities;

namespace AltomateHR.Api.Modules.Leave.Dtos;

// Staff ask to be granted days of an EARNED leave type.
public class CreateLeaveCreditRequestDto
{
    [Required, MaxLength(40)]
    public string LeaveTypeId { get; set; } = string.Empty;

    // The rest day or public holiday worked. Required for replacement leave
    // (GrantRule WORKED_OFF_DAY); ignored otherwise.
    public DateTime? WorkedDate { get; set; }

    // How many days. Ignored when the type fixes the days per grant.
    [Range(0.5, 365)]
    public double? Days { get; set; }

    [MaxLength(1000)]
    public string? Reason { get; set; }

    // From POST /leave/attachments, as on a leave application.
    [MaxLength(400)]
    public string? AttachmentUrl { get; set; }

    [MaxLength(260)]
    public string? AttachmentName { get; set; }

    [MaxLength(80)]
    public string? XeroFileId { get; set; }
}

public class LeaveCreditRequestDto
{
    public string Id { get; set; } = string.Empty;
    public string EmployeeId { get; set; } = string.Empty;
    public string? EmployeeName { get; set; }
    public string? EmployeeEmail { get; set; }
    public string LeaveTypeId { get; set; } = string.Empty;
    public string LeaveTypeName { get; set; } = string.Empty;
    public string? WorkedDate { get; set; }            // yyyy-MM-dd
    public double Days { get; set; }
    public double? GrantedDays { get; set; }
    public string? Reason { get; set; }
    public string? AttachmentName { get; set; }
    public string? AttachmentUrl { get; set; }
    public LeaveStatus Status { get; set; }
    public int CurrentStep { get; set; }
    public string? ReviewNotes { get; set; }
    public string? DecidedAt { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

// The last approver may grant fewer days than were asked for (a half day
// for a short shift). Null = as asked. Ignored at earlier steps.
public class ApproveLeaveCreditRequestDto
{
    [Range(0.5, 365)]
    public double? GrantedDays { get; set; }
}

// An admin adds days directly — no request, no approval chain.
public class GrantLeaveCreditDto
{
    [Required, MaxLength(40)]
    public string LeaveTypeId { get; set; } = string.Empty;

    [Range(0.5, 365)]
    public double Days { get; set; }

    // When they were earned (the date worked, for replacement leave). Expiry
    // counts from here. Null = today.
    public DateTime? EarnedOn { get; set; }

    [MaxLength(1000)]
    public string? Note { get; set; }
}

public class RevokeLeaveCreditDto
{
    [MaxLength(1000)]
    public string? Reason { get; set; }
}

// One grant of days, with how much of it is still there.
public class LeaveCreditDto
{
    public string Id { get; set; } = string.Empty;
    public string EmployeeId { get; set; } = string.Empty;
    public string LeaveTypeId { get; set; } = string.Empty;
    public string LeaveTypeName { get; set; } = string.Empty;
    public double Days { get; set; }

    // Spent by approved leave, and what is left of it (0 once revoked).
    public double UsedDays { get; set; }
    public double LeftDays { get; set; }

    public string EarnedOn { get; set; } = string.Empty;    // yyyy-MM-dd
    public string? ExpiresAt { get; set; }                  // yyyy-MM-dd; null = never
    public bool Expired { get; set; }
    public LeaveCreditSource Source { get; set; }
    public string? RequestId { get; set; }
    public string? GrantedByName { get; set; }
    public string? Note { get; set; }
    public string? RevokedAt { get; set; }
}
