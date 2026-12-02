using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.PayrollVault.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.PayrollVault;

public class VaultRepository(AppDbContext db) : IVaultRepository
{
    public Task<VaultCompanyKey?> GetCompanyKeyAsync() =>
        db.VaultCompanyKeys.SingleOrDefaultAsync();

    public Task<VaultUserKey?> GetUserKeyAsync(string userId) =>
        db.VaultUserKeys.SingleOrDefaultAsync(k => k.UserId == userId);

    public Task<List<VaultUserKey>> ListUserKeysAsync() =>
        db.VaultUserKeys.ToListAsync();

    public async Task ReplaceAllAsync(VaultCompanyKey companyKey, VaultUserKey ownerKey)
    {
        db.VaultCompanyKeys.RemoveRange(await db.VaultCompanyKeys.ToListAsync());
        db.VaultUserKeys.RemoveRange(await db.VaultUserKeys.ToListAsync());
        db.VaultCompanyKeys.Add(companyKey);
        db.VaultUserKeys.Add(ownerKey);
        await db.SaveChangesAsync();
    }

    public Task<VaultCompanyKey?> GetCompanyKeyInOrgAsync(string organizationId) =>
        db.VaultCompanyKeys.IgnoreQueryFilters().SingleOrDefaultAsync(k => k.OrganizationId == organizationId);

    public Task<VaultUserKey?> GetUserKeyInOrgAsync(string organizationId, string userId) =>
        db.VaultUserKeys.IgnoreQueryFilters()
            .SingleOrDefaultAsync(k => k.OrganizationId == organizationId && k.UserId == userId);

    public Task<List<VaultUserKey>> GetUserKeysOfUserAsync(string userId) =>
        db.VaultUserKeys.IgnoreQueryFilters().Where(k => k.UserId == userId).ToListAsync();

    public async Task AddUserKeyAsync(VaultUserKey key)
    {
        db.VaultUserKeys.Add(key);
        await db.SaveChangesAsync();
    }

    public async Task UpdateUserKeyAsync(VaultUserKey key)
    {
        db.VaultUserKeys.Update(key);
        await db.SaveChangesAsync();
    }
}
