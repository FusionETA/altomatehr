using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace AltomateHR.Api.Modules.PayrollVault;

// The Payroll Vault's cryptography, and nothing else: pure functions over
// bytes. No EF, no HTTP, no clock, no configuration — every key arrives as
// a parameter, so none of this can reach for a key on its own. See PLAN.md
// "Payroll Vault" for the design.
//
// The pieces, and what each is for:
//
//   · Seal / Open — AES-256-GCM under a 32-byte key. The COMPANY KEY seals
//     the payroll figures; a password- or recovery-derived key seals a
//     private key or the company key.
//   · NewKeyPair / SealTo / OpenWith — X25519. Each admin (and, for their own
//     payslips, each employee) has a key pair. SealTo locks something to a
//     person's PUBLIC key, so an owner can give a new admin the company key —
//     or the server can hand an employee their payslip — without knowing that
//     person's password. Only their private key opens it.
//   · DeriveFromPassword — Argon2id. Turns a login password into the key that
//     seals that person's private key. Slow on purpose.
//   · NewRecoveryCode / RecoveryKeyFrom — the recovery kit: a random code the
//     owner stores offline, and the key it stands for.
//
// Every sealed value carries a CONTEXT (AES-GCM associated data): a string
// naming exactly what it is and whose it is, e.g.
// "VaultUserKey.PrivateKey:{org}:{user}". A value opens only under the
// context it was sealed with, so a blob copied into another row, column or
// company is refused instead of decrypting into the wrong place.
//
// Open and OpenWith return null — never throw, never return garbage — for a
// wrong key, a wrong context, or a tampered or truncated blob. AES-GCM's tag
// is what makes "wrong" detectable.
public static class VaultCrypto
{
    public const int KeyBytes = 32;

    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    // The first byte of every blob says how it was made, so the format can
    // change later without guessing at old data.
    private const byte SealedV1 = 0x01;     // [01][nonce 12][tag 16][ciphertext]
    private const byte SealedToV1 = 0x02;   // [02][ephemeral public 32][nonce 12][tag 16][ciphertext]

    private static readonly byte[] SealToInfo = Encoding.UTF8.GetBytes("altomatehr/vault/seal-to/v1");
    private static readonly byte[] RecoveryInfo = Encoding.UTF8.GetBytes("altomatehr/vault/recovery/v1");

    // A fresh random company key (or any symmetric key).
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    // ─── Symmetric: AES-256-GCM ─────────────────────────────────────────

    public static byte[] Seal(byte[] key, ReadOnlySpan<byte> plaintext, string context)
    {
        RequireKey(key);

        var blob = new byte[1 + NonceBytes + TagBytes + plaintext.Length];
        blob[0] = SealedV1;
        var nonce = blob.AsSpan(1, NonceBytes);
        var tag = blob.AsSpan(1 + NonceBytes, TagBytes);
        var ciphertext = blob.AsSpan(1 + NonceBytes + TagBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, Aad(blob.AsSpan(0, 1), context));
        return blob;
    }

    public static byte[]? Open(byte[] key, ReadOnlySpan<byte> blob, string context)
    {
        RequireKey(key);
        if (blob.Length < 1 + NonceBytes + TagBytes || blob[0] != SealedV1) return null;

        var nonce = blob.Slice(1, NonceBytes);
        var tag = blob.Slice(1 + NonceBytes, TagBytes);
        var ciphertext = blob[(1 + NonceBytes + TagBytes)..];
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Aad(blob[..1], context));
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    // ─── Key pairs: X25519 ──────────────────────────────────────────────

    public sealed record KeyPair(byte[] PrivateKey, byte[] PublicKey);

    public static KeyPair NewKeyPair()
    {
        var secret = new X25519PrivateKeyParameters(new SecureRandom());
        return new KeyPair(secret.GetEncoded(), secret.GeneratePublicKey().GetEncoded());
    }

    // The public key that goes with a private key.
    public static byte[] PublicKeyOf(byte[] privateKey) =>
        new X25519PrivateKeyParameters(RequireKey(privateKey), 0).GeneratePublicKey().GetEncoded();

