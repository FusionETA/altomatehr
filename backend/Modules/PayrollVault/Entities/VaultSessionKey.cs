using System.ComponentModel.DataAnnotations;

namespace AltomateHR.Api.Modules.PayrollVault.Entities;

// An unlocked key of one sign-in session, SEALED so it survives a server
// restart (every deploy) without anyone typing their password again.
//
// Sealed with a per-session secret that exists only in that browser's
// httpOnly cookie (Path=/auth) and in the server's memory — never here. So
// this row on its own (a database dump, support, us) opens nothing; it takes
// the person's own browser to bring the key back, on its next /auth/refresh.
//
// Rows go with their keys: locking, signing out, losing access, the vault
// turning off and expiry (VaultKeyStore limits) all delete them.
//
// NOT tenant-scoped, like RefreshToken: it is written by a background writer
// and read at refresh, both before any company is current. Every query names
// the session, person or company explicitly.
public class VaultSessionKey
{
    [MaxLength(40)] public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)] public string OrganizationId { get; set; } = string.Empty;
    [MaxLength(40)] public string UserId { get; set; } = string.Empty;

    // The sign-in session (RefreshToken.SessionId).
    [MaxLength(40)] public string SessionId { get; set; } = string.Empty;

    // The person's own key (opens their payslips) rather than the company key.
    public bool Personal { get; set; }

    // VaultCrypto.Seal(sessionSecret, key, context naming all of the above), base64.
    [MaxLength(512)] public string SealedKey { get; set; } = string.Empty;

    // When it was unlocked: its 12-hour limit still counts from here.
    public DateTime UnlockedAt { get; set; }

    // Last known use (each /auth/refresh, at least every ~15 minutes while the
    // person is active). A key idle past VaultKeyStore.IdleTimeout is never
    // restored — a restart must not reopen what the idle lock had closed.
    public DateTime LastUsedAt { get; set; }
}
