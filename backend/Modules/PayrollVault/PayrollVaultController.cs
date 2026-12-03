using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.PayrollVault.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AltomateHR.Api.Modules.PayrollVault;

// The Payroll Vault: status, turn on, unlock / lock, and who holds the key.
// HTTP only — the rules are PayrollVaultService's. Deliberately NOT behind
// the vault gate itself: it is how a locked admin gets back in.
//
// People only: an API key can never hold an unlocked key, so it has nothing
// to do here. And behind the Payroll module grant, like every payroll screen.
[ApiController]
[Route("payroll/vault")]
[RequireModule(OrgModules.Payroll)]
[Authorize(Roles = "Admin,Owner")]
[HumanOnly]
public class PayrollVaultController(IPayrollVaultService vault) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<VaultStatusDto>> Status() => Ok(await vault.GetStatusAsync());

    [HttpPost("turn-on")]
    [SetsVaultSessionCookie]
    [EnableRateLimiting("auth-login")]
    public async Task<IActionResult> TurnOn(VaultPasswordDto dto) =>
        await Guarded(() => vault.TurnOnAsync(dto.Password));

    [HttpPost("turn-off")]
    [EnableRateLimiting("auth-login")]
    public async Task<IActionResult> TurnOff(VaultPasswordDto dto) =>
        await Guarded(() => vault.TurnOffAsync(dto.Password));

    [HttpPost("unlock")]
    [SetsVaultSessionCookie]
    [EnableRateLimiting("auth-login")]
    public async Task<IActionResult> Unlock(VaultPasswordDto dto) =>
        await Guarded(() => vault.UnlockAsync(dto.Password));

    [HttpPost("lock")]
    public IActionResult Lock()
    {
        vault.Lock();
        return NoContent();
    }

    [HttpPost("access/{userId}")]
    public async Task<IActionResult> GiveAccess(string userId) =>
        Result(await vault.GiveAccessAsync(userId));

    [HttpDelete("access/{userId}")]
    public async Task<IActionResult> RemoveAccess(string userId) =>
        Result(await vault.RemoveAccessAsync(userId));

    [HttpPost("recover")]
    [SetsVaultSessionCookie]
    [EnableRateLimiting("auth-login")]
    public async Task<IActionResult> Recover(VaultRecoverDto dto) =>
        await Guarded(() => vault.RecoverAsync(dto.RecoveryCode, dto.Password));

    // The password check is the sign-in check, lockout included.
    private async Task<IActionResult> Guarded<T>(Func<Task<VaultOutcome<T>>> action)
    {
        try
        {
            return Result(await action());
        }
        catch (LoginBlockedException ex)
        {
            Response.Headers.RetryAfter = ((int)Math.Ceiling(Math.Max(1, ex.RetryAfter.TotalSeconds))).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = ex.Message });
        }
    }

    private IActionResult Result<T>(VaultOutcome<T> outcome) => outcome.Refusal switch
    {
        null => Ok(outcome.Value),
        VaultRefusal.BadRequest => BadRequest(new { error = outcome.Error }),
        VaultRefusal.Forbidden => StatusCode(StatusCodes.Status403Forbidden, new { error = outcome.Error }),
        _ => Conflict(new { error = outcome.Error }),
    };
}
