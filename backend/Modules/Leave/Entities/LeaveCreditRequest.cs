using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.Leave.Entities;

// A request to be GRANTED days of an EARNED leave type ("I worked on Saturday
// 14 Dec, please credit me a replacement day"). Step one of two: once the
// LEAVE approval chain approves it, a LeaveCredit is created, and the person
// then applies for the dates themselves through the normal leave flow.
//
// Goes through the same chain as leave applications, step by step, and is
// approved on submit when nobody is above the person — as leave is.
public class LeaveCreditRequest : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant — auto-stamped + auto-filtered

    [MaxLength(40)]
    public string EmployeeId { get; set; } = string.Empty;

    [MaxLength(40)]
    public string LeaveTypeId { get; set; } = string.Empty;

    // The rest day or public holiday they worked. Required when the type's
    // GrantRule is WORKED_OFF_DAY; null otherwise.
    public DateTime? WorkedDate { get; set; }

    // Days asked for: the type's GrantDays when it fixes them, else the
    // person's own figure.
    public double Days { get; set; }

    // Days actually granted — the last approver may lower Days. Null until
    // approved.
    public double? GrantedDays { get; set; }

    [MaxLength(1000)]
    public string? Reason { get; set; }

    // Supporting document, stored like a leave application's (see there).
    [MaxLength(80)]
    public string? XeroFileId { get; set; }

    [MaxLength(260)]
    public string? AttachmentName { get; set; }

    [MaxLength(400)]
    public string? AttachmentUrl { get; set; }

    public LeaveStatus Status { get; set; } = LeaveStatus.PENDING;

    // Position in the LEAVE approval chain (0-based), as on LeaveApplication.
    public int CurrentStep { get; set; }

    // JSON trail of every step: who decided, what, when, with what notes.
    public string? Approvals { get; set; }

    [MaxLength(1000)]
    public string? ReviewNotes { get; set; }

    public DateTime? DecidedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
