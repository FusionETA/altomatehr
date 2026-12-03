using System.Security.Cryptography;
using AltomateHR.Api.Modules.PayrollVault;
using AltomateHR.Api.Modules.PayrollVault.Entities;

namespace AltomateHR.Api.Tests.PayrollVault;

// Unlocked keys survive a restart: each is also kept sealed (for the
// database) under a per-session secret that only the browser's cookie holds.
public class VaultKeyStoreRestartTests
{
    private static readonly VaultSlot Company = VaultSlot.Company("org-1", "usr-1", "sess-1");
    private static readonly VaultSlot Personal = VaultSlot.Personal("org-1", "usr-1", "sess-1");

    [Fact]
    public void AnUnlockedKey_IsSealed_NeverWrittenPlain()
    {
        var store = new VaultKeyStore(new Clock());
        var key = VaultCrypto.NewKey();

        store.Put(Company, key);

        var row = Saved(store).Single();
        Assert.Equal(("org-1", "usr-1", "sess-1", false), (row.OrganizationId, row.UserId, row.SessionId, row.Personal));
        Assert.DoesNotContain(Convert.ToBase64String(key), row.SealedKey);
        Assert.NotNull(store.SecretFor("sess-1"));
    }

    [Fact]
    public void AfterARestart_TheBrowsersSecret_BringsTheKeysBack()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        var company = VaultCrypto.NewKey();
        var personal = VaultCrypto.NewKey();
        before.Put(Company, company);
        before.Put(Personal, personal);
        var secret = before.SecretFor("sess-1")!;
        var rows = Saved(before);

        var after = new VaultKeyStore(clock);   // a fresh process
        Assert.Null(after.Get(Company));

