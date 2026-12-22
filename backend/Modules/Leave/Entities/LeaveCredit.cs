using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.Leave.Entities;

// Days GRANTED to one person of one EARNED leave type: an approved
// LeaveCreditRequest, or an admin adding them directly.
//
// The balance of an EARNED type is these credits, less the leave taken
// against them — worked out by LeaveCreditMath, which spends the credit that
// lapses soonest first. Nothing on this row records what has been used: that
// is always derived from the leave applications, so cancelling or editing
// leave can never leave a stale "used" figure behind.
public class LeaveCredit : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant — auto-stamped + auto-filtered

    [MaxLength(40)]
    public string EmployeeId { get; set; } = string.Empty;

    [MaxLength(40)]
    public string LeaveTypeId { get; set; } = string.Empty;

    public double Days { get; set; }

    // When it was earned: the date worked for replacement leave, else the
    // approval (or grant) date. Expiry counts from here.
    public DateTime EarnedOn { get; set; }

    // The last date leave may START and still use it. Null = never lapses.
    public DateTime? ExpiresAt { get; set; }

    public LeaveCreditSource Source { get; set; } = LeaveCreditSource.REQUEST;

    // The request that earned it (Source REQUEST). Unique, so approving the
    // same request twice can never grant its days twice.
    [MaxLength(40)]
    public string? RequestId { get; set; }

    // Who granted it: the last approver, or the admin who added it. Null for
    // a request approved on submit because nobody is above the person.
    [MaxLength(40)]
    public string? GrantedById { get; set; }

    [MaxLength(1000)]
    public string? Note { get; set; }

    // Taken back by an admin. A revoked credit counts for nothing; the row
    // stays so the history is complete.
    public DateTime? RevokedAt { get; set; }

    [MaxLength(40)]
    public string? RevokedById { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
