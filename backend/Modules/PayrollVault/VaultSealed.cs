using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;

namespace AltomateHR.Api.Modules.PayrollVault;

// Marks a property whose value, for a company with the Payroll Vault on, is
// kept only inside the row's sealed blob (IVaultSealedEntity.VaultSealed) —
// its own column then holds the type's empty value (0, null, the default
// JSON). See VaultSealedFields and AppDbContext's vault hooks.
[AttributeUsage(AttributeTargets.Property)]
public sealed class VaultSealedAttribute : Attribute;

// A row that belongs to one employee, who gets their own sealed copy of its
// protected values: their payslips, its line items, their profile.
public interface IVaultEmployeeCopy
{
    string? VaultEmployeeCopy { get; set; }
}

// A row with protected fields. VaultSealed is null for every company without
// the vault, and for a vault company's rows not sealed yet (the encrypt job
// works through them): such a row is read as it is.
public interface IVaultSealedEntity
{
    string Id { get; }
    string OrganizationId { get; }
    string? VaultSealed { get; set; }
}

// Sealing and unsealing one row's [VaultSealed] properties. Pure: the key is a
// parameter. The blob is the properties as JSON, sealed with the company key
// under the context "{Type}:{company}:{id}" — so a blob copied onto another
// row, type or company won't open there.
public static class VaultSealedFields
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();
    private static readonly ConcurrentDictionary<Type, object> Templates = new();

    public static IReadOnlyList<PropertyInfo> Of(Type type) =>
        Properties.GetOrAdd(type, t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<VaultSealedAttribute>() is not null && p.CanRead && p.CanWrite)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray());

    public static string Context(IVaultSealedEntity row) =>
        $"{row.GetType().Name}:{row.OrganizationId}:{row.Id}";

    // The protected values as they are now, sealed. The row is not changed.
    public static string Seal(IVaultSealedEntity row, byte[] companyKey) =>
        Convert.ToBase64String(VaultCrypto.Seal(companyKey, Json(row), Context(row)));

    // The employee's copy: the same values sealed to their public key, with
    // that key in front so a stale copy (made for an old key pair) is
    // recognisable without trying to open it.
    public static string SealForEmployee(IVaultSealedEntity row, string employeePublicKey) =>
        employeePublicKey + "." + Convert.ToBase64String(
            VaultCrypto.SealTo(Convert.FromBase64String(employeePublicKey), Json(row), Context(row)));

    public static string? CopyPublicKey(string? copy)
    {
        var dot = copy?.IndexOf('.') ?? -1;
        return dot < 1 ? null : copy![..dot];
    }

    // Opens the employee's copy with their private key. False when it isn't
    // theirs or won't open.
    public static bool UnsealEmployeeCopy(IVaultSealedEntity row, string copy, byte[] employeePrivateKey)
    {
        var dot = copy.IndexOf('.');
        if (dot < 1) return false;
        byte[]? json;
        try
        {
            json = VaultCrypto.OpenWith(employeePrivateKey, Convert.FromBase64String(copy[(dot + 1)..]), Context(row));
        }
        catch (FormatException)
        {
            return false;
        }
        if (json is null) return false;
        Apply(row, json);
        return true;
    }

    private static byte[] Json(IVaultSealedEntity row) => JsonSerializer.SerializeToUtf8Bytes(
        Of(row.GetType()).ToDictionary(p => p.Name, p => p.GetValue(row), StringComparer.Ordinal));

    private static void Apply(IVaultSealedEntity row, byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var property in Of(row.GetType()))
        {
            // A field added to the type after the row was sealed keeps the
            // value its column holds.
            if (doc.RootElement.TryGetProperty(property.Name, out var value))
                property.SetValue(row, value.Deserialize(property.PropertyType));
        }
    }

    // Puts the sealed values back on the row. False — row untouched — when
    // the blob doesn't open with this key (wrong company, tampered).
    public static bool Unseal(IVaultSealedEntity row, byte[] companyKey)
    {
        if (row.VaultSealed is null) return true;

        byte[]? json;
        try
        {
            json = VaultCrypto.Open(companyKey, Convert.FromBase64String(row.VaultSealed), Context(row));
        }
        catch (FormatException)
        {
            return false;
        }
        if (json is null) return false;
        Apply(row, json);
        return true;
    }

    // The value a protected property's own column holds while it is sealed:
    // what a new instance has (0, null, "[]"), so code reading a locked row
    // sees an empty value rather than a parse error.
    public static object? EmptyValue(PropertyInfo property) =>
        property.GetValue(Templates.GetOrAdd(property.DeclaringType!, t => Activator.CreateInstance(t)!));

    public static bool IsProtected(Type type) =>
        typeof(IVaultSealedEntity).IsAssignableFrom(type) && Of(type).Count > 0;
}

// Saving a protected row of a vault company without its key — the vault is
// locked for this caller, or the row was loaded while it was. Refused rather
// than written: writing would store the figures in the clear, or the 0s a
// locked row was loaded with over the real ones.
public sealed class VaultLockedException(string? message = null, string code = VaultLockedException.Code)
    : InvalidOperationException(message ?? "Payroll is locked. Unlock it with your password to continue.")
{
    public const string Code = "payroll_vault_locked";

    // An employee's own payslips, which they can't open right now: their
    // personal key isn't open this session (a restart, a long idle, an SSO
    // sign-in), or their copies aren't made yet.
    public const string EmployeeCode = "payroll_vault_employee_locked";

    public string ErrorCode { get; } = code;

    // Reached with their own key open (the Payslips page asks for the
    // password first when it isn't): their copies just aren't made yet.
    public static VaultLockedException ForEmployee() => new(
        "Your payslips are encrypted by your company and are still being prepared for you. "
        + "Try again in a minute — if they still don't open, ask your payroll admin to open Payroll once.",
        EmployeeCode);
}
