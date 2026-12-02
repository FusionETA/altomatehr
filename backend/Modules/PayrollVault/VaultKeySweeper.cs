namespace AltomateHR.Api.Modules.PayrollVault;

// Once a minute, wipes unlocked keys past their idle or lifetime limit
// (VaultKeyStore). Without it an expired key would sit in memory until the
// next unlock happened to sweep.
public sealed class VaultKeySweeper(IVaultKeyStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            store.SweepExpired();
    }
}
