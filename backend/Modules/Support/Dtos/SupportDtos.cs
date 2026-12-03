using System.ComponentModel.DataAnnotations;

namespace AltomateHR.Api.Modules.Support.Dtos;

// One company on the Fusioneta support page.
public class SupportOrganizationDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Plan { get; set; } = string.Empty;
    public string? Tier { get; set; }
    public IReadOnlyList<string> Addons { get; set; } = [];

    // The first Owner, so support can tell companies with the same name apart.
    public string? OwnerName { get; set; }
    public string? OwnerEmail { get; set; }

    // Employees and supervisors — the people the company actually runs.
    public int EmployeeCount { get; set; }

    public DateTime CreatedAt { get; set; }

    // Set when a superadmin deactivated it: when, why and who.
    public DateTime? DeactivatedAt { get; set; }
    public string? DeactivatedReason { get; set; }
    public string? DeactivatedBy { get; set; }

    // The company keeps its payroll encrypted (Payroll Vault): support can't
    // open its payroll, even in support mode. TurningOff: being decrypted.
    public bool PayrollVault { get; set; }
    public bool PayrollVaultTurningOff { get; set; }

    // The WhatsApp group its news also goes to (through Wazzup); both null = none.
    public string? WhatsAppChannelId { get; set; }
    public string? WhatsAppGroupChatId { get; set; }
}

// The WhatsApp group a company's news also goes to. Ids only, as Wazzup shows
// them; there's no number or recipient to type, so nothing else can be messaged.
public class SetWhatsAppGroupDto
{
    // The Wazzup channel (the WhatsApp number) to send from — a UUID.
    [Required, MaxLength(64)]
    public string ChannelId { get; set; } = string.Empty;

    // Wazzup's id for the group chat.
    [Required, MaxLength(100)]
    public string GroupChatId { get; set; } = string.Empty;
}

// Whether this server can send to WhatsApp groups at all (a Wazzup key is set).
public class WhatsAppStatusDto
{
    public bool Configured { get; set; }
}

// Deactivating a company needs a reason, kept for the support page.
public class DeactivateCompanyDto
{
    [Required, StringLength(500, MinimumLength = 3)]
    public string Reason { get; set; } = string.Empty;
}

// Provision a brand-new company and its Owner's sign-in, as the previous
// system's support page did.
public class CreateSupportCompanyDto
{
    [Required, MinLength(2), MaxLength(120)]
    public string OrgName { get; set; } = string.Empty;

    [Required, MaxLength(120)]
    public string OwnerName { get; set; } = string.Empty;

    [Required, EmailAddress, MaxLength(160)]
    public string OwnerEmail { get; set; } = string.Empty;

    // Required only when the email has no account yet; an existing account
    // keeps its own password and is simply made Owner of the new company.
    [MinLength(8), MaxLength(128)]
    public string? Password { get; set; }

    public string Plan { get; set; } = "DIY";       // DIY | EXPERT
    public string? Tier { get; set; } = "PAID";     // FREE | PAID (DIY only)
    public bool Claims { get; set; } = true;
    public bool Attendance { get; set; } = true;
}

public class CreateSupportCompanyResultDto
{
    public string OrganizationId { get; set; } = string.Empty;
    public string OrganizationName { get; set; } = string.Empty;

    // False when the owner email already had an account — their existing
    // password still applies.
    public bool OwnerCreated { get; set; }
}
