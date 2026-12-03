using AltomateHR.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.PayrollVault;

public sealed class VaultMigrationRepository(AppDbContext db) : IVaultMigrationRepository
{
    public async Task<int> CountAsync(string organizationId, bool sealedRows)
    {
        var total = 0;
        total += await Rows(db.EmployeeProfiles, organizationId, sealedRows).CountAsync();
        total += await Rows(db.SalaryChanges, organizationId, sealedRows).CountAsync();
        total += await Rows(db.PayrollRuns, organizationId, sealedRows).CountAsync();
        total += await Rows(db.PayrollRunAdjustments, organizationId, sealedRows).CountAsync();
        total += await Rows(db.Payslips, organizationId, sealedRows).CountAsync();
        total += await Rows(db.PayslipLineItems, organizationId, sealedRows).CountAsync();
        return total;
    }

    public async Task<int> ResaveBatchAsync(string organizationId, bool sealedRows, int batchSize)
    {
        var total = 0;
        total += await ResaveAsync(db.EmployeeProfiles, organizationId, sealedRows, batchSize);
        total += await ResaveAsync(db.SalaryChanges, organizationId, sealedRows, batchSize);
        total += await ResaveAsync(db.PayrollRuns, organizationId, sealedRows, batchSize);
        total += await ResaveAsync(db.PayrollRunAdjustments, organizationId, sealedRows, batchSize);
        total += await ResaveAsync(db.Payslips, organizationId, sealedRows, batchSize);
        total += await ResaveAsync(db.PayslipLineItems, organizationId, sealedRows, batchSize);
        return total;
    }

    private async Task<int> ResaveAsync<T>(DbSet<T> set, string organizationId, bool sealedRows, int batchSize)
        where T : class, IVaultSealedEntity
    {
        var rows = await Rows(set, organizationId, sealedRows)
            .OrderBy(r => r.Id)
            .Take(batchSize)
            .ToListAsync();
        if (rows.Count == 0) return 0;

        // A sealed row that didn't open (no key for this company, or a blob
        // that won't open with it) must not be written back as its 0s.
        if (sealedRows && rows.Any(db.IsVaultLocked)) throw new VaultLockedException();

        await ResaveRowsAsync(db.Set<T>(), rows, sealedRows);
        return rows.Count;
    }

