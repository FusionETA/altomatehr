using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.Organizations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AltomateHR.Api.Modules.Payroll;

// An employee's own payslips.
//
// Every read is scoped to the caller's own profile, resolved from their token.
// There is deliberately no id parameter for WHOSE payslips these are — the
// admin surfaces under /payroll/runs are where someone else's pay is read,
// and they are role-gated.
[ApiController]
[Route("payslips")]
[Authorize]
// Plan check only: [Authorize] carries no roles, so an employee's own
// payslips never need an admin grant — but a company without Payroll on its
// plan has no payslips to read, as every other payroll endpoint already says.
[RequireModule(OrgModules.Payroll)]
public class PayslipsController : ControllerBase
{
    private readonly IEmployeePayrollService _payroll;
    private readonly IPayslipPasswordService _passwords;

    public PayslipsController(IEmployeePayrollService payroll, IPayslipPasswordService passwords)
    {
        _payroll = payroll;
        _passwords = passwords;
    }

    [RequireScope("payroll:read")]
    [HttpGet]
    public async Task<IActionResult> GetMine() => Ok(await _payroll.GetMyPayslipsAsync());

    // The caller's own loans and salary advances, with what is left on each.
    [RequireScope("payroll:read")]
    [HttpGet("loans")]
    public async Task<IActionResult> GetMyLoans() => Ok(await _payroll.GetMyLoansAsync());

    // The years the caller has a Form EA for, and whether each is ready yet.
    // Literal segments, so these win over {id} below.
    [RequireScope("payroll:read")]
    [HttpGet("ea-forms")]
    public async Task<IActionResult> GetMyEaForms() => Ok(await _payroll.GetMyEaFormsAsync());

    // The caller's own Form EA for that year.
    [RequireScope("payroll:read")]
    [HttpGet("ea-forms/{year:int}")]
    public async Task<IActionResult> EaForm(int year)
    {
        var result = await _payroll.RenderMyEaFormAsync(year);

        if (!result.Ok) return result.Error is null ? NotFound() : Conflict(new { error = result.Error });

        return File(result.Content!, result.ContentType!, result.FileName);
    }

    [RequireScope("payroll:read")]
    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id)
    {
        var payslip = await _payroll.GetMyPayslipAsync(id);
        return payslip is null ? NotFound() : Ok(payslip);
    }

    // `loanStatement=false` leaves out the loan page after the payslip.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/pdf")]
    public async Task<IActionResult> Pdf(string id, [FromQuery] bool loanStatement = true)
    {
        var result = await _payroll.RenderMyPayslipPdfAsync(id, loanStatement);

        if (!result.Ok) return result.Error is null ? NotFound() : Conflict(new { error = result.Error });

        return File(result.Content!, result.ContentType!, result.FileName);
    }

    // The caller's payslip password — one for all their payslips — shown on
    // their Payslips page on request, so opening the page doesn't fetch it.
    // 404 while they have none and payslips aren't locked. People only: no
    // integration reads or sets it.
    [HumanOnly]
    [RequireScope("payroll:read")]
    [HttpGet("password")]
    public async Task<IActionResult> GetPassword()
    {
        var result = await _passwords.GetMineAsync();
        if (!result.Ok) return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
        return Ok(new Dtos.PayslipPdfPasswordDto { Password = result.Password! });
    }

    // The caller's previous payslip passwords (the last few), newest first:
    // dates only. A PDF downloaded back then still opens with the one of its
    // day. People only.
    [HumanOnly]
    [RequireScope("payroll:read")]
    [HttpGet("password/history")]
    public async Task<IActionResult> GetPasswordHistory() =>
        await _passwords.GetMyHistoryAsync() is { } history ? Ok(history) : NotFound();

    // One of them, on request.
    [HumanOnly]
    [RequireScope("payroll:read")]
    [HttpGet("password/history/{entryId}")]
    public async Task<IActionResult> GetPreviousPassword(string entryId)
    {
        var result = await _passwords.GetMyPreviousAsync(entryId);
        if (!result.Ok) return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
        return Ok(new Dtos.PayslipPdfPasswordDto { Password = result.Password! });
    }

    // The caller chooses their own. Every payslip downloaded from now on
    // opens with it; copies they already have keep their old one.
    //
    // Rate-limited like /auth/change-password: it refuses the caller's
    // sign-in password by name, so it answers "is this my sign-in password?"
    // and must not be walked.
    [HumanOnly]
    [RequireScope("payroll:write")]
    [HttpPut("password")]
    [EnableRateLimiting("auth-forgot-password")]
    public async Task<IActionResult> ChangePassword(Dtos.ChangePayslipPasswordDto dto)
    {
        var result = await _passwords.ChangeMineAsync(dto.NewPassword);
        if (!result.Ok) return result.Error is null ? NotFound() : BadRequest(new { error = result.Error });
        return NoContent();
    }

    // The caller's own Borang PCB/TP1 for this payslip's month.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/tp1")]
    public async Task<IActionResult> Tp1(string id)
    {
        var result = await _payroll.RenderMyTp1FormAsync(id);

        if (!result.Ok) return result.Error is null ? NotFound() : Conflict(new { error = result.Error });

        return File(result.Content!, result.ContentType!, result.FileName);
    }
}
