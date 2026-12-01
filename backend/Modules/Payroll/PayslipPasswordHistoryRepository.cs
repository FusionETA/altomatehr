using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Payroll.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.Payroll;

// Writes two tables in one step — the person's current payslip password on
// EmployeeProfile, and the one it replaces here — because the history is only
// right if it records what the write actually replaced.
public class PayslipPasswordHistoryRepository : IPayslipPasswordHistoryRepository
{
    private readonly AppDbContext _db;

    public PayslipPasswordHistoryRepository(AppDbContext db) => _db = db;

    private const int Attempts = 5;

    public Task<List<PayslipPasswordHistory>> GetForProfileAsync(string employeeProfileId) =>
        _db.PayslipPasswordHistories
            .Where(h => h.EmployeeProfileId == employeeProfileId)
            .OrderByDescending(h => h.UsedUntil).ThenByDescending(h => h.Id)
            .ToListAsync();

    public Task<PayslipPasswordHistory?> GetAsync(string employeeProfileId, string entryId) =>
        _db.PayslipPasswordHistories
            .FirstOrDefaultAsync(h => h.Id == entryId && h.EmployeeProfileId == employeeProfileId);

    public async Task<bool> ReplacePasswordAsync(string employeeProfileId, string newEncrypted, int keep)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            // What's stored now. The replace below only lands if it still is.
            var stored = await _db.EmployeeProfiles.AsNoTracking()
                .Where(p => p.Id == employeeProfileId)
                .Select(p => new { p.PayslipPasswordEncrypted, p.PayslipPasswordChangedAt })
                .FirstOrDefaultAsync();
            if (stored is null) return false;

            var now = DateTime.UtcNow;
            var replaced = _db.Database.IsRelational()
                ? await ReplaceRelationalAsync(employeeProfileId, stored.PayslipPasswordEncrypted,
                    stored.PayslipPasswordChangedAt, newEncrypted, now, keep)
                : await ReplaceInMemoryAsync(employeeProfileId, stored.PayslipPasswordEncrypted,
                    stored.PayslipPasswordChangedAt, newEncrypted, now, keep);
            if (!replaced) continue;   // someone else changed it first: read again

            SyncTracked(employeeProfileId, newEncrypted, now);
            return true;
        }
        return false;
    }

    // One conditional UPDATE: it lands only while the stored password is still
    // the one read, so the history row below records exactly what it replaced.
    // A concurrent replace (or first lock) that got there first makes this
    // change 0 rows, and the caller reads again. No explicit transaction: the
    // connection retries on failure (EnableRetryOnFailure), which refuses
    // user-started ones, and the conditional write is what keeps it right.
    private async Task<bool> ReplaceRelationalAsync(
        string profileId, string? expected, DateTime? expectedSince, string newEncrypted, DateTime now, int keep)
    {
        var rows = expected is null
            ? await _db.EmployeeProfiles
                .Where(p => p.Id == profileId && p.PayslipPasswordEncrypted == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.PayslipPasswordEncrypted, newEncrypted)
                    .SetProperty(p => p.PayslipPasswordChangedAt, now)
                    .SetProperty(p => p.UpdatedAt, now))
            : await _db.EmployeeProfiles
                .Where(p => p.Id == profileId && p.PayslipPasswordEncrypted == expected)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.PayslipPasswordEncrypted, newEncrypted)
                    .SetProperty(p => p.PayslipPasswordChangedAt, now)
                    .SetProperty(p => p.UpdatedAt, now));
        if (rows != 1) return false;

        if (expected is not null)
        {
            _db.PayslipPasswordHistories.Add(Entry(profileId, expected, expectedSince, now));   // StampTenant sets OrganizationId
            await _db.SaveChangesAsync();
            await TrimAsync(profileId, keep);
        }
        return true;
    }

    // The in-memory test provider has no ExecuteUpdate.
    private async Task<bool> ReplaceInMemoryAsync(
        string profileId, string? expected, DateTime? expectedSince, string newEncrypted, DateTime now, int keep)
    {
        var profile = await _db.EmployeeProfiles.FirstOrDefaultAsync(p => p.Id == profileId);
        if (profile is null) return false;
        // A copy tracked earlier in this request may be stale: compare what's stored.
        await _db.Entry(profile).ReloadAsync();
        if (profile.PayslipPasswordEncrypted != expected) return false;

        profile.PayslipPasswordEncrypted = newEncrypted;
        profile.PayslipPasswordChangedAt = now;
        profile.UpdatedAt = now;
        if (expected is not null)
            _db.PayslipPasswordHistories.Add(Entry(profileId, expected, expectedSince, now));
        await _db.SaveChangesAsync();
        if (expected is not null) await TrimAsync(profileId, keep);
        return true;
    }

    private static PayslipPasswordHistory Entry(string profileId, string password, DateTime? usedFrom, DateTime usedUntil) => new()
    {
        EmployeeProfileId = profileId,
        PasswordEncrypted = password,
        UsedFrom = usedFrom,
        UsedUntil = usedUntil,
    };

    // Everything past the newest `keep`, ties broken by id so the order is
    // stable. Deleted by id: a row someone else already trimmed is simply
    // gone, not an error.
    private async Task TrimAsync(string profileId, int keep)
    {
        var older = await _db.PayslipPasswordHistories
            .Where(h => h.EmployeeProfileId == profileId)
            .OrderByDescending(h => h.UsedUntil).ThenByDescending(h => h.Id)
            .Skip(keep)
            .Select(h => h.Id)
            .ToListAsync();
        if (older.Count == 0) return;

        if (_db.Database.IsRelational())
        {
            await _db.PayslipPasswordHistories.Where(h => older.Contains(h.Id)).ExecuteDeleteAsync();
        }
        else
        {
            _db.PayslipPasswordHistories.RemoveRange(
                await _db.PayslipPasswordHistories.Where(h => older.Contains(h.Id)).ToListAsync());
            await _db.SaveChangesAsync();
        }
    }

    // ExecuteUpdate bypasses the change tracker: a copy of the profile already
    // tracked in this request is brought in line as UNCHANGED, so a later save
    // can't write the old value back.
    private void SyncTracked(string profileId, string encrypted, DateTime changedAt)
    {
        if (_db.EmployeeProfiles.Local.FirstOrDefault(p => p.Id == profileId) is not { } tracked) return;
        var entry = _db.Entry(tracked);
        foreach (var (name, value) in new (string, object?)[]
                 {
                     (nameof(tracked.PayslipPasswordEncrypted), encrypted),
                     (nameof(tracked.PayslipPasswordChangedAt), changedAt),
                 })
        {
            var property = entry.Property(name);
            property.CurrentValue = value;
            property.OriginalValue = value;
            property.IsModified = false;
        }
    }
}
