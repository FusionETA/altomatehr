namespace AltomateHR.Api.Modules.PayrollVault;

// Which companies have the Payroll Vault on — for AltomateHR support, so the
// support page can show it before anyone enters a company whose payroll they
// can't open. The setting only: never a key, never a figure.
public interface IVaultCompanies
{
    // Company id → true while it is being turned off.
    Task<IReadOnlyDictionary<string, bool>> AllAsync();
}

public sealed class VaultCompanies(IVaultMigrationRepository migration) : IVaultCompanies
{
    public Task<IReadOnlyDictionary<string, bool>> AllAsync() => migration.VaultCompaniesAsync();
}
