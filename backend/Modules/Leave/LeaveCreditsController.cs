using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.Leave.Dtos;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Policies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AltomateHR.Api.Modules.Leave;

// Days of EARNED leave types (replacement leave and the like): asking for
// them, deciding, and an admin adding or taking them back. HTTP only — the
// rules are in LeaveCreditService. Spending the days is an ordinary leave
// application (LeaveController).
[ApiController]
[Route("leave")]
[RequireModule(OrgModules.Leave)]
[Authorize]
public class LeaveCreditsController : ControllerBase
{
    private readonly ILeaveCreditService _credits;

    public LeaveCreditsController(ILeaveCreditService credits) => _credits = credits;

    // GET /leave/credit-requests — the caller's own requests for days.
    [RequireScope("leave:read")]
    [RequirePolicyModule(PolicyModules.Leave)]
    [HttpGet("credit-requests")]
    public async Task<IActionResult> GetMine() => Ok(await _credits.GetMineAsync(GetUserId()));

    // GET /leave/credit-requests/team — pending requests the caller approves now.
    [RequireScope("leave:read")]
    [HttpGet("credit-requests/team")]
    [Authorize(Roles = "Supervisor,Admin,Owner")]
    public async Task<IActionResult> GetTeam() => Ok(await _credits.GetTeamAsync(GetUserId()));

    // GET /leave/credit-requests/all — every request in the admin's scope.
    [RequireScope("leave:read")]
    [HttpGet("credit-requests/all")]
    [Authorize(Roles = "Admin,Owner")]
    public async Task<IActionResult> GetAll() => Ok(await _credits.GetAllForOrgAsync());

    // POST /leave/credit-requests — ask for days.
    [RequirePolicyModule(PolicyModules.Leave)]
    [HumanOnly]
    [HttpPost("credit-requests")]
    public async Task<IActionResult> Ask(CreateLeaveCreditRequestDto dto)
    {
        var result = await _credits.RequestAsync(dto, GetUserId());
        return result.Ok ? Ok(result.Request) : BadRequest(new { message = result.Error });
    }

    // POST /leave/credit-requests/{id}/approve — the current-step approver.
    // The last step may grant fewer days than asked (grantedDays).
    [RequireScope("leave:write")]
    [HttpPost("credit-requests/{id}/approve")]
    [Authorize(Roles = "Supervisor,Admin,Owner")]
    public async Task<IActionResult> Approve(string id, ApproveLeaveCreditRequestDto? dto) =>
        ToResponse(await _credits.ApproveAsync(id, GetUserId(), dto?.GrantedDays));

    // POST /leave/credit-requests/{id}/reject
    [RequireScope("leave:write")]
    [HttpPost("credit-requests/{id}/reject")]
    [Authorize(Roles = "Supervisor,Admin,Owner")]
    public async Task<IActionResult> Reject(string id, RejectLeaveDto dto) =>
        ToResponse(await _credits.RejectAsync(id, GetUserId(), dto.ReviewNotes));

    // POST /leave/credit-requests/{id}/cancel — the person withdraws it.
    [HumanOnly]
    [HttpPost("credit-requests/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id) =>
        ToResponse(await _credits.CancelAsync(id, GetUserId()));

    // GET /leave/credits/{employeeId} — their granted days and what's left.
    [RequireScope("leave:read")]
    [HttpGet("credits/{employeeId}")]
    public async Task<IActionResult> GetCredits(string employeeId)
    {
        var result = await _credits.GetCreditsAsync(employeeId);
        if (!result.Found) return NotFound(new { message = "Employee not found." });
        if (!result.Allowed) return Forbid();
        return Ok(result.Credits);
    }

    // POST /leave/credits/{employeeId} — an admin adds days directly.
    [RequireScope("leave:write")]
    [HttpPost("credits/{employeeId}")]
    [Authorize(Roles = "Admin,Owner")]
    public async Task<IActionResult> Grant(string employeeId, GrantLeaveCreditDto dto) =>
        ToResponse(await _credits.GrantAsync(employeeId, dto, GetUserId()), "Employee not found.");

    // POST /leave/credits/{creditId}/revoke — take back days no leave is using.
    [RequireScope("leave:write")]
    [HttpPost("credits/{creditId}/revoke")]
    [Authorize(Roles = "Admin,Owner")]
    public async Task<IActionResult> Revoke(string creditId, RevokeLeaveCreditDto dto) =>
        ToResponse(await _credits.RevokeAsync(creditId, GetUserId(), dto.Reason), "Days not found.");

    private IActionResult ToResponse(LeaveCreditTransitionResult result)
    {
        if (!result.Found) return NotFound(new { message = result.Error ?? "Request not found" });
        if (result.Transitioned) return Ok(result.Request);
        return result.Error == LeaveCreditTransitionResult.NotYourStep
            ? StatusCode(StatusCodes.Status403Forbidden, new { message = result.Error })
            : BadRequest(new { message = result.Error });
    }

    private IActionResult ToResponse(LeaveCreditGrantResult result, string notFound)
    {
        if (!result.Found) return NotFound(new { message = notFound });
        return result.Ok ? Ok(result.Credit) : BadRequest(new { message = result.Error });
    }

    private string GetUserId() =>
        User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub)
        ?? throw new InvalidOperationException("Authenticated user id is missing.");
}
