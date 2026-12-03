using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.PayrollVault.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AltomateHR.Api.Modules.PayrollVault;

// An employee's own payslips in a Payroll Vault company: are they locked for
// this session, and open them with my password. Any signed-in person — it
// only ever opens the caller's own key. HTTP only; the rules are
// PayrollVaultService's.
[ApiController]
[Route("payslips/vault")]
[Authorize]
[HumanOnly]
public class OwnPayslipsVaultController(IPayrollVaultService vault) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Status() => Ok(new { locked = await vault.OwnPayslipsLockedAsync() });

    [HttpPost("unlock")]
    [EnableRateLimiting("auth-login")]
    [SetsVaultSessionCookie]
    public async Task<IActionResult> Unlock(VaultPasswordDto dto)
    {
        try
        {
            var outcome = await vault.UnlockOwnPayslipsAsync(dto.Password);
            return outcome.Refusal switch
            {
                null => Ok(new { locked = await vault.OwnPayslipsLockedAsync() }),
                VaultRefusal.BadRequest => BadRequest(new { error = outcome.Error }),
                VaultRefusal.Forbidden => StatusCode(StatusCodes.Status403Forbidden, new { error = outcome.Error }),
                _ => Conflict(new { error = outcome.Error }),
            };
        }
        catch (LoginBlockedException ex)
        {
            Response.Headers.RetryAfter = ((int)Math.Ceiling(Math.Max(1, ex.RetryAfter.TotalSeconds))).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = ex.Message });
        }
    }
}
