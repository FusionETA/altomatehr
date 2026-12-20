using AltomateHR.Api.Modules.Leave.Dtos;

namespace AltomateHR.Api.Modules.Leave;

// Days of EARNED leave types: staff ask for them (LeaveCreditRequest), the
// LEAVE approval chain decides, and an approval becomes a LeaveCredit. Admins
// can also add or revoke credits directly. Spending them is ordinary leave
// (LeaveService), checked against these credits.
public interface ILeaveCreditService
{
    // The caller's own requests for days, newest first.
    Task<IEnumerable<LeaveCreditRequestDto>> GetMineAsync(string userId);

    // Pending requests the caller approves at their current step.
    Task<IEnumerable<LeaveCreditRequestDto>> GetTeamAsync(string userId);

    // Every request in the org (in the admin's scope), newest first.
    Task<IEnumerable<LeaveCreditRequestDto>> GetAllForOrgAsync();

    Task<LeaveCreditRequestResult> RequestAsync(CreateLeaveCreditRequestDto dto, string employeeId);
    Task<LeaveCreditTransitionResult> ApproveAsync(string id, string approverId, double? grantedDays);
    Task<LeaveCreditTransitionResult> RejectAsync(string id, string approverId, string? reviewNotes);

    // The person withdraws their own pending request.
    Task<LeaveCreditTransitionResult> CancelAsync(string id, string userId);

    // One person's credits, with what is left of each. Same access as their
    // leave balances: themselves, their approvers' teams, admins.
    Task<LeaveCreditsResult> GetCreditsAsync(string employeeId);

    // Admin: add days directly, or take back a credit no leave is using.
    Task<LeaveCreditGrantResult> GrantAsync(string employeeId, GrantLeaveCreditDto dto, string adminId);
    Task<LeaveCreditGrantResult> RevokeAsync(string creditId, string adminId, string? reason);
}

// The narrow question overtime asks, kept apart from ILeaveCreditService so
// OvertimeService can depend on it without the two services depending on
// each other (LeaveCreditService reads overtime to make the same check).
public interface ILeaveCreditLookup
{
    // A pending or approved replacement-leave request names this worked date.
    Task<bool> IsWorkedDateClaimedAsync(string employeeId, DateTime workedDate);
}

public record LeaveCreditRequestResult(bool Ok, LeaveCreditRequestDto? Request, string? Error);

// Found=false → 404. Transitioned=false with an Error → 400, or 403 for
// NotYourStep.
public record LeaveCreditTransitionResult(
    bool Found, bool Transitioned, LeaveCreditRequestDto? Request, string? Error = null)
{
    public const string NotYourStep = "You are not authorized to review this step";
}

public record LeaveCreditsResult(bool Found, bool Allowed, IReadOnlyList<LeaveCreditDto> Credits);

// Found=false → 404; Ok=false with an Error → 400.
public record LeaveCreditGrantResult(bool Found, bool Ok, LeaveCreditDto? Credit, string? Error = null);
