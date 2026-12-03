namespace AltomateHR.Api.Modules.PayrollVault;

// The database side of the encrypt / decrypt jobs (VaultJobRunner). They run
// with no person behind them — so no current company, and the tenant filter
// does nothing — which is why EVERY method here names the company and filters
// on it explicitly. Never call one with a company the job wasn't started for.
public interface IVaultMigrationRepository
{
    // This company's protected rows still in the clear (`sealedRows` false)
    // or still sealed (true).
    Task<int> CountAsync(string organizationId, bool sealedRows);

    // Re-saves up to `batchSize` rows of each protected type that are still
    // in the clear (`sealedRows` false) or still sealed (true), with their
    // protected fields marked changed — AppDbContext then seals them (vault
    // on) or writes them back in the clear (turning off). Needs the company
    // key in IVaultKeyAccess. Returns how many rows it re-saved.
    Task<int> ResaveBatchAsync(string organizationId, bool sealedRows, int batchSize);

    // People in this company whose employee copies aren't all made for their
    // current key pair (VaultUserKey.CopiesPublicKey ≠ PublicKey).
    Task<List<string>> UsersNeedingCopiesAsync(string organizationId);

    // Re-saves one person's own sealed rows (payslips, their line items,
    // their profile) so each gets a copy sealed to their current key, then
    // marks their copies made. Needs the company key in IVaultKeyAccess.
    Task MakeCopiesAsync(string organizationId, string userId);

    // Is this the company's own key (it opens VaultCompanyKey.KeyCheck)? A
    // job checks before touching a row: sealing with any other key would make
    // the figures unreadable for good.
    Task<bool> IsCompanyKeyAsync(string organizationId, byte[] companyKey);

    // Every company with the vault on, and whether it is being turned off —
    // the setting only, never a key or a figure. For the support page.
    Task<IReadOnlyDictionary<string, bool>> VaultCompaniesAsync();

    // The company's vault state, read without the tenant filter.
    Task<(bool Enabled, bool TurningOff)> GetStateAsync(string organizationId);

    // The end of turning off: the setting off, every key and the recovery
    // copy deleted — one save.
    Task FinishTurnOffAsync(string organizationId);
}
