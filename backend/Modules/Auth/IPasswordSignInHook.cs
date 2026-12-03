namespace AltomateHR.Api.Modules.Auth;

// Told the moment a person proves their password — the only moments the
// plain password exists on the server. The Payroll Vault uses it to open the
// person's own keys for the session (so nobody types a password twice) and to
// re-lock them when the password changes. Implementations must never throw
// out of these: a sign-in or password change can't fail over them.
public interface IPasswordSignInHook
{
    // A password sign-in into `organizationId`, session `sessionId`.
    Task SignedInAsync(string userId, string organizationId, string? sessionId, string password);

    // They changed their own password, having proved the old one.
    Task PasswordChangedAsync(string userId, string oldPassword, string newPassword);

    // They signed out of this session: whatever was opened for it goes now.
    // Default keeps test doubles compiling.
    Task SignedOutAsync(string userId, string organizationId, string? sessionId) => Task.CompletedTask;

    // The session is in use (its access token was just refreshed — every
    // ~15 minutes of activity). What was opened for it stays open meanwhile.
    // Default keeps test doubles compiling.
    Task SessionActiveAsync(string sessionId) => Task.CompletedTask;

    // ---- Surviving a server restart ----
    // What the browser keeps for this session so its unlocked keys can come
    // back after a restart: a secret for an httpOnly cookie (never stored
    // server-side), or null when nothing is open. Default keeps test doubles
    // compiling.
    string? SessionCarrierFor(string sessionId) => null;

    // The browser sent that secret back on /auth/refresh: bring the session's
    // keys back if a restart lost them. Default keeps test doubles compiling.
    Task SessionResumedAsync(string sessionId, string carrier) => Task.CompletedTask;

    // An admin of `organizationId` set this person's password (Manage User →
    // Set password). Their old key pair can't be opened any more. Default
    // keeps test doubles compiling.
    Task PasswordSetByAdminAsync(string userId, string organizationId, string newPassword) => Task.CompletedTask;
}
