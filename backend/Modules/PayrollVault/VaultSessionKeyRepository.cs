using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.PayrollVault.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.PayrollVault;

public class VaultSessionKeyRepository(AppDbContext db) : IVaultSessionKeyRepository
{
    public Task<List<VaultSessionKey>> GetForSessionAsync(string sessionId) =>
        db.VaultSessionKeys.AsNoTracking().Where(k => k.SessionId == sessionId).ToListAsync();

    public async Task SaveAsync(VaultSessionKey key)
    {
        var existing = await db.VaultSessionKeys.FirstOrDefaultAsync(k =>
            k.OrganizationId == key.OrganizationId && k.UserId == key.UserId
            && k.SessionId == key.SessionId && k.Personal == key.Personal);
        if (existing is null)
        {
            db.VaultSessionKeys.Add(key);
        }
        else
        {
            existing.SealedKey = key.SealedKey;
            existing.UnlockedAt = key.UnlockedAt;
            existing.LastUsedAt = key.LastUsedAt;
        }
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(string? organizationId, string? userId, string? sessionId, bool? personal)
    {
        var query = db.VaultSessionKeys.AsQueryable();
        if (organizationId is not null) query = query.Where(k => k.OrganizationId == organizationId);
        if (userId is not null) query = query.Where(k => k.UserId == userId);
        if (sessionId is not null) query = query.Where(k => k.SessionId == sessionId);
        if (personal is not null) query = query.Where(k => k.Personal == personal);
        var rows = await query.ToListAsync();
        if (rows.Count == 0) return;
        db.VaultSessionKeys.RemoveRange(rows);
        await db.SaveChangesAsync();
    }

    public async Task DeleteUnlockedBeforeAsync(DateTime cutoffUtc)
    {
        var rows = await db.VaultSessionKeys.Where(k => k.UnlockedAt < cutoffUtc).ToListAsync();
        if (rows.Count == 0) return;
        db.VaultSessionKeys.RemoveRange(rows);
        await db.SaveChangesAsync();
    }

    public async Task TouchAsync(string sessionId, DateTime atUtc)
    {
        var rows = await db.VaultSessionKeys.Where(k => k.SessionId == sessionId).ToListAsync();
        if (rows.Count == 0) return;
        foreach (var row in rows) row.LastUsedAt = atUtc;
        await db.SaveChangesAsync();
    }

    public async Task DeleteIdleSinceAsync(DateTime cutoffUtc)
    {
        var rows = await db.VaultSessionKeys.Where(k => k.LastUsedAt < cutoffUtc).ToListAsync();
        if (rows.Count == 0) return;
        db.VaultSessionKeys.RemoveRange(rows);
        await db.SaveChangesAsync();
    }
}
