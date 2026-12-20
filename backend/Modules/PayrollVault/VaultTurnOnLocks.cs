using System.Collections.Concurrent;

namespace AltomateHR.Api.Modules.PayrollVault;

// One turn-on per company at a time (see PayrollVaultService.TurnOnAsync).
// Registered as a singleton, so the API process has one set of locks. It is
// not static: each app instance (each test host, too) gets its own, so two
// hosts that seed the same demo company don't refuse each other.
public sealed class VaultTurnOnLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public SemaphoreSlim For(string organizationId) =>
        _locks.GetOrAdd(organizationId, _ => new SemaphoreSlim(1, 1));
}
