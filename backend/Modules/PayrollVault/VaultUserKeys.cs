using System.Security.Cryptography;
using AltomateHR.Api.Modules.PayrollVault.Entities;

namespace AltomateHR.Api.Modules.PayrollVault;

// One person's key pair in one company's vault (VaultUserKey): made, opened
// with their password, re-locked with a new one, and given the company key.
// Pure — no database; callers save the row.
public static class VaultUserKeys
{
    public static VaultUserKey NewUserKey(string org, string userId, string password, DateTime now)
    {
        var row = new VaultUserKey { OrganizationId = org, UserId = userId, CreatedAt = now };
        ResetKeyPair(row, password, now);
        return row;
    }

    // A fresh key pair, its private key locked by `password`. Whatever access
    // the row had is gone: nothing sealed to the old public key opens any more.
    public static void ResetKeyPair(VaultUserKey row, string password, DateTime now)
    {
        var pair = VaultCrypto.NewKeyPair();
        var kdf = VaultCrypto.PasswordKdf.New();
        var passwordKey = VaultCrypto.DeriveFromPassword(password, kdf);
        try
        {
            row.PublicKey = B64(pair.PublicKey);
            row.EncryptedPrivateKey = B64(VaultCrypto.Seal(
                passwordKey, pair.PrivateKey, VaultContexts.PrivateKey(row.OrganizationId, row.UserId)));
            row.KdfSalt = B64(kdf.Salt);
            row.KdfMemoryKiB = kdf.MemoryKiB;
            row.KdfIterations = kdf.Iterations;
            row.KdfParallelism = kdf.Parallelism;
            row.WrappedCompanyKey = null;
            row.AccessGrantedById = null;
            row.AccessGrantedAt = null;
            row.UpdatedAt = now;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordKey);
            CryptographicOperations.ZeroMemory(pair.PrivateKey);
        }
    }

    public static byte[]? OpenPrivateKey(VaultUserKey row, string password)
    {
        var kdf = new VaultCrypto.PasswordKdf(
            FromB64(row.KdfSalt), row.KdfMemoryKiB, row.KdfIterations, row.KdfParallelism);
        var passwordKey = VaultCrypto.DeriveFromPassword(password, kdf);
        try
        {
            return VaultCrypto.Open(
                passwordKey, FromB64(row.EncryptedPrivateKey), VaultContexts.PrivateKey(row.OrganizationId, row.UserId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordKey);
        }
    }

    public static void Grant(VaultUserKey row, byte[] companyKey, string grantedById, DateTime now)
    {
        row.WrappedCompanyKey = B64(VaultCrypto.SealTo(
            FromB64(row.PublicKey), companyKey, VaultContexts.CompanyKey(row.OrganizationId, row.UserId)));
        row.AccessGrantedById = grantedById;
        row.AccessGrantedAt = now;
        row.UpdatedAt = now;
    }

    public static string B64(byte[] bytes) => Convert.ToBase64String(bytes);
    public static byte[] FromB64(string value) => Convert.FromBase64String(value);

    // Their password changed and they proved the old one: the SAME key pair
    // locked with the new password. Nothing sealed to their public key — the
    // company key, their employee copies — needs re-making.
    public static void Relock(VaultUserKey row, byte[] privateKey, string newPassword, DateTime now)
    {
        var kdf = VaultCrypto.PasswordKdf.New();
        var passwordKey = VaultCrypto.DeriveFromPassword(newPassword, kdf);
        try
        {
            row.EncryptedPrivateKey = B64(VaultCrypto.Seal(
                passwordKey, privateKey, VaultContexts.PrivateKey(row.OrganizationId, row.UserId)));
            row.KdfSalt = B64(kdf.Salt);
            row.KdfMemoryKiB = kdf.MemoryKiB;
            row.KdfIterations = kdf.Iterations;
            row.KdfParallelism = kdf.Parallelism;
            row.UpdatedAt = now;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordKey);
        }
    }
}
