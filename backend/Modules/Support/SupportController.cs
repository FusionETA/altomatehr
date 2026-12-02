using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Support.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AltomateHR.Api.Modules.ApiKeys;

namespace AltomateHR.Api.Modules.Support;

// Fusioneta support page — superadmins only (SUPERADMIN_EMAILS). Entering a
// company is POST /auth/support/enter/{id} (it sets the session cookie, so it
// lives with auth); a company's plan is PUT /organizations/{id}/plan.
[ApiController]
[Route("support")]
[Authorize(Policy = AuthPolicies.Superadmin)]
public class SupportController : ControllerBase
{
    private readonly ISupportService _support;
    private readonly ISupportLoginBlockService _loginBlocks;

    public SupportController(ISupportService support, ISupportLoginBlockService loginBlocks)
    {
        _support = support;
        _loginBlocks = loginBlocks;
    }

    // GET /support/organizations?search= — every company, by name or owner email.
    [HumanOnly]
    [HttpGet("organizations")]
    public async Task<IActionResult> Organizations([FromQuery] string? search) =>
        Ok(await _support.ListOrganizationsAsync(search));

    // POST /support/organizations — provision a company and its Owner.
    [HumanOnly]
    [HttpPost("organizations")]
    public async Task<IActionResult> CreateCompany(CreateSupportCompanyDto dto)
    {
        try
        {
            return Ok(await _support.CreateCompanyAsync(dto));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // POST /support/organizations/{id}/deactivate — close a company to
    // everyone in it (data kept). A reason is required.
    [HumanOnly]
    [HttpPost("organizations/{organizationId}/deactivate")]
    public async Task<IActionResult> Deactivate(string organizationId, DeactivateCompanyDto dto)
    {
        try
        {
            var row = await _support.DeactivateAsync(organizationId, dto.Reason);
            return row is null ? NotFound() : Ok(row);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // GET /support/login-blocks — accounts locked and IPs blocked from
    // signing in right now, after too many wrong passwords.
    [HumanOnly]
    [HttpGet("login-blocks")]
    public async Task<IActionResult> LoginBlocks() => Ok(await _loginBlocks.ListAsync());

    // POST /support/login-blocks/unblock — lift one early. 404 when it had
    // already run out (or been lifted).
    [HumanOnly]
    [HttpPost("login-blocks/unblock")]
    public async Task<IActionResult> Unblock(UnblockLoginDto dto) =>
        await _loginBlocks.UnblockAsync(dto.Kind!.Value, dto.Key) ? NoContent() : NotFound();

    // POST /support/organizations/{id}/reactivate — open it again.
    [HumanOnly]
    [HttpPost("organizations/{organizationId}/reactivate")]
    public async Task<IActionResult> Reactivate(string organizationId)
    {
        var row = await _support.ReactivateAsync(organizationId);
        return row is null ? NotFound() : Ok(row);
    }

    // GET /support/whatsapp — whether this server can send to WhatsApp groups.
    [HumanOnly]
    [HttpGet("whatsapp")]
    public IActionResult WhatsAppStatus() => Ok(_support.WhatsAppStatus());

    // PUT /support/organizations/{id}/whatsapp-group — the WhatsApp group the
    // company's notifications also go to.
    [HumanOnly]
    [HttpPut("organizations/{organizationId}/whatsapp-group")]
    public async Task<IActionResult> SetWhatsAppGroup(string organizationId, SetWhatsAppGroupDto dto)
    {
        try
        {
            var row = await _support.SetWhatsAppGroupAsync(organizationId, dto);
            return row is null ? NotFound() : Ok(row);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // DELETE /support/organizations/{id}/whatsapp-group — stop sending there.
    [HumanOnly]
    [HttpDelete("organizations/{organizationId}/whatsapp-group")]
    public async Task<IActionResult> ClearWhatsAppGroup(string organizationId)
    {
        var row = await _support.ClearWhatsAppGroupAsync(organizationId);
        return row is null ? NotFound() : Ok(row);
    }

    // POST /support/organizations/{id}/whatsapp-group/test — send one test
    // message to the group now. 409 when there's nothing to send to or with;
    // 502 when Wazzup refuses it (its reason in the message).
    [HumanOnly]
    [HttpPost("organizations/{organizationId}/whatsapp-group/test")]
    public async Task<IActionResult> TestWhatsAppGroup(string organizationId)
    {
        try
        {
            return await _support.TestWhatsAppGroupAsync(organizationId) ? NoContent() : NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = ex.Message });
        }
        catch (TaskCanceledException)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = "Wazzup didn't answer in time." });
        }
    }
}
