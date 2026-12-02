using AltomateHR.Api.Modules.Support.Dtos;

namespace AltomateHR.Api.Modules.Support;

// Fusioneta support: every company on the platform, and provisioning a new
// one. Superadmin-only (SUPERADMIN_EMAILS) — enforced at the controller.
// Entering a company is AuthService.EnterSupportAsync; changing its plan is
// OrganizationService.UpdatePlanAsync.
public interface ISupportService
{
    Task<IReadOnlyList<SupportOrganizationDto>> ListOrganizationsAsync(string? search);

    // Throws ArgumentException with a message for input to fix.
    Task<CreateSupportCompanyResultDto> CreateCompanyAsync(CreateSupportCompanyDto dto);

    // Closes a company to everyone in it, keeping all its data; null when it
    // doesn't exist. Doing it twice changes nothing. Throws ArgumentException
    // for the caller's own company or one a superadmin belongs to.
    Task<SupportOrganizationDto?> DeactivateAsync(string organizationId, string reason);

    // Opens it again, exactly as it was.
    Task<SupportOrganizationDto?> ReactivateAsync(string organizationId);

    // ---- WhatsApp group ----

    WhatsAppStatusDto WhatsAppStatus();

    // Sets the group a company's news also goes to; null when the company
    // doesn't exist. Throws ArgumentException for ids that can't be Wazzup's.
    Task<SupportOrganizationDto?> SetWhatsAppGroupAsync(string organizationId, SetWhatsAppGroupDto dto);

    // Stops it; null when the company doesn't exist.
    Task<SupportOrganizationDto?> ClearWhatsAppGroupAsync(string organizationId);

    // Sends one test message to the company's group, now (not queued), so a
    // wrong id shows here. False when the company doesn't exist. Throws
    // InvalidOperationException when there's nothing to send to or with, and
    // HttpRequestException when Wazzup refuses it.
    Task<bool> TestWhatsAppGroupAsync(string organizationId);
}
