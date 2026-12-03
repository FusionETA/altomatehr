using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Support.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.TeamChat;
using AltomateHR.Api.Modules.TeamChat.Dtos;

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
    private readonly IWhatsAppGroupService _whatsApp;

    public SupportController(ISupportService support, ISupportLoginBlockService loginBlocks, IWhatsAppGroupService whatsApp)
    {
        _support = support;
        _loginBlocks = loginBlocks;
        _whatsApp = whatsApp;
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

    // ---- WhatsApp notification groups ----
    // A group (Wazzup key, channel, group chat, what it gets) serving one or
    // more companies. Superadmin only, never with an API key.

    // GET /support/whatsapp — whether the server has a fallback Wazzup key.
    [HumanOnly]
    [HttpGet("whatsapp")]
    public IActionResult WhatsAppStatus() => Ok(_whatsApp.Status());

    // GET /support/whatsapp-groups — every group with its companies.
    [HumanOnly]
    [HttpGet("whatsapp-groups")]
    public async Task<IActionResult> ListWhatsAppGroups() => Ok(await _whatsApp.ListAsync());

    // POST /support/whatsapp-groups — a new group.
    [HumanOnly]
    [HttpPost("whatsapp-groups")]
    public async Task<IActionResult> CreateWhatsAppGroup(SaveWhatsAppGroupDto dto)
    {
        try
        {
            return Ok(await _whatsApp.CreateAsync(dto));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // PUT /support/whatsapp-groups/{id} — edit; a blank apiKey keeps the stored one.
    [HumanOnly]
    [HttpPut("whatsapp-groups/{id}")]
    public async Task<IActionResult> UpdateWhatsAppGroup(string id, SaveWhatsAppGroupDto dto)
    {
        try
        {
            var group = await _whatsApp.UpdateAsync(id, dto);
            return group is null ? NotFound() : Ok(group);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // DELETE /support/whatsapp-groups/{id} — its companies stop sending to WhatsApp.
    [HumanOnly]
    [HttpDelete("whatsapp-groups/{id}")]
    public async Task<IActionResult> DeleteWhatsAppGroup(string id) =>
        await _whatsApp.DeleteAsync(id) ? NoContent() : NotFound();

    // POST /support/whatsapp-groups/{id}/test — one test message, now. 409
    // when there's no key to send with; 502 when Wazzup refuses it.
    [HumanOnly]
    [HttpPost("whatsapp-groups/{id}/test")]
    public async Task<IActionResult> TestWhatsAppGroup(string id)
    {
        try
        {
            return await _whatsApp.TestAsync(id) ? NoContent() : NotFound();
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
