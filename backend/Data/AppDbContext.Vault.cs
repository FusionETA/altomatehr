using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.PayrollVault;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AltomateHR.Api.Data;

// The Payroll Vault's two hooks into EF (PLAN.md, Step 3a):
//
//   · LOADING a protected row with a sealed blob puts the real values back on
//     it — when this request holds the company's key. Without it the row
//     keeps the 0s / empties its columns hold, and is remembered as LOCKED.
//   · SAVING a protected row of a vault company seals its protected values
//     into VaultSealed and writes the empties to their columns; the entity in
//     memory keeps the real values afterwards.
//
// Everything above the repositories sees real values and never knows. A
// company without the vault never has a sealed row, so neither hook does
// anything for it.
//
// What saving refuses (VaultLockedException → 423), rather than doing the
// damage:
//   · a change to protected values without the key — the figures would be
//     written in the clear, or a locked row's 0s written over the real ones.
// What it allows without the key:
//   · a change to a protected row's other columns (an employee's phone);
//   · a new row whose protected values are all empty (a new employee with no
//     salary yet) — nothing secret to seal; it is sealed on its next change
//     or by the encrypt job.
public partial class AppDbContext
{
    private readonly IVaultKeyAccess? _vaultKeys;

    // Rows loaded sealed but not unsealed (no key, or a blob that wouldn't
    // open). Weak, so it doesn't keep entities alive.
    private readonly ConditionalWeakTable<object, object> _vaultLocked = new();
    private static readonly object LockedMark = new();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.AddInterceptors(VaultMaterializationInterceptor.Instance);

    // True when this row was loaded with its protected values left sealed —
    // what it shows are its columns' empties, not the figures.
    public bool IsVaultLocked(object row) => _vaultLocked.TryGetValue(row, out _);

