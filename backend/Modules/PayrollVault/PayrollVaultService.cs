using System.Security.Cryptography;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.PayrollVault.Dtos;
using AltomateHR.Api.Modules.PayrollVault.Entities;
using Microsoft.Extensions.Options;
using static AltomateHR.Api.Modules.PayrollVault.VaultUserKeys;

namespace AltomateHR.Api.Modules.PayrollVault;

// Server config: is the vault offered at all? Off in production until the
// payroll figures themselves are encrypted (Step 3) — turning it on before
// then would say "encrypted" about data that isn't.
public sealed class PayrollVaultOptions
{
    public const string Section = "PayrollVault";
    public bool Available { get; set; }
}

public sealed class PayrollVaultService(
    IVaultRepository repo,
    IVaultKeyStore store,
    IPayrollSettingsService settings,
    IAuthService auth,
    IOrganizationService organizations,
    ICurrentUser currentUser,
    IAuditService audit,
    IOptions<PayrollVaultOptions> options,
    IVaultJobRunner jobs,
    IVaultMigrationRepository migration,
    VaultSessionOpener opener,
    Employees.IDirectoryService directory) : IPayrollVaultService
{
    private bool IsOwner => string.Equals(currentUser.Role, OrgRoles.Owner, StringComparison.OrdinalIgnoreCase);

    // ─── Status ─────────────────────────────────────────────────────────

    public async Task<VaultStatusDto> GetStatusAsync()
    {
        var effective = await settings.GetEffectiveAsync();
        var enabled = effective.PayrollVaultEnabled;
        var turningOff = enabled && effective.PayrollVaultTurningOff;
        var mine = currentUser.UserId is { } userId ? await repo.GetUserKeyAsync(userId) : null;

        var status = new VaultStatusDto
        {
            Available = options.Value.Available,
            Enabled = enabled,
            IsOwner = IsOwner,
            Support = currentUser.IsSupport,
            TurnOnBlockedReason = enabled ? null : (await TurnOnBlockedAsync())?.Reason,
            MyAccess = AccessOf(mine),
            Unlocked = enabled && !turningOff && HasUnlockedKey(),
            TurningOff = turningOff,
        };

        // Counted only while there is a job to report on: the status is read
        // on every payroll page, and the count touches every protected row.
        if (enabled && currentUser.OrganizationId is { } org)
        {
            status.JobRunning = jobs.IsRunning(org);
            if (status.JobRunning || turningOff)
                status.RowsLeft = await migration.CountAsync(org, sealedRows: turningOff);
        }

        if (enabled && IsOwner)
        {
            var keys = (await repo.ListUserKeysAsync()).ToDictionary(k => k.UserId, StringComparer.Ordinal);
            var admins = await organizations.ListAdminsAsync();
            status.People = admins
                .Select(a =>
                {
                    keys.TryGetValue(a.UserId, out var key);
                    return new VaultPersonDto
                    {
                        UserId = a.UserId,
                        Name = a.Name,
                        Email = a.Email,
                        Role = a.Role,
                        Access = AccessOf(key),
                        AccessGrantedAt = key?.WrappedCompanyKey is null ? null : key.AccessGrantedAt,
                        IsYou = string.Equals(a.UserId, currentUser.UserId, StringComparison.Ordinal),
                    };
                })
                .ToList();

            // Still holding a copy but no longer an admin or owner (demoted, or
            // gone): listed so an owner can remove it now, rather than waiting
            // for that person's next sign-in to drop it.
            var adminIds = admins.Select(a => a.UserId).ToHashSet(StringComparer.Ordinal);
            foreach (var former in keys.Values.Where(k => k.WrappedCompanyKey is not null && !adminIds.Contains(k.UserId)))
            {
                var user = await directory.GetUserAsync(former.UserId);
                status.People.Add(new VaultPersonDto
                {
                    UserId = former.UserId,
                    Name = user?.Name ?? "",
                    Email = user?.Email ?? "",
                    Role = "No longer an admin",
                    Access = VaultAccess.GRANTED,
                    AccessGrantedAt = former.AccessGrantedAt,
                });
            }
        }

        return status;
    }

    // Why the caller can't turn it on, if they can't. Only ABPay is something
    // the company can fix (Conflict); the rest aren't theirs to do.
    private async Task<(string Reason, VaultRefusal Kind)?> TurnOnBlockedAsync()
    {
        if (!options.Value.Available) return ("The Payroll Vault isn't available yet.", VaultRefusal.Forbidden);
        if (currentUser.IsSupport) return ("Support can't turn on a company's Payroll Vault.", VaultRefusal.Forbidden);
        if (!IsOwner) return ("Only an owner can turn on the Payroll Vault.", VaultRefusal.Forbidden);
        if ((await settings.GetAsync()).AbPayEnabled)
        {
            return ("This company posts pay from ABPay, which can't work with the vault yet. "
                    + "Deactivate its ABPay API key first.", VaultRefusal.Conflict);
        }
        return null;
    }

    private static VaultAccess AccessOf(VaultUserKey? key) =>
        key is null ? VaultAccess.NONE
        : key.WrappedCompanyKey is null ? VaultAccess.WAITING
        : VaultAccess.GRANTED;

    // ─── Turning it on ──────────────────────────────────────────────────

    // One turn-on per company at a time. Two at once (two owners, two tabs, a
    // retried request) would each make a company key; the second replaces the
    // first's keys while the first's encrypt job seals everything with a key
    // nobody holds any more. A single API process, so a lock here is enough;
    // the encrypt job also checks its key against the company's before
    // sealing anything (VaultJobRunner).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> TurnOnLocks =
        new(StringComparer.Ordinal);

    public async Task<VaultOutcome<VaultTurnOnResultDto>> TurnOnAsync(string password)
    {
        var gate = TurnOnLocks.GetOrAdd(currentUser.OrganizationId ?? "", _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0))
            return VaultOutcome<VaultTurnOnResultDto>.Refuse(VaultRefusal.Conflict, "The Payroll Vault is already being turned on.");
        try
        {
            return await TurnOnOnceAsync(password);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<VaultOutcome<VaultTurnOnResultDto>> TurnOnOnceAsync(string password)
    {
        if ((await settings.GetEffectiveAsync()).PayrollVaultEnabled)
            return VaultOutcome<VaultTurnOnResultDto>.Refuse(VaultRefusal.Conflict, "The Payroll Vault is already on.");
        if (await TurnOnBlockedAsync() is { } blocked)
            return VaultOutcome<VaultTurnOnResultDto>.Refuse(blocked.Kind, blocked.Reason);
        if (await WrongPasswordAsync(password) is { } wrong)
            return VaultOutcome<VaultTurnOnResultDto>.Refuse(VaultRefusal.BadRequest, wrong);

        var (org, userId) = Caller();
        var now = DateTime.UtcNow;
        var companyKey = VaultCrypto.NewKey();
        var recoveryCode = VaultCrypto.NewRecoveryCode();
        var recoveryKey = VaultCrypto.RecoveryKeyFrom(recoveryCode)!;

        try
        {
            var ownerKey = NewUserKey(org, userId, password, now);
            Grant(ownerKey, companyKey, grantedById: userId, now);

            var company = new VaultCompanyKey
            {
                OrganizationId = org,
                KeyCheck = B64(VaultCrypto.Seal(companyKey, VaultContexts.KeyCheckValue, VaultContexts.KeyCheck(org))),
                RecoveryWrappedKey = B64(VaultCrypto.Seal(recoveryKey, companyKey, VaultContexts.Recovery(org))),
                CreatedById = userId,
                CreatedAt = now,
                UpdatedAt = now,
            };

            // Keys first, then the switch: if the switch fails, the vault is
            // simply still off, and the next turn-on replaces these keys.
            await repo.ReplaceAllAsync(company, ownerKey);
            await settings.EnablePayrollVaultAsync();
            store.Put(Slot(), companyKey);
            jobs.Start(org, VaultJobKind.Seal, companyKey);   // the company's existing rows

            await audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollVaultEnable,
                "Turned on the Payroll Vault (payslip passwords on with it)",
                TargetType: "PayrollVault",
                TargetId: company.Id));

            return VaultOutcome<VaultTurnOnResultDto>.Ok(new VaultTurnOnResultDto
            {
                RecoveryCode = recoveryCode,
                Status = await GetStatusAsync(),
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(companyKey);
            CryptographicOperations.ZeroMemory(recoveryKey);
        }
    }

    // ─── Unlocking ──────────────────────────────────────────────────────

    public async Task<VaultOutcome<VaultStatusDto>> UnlockAsync(string password)
    {
        if (!(await settings.GetEffectiveAsync()).PayrollVaultEnabled)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict, "The Payroll Vault isn't on.");
        if (currentUser.IsSupport)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Forbidden, "Support can't unlock a company's payroll.");
        if (await WrongPasswordAsync(password) is { } wrong)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.BadRequest, wrong);

        var (org, userId) = Caller();
        var opened = await opener.OpenAsync(org, userId, currentUser.SessionId, password);
        if (opened == VaultOpenResult.Broken)
        {
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict,
                "Your copy of the payroll key doesn't open. Ask an owner to restore your access.");
        }

        if (opened == VaultOpenResult.Unlocked)
        {
            await audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollVaultUnlock, "Unlocked the Payroll Vault",
                TargetType: "PayrollVault", TargetId: userId));
        }

        return VaultOutcome<VaultStatusDto>.Ok(await GetStatusAsync());
    }

    // An employee opening their OWN payslips: their key, from their password,
    // for this session. Needed after a restart, a long idle or an SSO sign-in;
    // a password sign-in has already done it. Any signed-in person.
    public async Task<VaultOutcome<bool>> UnlockOwnPayslipsAsync(string password)
    {
        if (currentUser.IsSupport)
            return VaultOutcome<bool>.Refuse(VaultRefusal.Forbidden, "Support can't open someone's payslips.");
        if (await WrongPasswordAsync(password) is { } wrong)
            return VaultOutcome<bool>.Refuse(VaultRefusal.BadRequest, wrong);

        var (org, userId) = Caller();
        var opened = await opener.OpenAsync(org, userId, currentUser.SessionId, password);
        return VaultOutcome<bool>.Ok(opened != VaultOpenResult.NotOn);
    }

    // Is this company's vault on, with the caller's own key not open this
    // session? What an employee's Payslips page asks before showing anything.
    public async Task<bool> OwnPayslipsLockedAsync()
    {
        if (!(await settings.GetEffectiveAsync()).PayrollVaultEnabled) return false;
        if (currentUser.UserId is not { } userId || currentUser.OrganizationId is not { } org) return true;
        var personal = store.Get(VaultSlot.Personal(org, userId, currentUser.SessionId));
        if (personal is null) return true;
        CryptographicOperations.ZeroMemory(personal);
        return false;
    }

    // Both keys: an admin's own private key opens their copy of the company
    // key, so leaving it open would leave the vault effectively unlocked.
    public void Lock()
    {
        if (currentUser.UserId is not { } userId || currentUser.OrganizationId is not { } org) return;
        store.Remove(VaultSlot.Company(org, userId, currentUser.SessionId));
        store.Remove(VaultSlot.Personal(org, userId, currentUser.SessionId));
    }

    // ─── Who holds a copy ───────────────────────────────────────────────

    public async Task<VaultOutcome<VaultStatusDto>> GiveAccessAsync(string userId)
    {
        if (await OwnerActionRefusedAsync() is { } refused) return refused;

        var companyKey = CompanyKeyForCaller();
        if (companyKey is null)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict, "Unlock payroll first.");

        try
        {
            var person = (await organizations.ListAdminsAsync())
                .FirstOrDefault(a => string.Equals(a.UserId, userId, StringComparison.Ordinal));
            if (person is null)
            {
                return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.BadRequest,
                    "Only this company's admins and owners can hold the payroll key.");
            }

            var row = await repo.GetUserKeyAsync(userId);
            if (row is null)
            {
                return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict,
                    $"{person.Name} hasn't opened Payroll yet. Ask them to open it and enter their password once, "
                    + "then give them access.");
            }

            Grant(row, companyKey, grantedById: currentUser.UserId!, DateTime.UtcNow);
            await repo.UpdateUserKeyAsync(row);

            await audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollVaultAccessGive,
                $"Gave Payroll Vault access to {person.Name}",
                TargetType: "PayrollVault",
                TargetId: userId));

            return VaultOutcome<VaultStatusDto>.Ok(await GetStatusAsync());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(companyKey);
        }
    }

    public async Task<VaultOutcome<VaultStatusDto>> RemoveAccessAsync(string userId)
    {
        if (await OwnerActionRefusedAsync() is { } refused) return refused;
        if (string.Equals(userId, currentUser.UserId, StringComparison.Ordinal))
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict, "You can't remove your own access.");

        // Only an owner who holds the key, unlocked, takes it from others: so
        // the person removing access always keeps a copy themselves. An owner
        // who can't unlock (a forgotten password, or someone who took the
        // account over by email reset) must not be able to leave nobody
        // holding the key.
        if (!HasUnlockedKey())
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict, "Unlock payroll first.");

        var row = await repo.GetUserKeyAsync(userId);
        if (row?.WrappedCompanyKey is not null)
        {
            row.WrappedCompanyKey = null;
            row.AccessGrantedById = null;
            row.AccessGrantedAt = null;
            row.UpdatedAt = DateTime.UtcNow;
            await repo.UpdateUserKeyAsync(row);

            await audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollVaultAccessRemove, "Removed Payroll Vault access",
                TargetType: "PayrollVault", TargetId: userId));
        }

        store.RemovePerson(currentUser.OrganizationId!, userId);
        return VaultOutcome<VaultStatusDto>.Ok(await GetStatusAsync());
    }

    public async Task<VaultOutcome<VaultStatusDto>> RecoverAsync(string recoveryCode, string password)
    {
        // Allowed while turning off: it may be the only way left to restart
        // the decrypt job after a restart.
        if (await OwnerActionRefusedAsync(allowWhileTurningOff: true) is { } refused) return refused;
        if (await WrongPasswordAsync(password) is { } wrong)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.BadRequest, wrong);

        var recoveryKey = VaultCrypto.RecoveryKeyFrom(recoveryCode);
        if (recoveryKey is null)
        {
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.BadRequest,
                "That isn't a recovery code. Check it against your recovery kit.");
        }

        var (org, userId) = Caller();
        var company = await repo.GetCompanyKeyAsync();
        var companyKey = company is null
            ? null
            : VaultCrypto.Open(recoveryKey, FromB64(company.RecoveryWrappedKey), VaultContexts.Recovery(org));
        CryptographicOperations.ZeroMemory(recoveryKey);

        if (companyKey is null)
        {
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.BadRequest,
                "That recovery code doesn't match this company's vault.");
        }

        try
        {
            var now = DateTime.UtcNow;
            var row = await repo.GetUserKeyAsync(userId);
            var isNew = row is null;
            if (row is null)
            {
                row = NewUserKey(org, userId, password, now);
            }
            else if (OpenPrivateKey(row, password) is { } privateKey)
            {
                CryptographicOperations.ZeroMemory(privateKey);   // their key pair still works; keep it
            }
            else
            {
                ResetKeyPair(row, password, now);
            }

            Grant(row, companyKey, grantedById: userId, now);
            if (isNew) await repo.AddUserKeyAsync(row);
            else await repo.UpdateUserKeyAsync(row);

            store.Put(Slot(), companyKey);
            await ResumeJobAsync(org, companyKey);

            await audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollVaultRecover,
                "Opened the Payroll Vault with the recovery kit and restored own access",
                TargetType: "PayrollVault",
                TargetId: userId));

            return VaultOutcome<VaultStatusDto>.Ok(await GetStatusAsync());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(companyKey);
        }
    }

    // ─── For the gate and for Step 3 ────────────────────────────────────

    // Locked for everyone while it is being turned off: the decrypt job is
    // rewriting the rows, and nothing else should be writing them meanwhile.
    public async Task<bool> IsLockedForCallerAsync()
    {
        var effective = await settings.GetEffectiveAsync();
        return effective.PayrollVaultEnabled && (effective.PayrollVaultTurningOff || !HasUnlockedKey());
    }

    public async Task<bool> IsTurningOffAsync()
    {
        var effective = await settings.GetEffectiveAsync();
        return effective.PayrollVaultEnabled && effective.PayrollVaultTurningOff;
    }

    // ─── Turning it off ─────────────────────────────────────────────────

    public async Task<VaultOutcome<VaultStatusDto>> TurnOffAsync(string password)
    {
        if (await OwnerActionRefusedAsync() is { } refused) return refused;
        if (await WrongPasswordAsync(password) is { } wrong)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.BadRequest, wrong);

        // The figures can only be decrypted with the key, so the owner turning
        // it off must have it open.
        var companyKey = CompanyKeyForCaller();
        if (companyKey is null)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict, "Unlock payroll first.");

        try
        {
            var (org, _) = Caller();
            await settings.StartTurningOffPayrollVaultAsync();
            jobs.Start(org, VaultJobKind.Unseal, companyKey);

            await audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollVaultTurnOff,
                "Started turning off the Payroll Vault (decrypting every figure)",
                TargetType: "PayrollVault",
                TargetId: org));

            return VaultOutcome<VaultStatusDto>.Ok(await GetStatusAsync());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(companyKey);
        }
    }

    // A job stopped part-way (a restart drops its key) starts again with the
    // key of whoever unlocks next.
    private async Task ResumeJobAsync(string org, byte[] companyKey) =>
        await opener.ResumeJobsAsync(org, (await settings.GetEffectiveAsync()).PayrollVaultTurningOff, companyKey);

    public byte[]? CompanyKeyForCaller() =>
        currentUser.UserId is null || currentUser.OrganizationId is null ? null : store.Get(Slot());

    private bool HasUnlockedKey()
    {
        var key = CompanyKeyForCaller();
        if (key is null) return false;
        CryptographicOperations.ZeroMemory(key);
        return true;
    }

    // ─── Helpers ────────────────────────────────────────────────────────

    private (string Org, string UserId) Caller() => (
        currentUser.OrganizationId ?? throw new InvalidOperationException("No organization on the request."),
        currentUser.UserId ?? throw new InvalidOperationException("No user on the request."));

    // One session's slot. A token without a session id (minted before
    // sign-in sessions existed) shares one slot per person per company.
    private VaultSlot Slot() =>
        VaultSlot.Company(currentUser.OrganizationId!, currentUser.UserId!, currentUser.SessionId);

    private async Task<VaultOutcome<VaultStatusDto>?> OwnerActionRefusedAsync(bool allowWhileTurningOff = false)
    {
        var effective = await settings.GetEffectiveAsync();
        if (!effective.PayrollVaultEnabled)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict, "The Payroll Vault isn't on.");
        if (effective.PayrollVaultTurningOff && !allowWhileTurningOff)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Conflict, "The Payroll Vault is being turned off.");
        if (currentUser.IsSupport)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Forbidden, "Support can't change who holds the payroll key.");
        if (!IsOwner)
            return VaultOutcome<VaultStatusDto>.Refuse(VaultRefusal.Forbidden, "Only an owner can do this.");
        return null;
    }

    // Null when the password is the caller's own login password; otherwise
    // what to tell them. Goes through the sign-in check, so the same lockout
    // applies (LoginBlockedException) — the unlock box is not a way around it.
    private async Task<string?> WrongPasswordAsync(string password)
    {
        if (string.IsNullOrEmpty(password) || currentUser.Email is null || currentUser.UserId is null)
            return "Enter your password.";

        var user = await auth.VerifyPasswordAsync(currentUser.Email, password, currentUser.IpAddress);
        if (user is not null && string.Equals(user.Id, currentUser.UserId, StringComparison.Ordinal)) return null;

        return currentUser.IsSso
            ? "That's not your AltomateHR password. If you sign in through Altomate, set one with "
              + "\"Forgot password\" on the sign-in page first."
            : "That's not your password.";
    }

    private async Task<bool> IsThisCompanysKeyAsync(string org, byte[] companyKey)
    {
        var company = await repo.GetCompanyKeyAsync();
        if (company is null) return false;
        var check = VaultCrypto.Open(companyKey, FromB64(company.KeyCheck), VaultContexts.KeyCheck(org));
        return check is not null && CryptographicOperations.FixedTimeEquals(check, VaultContexts.KeyCheckValue);
    }

}
