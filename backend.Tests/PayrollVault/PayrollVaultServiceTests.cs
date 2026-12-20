using AltomateHR.Api.Common;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.ApiKeys.Entities;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Auth.Dtos;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Organizations.Dtos;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.PayrollVault;
using AltomateHR.Api.Modules.PayrollVault.Dtos;
using AltomateHR.Api.Tests.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Tests.PayrollVault;

// Turning the vault on, unlocking it, and who holds the company key — the
// service against a real EF context (tenant filter included), real crypto and
// a real key store. Only sign-in and the admin list are stubbed.
public class PayrollVaultServiceTests : IDisposable
{
    private const string Org = "org-1";

    private readonly VaultCaller _caller = new();
    private readonly AppDbContext _db;
    private readonly FakeAuditService _audit = new();
    private readonly Passwords _passwords = new();
    private readonly Admins _admins = new();
    private readonly ManualClock _clock = new();
    private readonly VaultKeyStore _store;
    private readonly RecordingJobs _jobs = new();
    private readonly Roles _roles = new();
    private bool _available = true;

    public PayrollVaultServiceTests()
    {
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"vault-{Guid.NewGuid()}").Options,
            _caller);
        _store = new VaultKeyStore(_clock);

        _passwords.Set("owner-1", "owner@acme.com", "Owner-pass-1");
        _passwords.Set("admin-1", "admin@acme.com", "Admin-pass-1");
        _admins.Add("owner-1", "Olivia Owner", "owner@acme.com", "Owner");
        _admins.Add("admin-1", "Adam Admin", "admin@acme.com", "Admin");
        As("owner-1");
    }

    public void Dispose() => _db.Dispose();

    private PayrollSettingsService Settings() =>
        new(new PayrollSettingsRepository(_db), _audit, apiKeys: new ApiKeyService(new ApiKeyRepository(_db)));

    private PayrollVaultService Vault() => new(
        new VaultRepository(_db), _store, Settings(), _passwords, _admins, _caller, _audit,
        Options.Create(new PayrollVaultOptions { Available = _available }),
        _jobs, new VaultMigrationRepository(_db), Opener(), _roles, _turnOnLocks);

    // Shared by every Vault() in a test, as the singleton is in the app.
    private readonly VaultTurnOnLocks _turnOnLocks = new();

    private VaultSessionOpener Opener() => new(
        new VaultRepository(_db), new VaultMigrationRepository(_db), _store, _jobs, _audit, _roles,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<VaultSessionOpener>.Instance);

    private void As(string userId, string session = "s-1", bool support = false)
    {
        var (email, role) = userId switch
        {
            "owner-1" => ("owner@acme.com", "Owner"),
            "owner-2" => ("owner2@acme.com", "Owner"),
            _ => ($"{userId.Replace("-1", "")}@acme.com", "Admin"),
        };
        _caller.UserId = userId;
        _caller.Email = email;
        _caller.Role = role;
        _caller.SessionId = session;
        _caller.IsSupport = support;
    }

    private async Task<string> TurnOnAsOwner()
    {
        As("owner-1");
        var result = await Vault().TurnOnAsync("Owner-pass-1");
        Assert.Null(result.Error);
        return result.Value!.RecoveryCode;
    }

    // ─── Off: nothing changes ───────────────────────────────────────────

    [Fact]
    public async Task WithTheVaultOff_PayrollIsNeverLocked()
    {
        Assert.False(await Vault().IsLockedForCallerAsync());

        _caller.UserId = null;   // a machine caller too
        Assert.False(await Vault().IsLockedForCallerAsync());
    }

    [Fact]
    public async Task WhereTheServerDoesntOfferIt_NobodyCanTurnItOn()
    {
        _available = false;

        var status = await Vault().GetStatusAsync();
        Assert.False(status.Available);
        Assert.Equal("The Payroll Vault isn't available yet.", status.TurnOnBlockedReason);

        var result = await Vault().TurnOnAsync("Owner-pass-1");
        Assert.Equal(VaultRefusal.Forbidden, result.Refusal);
        Assert.False((await Settings().GetEffectiveAsync()).PayrollVaultEnabled);
    }

    // ─── Turning it on ──────────────────────────────────────────────────

    [Fact]
    public async Task OnlyAnOwner_WithTheirOwnPassword_CanTurnItOn()
    {
        As("admin-1");
        Assert.Equal(VaultRefusal.Forbidden, (await Vault().TurnOnAsync("Admin-pass-1")).Refusal);

        As("owner-1", support: true);
        Assert.Equal(VaultRefusal.Forbidden, (await Vault().TurnOnAsync("Owner-pass-1")).Refusal);

        As("owner-1");
        var wrong = await Vault().TurnOnAsync("not-it");
        Assert.Equal(VaultRefusal.BadRequest, wrong.Refusal);
        Assert.Equal("That's not your password.", wrong.Error);

        Assert.False((await Settings().GetEffectiveAsync()).PayrollVaultEnabled);
        Assert.Empty(await _db.VaultCompanyKeys.ToListAsync());
    }

    [Fact]
    public async Task ACompanyOnAbPay_CantTurnItOnYet()
    {
        _db.ApiKeys.Add(new ApiKey { Name = "ABPay importer", TokenHash = "h", TokenPrefix = "wp_live_x" });
        await _db.SaveChangesAsync();

        var result = await Vault().TurnOnAsync("Owner-pass-1");

        Assert.Equal(VaultRefusal.Conflict, result.Refusal);
        Assert.Contains("ABPay", result.Error);
    }

    [Fact]
    public async Task TurningItOn_LocksPayslipsToo_UnlocksForTheOwner_AndGivesARecoveryCode()
    {
        var code = await TurnOnAsOwner();

        Assert.NotNull(VaultCrypto.RecoveryKeyFrom(code));
        var settings = await Settings().GetEffectiveAsync();
        Assert.True(settings.PayrollVaultEnabled);
        Assert.True(settings.LockPayslips);

        Assert.False(await Vault().IsLockedForCallerAsync());   // this session
        As("owner-1", session: "s-2");
        Assert.True(await Vault().IsLockedForCallerAsync());    // another device

        Assert.Contains(_audit.Written, e => e.Action == AuditActions.PayrollVaultEnable);
        Assert.Equal(VaultRefusal.Conflict, (await Vault().TurnOnAsync("Owner-pass-1")).Refusal);
    }

    // The code is shown once: nothing in the database is the code or opens
    // without it.
    [Fact]
    public async Task TheRecoveryCodeIsNotStored()
    {
        var code = await TurnOnAsOwner();
        var company = await _db.VaultCompanyKeys.SingleAsync();

        Assert.DoesNotContain(code.Replace("-", ""), company.RecoveryWrappedKey);
        Assert.DoesNotContain(code.Replace("-", ""), company.KeyCheck);
    }

    [Fact]
    public async Task WhileTheVaultIsOn_PayslipPasswordsCantBeTurnedOff()
    {
        await TurnOnAsOwner();

        var result = await Settings().SavePayslipPasswordAsync(new SavePayslipPasswordDto { LockPayslips = false });

        Assert.NotNull(result.Error);
        Assert.True((await Settings().GetEffectiveAsync()).LockPayslips);
    }

    // ─── An admin: set up, wait for an owner, unlock ────────────────────

    [Fact]
    public async Task ANewAdmin_WaitsForAnOwner_ThenUnlocksWithTheirPassword()
    {
        await TurnOnAsOwner();

        As("admin-1");
        Assert.True(await Vault().IsLockedForCallerAsync());
        Assert.Equal(VaultAccess.NONE, (await Vault().GetStatusAsync()).MyAccess);

        var first = await Vault().UnlockAsync("Admin-pass-1");
        Assert.Equal(VaultAccess.WAITING, first.Value!.MyAccess);
        Assert.False(first.Value.Unlocked);
        Assert.True(await Vault().IsLockedForCallerAsync());

        As("owner-1");
        var owners = await Vault().GiveAccessAsync("admin-1");
        Assert.Null(owners.Error);
        Assert.Equal(VaultAccess.GRANTED, owners.Value!.People.Single(p => p.UserId == "admin-1").Access);

        As("admin-1");
        var unlocked = await Vault().UnlockAsync("Admin-pass-1");
        Assert.True(unlocked.Value!.Unlocked);
        Assert.False(await Vault().IsLockedForCallerAsync());

        // The same company key the owner holds.
        var adminKey = Vault().CompanyKeyForCaller();
        As("owner-1");
        Assert.Equal(Vault().CompanyKeyForCaller(), adminKey);
    }

    [Fact]
    public async Task GivingAccess_IsAnUnlockedOwnersJob()
    {
        await TurnOnAsOwner();
        As("admin-1");
        await Vault().UnlockAsync("Admin-pass-1");

        // Not an owner.
        Assert.Equal(VaultRefusal.Forbidden, (await Vault().GiveAccessAsync("admin-1")).Refusal);

        // An owner, but locked on this device.
        As("owner-1", session: "s-2");
        Assert.Equal(VaultRefusal.Conflict, (await Vault().GiveAccessAsync("admin-1")).Refusal);

        // Someone who isn't one of the company's admins.
        As("owner-1");
        Assert.Equal(VaultRefusal.BadRequest, (await Vault().GiveAccessAsync("employee-9")).Refusal);
    }

    [Fact]
    public async Task GivingAccess_ToAnAdminWhoHasntOpenedPayroll_SaysWhatToDo()
    {
        await TurnOnAsOwner();

        var result = await Vault().GiveAccessAsync("admin-1");

        Assert.Equal(VaultRefusal.Conflict, result.Refusal);
        Assert.Contains("Adam Admin hasn't opened Payroll yet", result.Error);
    }

    // ─── Forgot password ────────────────────────────────────────────────

    // An email reset gets you back into the app, not into the vault: the old
    // copy can't be opened with the new password, and only an owner restores it.
    [Fact]
    public async Task AfterAPasswordReset_AnAdminWaitsForAnOwnerToRestoreAccess()
    {
        await TurnOnAsOwner();
        As("admin-1");
        await Vault().UnlockAsync("Admin-pass-1");
        As("owner-1");
        await Vault().GiveAccessAsync("admin-1");

        _passwords.Set("admin-1", "admin@acme.com", "Reset-pass-2");
        As("admin-1", session: "s-9");
        var afterReset = await Vault().UnlockAsync("Reset-pass-2");

        Assert.Equal(VaultAccess.WAITING, afterReset.Value!.MyAccess);
        Assert.True(await Vault().IsLockedForCallerAsync());
        Assert.Contains(_audit.Written, e => e.Action == AuditActions.PayrollVaultAccessReset);

        As("owner-1");
        await Vault().GiveAccessAsync("admin-1");
        As("admin-1", session: "s-9");
        Assert.True((await Vault().UnlockAsync("Reset-pass-2")).Value!.Unlocked);
    }

    [Fact]
    public async Task AnOwnerWhoForgot_UsesTheRecoveryKit()
    {
        var code = await TurnOnAsOwner();
        _passwords.Set("owner-1", "owner@acme.com", "New-owner-pass");
        As("owner-1", session: "s-5");

        // Their old copy doesn't open with the new password.
        Assert.Equal(VaultAccess.WAITING, (await Vault().UnlockAsync("New-owner-pass")).Value!.MyAccess);

        var wrongCode = await Vault().RecoverAsync(VaultCrypto.NewRecoveryCode(), "New-owner-pass");
        Assert.Equal(VaultRefusal.BadRequest, wrongCode.Refusal);
        Assert.Equal(VaultRefusal.BadRequest, (await Vault().RecoverAsync("not a code", "New-owner-pass")).Refusal);

        var recovered = await Vault().RecoverAsync(code.ToLowerInvariant(), "New-owner-pass");
        Assert.True(recovered.Value!.Unlocked);
        Assert.Equal(VaultAccess.GRANTED, recovered.Value.MyAccess);

        // And from now on their new password unlocks it.
        As("owner-1", session: "s-6");
        Assert.True((await Vault().UnlockAsync("New-owner-pass")).Value!.Unlocked);
    }

    [Fact]
    public async Task TheRecoveryKit_IsForOwnersOnly()
    {
        var code = await TurnOnAsOwner();
        As("admin-1");

        Assert.Equal(VaultRefusal.Forbidden, (await Vault().RecoverAsync(code, "Admin-pass-1")).Refusal);
    }

    // ─── Removing access ────────────────────────────────────────────────

    [Fact]
    public async Task RemovingAccess_LocksTheirOpenSessionsAtOnce()
    {
        await TurnOnAsOwner();
        As("admin-1");
        await Vault().UnlockAsync("Admin-pass-1");
        As("owner-1");
        await Vault().GiveAccessAsync("admin-1");
        As("admin-1");
        await Vault().UnlockAsync("Admin-pass-1");
        Assert.False(await Vault().IsLockedForCallerAsync());

        As("owner-1");
        Assert.Equal(VaultRefusal.Conflict, (await Vault().RemoveAccessAsync("owner-1")).Refusal);   // not yourself
        await Vault().RemoveAccessAsync("admin-1");

        As("admin-1");
        Assert.True(await Vault().IsLockedForCallerAsync());
        Assert.Equal(VaultAccess.WAITING, (await Vault().UnlockAsync("Admin-pass-1")).Value!.MyAccess);
    }

    [Fact]
    public async Task Locking_EndsOnlyThisSession()
    {
        await TurnOnAsOwner();
        As("owner-1", session: "s-2");
        await Vault().UnlockAsync("Owner-pass-1");

        As("owner-1");
        Vault().Lock();
        Assert.True(await Vault().IsLockedForCallerAsync());

        As("owner-1", session: "s-2");
        Assert.False(await Vault().IsLockedForCallerAsync());
    }

    // ─── Support ────────────────────────────────────────────────────────

    [Fact]
    public async Task SupportCantUnlockACompanysPayroll()
    {
        await TurnOnAsOwner();
        As("owner-1", session: "support", support: true);

        Assert.Equal(VaultRefusal.Forbidden, (await Vault().UnlockAsync("Owner-pass-1")).Refusal);
        Assert.True(await Vault().IsLockedForCallerAsync());

        // …and the screen is told, so it shows "support can't open it", not
        // a password box that would refuse.
        Assert.True((await Vault().GetStatusAsync()).Support);
        As("owner-1");
        Assert.False((await Vault().GetStatusAsync()).Support);
    }

    // ─── Only owners see who holds a copy ───────────────────────────────

    [Fact]
    public async Task OnlyOwnersSeeTheAccessList()
    {
        await TurnOnAsOwner();
        var people = (await Vault().GetStatusAsync()).People;
        Assert.Equal(2, people.Count);
        Assert.True(people.Single(p => p.UserId == "owner-1").IsYou);
        Assert.False(people.Single(p => p.UserId == "admin-1").IsYou);

        As("admin-1");
        Assert.Empty((await Vault().GetStatusAsync()).People);
    }

    // ─── The key store's timers ─────────────────────────────────────────

    [Fact]
    public async Task AnUnlockedKey_EndsWhenIdle_AndAfterTwelveHoursWhatever()
    {
        await TurnOnAsOwner();

        _clock.Advance(TimeSpan.FromMinutes(29));
        Assert.False(await Vault().IsLockedForCallerAsync());   // used: the idle timer restarts
        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.True(await Vault().IsLockedForCallerAsync());    // idle too long

        await Vault().UnlockAsync("Owner-pass-1");
        for (var i = 0; i < 25; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(29));
            if (i < 24) Assert.False(await Vault().IsLockedForCallerAsync());
        }
        Assert.True(await Vault().IsLockedForCallerAsync());    // past 12 hours
    }

    // ─── The encrypt job, and turning off ───────────────────────────────

    [Fact]
    public async Task TurningItOn_StartsTheJobThatSealsTheExistingRows()
    {
        await TurnOnAsOwner();

        var job = Assert.Single(_jobs.Started);
        Assert.Equal((Org, VaultJobKind.Seal), (job.Org, job.Kind));
        As("owner-1");
        Assert.Equal(job.Key, Vault().CompanyKeyForCaller());   // with the company's own key
    }

    [Fact]
    public async Task TurningItOff_IsAnUnlockedOwnersJob_WithTheirPassword()
    {
        await TurnOnAsOwner();

        As("admin-1");
        Assert.Equal(VaultRefusal.Forbidden, (await Vault().TurnOffAsync("Admin-pass-1")).Refusal);

        As("owner-1", session: "elsewhere");   // not unlocked on this device
        Assert.Equal(VaultRefusal.Conflict, (await Vault().TurnOffAsync("Owner-pass-1")).Refusal);

        As("owner-1");
        Assert.Equal(VaultRefusal.BadRequest, (await Vault().TurnOffAsync("nope")).Refusal);
        Assert.False((await Settings().GetEffectiveAsync()).PayrollVaultTurningOff);
    }

    [Fact]
    public async Task TurningItOff_LocksPayrollForEveryone_AndStartsTheDecryptJob()
    {
        await TurnOnAsOwner();
        _jobs.Started.Clear();

        var status = (await Vault().TurnOffAsync("Owner-pass-1")).Value!;

        Assert.True(status.TurningOff);
        Assert.False(status.Unlocked);
        Assert.True(await Vault().IsLockedForCallerAsync());   // even the owner who did it
        Assert.Equal(VaultJobKind.Unseal, Assert.Single(_jobs.Started).Kind);
        Assert.Contains(_audit.Written, e => e.Action == AuditActions.PayrollVaultTurnOff);

        // Nobody changes who holds the key meanwhile.
        Assert.Equal(VaultRefusal.Conflict, (await Vault().GiveAccessAsync("admin-1")).Refusal);
    }

    // A restart drops the job's key; the next unlock starts it again.
    [Fact]
    public async Task AJobLeftPartWay_StartsAgainOnTheNextUnlock()
    {
        _db.Payslips.Add(new AltomateHR.Api.Modules.Payroll.Entities.Payslip
        {
            Id = "p-1", OrganizationId = Org, PayrollRunId = "r", EmployeeProfileId = "e", GrossPay = 100m,
        });
        await _db.SaveChangesAsync();
        await TurnOnAsOwner();
        _jobs.Started.Clear();

        As("owner-1", session: "after-restart");
        await Vault().UnlockAsync("Owner-pass-1");

        Assert.Equal(VaultJobKind.Seal, Assert.Single(_jobs.Started).Kind);
    }

    // ─── From the security review ───────────────────────────────────────

    // Two turn-ons at once must not make two company keys.
    [Fact]
    public async Task TwoTurnOnsAtOnce_MakeOneCompanyKey()
    {
        As("owner-1");
        var results = await Task.WhenAll(Vault().TurnOnAsync("Owner-pass-1"), Vault().TurnOnAsync("Owner-pass-1"));

        Assert.Single(results, r => r.Refusal is null);
        Assert.Single(results, r => r.Refusal == VaultRefusal.Conflict);
        Assert.Single(await _db.VaultCompanyKeys.IgnoreQueryFilters().ToListAsync());
    }

    // An owner who can't unlock — a forgotten password, or someone who took
    // the account over by email reset — can't take the key from everyone.
    [Fact]
    public async Task RemovingAccess_NeedsTheOwnerToHoldTheKeyUnlocked()
    {
        await TurnOnAsOwner();
        As("admin-1");
        await Vault().UnlockAsync("Admin-pass-1");
        As("owner-1");
        await Vault().GiveAccessAsync("admin-1");

        As("owner-1", session: "locked-device");
        Assert.Equal(VaultRefusal.Conflict, (await Vault().RemoveAccessAsync("admin-1")).Refusal);
        Assert.Equal(VaultAccess.GRANTED, (await _db.VaultUserKeys.SingleAsync(k => k.UserId == "admin-1")).WrappedCompanyKey is null
            ? VaultAccess.WAITING : VaultAccess.GRANTED);
    }

    // Someone demoted after being given the key loses it at their next
    // sign-in — it is never opened again — and the owner sees them meanwhile.
    [Fact]
    public async Task ADemotedAdmin_LosesTheKey_AndShowsInTheOwnersList()
    {
        await TurnOnAsOwner();
        As("admin-1");
        await Vault().UnlockAsync("Admin-pass-1");
        As("owner-1");
        await Vault().GiveAccessAsync("admin-1");

        _roles.Set("admin-1", "Employee");
        _admins.Remove("admin-1");

        As("owner-1");
        var listed = (await Vault().GetStatusAsync()).People.Single(p => p.UserId == "admin-1");
        Assert.Equal("No longer an admin", listed.Role);
        Assert.Equal(VaultAccess.GRANTED, listed.Access);

        As("admin-1", session: "next-sign-in");
        var opened = await Opener().OpenAsync(Org, "admin-1", "next-sign-in", "Admin-pass-1");
        Assert.Equal(VaultOpenResult.Waiting, opened);
        Assert.Null((await _db.VaultUserKeys.SingleAsync(k => k.UserId == "admin-1")).WrappedCompanyKey);
        Assert.Null(Vault().CompanyKeyForCaller());
    }

    // Support mode never uses a key, even one the same person unlocked as an
    // admin of the company in the same session.
    [Fact]
    public async Task SupportMode_NeverUsesAnUnlockedKey()
    {
        await TurnOnAsOwner();
        var access = new VaultKeyAccess(_store, _caller);
        Assert.NotNull(access.KeyFor(Org));

        _caller.IsSupport = true;
        Assert.Null(access.KeyFor(Org));
        Assert.Null(access.PersonalKeyFor(Org));
        _caller.IsSupport = false;
    }

    // Locking drops the admin's own key too — it opens their copy of the
    // company key, so leaving it would leave the vault open.
    [Fact]
    public async Task Locking_DropsTheOwnKeyToo()
    {
        await TurnOnAsOwner();
        await Opener().OpenAsync(Org, "owner-1", "s-1", "Owner-pass-1");
        var access = new VaultKeyAccess(_store, _caller);
        Assert.NotNull(access.PersonalKeyFor(Org));

        Vault().Lock();
        Assert.Null(access.KeyFor(Org));
        Assert.Null(access.PersonalKeyFor(Org));
    }

    // The jobs only ever work with the company's own key.
    [Fact]
    public async Task TheJobsCheckTheirKeyIsTheCompanys()
    {
        await TurnOnAsOwner();
        var migration = new VaultMigrationRepository(_db);

        Assert.True(await migration.IsCompanyKeyAsync(Org, Vault().CompanyKeyForCaller()!));
        Assert.False(await migration.IsCompanyKeyAsync(Org, VaultCrypto.NewKey()));
    }

    // Using the app anywhere keeps a session's keys open in every company it
    // opened — someone working in one company can switch to another after
    // 30 minutes without a password. 30 minutes away from the app still locks.
    [Fact]
    public void ActivityAnywhere_KeepsTheSessionsKeysInEveryCompanyOpen()
    {
        var one = VaultSlot.Company("org-1", "u-1", "s-1");
        var two = VaultSlot.Company("org-2", "u-1", "s-1");
        var otherSession = VaultSlot.Company("org-2", "u-1", "s-2");
        _store.Put(one, VaultCrypto.NewKey());
        _store.Put(two, VaultCrypto.NewKey());
        _store.Put(otherSession, VaultCrypto.NewKey());

        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(15));
            _store.TouchSession("s-1");          // a sign-in refresh, working in org-1
        }

        Assert.NotNull(_store.Get(two));         // 45 minutes on: still open
        Assert.Null(_store.Get(otherSession));   // another device, idle: closed

        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Null(_store.Get(one));
        Assert.Null(_store.Get(two));
    }

    // ─── Doubles ────────────────────────────────────────────────────────

    // Membership roles, for the opener's "still an admin?" check.
    private sealed class Roles : AltomateHR.Api.Modules.Employees.IDirectoryService
    {
        private readonly Dictionary<string, string> _roles = new()
        {
            ["owner-1"] = "Owner", ["owner-2"] = "Owner", ["admin-1"] = "Admin",
        };

        public void Set(string userId, string role) => _roles[userId] = role;

        public Task<AltomateHR.Api.Modules.Employees.Entities.OrganizationMembership?> GetMembershipAsync(string organizationId, string userId) =>
            Task.FromResult(_roles.TryGetValue(userId, out var role)
                ? new AltomateHR.Api.Modules.Employees.Entities.OrganizationMembership { OrganizationId = organizationId, UserId = userId, Role = role }
                : null);

        public Task<User?> GetUserAsync(string id) => Task.FromResult<User?>(new User { Id = id, Email = id + "@acme.com", Name = id });

        public Task<AltomateHR.Api.Modules.Employees.Entities.OrganizationMembership?> GetMembershipForUserAsync(string userId) => throw new NotSupportedException();
        public Task<List<AltomateHR.Api.Modules.Employees.Entities.OrganizationMembership>> GetMembershipsForCurrentOrgAsync() => throw new NotSupportedException();
        public Task<List<AltomateHR.Api.Modules.Employees.Entities.OrganizationMembership>> GetMembershipsByUserAsync(string userId) => throw new NotSupportedException();
        public Task<int> CountMembershipsByShiftAsync(string shiftId) => throw new NotSupportedException();
        public Task<List<AltomateHR.Api.Modules.Employees.Entities.EmployeeProfile>> GetProfilesForCurrentOrgAsync() => throw new NotSupportedException();
        public Task<List<User>> GetUsersAsync() => throw new NotSupportedException();
    }

    private sealed class RecordingJobs : IVaultJobRunner
    {
        public List<(string Org, VaultJobKind Kind, byte[] Key)> Started { get; } = [];

        public bool Start(string organizationId, VaultJobKind kind, byte[] companyKey)
        {
            Started.Add((organizationId, kind, (byte[])companyKey.Clone()));
            return true;
        }

        public bool IsRunning(string organizationId) => false;
    }


    private sealed class VaultCaller : ICurrentUser
    {
        public string? UserId { get; set; } = "owner-1";
        public string? OrganizationId { get; set; } = Org;
        public string? Email { get; set; }
        public string? Role { get; set; }
        public bool IsAdmin => Role is "Admin" or "Owner";
        public bool IsAuthenticated => UserId is not null;
        public string? IpAddress => "127.0.0.1";
        public bool IsSupport { get; set; }
        public string? SessionId { get; set; }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    // Sign-in: one password per person, changeable to act out a reset.
    private sealed class Passwords : IAuthService
    {
        private readonly Dictionary<string, (string Id, string Password)> _byEmail = new();

        public void Set(string userId, string email, string password) => _byEmail[email] = (userId, password);

        public Task<User?> VerifyPasswordAsync(string email, string password, string? clientIp = null) =>
            Task.FromResult(_byEmail.TryGetValue(email, out var p) && p.Password == password
                ? new User { Id = p.Id, Email = email }
                : null);

        public Task<AuthResult?> LoginAsync(string email, string password, string? clientIp = null) => throw new NotSupportedException();
        public Task<AuthResult?> RefreshAsync(string refreshToken, string? carrier = null) => throw new NotSupportedException();
        public Task<AuthResult?> SwitchOrgAsync(string userId, string organizationId, bool sso = false, string? signInVia = null) => throw new NotSupportedException();
        public Task<AuthResult?> SwitchPortalAsync(string userId, string organizationId, string? currentRole, bool sso = false) => throw new NotSupportedException();
        public Task<AuthResult?> EnterSupportAsync(string userId, string organizationId, bool sso = false) => throw new NotSupportedException();
        public Task<AuthResult?> ExitSupportAsync(string userId, bool sso = false) => throw new NotSupportedException();
        public Task<IReadOnlyList<UserOrgDto>> GetOrgsAsync(string userId) => throw new NotSupportedException();
        public Task<LeaveOrgResult> LeaveFormerOrgAsync(string userId, string organizationId, string? activeOrganizationId, bool sso = false) => throw new NotSupportedException();
        public Task LogoutAsync(string refreshToken) => throw new NotSupportedException();
        public Task ForgotPasswordAsync(string email, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> ResetPasswordAsync(string email, string otp, string newPassword) => throw new NotSupportedException();
        public Task<string?> ChangePasswordAsync(string userId, string current, string next, bool viaSso = false) => throw new NotSupportedException();
    }

    private sealed class Admins : IOrganizationService
    {
        private readonly List<AdminAccessDto> _admins = [];

        public void Add(string userId, string name, string email, string role) =>
            _admins.Add(new AdminAccessDto { UserId = userId, Name = name, Email = email, Role = role });

        public void Remove(string userId) => _admins.RemoveAll(a => a.UserId == userId);

        public Task<IReadOnlyList<AdminAccessDto>> ListAdminsAsync() =>
            Task.FromResult<IReadOnlyList<AdminAccessDto>>(_admins);

        public Task<AdminAccessDto?> SetAdminModulesAsync(string userId, List<string>? modules) => throw new NotSupportedException();
        public Task<OrganizationDto?> GetByIdAsync(string organizationId) => throw new NotSupportedException();
        public Task<OrganizationDto> CreateAsync(CreateOrganizationDto dto, string ownerUserId, bool viaSso = false, bool viaSupport = false) => throw new NotSupportedException();
        public Task<OrganizationDto?> UpdateAsync(string organizationId, UpdateOrganizationDto dto) => throw new NotSupportedException();
        public Task<OrganizationDto?> SetClaimSettingsAsync(
            string organizationId, int cutoffDay,
            AltomateHR.Api.Modules.Claims.Entities.ClaimSettlement settlementRoute,
            AltomateHR.Api.Modules.Xero.Dtos.XeroBillStatus xeroBillStage) => throw new NotSupportedException();
        public Task<OrganizationDto?> UpdatePlanAsync(string organizationId, UpdateOrgPlanDto dto) => throw new NotSupportedException();
    }
}
