using System.Text;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Tests.PayrollVault;

// The vault's cryptography. Known-answer values come from independent
// implementations (RFC 7748's own X25519 vectors; Argon2id from the
// reference argon2 library via argon2-cffi), so these tests check the
// algorithms are the right ones — not just that this code agrees with itself.
public class VaultCryptoTests
{
    private static byte[] Hex(string hex) => Convert.FromHexString(hex);
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    // ─── Seal / Open (AES-256-GCM) ──────────────────────────────────────

    [Fact]
    public void Seal_ThenOpen_GivesBackTheSameBytes()
    {
        var key = VaultCrypto.NewKey();
        var blob = VaultCrypto.Seal(key, Utf8("2900.00"), "Payslip.BasicPay:p-1");

        Assert.Equal("2900.00", Encoding.UTF8.GetString(VaultCrypto.Open(key, blob, "Payslip.BasicPay:p-1")!));
    }

    [Fact]
    public void Seal_TheSameValueTwice_GivesDifferentBlobs()
    {
        // Otherwise a reader of the database could tell who is paid the same.
        var key = VaultCrypto.NewKey();

        Assert.NotEqual(
            VaultCrypto.Seal(key, Utf8("2900.00"), "c"),
            VaultCrypto.Seal(key, Utf8("2900.00"), "c"));
    }

    [Fact]
    public void Open_WithTheWrongKey_IsNull()
    {
        var blob = VaultCrypto.Seal(VaultCrypto.NewKey(), Utf8("2900.00"), "c");

        Assert.Null(VaultCrypto.Open(VaultCrypto.NewKey(), blob, "c"));
    }

    // A figure copied into another person's row, or another company's, must
    // not open there.
    [Fact]
    public void Open_UnderAnotherContext_IsNull()
    {
        var key = VaultCrypto.NewKey();
        var blob = VaultCrypto.Seal(key, Utf8("2900.00"), "Payslip.BasicPay:p-1");

        Assert.Null(VaultCrypto.Open(key, blob, "Payslip.BasicPay:p-2"));
    }

    [Fact]
    public void Open_ATamperedOrTruncatedBlob_IsNull()
    {
        var key = VaultCrypto.NewKey();
        var blob = VaultCrypto.Seal(key, Utf8("2900.00"), "c");

        for (var i = 0; i < blob.Length; i++)
        {
            var tampered = (byte[])blob.Clone();
            tampered[i] ^= 0x01;
            Assert.Null(VaultCrypto.Open(key, tampered, "c"));
        }

        Assert.Null(VaultCrypto.Open(key, blob[..^1], "c"));
        Assert.Null(VaultCrypto.Open(key, [], "c"));
    }

    [Fact]
    public void Seal_RefusesAKeyOfTheWrongSize_AndAnEmptyContext()
    {
        Assert.Throws<ArgumentException>(() => VaultCrypto.Seal(new byte[16], Utf8("x"), "c"));
        Assert.Throws<ArgumentException>(() => VaultCrypto.Seal(VaultCrypto.NewKey(), Utf8("x"), ""));
    }

    // ─── Key pairs (X25519) ─────────────────────────────────────────────

