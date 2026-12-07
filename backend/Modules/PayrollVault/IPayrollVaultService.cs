using AltomateHR.Api.Modules.PayrollVault.Dtos;

namespace AltomateHR.Api.Modules.PayrollVault;

// Why a vault action was refused, so the controller can pick the status
// without knowing the rules.
public enum VaultRefusal
{
    BadRequest,   // a wrong password or recovery code — the caller can fix it
    Forbidden,    // not theirs to do (not an owner; support mode)
    Conflict,     // not now (already on, not unlocked, nobody to give it to)
}

public sealed record VaultOutcome<T>(T? Value, VaultRefusal? Refusal = null, string? Error = null)
{
    public static VaultOutcome<T> Ok(T value) => new(value);
    public static VaultOutcome<T> Refuse(VaultRefusal refusal, string error) => new(default, refusal, error);
}

// The Payroll Vault: turning it on, unlocking it, and who holds a copy of the
// company key. See PLAN.md "Payroll Vault" and VaultCrypto.
public interface IPayrollVaultService
{
    Task<VaultStatusDto> GetStatusAsync();

    // Owner only. Sets up the company key and the owner's copy, turns the
    // vault (and payslip passwords) on, unlocks it for this session, and
    // returns the recovery code — shown once, never stored.
    Task<VaultOutcome<VaultTurnOnResultDto>> TurnOnAsync(string password);

    // Opens the caller's copy with their login password, for this session.
    // Someone with no key pair yet gets one (and waits for an owner); someone
    // whose password was reset since gets a new one (and waits for an owner to
    // restore access — a password reset by email never restores it).
    // Throws LoginBlockedException while their sign-in is locked out.
    Task<VaultOutcome<VaultStatusDto>> UnlockAsync(string password);

    void Lock();

    // An employee opening their own payslips with their password, for this
    // session (PayrollVault's employee copies). Value: the company has the vault.
    Task<VaultOutcome<bool>> UnlockOwnPayslipsAsync(string password);

    // The company has the vault on and the caller's own key isn't open this
    // session — their payslips can't be shown until they enter their password.
    Task<bool> OwnPayslipsLockedAsync();

    // Owner only, with the vault unlocked: seal the company key to someone's
    // key pair — a new admin, or one whose password was reset.
    Task<VaultOutcome<VaultStatusDto>> GiveAccessAsync(string userId);

    // Owner only. Their copy is deleted and any session they have unlocked is
    // locked. Not your own.
    Task<VaultOutcome<VaultStatusDto>> RemoveAccessAsync(string userId);

    // Owner only, the last resort: the recovery code opens the company key,
    // which is then given to the owner (with a new key pair if their password
    // was reset) and unlocked for this session.
    Task<VaultOutcome<VaultStatusDto>> RecoverAsync(string recoveryCode, string password);

    // Owner only, with the vault unlocked and their password: starts the
    // decrypt job. Payroll stays locked for everyone until it finishes; then
    // the vault is off and every key and the recovery kit are deleted.
    Task<VaultOutcome<VaultStatusDto>> TurnOffAsync(string password);

    // True when this company's vault is on and the caller has not unlocked it
    // in this session — what makes payroll endpoints answer 423.
    Task<bool> IsLockedForCallerAsync();

    // True while the vault is being turned off (its decrypt job running or
    // paused) — when everyone, support included, waits for it.
    Task<bool> IsTurningOffAsync();

    // The caller's unlocked company key (a copy — wipe it after use), or null.
    // For reading and writing encrypted figures (Step 3).
    byte[]? CompanyKeyForCaller();
}
