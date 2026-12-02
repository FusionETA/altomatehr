using System.Security.Cryptography;
using System.Threading.Channels;
using AltomateHR.Api.Modules.Audit;

namespace AltomateHR.Api.Modules.PayrollVault;

public enum VaultJobKind
{
    Seal,     // after turning on: seal the rows still in the clear, then make copies
    Unseal,   // turning off: put every figure back in its column
    Copies,   // employees' own copies, for anyone whose copies aren't made for their key
}

// The encrypt / decrypt jobs. A company's existing payroll is thousands of
// rows — too many for the request that turns the vault on or off — so they are
// worked through here in batches, with the company key held in this process's
// memory for the job only (copied from the owner's unlocked session, wiped
// when the job ends).
//
// Resumable by design: each batch picks up whatever is still left, and rows
// sealed and in the clear read fine side by side meanwhile. A restart (every
// deploy) drops the key, so the job stops; the next unlock by anyone holding
// the key starts it again (PayrollVaultService.UnlockAsync).
public interface IVaultJobRunner
{
    // Queues the job unless one is already queued or running for this
    // company. The key is copied; the caller still wipes its own.
    bool Start(string organizationId, VaultJobKind kind, byte[] companyKey);

    bool IsRunning(string organizationId);
}

public sealed class VaultJobRunner(IServiceScopeFactory scopes, IVaultKeyStore keyStore, ILogger<VaultJobRunner> logger)
    : BackgroundService, IVaultJobRunner
{
    public const int BatchSize = 100;

    private sealed record Job(string OrganizationId, VaultJobKind Kind, byte[] Key);

    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>();

    // Per company: a job is queued or running, and at most one more asked for
    // meanwhile — run straight after it, so a request that arrives while the
    // company is busy (copies for someone who just signed in) isn't lost.
    private readonly object _gate = new();
    private readonly Dictionary<string, Job?> _active = new(StringComparer.Ordinal);

    public bool Start(string organizationId, VaultJobKind kind, byte[] companyKey)
    {
        var job = new Job(organizationId, kind, (byte[])companyKey.Clone());
        lock (_gate)
        {
            if (_active.TryGetValue(organizationId, out var next))
            {
                // Busy: keep the latest ask for afterwards.
                if (next is not null) CryptographicOperations.ZeroMemory(next.Key);
                _active[organizationId] = job;
                return false;
            }
            _active[organizationId] = null;
        }
        _queue.Writer.TryWrite(job);
        return true;
    }

    public bool IsRunning(string organizationId)
    {
        lock (_gate) return _active.ContainsKey(organizationId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RunAsync(job, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Payroll Vault {Kind} job failed for {Organization}", job.Kind, job.OrganizationId);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(job.Key);
                Job? next;
                lock (_gate)
                {
                    _active.TryGetValue(job.OrganizationId, out next);
                    if (next is null) _active.Remove(job.OrganizationId);
                    else _active[job.OrganizationId] = null;   // still busy: the next one runs now
                }
                if (next is not null) _queue.Writer.TryWrite(next);
            }
        }
    }

    // Public for tests: runs one job to the end, in the caller's flow.
    public async Task RunAsync(string organizationId, VaultJobKind kind, byte[] companyKey, CancellationToken ct = default) =>
        await RunAsync(new Job(organizationId, kind, companyKey), ct);

    private async Task RunAsync(Job job, CancellationToken ct)
    {
        // Never seal (or unseal) with a key that isn't the company's own: a
        // stale key — say from a turn-on another replaced — would make every
        // figure unreadable for good.
        using (var scope = scopes.CreateScope())
        {
            if (!await scope.ServiceProvider.GetRequiredService<IVaultMigrationRepository>()
                    .IsCompanyKeyAsync(job.OrganizationId, job.Key))
            {
                logger.LogError("Payroll Vault {Kind} job for {Organization} refused: not the company's key",
                    job.Kind, job.OrganizationId);
                return;
            }
        }

        if (job.Kind == VaultJobKind.Copies)
        {
            await MakeCopiesAsync(job, ct);
            return;
        }

        var sealing = job.Kind == VaultJobKind.Seal;
        int? lastLeft = null;

        while (!ct.IsCancellationRequested)
        {
            // A scope per batch: a fresh DbContext (no build-up of tracked
            // rows), and the key lent to it only for this batch.
            using var scope = scopes.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IVaultMigrationRepository>();
            using var _ = scope.ServiceProvider.GetRequiredService<IVaultKeyAccess>().UseKey(job.OrganizationId, job.Key);

            // Stop when the job no longer fits the company's state: sealing
            // after an owner has started turning it off, or unsealing when it
            // isn't being turned off.
            var (enabled, turningOff) = await repo.GetStateAsync(job.OrganizationId);
            if (sealing ? !enabled || turningOff : !turningOff) return;

            // Rows still to do: still in the clear when sealing, still sealed
            // when unsealing. Nothing left ends the job (and finishes turning
            // off). No fewer left than last time means a batch made no
            // progress — stop rather than loop.
            var left = await repo.CountAsync(job.OrganizationId, sealedRows: !sealing);
            if (left == 0)
            {
                if (!sealing) await FinishTurnOffAsync(scope.ServiceProvider, repo, job.OrganizationId);
                logger.LogInformation("Payroll Vault {Kind} job done for {Organization}", job.Kind, job.OrganizationId);
                if (sealing) await MakeCopiesAsync(job, ct);   // everything sealed: now everyone's own copies
                return;
            }
            if (lastLeft is { } previous && left >= previous)
            {
                logger.LogError("Payroll Vault {Kind} job made no progress for {Organization} ({Left} rows left)",
                    job.Kind, job.OrganizationId, left);
                return;
            }
            lastLeft = left;

            await repo.ResaveBatchAsync(job.OrganizationId, sealedRows: !sealing, BatchSize);
        }
    }

    // One person at a time: whose copies aren't made for their current key.
    private async Task MakeCopiesAsync(Job job, CancellationToken ct)
    {
        List<string> users;
        using (var scope = scopes.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IVaultMigrationRepository>();
            var (enabled, turningOff) = await repo.GetStateAsync(job.OrganizationId);
            if (!enabled || turningOff) return;
            users = await repo.UsersNeedingCopiesAsync(job.OrganizationId);
        }

        foreach (var userId in users)
        {
            if (ct.IsCancellationRequested) return;
            using var scope = scopes.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IVaultMigrationRepository>();
            using var _ = scope.ServiceProvider.GetRequiredService<IVaultKeyAccess>().UseKey(job.OrganizationId, job.Key);
            var (enabled, turningOff) = await repo.GetStateAsync(job.OrganizationId);
            if (!enabled || turningOff) return;
            await repo.MakeCopiesAsync(job.OrganizationId, userId);
        }
        logger.LogInformation("Payroll Vault copies made for {Count} people in {Organization}", users.Count, job.OrganizationId);
    }

    private async Task FinishTurnOffAsync(IServiceProvider services, IVaultMigrationRepository repo, string organizationId)
    {
        await repo.FinishTurnOffAsync(organizationId);
        keyStore.RemoveOrganization(organizationId);

        await services.GetRequiredService<IAuditService>().WriteAsync(new AuditEvent(
            AuditActions.PayrollVaultTurnedOff,
            "Payroll Vault turned off: every figure decrypted, the keys and recovery kit deleted",
            TargetType: "PayrollVault",
            OrganizationId: organizationId,
            ActorName: "Payroll Vault"));
    }
}
