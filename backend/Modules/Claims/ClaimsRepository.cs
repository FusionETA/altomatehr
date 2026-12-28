using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Claims.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.Claims;

// The ONLY place that touches the database for claims (via EF Core).
public class ClaimsRepository : IClaimsRepository
{
    private readonly AppDbContext _db;

    public ClaimsRepository(AppDbContext db) => _db = db;

    public Task<List<Claim>> GetAllAsync() => _db.Claims.ToListAsync();

    public Task<List<Claim>> GetByEmployeeIdAsync(string employeeId) =>
        _db.Claims.Where(c => c.EmployeeId == employeeId).ToListAsync();

    public Task<Claim?> GetByIdAsync(string id) =>
        _db.Claims.FirstOrDefaultAsync(c => c.Id == id);

    public async Task<Claim?> GetByReceiptUrlAsync(string receiptUrl)
    {
        var claims = await _db.Claims.ToListAsync();
        return claims.FirstOrDefault(c =>
            c.ReceiptUrl == receiptUrl || c.SupportingDocumentUrls.Contains(receiptUrl));
    }

    public async Task<Claim> AddAsync(Claim claim)
    {
        _db.Claims.Add(claim);
        await _db.SaveChangesAsync();
        return claim;
    }

    public async Task UpdateAsync(Claim claim)
    {
        _db.Claims.Update(claim);
        await _db.SaveChangesAsync();
    }

    // One guarded UPDATE on MySQL, atomic under InnoDB's row locks; the same
    // guard checked first on the in-memory provider, which can't run
    // ExecuteUpdate. As LeaveApplicationRepository.SaveEditIfUntouchedAsync.
    public async Task<bool> SaveEditIfUntouchedAsync(Claim edited)
    {
        var entry = _db.Entry(edited);
        var untouched = _db.Claims.Where(c =>
            c.Id == edited.Id
            && (c.Status == ClaimStatus.PENDING || c.Status == ClaimStatus.SUBMITTED)
            && c.CurrentStep == 0);

        if (_db.Database.IsRelational())
        {
            var affected = await untouched.ExecuteUpdateAsync(set => set
                .SetProperty(c => c.Title, edited.Title)
                .SetProperty(c => c.Description, edited.Description)
                .SetProperty(c => c.Category, edited.Category)
                .SetProperty(c => c.Amount, edited.Amount)
                .SetProperty(c => c.Currency, edited.Currency)
                .SetProperty(c => c.SpentAt, edited.SpentAt)
                .SetProperty(c => c.PayViaAccountId, edited.PayViaAccountId)
                .SetProperty(c => c.SpendingWith, edited.SpendingWith)
                .SetProperty(c => c.SpendingAt, edited.SpendingAt)
                .SetProperty(c => c.ChartOfAccountId, edited.ChartOfAccountId)
                .SetProperty(c => c.ProjectId, edited.ProjectId)
                .SetProperty(c => c.ExceedsLimit, edited.ExceedsLimit)
                .SetProperty(c => c.Distance, edited.Distance)
                .SetProperty(c => c.MileageOriginAddress, edited.MileageOriginAddress)
                .SetProperty(c => c.MileageDestinationAddress, edited.MileageDestinationAddress)
                .SetProperty(c => c.MileageRateUsed, edited.MileageRateUsed)
                .SetProperty(c => c.MileageUnitUsed, edited.MileageUnitUsed)
                .SetProperty(c => c.ReceiptUrl, edited.ReceiptUrl)
                .SetProperty(c => c.ReceiptXeroFileId, edited.ReceiptXeroFileId)
                .SetProperty(c => c.SupportingDocumentUrlsJson, edited.SupportingDocumentUrlsJson)
                .SetProperty(c => c.UpdatedAt, edited.UpdatedAt));

            // Written, or refused. Either way a later SaveChanges in this
            // request must not flush the tracked copy over the row.
            entry.State = EntityState.Detached;
            return affected > 0;
        }

        if (!await untouched.AsNoTracking().AnyAsync())
        {
            entry.State = EntityState.Detached;
            return false;
        }

        if (entry.State == EntityState.Detached) _db.Claims.Attach(edited);
        foreach (var name in EditedColumns) entry.Property(name).IsModified = true;
        await _db.SaveChangesAsync();
        return true;
    }

    private static readonly string[] EditedColumns =
    [
        nameof(Claim.Title), nameof(Claim.Description), nameof(Claim.Category),
        nameof(Claim.Amount), nameof(Claim.Currency), nameof(Claim.SpentAt),
        nameof(Claim.PayViaAccountId), nameof(Claim.SpendingWith), nameof(Claim.SpendingAt),
        nameof(Claim.ChartOfAccountId), nameof(Claim.ProjectId), nameof(Claim.ExceedsLimit),
        nameof(Claim.Distance), nameof(Claim.MileageOriginAddress),
        nameof(Claim.MileageDestinationAddress), nameof(Claim.MileageRateUsed),
        nameof(Claim.MileageUnitUsed), nameof(Claim.ReceiptUrl), nameof(Claim.ReceiptXeroFileId),
        nameof(Claim.SupportingDocumentUrlsJson), nameof(Claim.UpdatedAt),
    ];

    public async Task<bool> DeleteAsync(string id)
    {
        var claim = await _db.Claims.FindAsync(id);
        if (claim is null) return false;
        _db.Claims.Remove(claim);
        await _db.SaveChangesAsync();
        return true;
    }
}
