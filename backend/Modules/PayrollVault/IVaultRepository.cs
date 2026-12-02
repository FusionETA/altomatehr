using AltomateHR.Api.Modules.PayrollVault.Entities;

namespace AltomateHR.Api.Modules.PayrollVault;

// The vault's key rows. Tenant-filtered like every other table: each call
// sees only the current company's keys.
public interface IVaultRepository
{
    Task<VaultCompanyKey?> GetCompanyKeyAsync();

    Task<VaultUserKey?> GetUserKeyAsync(string userId);

    Task<List<VaultUserKey>> ListUserKeysAsync();

    // A first turn-on: the company key and the owner's key pair together, in
    // one save. Anything left over from a turn-on that failed part-way (keys
    // written, the setting never switched on) is replaced.
    Task ReplaceAllAsync(VaultCompanyKey companyKey, VaultUserKey ownerKey);

    // By company, without the tenant filter: for sign-in and password
    // change, which run before (or outside) any company is current.
    Task<VaultCompanyKey?> GetCompanyKeyInOrgAsync(string organizationId);
    Task<VaultUserKey?> GetUserKeyInOrgAsync(string organizationId, string userId);
    Task<List<VaultUserKey>> GetUserKeysOfUserAsync(string userId);

    Task AddUserKeyAsync(VaultUserKey key);

    Task UpdateUserKeyAsync(VaultUserKey key);
}
