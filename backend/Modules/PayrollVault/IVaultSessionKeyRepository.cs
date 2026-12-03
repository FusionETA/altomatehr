using AltomateHR.Api.Modules.PayrollVault.Entities;

namespace AltomateHR.Api.Modules.PayrollVault;

// Sealed session keys (VaultSessionKey). No tenant filter applies: each call
// names what it touches.
public interface IVaultSessionKeyRepository
{
    Task<List<VaultSessionKey>> GetForSessionAsync(string sessionId);

    // Insert or replace the row for this slot.
    Task SaveAsync(VaultSessionKey key);

    // Deletes rows matching every non-null part.
    Task DeleteAsync(string? organizationId, string? userId, string? sessionId, bool? personal);

    Task DeleteUnlockedBeforeAsync(DateTime cutoffUtc);

    // The session is in use: its keys' last-used time moves on.
    Task TouchAsync(string sessionId, DateTime atUtc);

    Task DeleteIdleSinceAsync(DateTime cutoffUtc);
}
