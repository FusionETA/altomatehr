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
    ILogger<VaultSessionOpener> logger) : IPasswordSignInHook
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

    public async Task SignedInAsync(string userId, string organizationId, string? sessionId, string password)
    {
        try
        {
            await OpenAsync(organizationId, userId, sessionId, password);
        }
        catch (Exception ex)
        {
            // The sign-in stands; they can still unlock from the Payroll page.
            logger.LogError(ex, "Payroll Vault: opening keys at sign-in failed for {User} in {Organization}",
                userId, organizationId);
        }
    }

    // Signing out wipes the session's keys at once, rather than leaving them
    // for the idle timer.
    public Task SignedOutAsync(string userId, string organizationId, string? sessionId)
    {
        store.Remove(VaultSlot.Company(organizationId, userId, sessionId));
        store.Remove(VaultSlot.Personal(organizationId, userId, sessionId));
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
