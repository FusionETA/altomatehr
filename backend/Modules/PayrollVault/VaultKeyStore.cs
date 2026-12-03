using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using AltomateHR.Api.Modules.PayrollVault.Entities;

namespace AltomateHR.Api.Modules.PayrollVault;

// Where an UNLOCKED company key lives: this process's memory, and nowhere
// else — never the database, Redis, a cookie or a log. One entry per
// sign-in session (company + person + session), so unlocking on one device
// unlocks nothing on another. A password sign-in opens every company the
// person is in, under the same session, so a later company switch finds its
// key open.
//
// An entry ends after IdleTimeout unused or MaxLifetime after unlocking,
// whichever comes first — or when the person locks, signs out or loses
// access. Then they unlock again with their password.
//
// A server restart (every deploy) does NOT end them. Each key is also kept
// SEALED (VaultSessionKey rows, written by VaultKeyBackupWriter from Changes)
// under a per-session secret that lives only here and in that browser's
// httpOnly cookie. The browser's next /auth/refresh hands the secret back and
// Restore unseals the session's keys. The database alone opens nothing. Using the app anywhere counts as use: each sign-in refresh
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

    // ---- Surviving a restart ----

    // The session's secret (base64url) for the browser's cookie, once it has
    // any key here; null otherwise.
    string? SecretFor(string sessionId);

    // After a restart: unseals the session's keys with the secret its browser
    // sent back and puts them back, each keeping its own unlock time. Nothing
    // when the session already has keys here, or the secret is wrong. Returns
    // how many came back.
    // accept: a last check on each unsealed key (false = leave it out).
    int Restore(string sessionId, string secret, IReadOnlyList<VaultSessionKey> sealedKeys,
        Func<VaultSlot, byte[], bool>? accept = null);

    // What VaultKeyBackupWriter mirrors into the database: sealed keys to
    // save, and which to delete. Never a plain key.
    ChannelReader<VaultKeyChange> Changes { get; }
}

// A change for the database copy (VaultSessionKey).
public abstract record VaultKeyChange;

// Save this sealed key for its slot.
public sealed record VaultKeySealed(VaultSessionKey Key) : VaultKeyChange;

// The session was used at this time: its rows' LastUsedAt moves on.
public sealed record VaultSessionTouched(string SessionId, DateTime AtUtc) : VaultKeyChange;

// Delete every row matching all the non-null parts.
public sealed record VaultKeysDropped(
    string? OrganizationId = null, string? UserId = null, string? SessionId = null, bool? Personal = null) : VaultKeyChange;