    internal void UnsealOnLoad(IVaultSealedEntity row)
    {
        var key = _vaultKeys?.KeyFor(row.OrganizationId);
        if (key is not null)
        {
            try
            {
                if (VaultSealedFields.Unseal(row, key)) return;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        // No company key — an employee, or an admin not unlocked: the row's
        // employee copy opens with the caller's own key, if the row is theirs.
        // Only tried when the copy names their public key, so loading other
        // people's rows costs nothing.
        if (row is IVaultEmployeeCopy { VaultEmployeeCopy: { } copy }
            && OwnPublicKey(row.OrganizationId) is { } own
            && VaultSealedFields.CopyPublicKey(copy) == own
            && _vaultKeys?.PersonalKeyFor(row.OrganizationId) is { } personal)
        {
            try
            {
                if (VaultSealedFields.UnsealEmployeeCopy(row, copy, personal)) return;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(personal);
            }
        }

        _vaultLocked.AddOrUpdate(row, LockedMark);
    }

    // The caller's own public key in this company (from their open personal
    // key), worked out once per context.
    private readonly Dictionary<string, string?> _ownPublicKeys = new(StringComparer.Ordinal);

    private string? OwnPublicKey(string organizationId)
    {
        if (_ownPublicKeys.TryGetValue(organizationId, out var cached)) return cached;
        var personal = _vaultKeys?.PersonalKeyFor(organizationId);
        string? own = null;
        if (personal is not null)
        {
            own = Convert.ToBase64String(VaultCrypto.PublicKeyOf(personal));
            CryptographicOperations.ZeroMemory(personal);
        }
        return _ownPublicKeys[organizationId] = own;
    }

    private sealed record SealedRow(EntityEntry Entry, List<(PropertyInfo Property, object? Value)> Values);

    private async Task<List<SealedRow>> SealForSaveAsync(bool async, CancellationToken cancellationToken)
    {
        var sealedRows = new List<SealedRow>();
        var vaultStates = new Dictionary<string, VaultState>(StringComparer.Ordinal);
        var copies = new EmployeeCopyLookup(this, async, cancellationToken);

        var entries = ChangeTracker.Entries()
            .Where(e => e.Entity is IVaultSealedEntity && e.State is EntityState.Added or EntityState.Modified)
            .ToList();

        foreach (var entry in entries)
        {
            var row = (IVaultSealedEntity)entry.Entity;
            var properties = VaultSealedFields.Of(row.GetType());
            if (properties.Count == 0) continue;

            var figuresChanged = entry.State == EntityState.Added
                || properties.Any(p => entry.Property(p.Name).IsModified);
            // Its other columns only: the blob, if any, stays as it is.
            if (!figuresChanged) continue;

            if (!vaultStates.TryGetValue(row.OrganizationId, out var state))
                vaultStates[row.OrganizationId] = state = await VaultStateAsync(row.OrganizationId, async, cancellationToken);

            var wasSealed = entry.State == EntityState.Modified
                && entry.Property(nameof(IVaultSealedEntity.VaultSealed)).OriginalValue is not null;

            // Being turned off: nothing is sealed any more. A sealed row whose
            // figures change is written back in the clear — all of them, since
            // its columns still hold empties.
            if (state.TurningOff)
            {
                if (!wasSealed) continue;
                if (IsVaultLocked(row)) throw new VaultLockedException();
                row.VaultSealed = null;
                if (row is IVaultEmployeeCopy turningOffCopy) turningOffCopy.VaultEmployeeCopy = null;
                foreach (var property in properties) entry.Property(property.Name).IsModified = true;
                continue;
            }

            if (!wasSealed && !state.On) continue;

            // New, and nothing secret on it yet: no key needed. It is sealed on
            // its next change, or by the encrypt job.
            if (entry.State == EntityState.Added
                && properties.All(p => Equals(p.GetValue(row), VaultSealedFields.EmptyValue(p))))
            {
                continue;
            }

            if (IsVaultLocked(row)) throw new VaultLockedException();
            var key = _vaultKeys?.KeyFor(row.OrganizationId) ?? throw new VaultLockedException();
            try
            {
                row.VaultSealed = VaultSealedFields.Seal(row, key);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }

            // The employee's own copy, when the row is someone's and they have
            // a key pair; otherwise none (the copies job makes it later).
            if (row is IVaultEmployeeCopy employeeCopy)
            {
                var publicKey = await copies.PublicKeyOfOwnerAsync(row);
                employeeCopy.VaultEmployeeCopy = publicKey is null
                    ? null
                    : VaultSealedFields.SealForEmployee(row, publicKey);
            }

            var values = properties.Select(p => (p, p.GetValue(row))).ToList();
            foreach (var property in properties) property.SetValue(row, VaultSealedFields.EmptyValue(property));
            sealedRows.Add(new SealedRow(entry, values));
        }

        return sealedRows;
    }

    // Whose row it is, and their public key — looked up once per save.
    private sealed class EmployeeCopyLookup(AppDbContext db, bool async, CancellationToken ct)
    {
        private readonly Dictionary<string, Dictionary<string, string>> _publicKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _payslipOwners = new(StringComparer.Ordinal);

        public async Task<string?> PublicKeyOfOwnerAsync(IVaultSealedEntity row)
        {
            var owner = row switch
            {
                Payslip p => p.UserId,
                Modules.Employees.Entities.EmployeeProfile e => e.UserId,
                PayslipLineItem li => await PayslipOwnerAsync(li.PayslipId),
                _ => null,
            };
            if (string.IsNullOrEmpty(owner)) return null;

            if (!_publicKeys.TryGetValue(row.OrganizationId, out var keys))
            {
                var query = db.VaultUserKeys.IgnoreQueryFilters().AsNoTracking()
                    .Where(k => k.OrganizationId == row.OrganizationId)
                    .Select(k => new { k.UserId, k.PublicKey });
                var list = async ? await query.ToListAsync(ct) : query.ToList();
                _publicKeys[row.OrganizationId] = keys = list.ToDictionary(k => k.UserId, k => k.PublicKey, StringComparer.Ordinal);
            }
            return keys.GetValueOrDefault(owner);
        }

        private async Task<string?> PayslipOwnerAsync(string payslipId)
        {
            if (_payslipOwners.TryGetValue(payslipId, out var cached)) return cached;
            var tracked = db.ChangeTracker.Entries<Payslip>().FirstOrDefault(e => e.Entity.Id == payslipId)?.Entity;
            string? owner;
            if (tracked is not null)
            {
                owner = tracked.UserId;
            }
            else
            {
                var query = db.Payslips.IgnoreQueryFilters().AsNoTracking()
                    .Where(p => p.Id == payslipId).Select(p => p.UserId);
                owner = async ? await query.FirstOrDefaultAsync(ct) : query.FirstOrDefault();
            }
            return _payslipOwners[payslipId] = owner;
        }
    }

    // The real values back on the entities. After a successful save they are
    // also the "original" values, so EF doesn't see them as a change to save.
    private static void RestoreAfterSave(List<SealedRow> sealedRows, bool saved)
    {
        foreach (var (entry, values) in sealedRows)
        {
            foreach (var (property, value) in values)
            {
                property.SetValue(entry.Entity, value);
                if (saved)
                {
                    var tracked = entry.Property(property.Name);
                    tracked.OriginalValue = value;
                    tracked.IsModified = false;
                }
            }
        }
    }

    private readonly record struct VaultState(bool On, bool TurningOff);

    private async Task<VaultState> VaultStateAsync(string organizationId, bool async, CancellationToken cancellationToken)
    {
        var query = Set<PayrollSettings>().IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.OrganizationId == organizationId)
            .Select(s => new VaultState(s.PayrollVaultEnabled, s.PayrollVaultTurningOff));
        return async ? await query.FirstOrDefaultAsync(cancellationToken) : query.FirstOrDefault();
    }

    private async Task<int> SaveWithVaultAsync(bool async, Func<Task<int>> save, CancellationToken cancellationToken)
    {
        StampTenant();
        var sealedRows = await SealForSaveAsync(async, cancellationToken);
        var saved = false;
        try
        {
            var count = await save();
            saved = true;
            return count;
        }
        finally
        {
            RestoreAfterSave(sealedRows, saved);
        }
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        SaveChangesAsync(acceptAllChangesOnSuccess: true, cancellationToken);

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) =>
        SaveWithVaultAsync(async: true,
            () => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken), cancellationToken);

    public override int SaveChanges() => SaveChanges(acceptAllChangesOnSuccess: true);

    public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
        SaveWithVaultAsync(async: false,
            () => Task.FromResult(base.SaveChanges(acceptAllChangesOnSuccess)), CancellationToken.None)
            .GetAwaiter().GetResult();
}

// Hands each loaded protected row with a blob to its context to unseal.
internal sealed class VaultMaterializationInterceptor : IMaterializationInterceptor
{
    public static readonly VaultMaterializationInterceptor Instance = new();

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        if (entity is IVaultSealedEntity { VaultSealed: not null } row
            && materializationData.Context is AppDbContext db)
        {
            db.UnsealOnLoad(row);
        }
        return entity;
    }
}
