namespace AltomateHR.Api.Modules.PayrollVault;

// Mirrors VaultKeyStore.Changes into the database (VaultSessionKey): the
// sealed copies that let unlocked keys survive a restart, and their deletion
// whenever a key ends. In order, one at a time. On shutdown it writes what's
// still queued before stopping, so a deploy doesn't lose the last unlock or —
// worse — the last removal.
//
// On start it also deletes sealed keys past VaultKeyStore.MaxLifetime or idle
// past IdleTimeout: they could never be restored, and nothing else would
// remove them.
public sealed class VaultKeyBackupWriter(
    IVaultKeyStore store,
    IServiceScopeFactory scopes,
    ILogger<VaultKeyBackupWriter> logger) : BackgroundService
{
    private static readonly TimeProvider Clock = TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunAsync(async repo =>
        {
            var now = Clock.GetUtcNow();
            await repo.DeleteUnlockedBeforeAsync((now - VaultKeyStore.MaxLifetime).UtcDateTime);
            await repo.DeleteIdleSinceAsync((now - VaultKeyStore.IdleTimeout).UtcDateTime);
        });

        try
        {
            while (await store.Changes.WaitToReadAsync(stoppingToken))
            {
                while (store.Changes.TryRead(out var change)) await ApplyAsync(change);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: write what's left, then stop.
            while (store.Changes.TryRead(out var change)) await ApplyAsync(change);
        }
    }

    private Task ApplyAsync(VaultKeyChange change) => RunAsync(repo => change switch
    {
        VaultKeySealed saved => repo.SaveAsync(saved.Key),
        VaultSessionTouched touched => repo.TouchAsync(touched.SessionId, touched.AtUtc),
        VaultKeysDropped dropped => repo.DeleteAsync(dropped.OrganizationId, dropped.UserId, dropped.SessionId, dropped.Personal),
        _ => Task.CompletedTask,
    });

    // A failed write costs at most a password prompt after the next restart
    // (or, for a delete, leaves a sealed key only that browser could open, and
    // only until its 12 hours run out) — logged, never fatal.
    private async Task RunAsync(Func<IVaultSessionKeyRepository, Task> work)
    {
        try
        {
            using var scope = scopes.CreateScope();
            await work(scope.ServiceProvider.GetRequiredService<IVaultSessionKeyRepository>());
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Couldn't update the sealed Payroll Vault session keys.");
        }
    }
}