public readonly record struct VaultSlot(string OrganizationId, string UserId, string SessionId)
{
    private const string PersonalSuffix = "#personal";

    public bool IsPersonal => SessionId.EndsWith(PersonalSuffix, StringComparison.Ordinal);

    // The sign-in session, without the "#personal" of a personal slot.
    public string SignInSession => IsPersonal ? SessionId[..^PersonalSuffix.Length] : SessionId;

    // The company key, for an admin with access.
    public static VaultSlot Company(string organizationId, string userId, string? sessionId) =>
        new(organizationId, userId, sessionId ?? "-");

    // The person's own private key — what opens their employee copies.
    public static VaultSlot Personal(string organizationId, string userId, string? sessionId) =>
        new(organizationId, userId, (sessionId ?? "-") + PersonalSuffix);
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

    // Per sign-in session: the secret its keys are sealed with for the
    // database copy. Also in that browser's cookie; nowhere else.
    private readonly ConcurrentDictionary<string, byte[]> _secrets = new(StringComparer.Ordinal);

    // Unbounded: a change is a few hundred bytes, and dropping a delete would
    // leave a key restorable that shouldn't be.
    private readonly Channel<VaultKeyChange> _changes =
        Channel.CreateUnbounded<VaultKeyChange>(new UnboundedChannelOptions { SingleReader = true });

    public ChannelReader<VaultKeyChange> Changes => _changes.Reader;

    public void Put(VaultSlot slot, byte[] companyKey)
    {
        var entry = new Entry((byte[])companyKey.Clone(), clock.GetUtcNow());
        _entries.AddOrUpdate(slot, entry, (_, old) => { Wipe(old); return entry; });
        Seal(slot, entry);
        Sweep();
    }

    // What a restart does to this process: every key and secret gone from
    // memory, the sealed copies in the database untouched. For tests.
    public void ForgetEverythingInMemory()
    {
        foreach (var slot in _entries.Keys) RemoveInMemory(slot);
        foreach (var session in _secrets.Keys)
        {
            if (_secrets.TryRemove(session, out var secret)) CryptographicOperations.ZeroMemory(secret);
        }
    }

    public string? SecretFor(string sessionId) =>
        _secrets.TryGetValue(sessionId, out var secret) ? Convert.ToBase64String(secret) : null;

    public int Restore(string sessionId, string secret, IReadOnlyList<VaultSessionKey> sealedKeys,
        Func<VaultSlot, byte[], bool>? accept = null)
    {
        if (_secrets.ContainsKey(sessionId)) return 0;   // keys still here — nothing was lost
        byte[] key;
        try { key = Convert.FromBase64String(secret); }
        catch (FormatException) { return 0; }
        if (key.Length != VaultCrypto.KeyBytes) return 0;

        var now = clock.GetUtcNow();
        var restored = new List<(VaultSlot Slot, Entry Entry)>();
        var unopened = new List<VaultSlot>();
        foreach (var row in sealedKeys)
        {
            if (row.SessionId != sessionId) continue;
            var slot = row.Personal
                ? VaultSlot.Personal(row.OrganizationId, row.UserId, row.SessionId)
                : VaultSlot.Company(row.OrganizationId, row.UserId, row.SessionId);
            var unlockedAt = new DateTimeOffset(DateTime.SpecifyKind(row.UnlockedAt, DateTimeKind.Utc));
            var lastUsed = new DateTimeOffset(DateTime.SpecifyKind(row.LastUsedAt, DateTimeKind.Utc));
            // Past either limit: it would have ended had the server stayed up.
            if (now - unlockedAt > MaxLifetime || now - lastUsed > IdleTimeout)
            {
                Drop(slot);
                continue;
            }

            byte[] blob;
            try { blob = Convert.FromBase64String(row.SealedKey); }
            catch (FormatException) { Drop(slot); continue; }
            var plain = VaultCrypto.Open(key, blob, Context(slot));
            // Doesn't open with this secret (an old cookie, a tampered row,
            // a copy left from an earlier secret): left out, and deleted only
            // if another of the session's keys proves the secret right.
            if (plain is null) { unopened.Add(slot); continue; }
            if (accept is not null && !accept(slot, plain))
            {
                CryptographicOperations.ZeroMemory(plain);
                Drop(slot);
                continue;
            }
            // Idle since its last known use, not reset by the restart.
            restored.Add((slot, new Entry(plain, unlockedAt) { LastUsed = lastUsed }));
        }
        if (restored.Count == 0) { CryptographicOperations.ZeroMemory(key); return 0; }
        foreach (var slot in unopened) Drop(slot);

        if (!_secrets.TryAdd(sessionId, key))
        {
            // Another request restored it first.
            WipeAll(restored);
            CryptographicOperations.ZeroMemory(key);
            return 0;
        }
        foreach (var (slot, entry) in restored)
            _entries.AddOrUpdate(slot, entry, (_, old) => { Wipe(old); return entry; });
        return restored.Count;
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
        Drop(slot);
    }

    private void Drop(VaultSlot slot) =>
        _changes.Writer.TryWrite(new VaultKeysDropped(slot.OrganizationId, slot.UserId, slot.SignInSession, slot.IsPersonal));

    // In memory AND in the database copy — including sessions whose keys
    // aren't back in memory yet after a restart.
    public void RemovePerson(string organizationId, string userId)
    {
        foreach (var slot in _entries.Keys)
        {
            if (slot.OrganizationId == organizationId && slot.UserId == userId) RemoveInMemory(slot);
        }
        _changes.Writer.TryWrite(new VaultKeysDropped(OrganizationId: organizationId, UserId: userId));
    }

    public void RemoveOrganization(string organizationId)
    {
        foreach (var slot in _entries.Keys)
        {
            if (slot.OrganizationId == organizationId) RemoveInMemory(slot);
        }
        _changes.Writer.TryWrite(new VaultKeysDropped(OrganizationId: organizationId));
    }

    public void SweepExpired() => Sweep();

    public void TouchSession(string sessionId)
    {
        var now = clock.GetUtcNow();
        var personal = sessionId + "#personal";
        var any = false;
        foreach (var (slot, entry) in _entries)
        {
            if (slot.SessionId != sessionId && slot.SessionId != personal) continue;
            if (Expired(entry, now)) Remove(slot);
            else { entry.LastUsed = now; any = true; }
        }
        // The database copy's idle clock too, so a restart can tell an
        // active session from one left idle.
        if (any) _changes.Writer.TryWrite(new VaultSessionTouched(sessionId, now.UtcDateTime));
    }

    public void RemoveSession(string userId, string? sessionId)
    {
        var company = VaultSlot.Company("-", userId, sessionId).SessionId;
        var personal = VaultSlot.Personal("-", userId, sessionId).SessionId;
        foreach (var slot in _entries.Keys)
        {
            if (slot.UserId == userId && (slot.SessionId == company || slot.SessionId == personal)) RemoveInMemory(slot);
        }
        if (_secrets.TryRemove(company, out var secret)) CryptographicOperations.ZeroMemory(secret);
        _changes.Writer.TryWrite(new VaultKeysDropped(UserId: userId, SessionId: company));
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
        // A session with no keys left needs no secret; its next key makes a
        // new one (and the browser's cookie follows on its next refresh).
        var live = _entries.Keys.Select(k => k.SignInSession).ToHashSet(StringComparer.Ordinal);
        foreach (var session in _secrets.Keys)
        {
            if (!live.Contains(session) && _secrets.TryRemove(session, out var secret))
                CryptographicOperations.ZeroMemory(secret);
        }
    }

    private void RemoveInMemory(VaultSlot slot)
    {
        if (_entries.TryRemove(slot, out var entry)) Wipe(entry);
    }

    // The database copy of a newly unlocked key, sealed with its session's
    // secret (made on the session's first key).
    private void Seal(VaultSlot slot, Entry entry)
    {
        var session = slot.SignInSession;
        var created = false;
        var secret = _secrets.GetOrAdd(session, _ => { created = true; return VaultCrypto.NewKey(); });
        // A new secret for a session that may already have copies (sealed
        // under one a restart or sweep lost): those can never open again, and
        // a mix would spoil the next restore — delete them first.
        if (created) _changes.Writer.TryWrite(new VaultKeysDropped(SessionId: session));
        var sealedKey = VaultCrypto.Seal(secret, entry.Key, Context(slot));
        _changes.Writer.TryWrite(new VaultKeySealed(new VaultSessionKey
        {
            OrganizationId = slot.OrganizationId,
            UserId = slot.UserId,
            SessionId = slot.SignInSession,
            Personal = slot.IsPersonal,
            SealedKey = Convert.ToBase64String(sealedKey),
            UnlockedAt = entry.UnlockedAt.UtcDateTime,
            LastUsedAt = entry.LastUsed.UtcDateTime,
        }));
    }

    // Names exactly whose key it is, so a sealed key can't be moved to
    // another person, company or session and still open.
    private static string Context(VaultSlot slot) =>
        $"vault-session-key:{slot.OrganizationId}:{slot.UserId}:{slot.SessionId}";

    private static void WipeAll(List<(VaultSlot Slot, Entry Entry)> entries)
    {
        foreach (var (_, entry) in entries) Wipe(entry);
    }

    private static bool Expired(Entry entry, DateTimeOffset now) =>
        now - entry.LastUsed > IdleTimeout || now - entry.UnlockedAt > MaxLifetime;

    private static void Wipe(Entry entry) => CryptographicOperations.ZeroMemory(entry.Key);
}
