using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.PayrollVault;

// Which company key, if any, this request (or job) may seal and unseal rows
// with. Read by AppDbContext as it loads and saves protected rows.
//
// Depends on nothing that needs the database — AppDbContext depends on it.
public interface IVaultKeyAccess
{
    // A copy of the key for this company (the caller may wipe it), or null.
    byte[]? KeyFor(string organizationId);

    // The caller's OWN private key in this company, open this session, or
    // null — what opens their employee copies (IVaultEmployeeCopy).
    byte[]? PersonalKeyFor(string organizationId);

    // For the encrypt / decrypt jobs, which run with no person behind the
    // request: use this key for this company until disposed.
    IDisposable UseKey(string organizationId, byte[] companyKey);
}

public sealed class VaultKeyAccess(IVaultKeyStore store, ICurrentUser currentUser) : IVaultKeyAccess
{
    private (string OrganizationId, byte[] Key)? _job;

    public byte[]? KeyFor(string organizationId)
    {
        if (_job is { } job && job.OrganizationId == organizationId) return (byte[])job.Key.Clone();

        // A person's own unlocked key, for their current company only — and
        // never in support mode, even when the same person, in the same
        // session, unlocked it as one of the company's admins.
        if (currentUser.IsSupport) return null;
        // The company key is an admin's: someone demoted mid-session loses it
        // as soon as their token says so (on its next refresh).
        if (!Common.OrgRoles.IsAdministrative(currentUser.Role)) return null;
        if (currentUser.UserId is not { } userId || currentUser.OrganizationId != organizationId) return null;
        return store.Get(VaultSlot.Company(organizationId, userId, currentUser.SessionId));
    }

    public byte[]? PersonalKeyFor(string organizationId)
    {
        if (currentUser.IsSupport) return null;
        if (currentUser.UserId is not { } userId || currentUser.OrganizationId != organizationId) return null;
        return store.Get(VaultSlot.Personal(organizationId, userId, currentUser.SessionId));
    }

    public IDisposable UseKey(string organizationId, byte[] companyKey)
    {
        _job = (organizationId, (byte[])companyKey.Clone());
        return new Release(this);
    }

    private sealed class Release(VaultKeyAccess owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner._job is { } job) System.Security.Cryptography.CryptographicOperations.ZeroMemory(job.Key);
            owner._job = null;
        }
    }
}