    // Lock `plaintext` so only the holder of `publicKey`'s private key can
    // open it. A throwaway key pair is made for each call; the AES key comes
    // from the X25519 secret shared between it and the recipient (HKDF-SHA256,
    // salted with both public keys so the key is tied to this pair).
    public static byte[] SealTo(byte[] publicKey, ReadOnlySpan<byte> plaintext, string context)
    {
        RequireKey(publicKey);

        var ephemeral = new X25519PrivateKeyParameters(new SecureRandom());
        var ephemeralPublic = ephemeral.GeneratePublicKey().GetEncoded();
        var aesKey = SharedKey(ephemeral, peerPublic: publicKey, ephemeralPublic, recipientPublic: publicKey)
            ?? throw new CryptographicException("That public key can't be used.");

        try
        {
            var blob = new byte[1 + KeyBytes + NonceBytes + TagBytes + plaintext.Length];
            blob[0] = SealedToV1;
            ephemeralPublic.CopyTo(blob, 1);
            var nonce = blob.AsSpan(1 + KeyBytes, NonceBytes);
            var tag = blob.AsSpan(1 + KeyBytes + NonceBytes, TagBytes);
            var ciphertext = blob.AsSpan(1 + KeyBytes + NonceBytes + TagBytes);
            RandomNumberGenerator.Fill(nonce);

            using var aes = new AesGcm(aesKey, TagBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Aad(blob.AsSpan(0, 1 + KeyBytes), context));
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    public static byte[]? OpenWith(byte[] privateKey, ReadOnlySpan<byte> blob, string context)
    {
        RequireKey(privateKey);
        if (blob.Length < 1 + KeyBytes + NonceBytes + TagBytes || blob[0] != SealedToV1) return null;

        var ephemeralPublic = blob.Slice(1, KeyBytes).ToArray();
        var secret = new X25519PrivateKeyParameters(privateKey, 0);
        var aesKey = SharedKey(secret, peerPublic: ephemeralPublic, ephemeralPublic,
            recipientPublic: secret.GeneratePublicKey().GetEncoded());
        if (aesKey is null) return null;

        var nonce = blob.Slice(1 + KeyBytes, NonceBytes);
        var tag = blob.Slice(1 + KeyBytes + NonceBytes, TagBytes);
        var ciphertext = blob[(1 + KeyBytes + NonceBytes + TagBytes)..];
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(aesKey, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Aad(blob[..(1 + KeyBytes)], context));
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    // HKDF over the X25519 shared secret between `own` and `peerPublic`.
    // Both public keys of the pair — the throwaway one in the blob and the
    // recipient's — go in the salt, so the AES key belongs to this pair only.
    // Null when the peer key is one of the few points whose shared secret is
    // all zeros (a deliberately bad key): nothing safe can come of it.
    private static byte[]? SharedKey(
        X25519PrivateKeyParameters own, byte[] peerPublic, byte[] ephemeralPublic, byte[] recipientPublic)
    {
        var shared = new byte[KeyBytes];
        try
        {
            var agreement = new X25519Agreement();
            agreement.Init(own);
            agreement.CalculateAgreement(new X25519PublicKeyParameters(peerPublic, 0), shared, 0);
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeyBytes,
                salt: [.. ephemeralPublic, .. recipientPublic], info: SealToInfo);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    // ─── Passwords: Argon2id ────────────────────────────────────────────

    // How a password became a key. Stored next to what it sealed, so the cost
    // can be raised later without breaking keys made under the old one.
    public sealed record PasswordKdf(byte[] Salt, int MemoryKiB, int Iterations, int Parallelism)
    {
        // 64 MiB, 3 passes: above OWASP's Argon2id minimum. Unlocking happens
        // once a session, so the cost is paid rarely — and an attacker with a
        // copy of the database pays it on every guess.
        public static PasswordKdf New() => new(RandomNumberGenerator.GetBytes(16), 65536, 3, 1);
    }

    public static byte[] DeriveFromPassword(string password, PasswordKdf kdf)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (kdf.Salt.Length < 16) throw new ArgumentException("The salt must be at least 16 bytes.", nameof(kdf));

        var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithSalt(kdf.Salt)
            .WithMemoryAsKB(kdf.MemoryKiB)
            .WithIterations(kdf.Iterations)
            .WithParallelism(kdf.Parallelism)
            .Build();

        var generator = new Argon2BytesGenerator();
        generator.Init(parameters);

        // NFC, so the same password typed on a Mac and on Windows (which can
        // compose accented letters differently) is the same key.
        var passwordBytes = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        var key = new byte[KeyBytes];
        try
        {
            generator.GenerateBytes(passwordBytes, key);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    // ─── Recovery code ──────────────────────────────────────────────────

    // Crockford base32: no I, L, O or U, so a code copied off paper can't be
    // misread — and RecoveryKeyFrom accepts the look-alikes anyway.
    private const string Base32 = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int RecoveryBytes = 20;   // 160 bits: far past guessing
    private const int RecoveryChars = RecoveryBytes * 8 / 5;   // 32

    // "7K2M-Q9XD-…" — eight groups of four.
    public static string NewRecoveryCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(RecoveryBytes);
        var chars = new StringBuilder(RecoveryChars + 7);
        var bits = 0;
        var value = 0;
        foreach (var b in bytes)
        {
            value = (value << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                if (chars.Length > 0 && (chars.Length + 1) % 5 == 0) chars.Append('-');
                chars.Append(Base32[(value >> bits) & 31]);
            }
        }
        return chars.ToString();
    }

    // The key a recovery code stands for, or null when it isn't one —
    // wrong length or a character that isn't in the alphabet. Case, spaces
    // and dashes don't matter. The code is 160 random bits, so a plain HKDF
    // is enough; there is no password to slow guessing down for.
    public static byte[]? RecoveryKeyFrom(string? code)
    {
        if (code is null) return null;

        var bytes = new byte[RecoveryBytes];
        var count = 0;
        var bits = 0;
        var value = 0;
        var index = 0;

        foreach (var raw in code.ToUpperInvariant())
        {
            if (raw is '-' or ' ') continue;
            var c = raw switch { 'O' => '0', 'I' or 'L' => '1', _ => raw };
            var digit = Base32.IndexOf(c);
            if (digit < 0 || ++count > RecoveryChars) return null;

            value = (value << 5) | digit;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes[index++] = (byte)(value >> bits);
                value &= (1 << bits) - 1;
            }
        }

        if (count != RecoveryChars) return null;

        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, bytes, KeyBytes, salt: [], info: RecoveryInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    // ─── Helpers ────────────────────────────────────────────────────────

    // The blob's header (version byte, and the throwaway public key for
    // SealTo) is authenticated too, so it can't be swapped either.
    private static byte[] Aad(ReadOnlySpan<byte> header, string context)
    {
        ArgumentException.ThrowIfNullOrEmpty(context);
        return [.. header, .. Encoding.UTF8.GetBytes(context)];
    }

    private static byte[] RequireKey(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeyBytes) throw new ArgumentException($"A key is {KeyBytes} bytes.", nameof(key));
        return key;
    }
}
