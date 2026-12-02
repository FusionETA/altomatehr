using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.PayrollVault.Entities;

// One per company that has set up the Payroll Vault. Holds nothing that opens
// the vault on its own: the company key itself is never stored in the clear —
// only sealed to each admin (VaultUserKey.WrappedCompanyKey) and to the
// recovery code (RecoveryWrappedKey), which the owner keeps offline.
//
// A row existing means the vault has been SET UP; whether it is in force is
// the company's payroll setting (added with the turn-on flow).
public class VaultCompanyKey : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant — one row per org

    // A fixed value sealed with the company key (VaultCrypto.Seal, context
    // VaultContexts.KeyCheck). Opening it proves an unlocked key is THIS
    // company's key before anything is encrypted or read with it.
    [MaxLength(200)] public string KeyCheck { get; set; } = string.Empty;

    // The company key sealed with the key the recovery code stands for
    // (VaultCrypto.RecoveryKeyFrom, context VaultContexts.Recovery). The
    // owners' last resort when nobody who holds a copy can unlock.
    [MaxLength(200)] public string RecoveryWrappedKey { get; set; } = string.Empty;

    [MaxLength(40)] public string? CreatedById { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
