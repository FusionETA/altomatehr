using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.PayrollVault;
using AltomateHR.Api.Tests.Audit;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.PayrollVault;

// Step 3a: protected rows sealed as they save and unsealed as they load
// (AppDbContext.Vault.cs). Each test reads back through a FRESH context, as a
// later request would — with the key, or without it to see what the
// database itself holds.
public class VaultSealedRowsTests
{
    private const string Org = "org-1";

    private readonly string _database = $"vault-rows-{Guid.NewGuid()}";
    private readonly StubCurrentUser _caller = new() { OrganizationId = Org };
    private readonly byte[] _companyKey = VaultCrypto.NewKey();

    private AppDbContext Context(bool withKey) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options,
        _caller,
        vaultKeys: new FixedKey(withKey ? _companyKey : null));

    private async Task TurnVaultOn()
    {
        await using var db = Context(withKey: true);
        db.PayrollSettings.Add(new PayrollSettings { OrganizationId = Org, PayrollVaultEnabled = true });
        await db.SaveChangesAsync();
    }

    private static Payslip Payslip(decimal gross = 5562.53m) => new()
    {
        Id = "p-1",
        OrganizationId = Org,
        PayrollRunId = "run-1",
        EmployeeProfileId = "emp-1",
        PeriodYear = 2026,
        PeriodMonth = 11,
        SnapshotName = "YOONG CHOY HAR",
        BasicPay = 2900m,
        GrossPay = gross,
        NetPay = 4800m,
        PcbCalculationJson = "{\"P\":12345.67}",
    };

    private async Task Save(object row, bool withKey = true)
    {
        await using var db = Context(withKey);
        db.Add(row);
        await db.SaveChangesAsync();
    }

    private async Task<Payslip> Read(bool withKey)
    {
        await using var db = Context(withKey);
        return await db.Payslips.AsNoTracking().SingleAsync();
    }

    // ─── Without the vault: nothing changes ─────────────────────────────

    [Fact]
    public async Task ACompanyWithoutTheVault_IsStoredAsAlways()
    {
        await Save(Payslip(), withKey: false);

        var stored = await Read(withKey: false);
        Assert.Null(stored.VaultSealed);
        Assert.Equal(5562.53m, stored.GrossPay);
        Assert.Equal("{\"P\":12345.67}", stored.PcbCalculationJson);
    }

    // ─── With it ────────────────────────────────────────────────────────

    [Fact]
    public async Task WithTheVault_TheColumnsHoldNothing_AndTheKeyBringsTheFiguresBack()
    {
        await TurnVaultOn();
        await Save(Payslip());

        await using (var locked = Context(withKey: false))
        {
            var raw = await locked.Payslips.AsNoTracking().SingleAsync();
            Assert.NotNull(raw.VaultSealed);
            Assert.Equal(0m, raw.GrossPay);
            Assert.Equal(0m, raw.BasicPay);
            Assert.Null(raw.PcbCalculationJson);
            Assert.Equal("YOONG CHOY HAR", raw.SnapshotName);   // not protected
            Assert.True(locked.IsVaultLocked(raw));
        }

        var opened = await Read(withKey: true);
        Assert.Equal(5562.53m, opened.GrossPay);
        Assert.Equal(2900m, opened.BasicPay);
        Assert.Equal("{\"P\":12345.67}", opened.PcbCalculationJson);
    }

    [Fact]
    public async Task AfterSaving_TheEntityInMemoryStillHasItsFigures_AndNothingLeftToSave()
    {
        await TurnVaultOn();
        await using var db = Context(withKey: true);
        var payslip = Payslip();
        db.Payslips.Add(payslip);
        await db.SaveChangesAsync();

        Assert.Equal(5562.53m, payslip.GrossPay);
        Assert.Equal(EntityState.Unchanged, db.Entry(payslip).State);
    }

    [Fact]
    public async Task WhileLocked_OtherColumnsCanStillBeChanged_AndTheFiguresSurvive()
    {
        await TurnVaultOn();
        await Save(Payslip());

        await using (var locked = Context(withKey: false))
        {
            var row = await locked.Payslips.SingleAsync();
            row.SnapshotName = "YOONG C. H.";
            await locked.SaveChangesAsync();
        }

        var opened = await Read(withKey: true);
        Assert.Equal("YOONG C. H.", opened.SnapshotName);
        Assert.Equal(5562.53m, opened.GrossPay);
    }

    // The 0s a locked row was loaded with must never be written over the
    // real figures.
    [Fact]
    public async Task WhileLocked_ChangingAFigure_IsRefused_AndNothingIsWritten()
    {
        await TurnVaultOn();
        await Save(Payslip());

        await using (var locked = Context(withKey: false))
        {
            var row = await locked.Payslips.SingleAsync();
            row.GrossPay = 1m;
            await Assert.ThrowsAsync<VaultLockedException>(() => locked.SaveChangesAsync());
        }

        Assert.Equal(5562.53m, (await Read(withKey: true)).GrossPay);
    }

    [Fact]
    public async Task WithoutTheKey_ANewRowWithFiguresIsRefused_ButOneWithoutIsFine()
    {
        await TurnVaultOn();

        await using var locked = Context(withKey: false);
        locked.EmployeeProfiles.Add(new EmployeeProfile { Id = "emp-new", OrganizationId = Org, UserId = "u-new" });
        await locked.SaveChangesAsync();   // no salary yet: nothing to seal

        locked.EmployeeProfiles.Add(new EmployeeProfile
        {
            Id = "emp-paid", OrganizationId = Org, UserId = "u-paid", MonthlySalary = 3200m,
        });
        await Assert.ThrowsAsync<VaultLockedException>(() => locked.SaveChangesAsync());
    }

    // Rows written before the vault was on (or not reached by the encrypt job
    // yet) read as they are, and are sealed the next time their figures change.
    [Fact]
    public async Task APlainRowInAVaultCompany_ReadsFine_AndIsSealedOnItsNextChange()
    {
        await Save(Payslip(), withKey: false);
        await TurnVaultOn();

        await using (var locked = Context(withKey: false))
        {
            var row = await locked.Payslips.AsNoTracking().SingleAsync();
            Assert.Null(row.VaultSealed);
            Assert.Equal(5562.53m, row.GrossPay);
            Assert.False(locked.IsVaultLocked(row));
        }

        await using (var db = Context(withKey: true))
        {
            var row = await db.Payslips.SingleAsync();
            row.GrossPay = 6000m;
            await db.SaveChangesAsync();
        }

        var raw = await Read(withKey: false);
        Assert.NotNull(raw.VaultSealed);
        Assert.Equal(0m, raw.GrossPay);
        Assert.Equal(6000m, (await Read(withKey: true)).GrossPay);
    }

    // A sealed blob copied onto another row doesn't open there.
    [Fact]
    public async Task ABlobMovedToAnotherRow_DoesntOpen()
    {
        await TurnVaultOn();
        await Save(Payslip());

        await using (var db = Context(withKey: false))
        {
            var original = await db.Payslips.AsNoTracking().SingleAsync();
            db.Payslips.Add(new Payslip
            {
                Id = "p-2", OrganizationId = Org, PayrollRunId = "run-1", EmployeeProfileId = "emp-2",
                VaultSealed = original.VaultSealed,
            });
            await db.SaveChangesAsync();
        }

        await using var keyed = Context(withKey: true);
        var copy = await keyed.Payslips.AsNoTracking().SingleAsync(p => p.Id == "p-2");
        Assert.True(keyed.IsVaultLocked(copy));
        Assert.Equal(0m, copy.GrossPay);
    }

    // A background job that loaded a row can't write its older copy over what
    // a request saved after it: the sealed blob is the row's concurrency token.
    [Fact]
    public async Task AnOlderCopyOfARow_CantBeSavedOverANewerOne()
    {
        await TurnVaultOn();
        await Save(Payslip());

        await using var job = Context(withKey: true);
        var stale = await job.Payslips.SingleAsync();

        await using (var request = Context(withKey: true))
        {
            var row = await request.Payslips.SingleAsync();
            row.GrossPay = 7000m;
            await request.SaveChangesAsync();
        }

        foreach (var property in VaultSealedFields.Of(typeof(Payslip)))
            job.Entry(stale).Property(property.Name).IsModified = true;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => job.SaveChangesAsync());

        Assert.Equal(7000m, (await Read(withKey: true)).GrossPay);
    }

    // ─── The one figure query that used to read columns in SQL ──────────

    [Fact]
    public async Task YearToDate_IsWorkedOutFromTheSealedFigures()
    {
        await TurnVaultOn();
        await using (var db = Context(withKey: true))
        {
            db.PayrollRuns.Add(new PayrollRun
            {
                Id = "run-1", OrganizationId = Org, PeriodYear = 2026, PeriodMonth = 11,
                Status = PayrollRunStatus.SUBMITTED, TotalGross = 5562.53m,
            });
            var payslip = Payslip();
            payslip.ProratedPay = 2900m;
            payslip.Pcb = 412.35m;
            payslip.EpfEmployee = 612m;
            db.Payslips.Add(payslip);
            await db.SaveChangesAsync();
        }

        await using (var keyed = Context(withKey: true))
        {
            var ytd = await new PayslipRepository(keyed).GetYtdByEmployeeAsync(2026, excludeRunId: null);
            Assert.Equal(412.35m, ytd["emp-1"].Pcb);
            Assert.Equal(612m, ytd["emp-1"].Epf);
        }

        // Without the key, refused — never a year-to-date of 0s feeding PCB.
        await using var locked = Context(withKey: false);
        await Assert.ThrowsAsync<VaultLockedException>(
            () => new PayslipRepository(locked).GetYtdByEmployeeInOrgAsync(Org, 2026));
    }

    private sealed class FixedKey(byte[]? key, byte[]? personal = null) : IVaultKeyAccess
    {
        public byte[]? KeyFor(string organizationId) =>
            key is not null && organizationId == Org ? (byte[])key.Clone() : null;

        public byte[]? PersonalKeyFor(string organizationId) =>
            personal is not null && organizationId == Org ? (byte[])personal.Clone() : null;

        public IDisposable UseKey(string organizationId, byte[] companyKey) => throw new NotSupportedException();
    }
}
