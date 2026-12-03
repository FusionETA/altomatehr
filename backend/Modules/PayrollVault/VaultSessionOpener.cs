using System.Security.Cryptography;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.PayrollVault.Entities;
using static AltomateHR.Api.Modules.PayrollVault.VaultUserKeys;

namespace AltomateHR.Api.Modules.PayrollVault;

public enum VaultOpenResult
{
    NotOn,      // the company has no vault
    Waiting,    // their own key is open, but they hold no copy of the company key
    Unlocked,   // the company key is open too
    Broken,     // their copy of the company key wouldn't open
}

// Opens a person's keys with their password, for one session — at sign-in
// (IPasswordSignInHook), from the Unlock box, and from an employee's
// "open my payslips". The one place that does it, so all three agree:
//
//   · no key pair yet → one is made (an admin then waits for an owner);
//   · their password doesn't open it → it was reset since: a NEW key pair,
//     and any access they had must be restored by an owner — never by a
//     password reset alone;
//   · their own private key is held for the session (it opens their employee
//     copies — their payslips);
//   · holding a copy of the company key → that is opened and held too, and
//     any encrypt / decrypt / copies job left part-way starts again with it.
//
// Every lookup names the company: at sign-in there is no current company
// yet, so the tenant filter would not narrow anything.
public sealed class VaultSessionOpener(
    IVaultRepository repo,
    IVaultMigrationRepository migration,
    IVaultKeyStore store,
    IVaultJobRunner jobs,
    IAuditService audit,
    Employees.IDirectoryService directory,
    ILogger<VaultSessionOpener> logger,
    Organizations.IOrganizationStatus? status = null,
    IVaultSessionKeyRepository? sessionKeys = null) : IPasswordSignInHook
{
    public async Task<VaultOpenResult> OpenAsync(string organizationId, string userId, string? sessionId, string password)
    {
        var (enabled, turningOff) = await migration.GetStateAsync(organizationId);
        if (!enabled) return VaultOpenResult.NotOn;

        var now = DateTime.UtcNow;
        var row = await repo.GetUserKeyInOrgAsync(organizationId, userId);
        if (row is null)
        {
            row = NewUserKey(organizationId, userId, password, now);
            await repo.AddUserKeyAsync(row);
            StartCopiesIfAnyoneUnlocked(organizationId, turningOff);
        }

        var privateKey = OpenPrivateKey(row, password);
        if (privateKey is null)
        {
            // The password is right (the caller checked) but doesn't open the
            // key pair: it was reset since.
            var hadAccess = row.WrappedCompanyKey is not null;
            ResetKeyPair(row, password, now);
            await repo.UpdateUserKeyAsync(row);
            if (hadAccess)
            {
                await audit.WriteAsync(new AuditEvent(
                    AuditActions.PayrollVaultAccessReset,
                    "Payroll Vault access needs restoring by an owner (password changed)",
                    TargetType: "PayrollVault",
                    TargetId: userId,
                    OrganizationId: organizationId));
            }
            privateKey = OpenPrivateKey(row, password)!;
            StartCopiesIfAnyoneUnlocked(organizationId, turningOff);
        }

        try
        {
            store.Put(VaultSlot.Personal(organizationId, userId, sessionId), privateKey);
            if (row.WrappedCompanyKey is null) return VaultOpenResult.Waiting;

            // The company key is for the company's admins and owners as they
            // are NOW. Someone demoted or removed since they were given it
            // loses it here, at their next sign-in — never opened again.
            var role = (await directory.GetMembershipAsync(organizationId, userId))?.Role;
            if (!Common.OrgRoles.IsAdministrative(role))
            {
                row.WrappedCompanyKey = null;
                row.AccessGrantedById = null;
                row.AccessGrantedAt = null;
                row.UpdatedAt = now;
                await repo.UpdateUserKeyAsync(row);
                store.Remove(VaultSlot.Company(organizationId, userId, sessionId));
                await audit.WriteAsync(new AuditEvent(
                    AuditActions.PayrollVaultAccessRemove,
                    "Payroll Vault access removed: no longer an admin or owner",
                    TargetType: "PayrollVault",
                    TargetId: userId,
                    OrganizationId: organizationId));
                return VaultOpenResult.Waiting;
            }

            var companyKey = VaultCrypto.OpenWith(
                privateKey, FromB64(row.WrappedCompanyKey), VaultContexts.CompanyKey(organizationId, userId));
            if (companyKey is null || !await IsThisCompanysKeyAsync(organizationId, companyKey))
                return VaultOpenResult.Broken;

            try
            {
                // While it is being turned off nobody works in payroll; the key
                // is only lent to the decrypt job.
                if (!turningOff) store.Put(VaultSlot.Company(organizationId, userId, sessionId), companyKey);
                await ResumeJobsAsync(organizationId, turningOff, companyKey);
                return turningOff ? VaultOpenResult.Waiting : VaultOpenResult.Unlocked;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(companyKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    // Someone just got a new key pair: if an admin has the company key open
    // right now, make their own copies at once — their payslips open as soon
    // as they look, instead of waiting for the next admin unlock.
    private void StartCopiesIfAnyoneUnlocked(string organizationId, bool turningOff)
    {
        if (turningOff) return;
        var companyKey = store.AnyCompanyKey(organizationId);
        if (companyKey is null) return;
        try
        {
            jobs.Start(organizationId, VaultJobKind.Copies, companyKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(companyKey);
        }
    }

    // An admin set this person's password. Their old key pair is locked with
    // the old one, so it's replaced now with one locked by the new password —
    // and, the admin being unlocked, their copies are made straight away: the
    // employee opens their payslips on their first sign-in. It never brings
    // back access to the company key (an admin who had it waits for an owner,
    // as after any reset).
    public async Task PasswordSetByAdminAsync(string userId, string organizationId, string newPassword)
    {
        try
        {
            var (enabled, turningOff) = await migration.GetStateAsync(organizationId);
            if (!enabled) return;

            var now = DateTime.UtcNow;
            var row = await repo.GetUserKeyInOrgAsync(organizationId, userId);
            if (row is null)
            {
                await repo.AddUserKeyAsync(NewUserKey(organizationId, userId, newPassword, now));
            }
            else
            {
                var hadAccess = row.WrappedCompanyKey is not null;
                ResetKeyPair(row, newPassword, now);
                await repo.UpdateUserKeyAsync(row);
                if (hadAccess)
                {
                    await audit.WriteAsync(new AuditEvent(
                        AuditActions.PayrollVaultAccessReset,
                        "Payroll Vault access needs restoring by an owner (password set by an admin)",
                        TargetType: "PayrollVault",
                        TargetId: userId,
                        OrganizationId: organizationId));
                }
            }

            // Their sessions held the old key: gone with it.
            store.RemovePerson(organizationId, userId);

            StartCopiesIfAnyoneUnlocked(organizationId, turningOff);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Payroll Vault: renewing keys after an admin set the password failed for {User} in {Organization}",
                userId, organizationId);
        }
    }

    // A job stopped part-way (a restart drops its key), or employees whose
    // copies aren't made: started again with the key of whoever just opened it.
    public async Task ResumeJobsAsync(string organizationId, bool turningOff, byte[] companyKey)
    {
        if (turningOff)
        {
            if (await migration.CountAsync(organizationId, sealedRows: true) > 0)
                jobs.Start(organizationId, VaultJobKind.Unseal, companyKey);
        }
        else if (await migration.CountAsync(organizationId, sealedRows: false) > 0)
        {
            jobs.Start(organizationId, VaultJobKind.Seal, companyKey);   // copies follow it
        }
        else if ((await migration.UsersNeedingCopiesAsync(organizationId)).Count > 0)
        {
            jobs.Start(organizationId, VaultJobKind.Copies, companyKey);
        }
    }

    private async Task<bool> IsThisCompanysKeyAsync(string organizationId, byte[] companyKey)
    {
        var company = await repo.GetCompanyKeyInOrgAsync(organizationId);
        if (company is null) return false;
        var check = VaultCrypto.Open(companyKey, FromB64(company.KeyCheck), VaultContexts.KeyCheck(organizationId));
        return check is not null && CryptographicOperations.FixedTimeEquals(check, VaultContexts.KeyCheckValue);
    }

    // ─── IPasswordSignInHook ────────────────────────────────────────────

    // Every company the person belongs to, not only the one the sign-in lands
    // in: switching company keeps the session but involves no password, so a
    // vault company switched into later would otherwise ask for it again.
    // Companies without the vault cost one small lookup each.
    public async Task SignedInAsync(string userId, string organizationId, string? sessionId, string password)
    {
        var organizations = new List<string> { organizationId };
        try
        {
            // Only companies they can switch into: not one they've left
            // ("Leave company") or one that's deactivated — as the rest of
            // sign-in treats them.
            var deactivated = status is null ? new HashSet<string>() : await status.DeactivatedIdsAsync();
            organizations.AddRange((await directory.GetMembershipsByUserAsync(userId))
                .Where(m => m.HiddenByEmployeeAt is null && !deactivated.Contains(m.OrganizationId))
                .Select(m => m.OrganizationId)
                .Where(id => id != organizationId)
                .Distinct(StringComparer.Ordinal));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Payroll Vault: listing {User}'s companies at sign-in failed", userId);
        }

        foreach (var org in organizations)
        {
            try
            {
                await OpenAsync(org, userId, sessionId, password);
            }
            catch (Exception ex)
            {
                // The sign-in stands; they can still unlock from the Payroll page.
                logger.LogError(ex, "Payroll Vault: opening keys at sign-in failed for {User} in {Organization}",
                    userId, org);
            }
        }
    }

    // ---- Surviving a restart (see VaultKeyStore / VaultSessionKey) ----

    public string? SessionCarrierFor(string sessionId) => store.SecretFor(sessionId);

    // The browser's secret came back on /auth/refresh. If a restart emptied
    // this session's keys, bring back the sealed ones — but only those the
    // person may still hold NOW: the vault still on, their key pair still the
    // one sealed for, and (for the company key) their access and admin seat
    // still there. Anything else is deleted, never restored. Never throws.
    public async Task SessionResumedAsync(string sessionId, string carrier)
    {
        if (sessionKeys is null || store.SecretFor(sessionId) is not null) return;
        try
        {
            var rows = await sessionKeys.GetForSessionAsync(sessionId);
            if (rows.Count == 0) return;

            var allowed = new List<VaultSessionKey>();
            var publicKeys = new Dictionary<(string Org, string User), string>();
            foreach (var row in rows)
            {
                if (await MayStillHoldAsync(row) is { } publicKey)
                {
                    allowed.Add(row);
                    publicKeys[(row.OrganizationId, row.UserId)] = publicKey;
                }
                else
                {
                    await sessionKeys.DeleteAsync(row.OrganizationId, row.UserId, row.SessionId, row.Personal);
                }
            }
            // Their own key must still be the one their key pair says: a pair
            // reset since (a new password) leaves the old private key worthless.
            store.Restore(sessionId, carrier, allowed, (slot, key) =>
                !slot.IsPersonal
                || (publicKeys.TryGetValue((slot.OrganizationId, slot.UserId), out var expected)
                    && CryptographicOperations.FixedTimeEquals(VaultCrypto.PublicKeyOf(key), FromB64(expected))));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Payroll Vault: couldn't bring back a session's keys after a restart.");
        }
    }

    // Their current public key when they may still hold this key; null otherwise.
    private async Task<string?> MayStillHoldAsync(VaultSessionKey row)
    {
        var (enabled, turningOff) = await migration.GetStateAsync(row.OrganizationId);
        if (!enabled) return null;
        if (status is not null && await status.IsDeactivatedAsync(row.OrganizationId)) return null;
        var userKey = await repo.GetUserKeyInOrgAsync(row.OrganizationId, row.UserId);
        if (userKey is null) return null;
        if (row.Personal) return userKey.PublicKey;

        // The company key: still given to them, still an admin or owner, and
        // not lent out to a turn-off.
        if (turningOff || userKey.WrappedCompanyKey is null) return null;
        var role = (await directory.GetMembershipAsync(row.OrganizationId, row.UserId))?.Role;
        return Common.OrgRoles.IsAdministrative(role) ? userKey.PublicKey : null;
    }

    // Signing out wipes the session's keys at once, rather than leaving them
    // for the idle timer.
    public Task SessionActiveAsync(string sessionId)
    {
        store.TouchSession(sessionId);
        return Task.CompletedTask;
    }

    // Every company's keys for that session — the sign-in opened them all.
    public Task SignedOutAsync(string userId, string organizationId, string? sessionId)
    {
        store.RemoveSession(userId, sessionId);
        return Task.CompletedTask;
    }

    // The same key pairs, locked with the new password — in every company the
    // person has one. One that the old password doesn't open (already reset
    // elsewhere) is left for their next sign-in to replace.
    public async Task PasswordChangedAsync(string userId, string oldPassword, string newPassword)
    {
        try
        {
            foreach (var row in await repo.GetUserKeysOfUserAsync(userId))
            {
                var privateKey = OpenPrivateKey(row, oldPassword);
                if (privateKey is null) continue;
                try
                {
                    Relock(row, privateKey, newPassword, DateTime.UtcNow);
                    await repo.UpdateUserKeyAsync(row);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(privateKey);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Payroll Vault: re-locking keys after a password change failed for {User}", userId);
        }
    }
}
