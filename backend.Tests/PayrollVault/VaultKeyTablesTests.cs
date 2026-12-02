using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.PayrollVault.Entities;
using AltomateHR.Api.Tests.Audit;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.PayrollVault;

// The vault's key tables against a real EF context: like every tenant table,
// one company must never see another's keys — the keys are what stands
// between a company's payroll and everyone else.
public class VaultKeyTablesTests : IDisposable
{
    private readonly StubCurrentUser _currentUser = new();
    private readonly AppDbContext _db;

    public VaultKeyTablesTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"vault-keys-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, _currentUser);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task ACompanySeesOnlyItsOwnKeys()
    {
        _currentUser.OrganizationId = "org-1";
        _db.VaultCompanyKeys.Add(new VaultCompanyKey { KeyCheck = "a", RecoveryWrappedKey = "b" });
        _db.VaultUserKeys.Add(new VaultUserKey { UserId = "u-1", PublicKey = "p", EncryptedPrivateKey = "e", KdfSalt = "s" });
        await _db.SaveChangesAsync();

        _currentUser.OrganizationId = "org-2";
        Assert.Empty(await _db.VaultCompanyKeys.ToListAsync());
        Assert.Empty(await _db.VaultUserKeys.ToListAsync());

        _currentUser.OrganizationId = "org-1";
        Assert.Equal("org-1", (await _db.VaultCompanyKeys.SingleAsync()).OrganizationId);   // auto-stamped
        Assert.Equal("org-1", (await _db.VaultUserKeys.SingleAsync()).OrganizationId);
    }

    // One company key per company, one key pair per person per company.
    [Fact]
    public void TheKeysAreUniquePerCompany_AndPerPersonPerCompany()
    {
        var companyKey = _db.Model.FindEntityType(typeof(VaultCompanyKey))!;
        Assert.Contains(companyKey.GetIndexes(), i =>
            i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual([nameof(VaultCompanyKey.OrganizationId)]));

        var userKey = _db.Model.FindEntityType(typeof(VaultUserKey))!;
        Assert.Contains(userKey.GetIndexes(), i =>
            i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual(
                [nameof(VaultUserKey.OrganizationId), nameof(VaultUserKey.UserId)]));
    }
}
