namespace AltomateHR.Api.Modules.PayrollVault;

// The contexts the vault's own keys are sealed under (see VaultCrypto: a
// sealed value opens only under the context it was sealed with). Built here,
// in one place, so sealing and opening can never spell one differently — and
// each names the company, and the person where there is one, so a blob moved
// to another row or company is refused.
public static class VaultContexts
{
    // The fixed value VaultCompanyKey.KeyCheck seals.
    public static readonly byte[] KeyCheckValue = "altomatehr-payroll-vault"u8.ToArray();

    public static string KeyCheck(string organizationId) =>
        $"VaultCompanyKey.KeyCheck:{Require(organizationId)}";

    public static string Recovery(string organizationId) =>
        $"VaultCompanyKey.Recovery:{Require(organizationId)}";

    public static string PrivateKey(string organizationId, string userId) =>
        $"VaultUserKey.PrivateKey:{Require(organizationId)}:{Require(userId)}";

    public static string CompanyKey(string organizationId, string userId) =>
        $"VaultUserKey.CompanyKey:{Require(organizationId)}:{Require(userId)}";

    private static string Require(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value;
    }
}
