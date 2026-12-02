using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.PayrollVault.Entities;

// One person's key pair in one company's vault — an admin's or owner's, and
// (for their own payslips) an employee's. Per company rather than per user,
// so it is tenant-scoped like everything else; someone in two companies has
// two, both locked by the same login password.
//
//   · PublicKey — in the clear. What others seal TO: an owner giving this
//     person the company key, the server sealing an employee their payslip.
//   · EncryptedPrivateKey — the private key, sealed with the key their
//     password derives (VaultCrypto.DeriveFromPassword under the Kdf*
//     columns). A password reset by email can't open it; only the old
//     password could. That is the point: access comes back from an owner.
//   · WrappedCompanyKey — the company key sealed to PublicKey. Null = no
//     access to the company's payroll (an employee; or an admin waiting for an
//     owner to give or restore access).
public class VaultUserKey : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)] public string UserId { get; set; } = string.Empty;

    [MaxLength(64)] public string PublicKey { get; set; } = string.Empty;

    [MaxLength(200)] public string EncryptedPrivateKey { get; set; } = string.Empty;

    // How the password became the key that seals EncryptedPrivateKey
    // (VaultCrypto.PasswordKdf). Kept per row, so the cost can be raised for
    // new keys without breaking old ones.
    [MaxLength(64)] public string KdfSalt { get; set; } = string.Empty;
    public int KdfMemoryKiB { get; set; }
    public int KdfIterations { get; set; }
    public int KdfParallelism { get; set; }

    [MaxLength(200)] public string? WrappedCompanyKey { get; set; }

    // Who gave this person access to the company key, and when. Null while
    // they have none.
    [MaxLength(40)] public string? AccessGrantedById { get; set; }
    public DateTime? AccessGrantedAt { get; set; }

    // The public key this person's employee copies (IVaultEmployeeCopy) were
    // last all made for. Differs from PublicKey → some of their own rows have
    // no copy, or one they can no longer open (a new key pair after a password
    // reset); the copies job re-makes them.
    [MaxLength(64)] public string? CopiesPublicKey { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
