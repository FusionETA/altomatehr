using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AltomateHR.Api.Modules.PayrollVault;

// Where an UNLOCKED company key lives: this process's memory, and nowhere
// else — never the database, Redis, a cookie or a log. One entry per
// sign-in session (company + person + session), so unlocking on one device
// unlocks nothing on another. A password sign-in opens every company the
// person is in, under the same session, so a later company switch finds its
// key open.
//
// An entry ends after IdleTimeout unused or MaxLifetime after unlocking,
// whichever comes first — or when the person locks, signs out, loses access,
// or the server restarts (every deploy). Then they unlock again with their
// password. Using the app anywhere counts as use: each sign-in refresh
// (TouchSession) restarts the idle timer of the session's keys in every
// company. Ended keys are wiped from memory, not just dropped.
//
// A singleton: it must outlive the request that unlocked.
public interface IVaultKeyStore
{
    void Put(VaultSlot slot, byte[] companyKey);

    // A copy of the key (the caller may wipe it), refreshing the idle timer;
    // null when there is none or it has run out.
    byte[]? Get(VaultSlot slot);

    void Remove(VaultSlot slot);

    // Every session of one person in one company — their access was removed.
    void RemovePerson(string organizationId, string userId);

    // Every session in one company — its vault was turned off.
    void RemoveOrganization(string organizationId);

    // One sign-in session's keys, in every company — they signed out.
    void RemoveSession(string userId, string? sessionId);

    // The session is in use: its keys in every company stay open (the idle
    // timer restarts). One already ended stays ended.
    void TouchSession(string sessionId);

    // A copy of any unlocked, unexpired company key for this company (any
    // admin's session), or null. Only for starting the copies job the moment
    // someone gets a new key pair, so their payslips needn't wait for the next
    // unlock. Never handed to a request.
    byte[]? AnyCompanyKey(string organizationId);

    // Wipes every entry past its idle or lifetime limit. Run on a timer
    // (VaultKeySweeper), so an expired key doesn't wait in memory for the
    // next unlock to notice it.
    void SweepExpired();
}

public readonly record struct VaultSlot(string OrganizationId, string UserId, string SessionId)
{
    // The company key, for an admin with access.
    public static VaultSlot Company(string organizationId, string userId, string? sessionId) =>
        new(organizationId, userId, sessionId ?? "-");

    // The person's own private key — what opens their employee copies.
    public static VaultSlot Personal(string organizationId, string userId, string? sessionId) =>
        new(organizationId, userId, (sessionId ?? "-") + "#personal");
}

public sealed class VaultKeyStore(TimeProvider clock) : IVaultKeyStore
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(12);

    private sealed class Entry(byte[] key, DateTimeOffset unlockedAt)
    {
        public byte[] Key { get; } = key;
        public DateTimeOffset UnlockedAt { get; } = unlockedAt;
        public DateTimeOffset LastUsed { get; set; } = unlockedAt;
    }

    private readonly ConcurrentDictionary<VaultSlot, Entry> _entries = new();

    public void Put(VaultSlot slot, byte[] companyKey)
    {
        var entry = new Entry((byte[])companyKey.Clone(), clock.GetUtcNow());
        _entries.AddOrUpdate(slot, entry, (_, old) => { Wipe(old); return entry; });
        Sweep();
    }

    public byte[]? Get(VaultSlot slot)
    {
        if (!_entries.TryGetValue(slot, out var entry)) return null;

        var now = clock.GetUtcNow();
        if (Expired(entry, now))
        {
            Remove(slot);
            return null;
        }

        entry.LastUsed = now;
        return (byte[])entry.Key.Clone();
    }

    public void Remove(VaultSlot slot)
    {
        if (_entries.TryRemove(slot, out var entry)) Wipe(entry);
    }

    public void RemovePerson(string organizationId, string userId)
    {
        foreach (var slot in _entries.Keys)
        {
            if (slot.OrganizationId == organizationId && slot.UserId == userId) Remove(slot);
        }
    }

    public void RemoveOrganization(string organizationId)
    {
        foreach (var slot in _entries.Keys)
        {
            if (slot.OrganizationId == organizationId) Remove(slot);
        }
    }

    public void SweepExpired() => Sweep();

    public void TouchSession(string sessionId)
    {
        var now = clock.GetUtcNow();
        var personal = sessionId + "#personal";
        foreach (var (slot, entry) in _entries)
        {
            if (slot.SessionId != sessionId && slot.SessionId != personal) continue;
            if (Expired(entry, now)) Remove(slot);
            else entry.LastUsed = now;
        }
    }

    public void RemoveSession(string userId, string? sessionId)
    {
        var company = VaultSlot.Company("-", userId, sessionId).SessionId;
        var personal = VaultSlot.Personal("-", userId, sessionId).SessionId;
        foreach (var slot in _entries.Keys)
        {
            if (slot.UserId == userId && (slot.SessionId == company || slot.SessionId == personal)) Remove(slot);
        }
    }

    public byte[]? AnyCompanyKey(string organizationId)
    {
        var now = clock.GetUtcNow();
        foreach (var (slot, entry) in _entries)
        {
            if (slot.OrganizationId != organizationId || slot.SessionId.EndsWith("#personal", StringComparison.Ordinal))
                continue;
            if (Expired(entry, now)) continue;
            return (byte[])entry.Key.Clone();
        }
        return null;
    }

    // Ended entries are wiped as they're found, so a key isn't left sitting in
    // memory just because nobody asked for it again.
    private void Sweep()
    {
        var now = clock.GetUtcNow();
        foreach (var (slot, entry) in _entries)
        {
            if (Expired(entry, now)) Remove(slot);
        }
    }

    private static bool Expired(Entry entry, DateTimeOffset now) =>
        now - entry.LastUsed > IdleTimeout || now - entry.UnlockedAt > MaxLifetime;

    private static void Wipe(Entry entry) => CryptographicOperations.ZeroMemory(entry.Key);
}