    // Re-saves the rows with every protected field marked changed, so the
    // save hook seals, unseals or re-copies them. VaultSealed is a concurrency
    // token (AppDbContext): a row a request saved after these were loaded is
    // not written over with this older copy. One conflict rolls the whole save
    // back, so on a conflict the rows go again one at a time, each loaded
    // fresh — every row but the conflicting one gets done. Returns false when
    // any row was skipped for a conflict.
    private async Task<bool> ResaveRowsAsync<T>(DbSet<T> set, List<T> rows, bool sealedRows)
        where T : class, IVaultSealedEntity
    {
        var properties = VaultSealedFields.Of(typeof(T));
        void MarkChanged(T row)
        {
            var entry = db.Entry(row);
            foreach (var property in properties) entry.Property(property.Name).IsModified = true;
        }

        foreach (var row in rows) MarkChanged(row);
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Fall through to one at a time.
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var allDone = true;
        foreach (var id in rows.Select(r => r.Id).ToList())
        {
            var fresh = await set.IgnoreQueryFilters().SingleOrDefaultAsync(r => r.Id == id);
            if (fresh is null) continue;   // deleted meanwhile
            if (sealedRows && db.IsVaultLocked(fresh)) throw new VaultLockedException();
            MarkChanged(fresh);
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                allDone = false;
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return allDone;
    }

    private static IQueryable<T> Rows<T>(DbSet<T> set, string organizationId, bool sealedRows)
        where T : class, IVaultSealedEntity =>
        set.IgnoreQueryFilters()
            .Where(r => r.OrganizationId == organizationId
                        && (sealedRows ? r.VaultSealed != null : r.VaultSealed == null));

    public Task<List<string>> UsersNeedingCopiesAsync(string organizationId) =>
        db.VaultUserKeys.IgnoreQueryFilters()
            .Where(k => k.OrganizationId == organizationId
                        && (k.CopiesPublicKey == null || k.CopiesPublicKey != k.PublicKey))
            .Select(k => k.UserId)
            .ToListAsync();

    public async Task MakeCopiesAsync(string organizationId, string userId)
    {
        // The key the copies are made for, as it is now: if it changes while
        // this runs, the marker won't match it and the copies are made again.
        var publicKey = await db.VaultUserKeys.IgnoreQueryFilters()
            .Where(k => k.OrganizationId == organizationId && k.UserId == userId)
            .Select(k => k.PublicKey)
            .SingleOrDefaultAsync();
        if (publicKey is null) return;

        var payslipIds = await db.Payslips.IgnoreQueryFilters()
            .Where(p => p.OrganizationId == organizationId && p.UserId == userId)
            .Select(p => p.Id)
            .ToListAsync();

        var allDone = await ResaveSealedAsync(db.EmployeeProfiles, db.EmployeeProfiles.IgnoreQueryFilters()
            .Where(p => p.OrganizationId == organizationId && p.UserId == userId && p.VaultSealed != null));
        foreach (var chunk in payslipIds.Chunk(200))
        {
            // A List, not the array Chunk gives: on .NET 10 an array's Contains
            // binds to the span overload, which EF can't translate.
            var batch = chunk.ToList();
            allDone &= await ResaveSealedAsync(db.Payslips, db.Payslips.IgnoreQueryFilters()
                .Where(p => p.OrganizationId == organizationId && batch.Contains(p.Id) && p.VaultSealed != null));
            allDone &= await ResaveSealedAsync(db.PayslipLineItems, db.PayslipLineItems.IgnoreQueryFilters()
                .Where(li => li.OrganizationId == organizationId && batch.Contains(li.PayslipId) && li.VaultSealed != null));
        }

        // A row skipped for a conflict: leave them listed, so the next copies
        // job goes through them again.
        if (!allDone) return;

        var key = await db.VaultUserKeys.IgnoreQueryFilters()
            .SingleAsync(k => k.OrganizationId == organizationId && k.UserId == userId);
        key.CopiesPublicKey = publicKey;
        key.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    // True when every row was re-saved; false when a request changed one
    // meanwhile (it then has its own fresh copy anyway, but the marker must not
    // claim they all went through).
    private async Task<bool> ResaveSealedAsync<T>(DbSet<T> set, IQueryable<T> query) where T : class, IVaultSealedEntity
    {
        var rows = await query.ToListAsync();
        if (rows.Count == 0) return true;
        if (rows.Any(db.IsVaultLocked)) throw new VaultLockedException();
        return await ResaveRowsAsync(set, rows, sealedRows: true);
    }

    public async Task<bool> IsCompanyKeyAsync(string organizationId, byte[] companyKey)
    {
        var company = await db.VaultCompanyKeys.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(k => k.OrganizationId == organizationId);
        if (company is null) return false;
        var check = VaultCrypto.Open(companyKey, Convert.FromBase64String(company.KeyCheck), VaultContexts.KeyCheck(organizationId));
        return check is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(check, VaultContexts.KeyCheckValue);
    }

    public async Task<IReadOnlyDictionary<string, bool>> VaultCompaniesAsync() =>
        await db.PayrollSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.PayrollVaultEnabled)
            .ToDictionaryAsync(s => s.OrganizationId, s => s.PayrollVaultTurningOff, StringComparer.Ordinal);

    public async Task<(bool Enabled, bool TurningOff)> GetStateAsync(string organizationId)
    {
        var settings = await db.PayrollSettings.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(s => s.OrganizationId == organizationId);
        return settings is null ? (false, false) : (settings.PayrollVaultEnabled, settings.PayrollVaultTurningOff);
    }

    public async Task FinishTurnOffAsync(string organizationId)
    {
        var settings = await db.PayrollSettings.IgnoreQueryFilters()
            .SingleAsync(s => s.OrganizationId == organizationId);
        settings.PayrollVaultEnabled = false;
        settings.PayrollVaultTurningOff = false;
        settings.UpdatedAt = DateTime.UtcNow;

        db.VaultUserKeys.RemoveRange(await db.VaultUserKeys.IgnoreQueryFilters()
            .Where(k => k.OrganizationId == organizationId).ToListAsync());
        db.VaultCompanyKeys.RemoveRange(await db.VaultCompanyKeys.IgnoreQueryFilters()
            .Where(k => k.OrganizationId == organizationId).ToListAsync());

        await db.SaveChangesAsync();
    }
}
