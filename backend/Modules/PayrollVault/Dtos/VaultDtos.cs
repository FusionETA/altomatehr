using System.ComponentModel.DataAnnotations;

namespace AltomateHR.Api.Modules.PayrollVault.Dtos;

// A person's access to the company key:
//   NONE     — they have never opened the vault (no key pair yet);
//   WAITING  — they have a key pair but no copy of the company key: new, or
//              their password was reset. An owner gives / restores it;
//   GRANTED  — they hold a copy and can unlock.
public enum VaultAccess { NONE, WAITING, GRANTED }

public class VaultStatusDto
{
    // The server offers the vault at all (PayrollVault:Available). Off in
    // production until the data itself is encrypted.
    public bool Available { get; set; }

    public bool Enabled { get; set; }

    // Can the caller turn it on, and if not, why (shown on the button).
    public bool IsOwner { get; set; }

    // The caller is AltomateHR support (support mode). Support can never
    // unlock a company's payroll, so the screen says so instead of asking for
    // a password it would refuse.
    public bool Support { get; set; }
    public string? TurnOnBlockedReason { get; set; }

    public VaultAccess MyAccess { get; set; }
    public bool Unlocked { get; set; }

    // An owner has turned it off and the decrypt job is still putting the
    // figures back: payroll is locked for everyone until it finishes.
    public bool TurningOff { get; set; }

    // Rows the encrypt job (on) or decrypt job (turning off) still has to do,
    // and whether a job is working on them now. A job stops when the server
    // restarts; the next unlock starts it again.
    public int RowsLeft { get; set; }
    public bool JobRunning { get; set; }

    // Everyone who could hold a copy — the company's admins and owners —
    // listed for owners only (they give and restore access). Empty otherwise.
    public List<VaultPersonDto> People { get; set; } = [];
}

public class VaultPersonDto
{
    public string UserId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public VaultAccess Access { get; set; }
    public DateTime? AccessGrantedAt { get; set; }

    // The caller's own row: an owner can't remove their own access.
    public bool IsYou { get; set; }
}

public class VaultPasswordDto
{
    [Required, MaxLength(200)] public string Password { get; set; } = string.Empty;
}

public class VaultRecoverDto
{
    [Required, MaxLength(100)] public string RecoveryCode { get; set; } = string.Empty;
    [Required, MaxLength(200)] public string Password { get; set; } = string.Empty;
}

// Turning the vault on: the recovery code, shown ONCE. The server keeps only
// what it locks — it can't show the code again.
public class VaultTurnOnResultDto
{
    public string RecoveryCode { get; set; } = string.Empty;
    public VaultStatusDto Status { get; set; } = new();
}