        Assert.Equal(2, after.Restore("sess-1", secret, rows));
        Assert.Equal(company, after.Get(Company));
        Assert.Equal(personal, after.Get(Personal));
        Assert.Equal(secret, after.SecretFor("sess-1"));
        // Restoring writes nothing back: the rows are already there.
        Assert.Empty(Saved(after));
    }

    [Fact]
    public void AWrongSecret_OpensNothing()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        before.Put(Company, VaultCrypto.NewKey());
        var rows = Saved(before);

        var after = new VaultKeyStore(clock);
        Assert.Equal(0, after.Restore("sess-1", Convert.ToBase64String(VaultCrypto.NewKey()), rows));
        Assert.Equal(0, after.Restore("sess-1", "not-base64!", rows));
        Assert.Null(after.Get(Company));
        Assert.Null(after.SecretFor("sess-1"));
    }

    // A sealed key moved to another session (or person) won't open there.
    [Fact]
    public void ASealedKey_OnlyOpensForItsOwnSession()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        before.Put(Company, VaultCrypto.NewKey());
        var secret = before.SecretFor("sess-1")!;
        var moved = Saved(before).Select(r => { r.SessionId = "sess-2"; return r; }).ToList();

        Assert.Equal(0, new VaultKeyStore(clock).Restore("sess-2", secret, moved));
    }

    // The 12-hour limit still counts from the original unlock.
    [Fact]
    public void AKeyPastItsLifetime_IsNotRestored()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        before.Put(Company, VaultCrypto.NewKey());
        var secret = before.SecretFor("sess-1")!;
        var rows = Saved(before);

        clock.Advance(VaultKeyStore.MaxLifetime + TimeSpan.FromMinutes(1));
        Assert.Equal(0, new VaultKeyStore(clock).Restore("sess-1", secret, rows));
    }

    // A session left idle at the restart stays locked: the restart can't
    // reopen what the 30-minute idle lock would have closed.
    [Fact]
    public void ASessionIdleAtTheRestart_IsNotRestored()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        before.Put(Company, VaultCrypto.NewKey());
        var secret = before.SecretFor("sess-1")!;
        var rows = Saved(before);

        clock.Advance(TimeSpan.FromMinutes(10));   // laptop closed…
        var after = new VaultKeyStore(clock);      // …a deploy…
        clock.Advance(TimeSpan.FromHours(5));      // …opened again hours later

        Assert.Equal(0, after.Restore("sess-1", secret, rows));
        Assert.Null(after.Get(Company));
        Assert.Contains(new VaultKeysDropped("org-1", "usr-1", "sess-1", false), Dropped(after));
    }

    // Active up to the restart (each refresh moves the copy's last-used time
    // on), it comes back — with that idle clock, not a fresh one.
    [Fact]
    public void AnActiveSession_IsRestored_WithItsIdleClockRunningOn()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        before.Put(Company, VaultCrypto.NewKey());
        var secret = before.SecretFor("sess-1")!;
        var rows = Saved(before);

        clock.Advance(TimeSpan.FromMinutes(25));
        before.TouchSession("sess-1");
        var touched = before.Changes.TryRead(out var change) ? change as VaultSessionTouched : null;
        Assert.NotNull(touched);
        foreach (var row in rows) row.LastUsedAt = touched!.AtUtc;   // what the writer does

        clock.Advance(TimeSpan.FromMinutes(20));   // 45 min after unlock, 20 after last use
        var after = new VaultKeyStore(clock);
        Assert.Equal(1, after.Restore("sess-1", secret, rows));

        clock.Advance(TimeSpan.FromMinutes(11));   // now 31 min idle
        Assert.Null(after.Get(Company));
    }

    // A session that gets a new secret (its old one lost) deletes its older
    // copies first, so it never holds copies under two secrets.
    [Fact]
    public void ANewSecret_DeletesTheSessionsOlderCopies()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        before.Put(Company, VaultCrypto.NewKey());
        _ = Saved(before);
        before.ForgetEverythingInMemory();

        before.Put(Personal, VaultCrypto.NewKey());

        var changes = new List<VaultKeyChange>();
        while (before.Changes.TryRead(out var c)) changes.Add(c);
        Assert.Equal(new VaultKeysDropped(SessionId: "sess-1"), changes[0]);
        Assert.IsType<VaultKeySealed>(changes[1]);
    }

    // A copy that won't open with the session's secret doesn't spoil the rest.
    [Fact]
    public void ACopyThatWontOpen_IsSkipped_NotTheWholeRestore()
    {
        var clock = new Clock();
        var store = new VaultKeyStore(clock);
        store.Put(Company, VaultCrypto.NewKey());
        store.Put(Personal, VaultCrypto.NewKey());
        var secret = store.SecretFor("sess-1")!;
        var rows = Saved(store);
        rows.Single(r => r.Personal).SealedKey = Convert.ToBase64String(
            VaultCrypto.Seal(VaultCrypto.NewKey(), VaultCrypto.NewKey(), "other"));

        var after = new VaultKeyStore(clock);
        Assert.Equal(1, after.Restore("sess-1", secret, rows));
        Assert.NotNull(after.Get(Company));
        Assert.Contains(new VaultKeysDropped("org-1", "usr-1", "sess-1", true), Dropped(after));
    }

    [Fact]
    public void ARefusedKey_IsLeftOut_AndItsCopyDeleted()
    {
        var clock = new Clock();
        var before = new VaultKeyStore(clock);
        before.Put(Company, VaultCrypto.NewKey());
        before.Put(Personal, VaultCrypto.NewKey());
        var secret = before.SecretFor("sess-1")!;
        var rows = Saved(before);

        var after = new VaultKeyStore(clock);
        Assert.Equal(1, after.Restore("sess-1", secret, rows, (slot, _) => slot.IsPersonal));

        Assert.Null(after.Get(Company));
        Assert.NotNull(after.Get(Personal));
        Assert.Contains(Dropped(after), d => d is { OrganizationId: "org-1", UserId: "usr-1", SessionId: "sess-1", Personal: false });
    }

    // Nothing lost → nothing restored (and the live keys aren't replaced).
    [Fact]
    public void WhileTheKeysAreStillInMemory_RestoreDoesNothing()
    {
        var store = new VaultKeyStore(new Clock());
        store.Put(Company, VaultCrypto.NewKey());
        Assert.Equal(0, store.Restore("sess-1", store.SecretFor("sess-1")!, Saved(store)));
    }

    // Every way a key ends also deletes its sealed copy — including copies of
    // sessions not back in memory yet after a restart.
    [Fact]
    public void EndingKeys_DeletesTheirCopies()
    {
        var clock = new Clock();
        var store = new VaultKeyStore(clock);
        store.Put(Company, VaultCrypto.NewKey());
        _ = Saved(store);

        store.Remove(Company);
        store.RemovePerson("org-2", "usr-9");
        store.RemoveOrganization("org-3");
        store.RemoveSession("usr-1", "sess-1");

        var dropped = Dropped(store);
        Assert.Contains(new VaultKeysDropped("org-1", "usr-1", "sess-1", false), dropped);
        Assert.Contains(new VaultKeysDropped(OrganizationId: "org-2", UserId: "usr-9"), dropped);
        Assert.Contains(new VaultKeysDropped(OrganizationId: "org-3"), dropped);
        Assert.Contains(new VaultKeysDropped(UserId: "usr-1", SessionId: "sess-1"), dropped);
        Assert.Null(store.SecretFor("sess-1"));
    }

    [Fact]
    public void AnExpiredKey_HasItsCopyDeleted_AndItsSessionSecretGoes()
    {
        var clock = new Clock();
        var store = new VaultKeyStore(clock);
        store.Put(Company, VaultCrypto.NewKey());
        _ = Saved(store);

        clock.Advance(VaultKeyStore.IdleTimeout + TimeSpan.FromMinutes(1));
        store.SweepExpired();

        Assert.Contains(new VaultKeysDropped("org-1", "usr-1", "sess-1", false), Dropped(store));
        Assert.Null(store.SecretFor("sess-1"));
    }

    private static List<VaultSessionKey> Saved(VaultKeyStore store)
    {
        var rows = new List<VaultSessionKey>();
        while (store.Changes.TryRead(out var change))
        {
            if (change is VaultKeySealed s) rows.Add(s.Key);
        }
        return rows;
    }

    private static List<VaultKeysDropped> Dropped(VaultKeyStore store)
    {
        var rows = new List<VaultKeysDropped>();
        while (store.Changes.TryRead(out var change))
        {
            if (change is VaultKeysDropped d) rows.Add(d);
        }
        return rows;
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
