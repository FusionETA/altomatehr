using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Payroll.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.Payroll;

public class PayslipPasswordHistoryRepository : IPayslipPasswordHistoryRepository
{
    private readonly AppDbContext _db;

    public PayslipPasswordHistoryRepository(AppDbContext db) => _db = db;

    public Task<List<PayslipPasswordHistory>> GetForProfileAsync(string employeeProfileId) =>
        _db.PayslipPasswordHistories
            .Where(h => h.EmployeeProfileId == employeeProfileId)
            .OrderByDescending(h => h.UsedUntil)
            .ToListAsync();

    public Task<PayslipPasswordHistory?> GetAsync(string employeeProfileId, string entryId) =>
        _db.PayslipPasswordHistories
            .FirstOrDefaultAsync(h => h.Id == entryId && h.EmployeeProfileId == employeeProfileId);

    public async Task AddAndTrimAsync(PayslipPasswordHistory entry, int keep)
    {
        _db.PayslipPasswordHistories.Add(entry);   // StampTenant sets OrganizationId
        await _db.SaveChangesAsync();

        var older = await _db.PayslipPasswordHistories
            .Where(h => h.EmployeeProfileId == entry.EmployeeProfileId)
            .OrderByDescending(h => h.UsedUntil)
            .Skip(keep)
            .ToListAsync();
        if (older.Count == 0) return;

        _db.PayslipPasswordHistories.RemoveRange(older);
        await _db.SaveChangesAsync();
    }
}