    // RFC 7748 §6.1: Alice's and Bob's keys.
    [Fact]
    public void PublicKeyOf_MatchesRfc7748()
    {
        Assert.Equal(
            Hex("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"),
            VaultCrypto.PublicKeyOf(Hex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")));
        Assert.Equal(
            Hex("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f"),
            VaultCrypto.PublicKeyOf(Hex("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb")));
    }

    [Fact]
    public void SealTo_OpensOnlyWithTheRecipientsPrivateKey()
    {
        var owner = VaultCrypto.NewKeyPair();
        var someoneElse = VaultCrypto.NewKeyPair();
        var companyKey = VaultCrypto.NewKey();

        var blob = VaultCrypto.SealTo(owner.PublicKey, companyKey, "VaultUserKey.CompanyKey:o:u");

        Assert.Equal(companyKey, VaultCrypto.OpenWith(owner.PrivateKey, blob, "VaultUserKey.CompanyKey:o:u"));
        Assert.Null(VaultCrypto.OpenWith(someoneElse.PrivateKey, blob, "VaultUserKey.CompanyKey:o:u"));
        Assert.Null(VaultCrypto.OpenWith(owner.PrivateKey, blob, "VaultUserKey.CompanyKey:o:other"));
    }

    [Fact]
    public void NewKeyPair_PublicKeyBelongsToThePrivateKey()
    {
        var pair = VaultCrypto.NewKeyPair();

        Assert.Equal(pair.PublicKey, VaultCrypto.PublicKeyOf(pair.PrivateKey));
        Assert.NotEqual(pair.PublicKey, VaultCrypto.NewKeyPair().PublicKey);
    }

    [Fact]
    public void OpenWith_ATamperedBlob_IsNull()
    {
        var pair = VaultCrypto.NewKeyPair();
        var blob = VaultCrypto.SealTo(pair.PublicKey, VaultCrypto.NewKey(), "c");

        for (var i = 0; i < blob.Length; i++)
        {
            var tampered = (byte[])blob.Clone();
            tampered[i] ^= 0x01;
            Assert.Null(VaultCrypto.OpenWith(pair.PrivateKey, tampered, "c"));
        }
    }

    // A blob from one kind of sealing never opens as the other.
    [Fact]
    public void TheTwoBlobKinds_AreNotInterchangeable()
    {
        var key = VaultCrypto.NewKey();
        var pair = VaultCrypto.NewKeyPair();

        Assert.Null(VaultCrypto.OpenWith(pair.PrivateKey, VaultCrypto.Seal(key, Utf8("x"), "c"), "c"));
        Assert.Null(VaultCrypto.Open(key, VaultCrypto.SealTo(pair.PublicKey, Utf8("x"), "c"), "c"));
    }

    // The all-zero public key gives an all-zero shared secret: sealing to it
    // would lock data with a key anyone can work out.
    [Fact]
    public void SealTo_ADegeneratePublicKey_IsRefused()
    {
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(
            () => VaultCrypto.SealTo(new byte[32], Utf8("x"), "c"));
    }

    // ─── Passwords (Argon2id) ───────────────────────────────────────────

    private static readonly VaultCrypto.PasswordKdf Cheap =
        new(Utf8("altomatehr-salt!"), MemoryKiB: 1024, Iterations: 2, Parallelism: 1);

    // From the reference implementation (argon2-cffi, Type.ID): proves this
    // is Argon2id v1.3 with these parameters, not Argon2i or Argon2d.
    [Fact]
    public void DeriveFromPassword_MatchesTheReferenceArgon2id()
    {
        Assert.Equal(
            Hex("5329879272aae1258cb4a5d84bb79d5e24b19fe5be3e4a957faf0fdee7a8dfb4"),
            VaultCrypto.DeriveFromPassword("correct horse battery staple", Cheap));
    }

    [Fact]
    public void DeriveFromPassword_DependsOnThePasswordAndTheSalt()
    {
        var key = VaultCrypto.DeriveFromPassword("Password1!", Cheap);

        Assert.Equal(key, VaultCrypto.DeriveFromPassword("Password1!", Cheap));
        Assert.NotEqual(key, VaultCrypto.DeriveFromPassword("Password2!", Cheap));
        Assert.NotEqual(key, VaultCrypto.DeriveFromPassword("Password1!", Cheap with { Salt = Utf8("another-salt-16b") }));
    }

    // "é" typed as one character or as e + combining accent is the same password.
    [Fact]
    public void DeriveFromPassword_TheSamePasswordComposedDifferently_IsTheSameKey()
    {
        Assert.Equal(
            VaultCrypto.DeriveFromPassword("café", Cheap),
            VaultCrypto.DeriveFromPassword("café", Cheap));
    }

    [Fact]
    public void PasswordKdf_New_IsAFreshSaltAtFullCost()
    {
        var a = VaultCrypto.PasswordKdf.New();

        Assert.Equal(16, a.Salt.Length);
        Assert.NotEqual(a.Salt, VaultCrypto.PasswordKdf.New().Salt);
        Assert.True(a.MemoryKiB >= 19456 && a.Iterations >= 2);   // OWASP's Argon2id floor
    }

    [Fact]
    public void DeriveFromPassword_RefusesAShortSalt()
    {
        Assert.Throws<ArgumentException>(() =>
            VaultCrypto.DeriveFromPassword("x", Cheap with { Salt = new byte[8] }));
    }

    // ─── Recovery code ──────────────────────────────────────────────────

    [Fact]
    public void NewRecoveryCode_IsEightGroupsOfFour_AndDifferentEachTime()
    {
        var code = VaultCrypto.NewRecoveryCode();

        Assert.Matches("^([0-9A-HJKMNP-TV-Z]{4}-){7}[0-9A-HJKMNP-TV-Z]{4}$", code);
        Assert.NotEqual(code, VaultCrypto.NewRecoveryCode());
    }

    [Fact]
    public void RecoveryKeyFrom_IgnoresCaseSpacesDashesAndLookAlikes()
    {
        var code = VaultCrypto.NewRecoveryCode();
        var key = VaultCrypto.RecoveryKeyFrom(code)!;

        Assert.Equal(32, key.Length);
        Assert.Equal(key, VaultCrypto.RecoveryKeyFrom(code.ToLowerInvariant().Replace("-", " ")));

        // O for 0 and I / L for 1, as someone copying it off paper might.
        var misread = code.Replace('0', 'O').Replace('1', 'I');
        Assert.Equal(key, VaultCrypto.RecoveryKeyFrom(misread));
    }

    [Fact]
    public void RecoveryKeyFrom_ADifferentCode_IsADifferentKey()
    {
        Assert.NotEqual(
            VaultCrypto.RecoveryKeyFrom(VaultCrypto.NewRecoveryCode()),
            VaultCrypto.RecoveryKeyFrom(VaultCrypto.NewRecoveryCode()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("7K2M-Q9XD")]                                     // too short
    [InlineData("7K2M-Q9XD-7K2M-Q9XD-7K2M-Q9XD-7K2M-Q9XD-7")]     // too long
    [InlineData("7K2M-Q9XD-7K2M-Q9XD-7K2M-Q9XD-7K2M-Q9U!")]       // not in the alphabet
    public void RecoveryKeyFrom_SomethingThatIsntACode_IsNull(string? code)
    {
        Assert.Null(VaultCrypto.RecoveryKeyFrom(code));
    }

    // ─── Putting it together: the chain Step 2 will use ─────────────────

    // Password → private key → company key → a payroll figure; and the
    // recovery code → company key, without any password.
    [Fact]
    public void TheWholeChain_OpensWithThePassword_OrTheRecoveryCode_AndNothingElse()
    {
        const string org = "org-1", user = "user-1";
        var companyKey = VaultCrypto.NewKey();
        var figure = VaultCrypto.Seal(companyKey, Utf8("5562.53"), "Payslip.Commission:p-1");

        // Setting up an admin.
        var pair = VaultCrypto.NewKeyPair();
        var lockedPrivate = VaultCrypto.Seal(
            VaultCrypto.DeriveFromPassword("Admin-pass-1", Cheap), pair.PrivateKey, VaultContexts.PrivateKey(org, user));
        var wrapped = VaultCrypto.SealTo(pair.PublicKey, companyKey, VaultContexts.CompanyKey(org, user));

        // Unlocking with the password.
        var privateKey = VaultCrypto.Open(
            VaultCrypto.DeriveFromPassword("Admin-pass-1", Cheap), lockedPrivate, VaultContexts.PrivateKey(org, user))!;
        var unlocked = VaultCrypto.OpenWith(privateKey, wrapped, VaultContexts.CompanyKey(org, user))!;
        Assert.Equal("5562.53", Encoding.UTF8.GetString(VaultCrypto.Open(unlocked, figure, "Payslip.Commission:p-1")!));

        // A reset password can't open the old private key.
        Assert.Null(VaultCrypto.Open(
            VaultCrypto.DeriveFromPassword("Reset-pass-2", Cheap), lockedPrivate, VaultContexts.PrivateKey(org, user)));

        // The recovery code opens the company key on its own.
        var code = VaultCrypto.NewRecoveryCode();
        var recovery = VaultCrypto.Seal(VaultCrypto.RecoveryKeyFrom(code)!, companyKey, VaultContexts.Recovery(org));
        Assert.Equal(companyKey, VaultCrypto.Open(VaultCrypto.RecoveryKeyFrom(code)!, recovery, VaultContexts.Recovery(org)));
        Assert.Null(VaultCrypto.Open(VaultCrypto.RecoveryKeyFrom(VaultCrypto.NewRecoveryCode())!, recovery, VaultContexts.Recovery(org)));

        // And none of it opens for another company.
        Assert.Null(VaultCrypto.Open(VaultCrypto.RecoveryKeyFrom(code)!, recovery, VaultContexts.Recovery("org-2")));
    }

    // Stored blobs must fit their columns (MaxLength 200 for keys).
    [Fact]
    public void SealedKeys_FitTheirColumnsAsBase64()
    {
        var key = VaultCrypto.NewKey();
        var pair = VaultCrypto.NewKeyPair();

        Assert.True(Convert.ToBase64String(VaultCrypto.Seal(key, VaultCrypto.NewKey(), "c")).Length <= 200);
        Assert.True(Convert.ToBase64String(VaultCrypto.SealTo(pair.PublicKey, key, "c")).Length <= 200);
        Assert.True(Convert.ToBase64String(pair.PublicKey).Length <= 64);
    }
}
