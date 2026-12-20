using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Leave.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.Leave;

// All queries auto-scoped to the current org by the global query filter.
public class LeaveTypeRepository : ILeaveTypeRepository
{
    private readonly AppDbContext _db;

    public LeaveTypeRepository(AppDbContext db) => _db = db;

    // Every read brings the type's dated day changes with it, so any caller can
    // resolve its figure for a year (LeaveDaysSchedule.ForYear).
    private IQueryable<LeaveType> Types => _db.LeaveTypes.Include(t => t.DaysChanges);

    public Task<List<LeaveType>> GetAllAsync() =>
        Types.OrderBy(t => t.Name).ToListAsync();

    public Task<LeaveType?> GetByIdAsync(string id) =>
        Types.FirstOrDefaultAsync(t => t.Id == id);

    public Task<LeaveType?> GetByCodeAsync(string code) =>
        Types.FirstOrDefaultAsync(t => t.Code == code);

    public async Task<LeaveType> AddAsync(LeaveType type)
    {
        _db.LeaveTypes.Add(type);
        await _db.SaveChangesAsync();   // OrganizationId auto-stamped here
        return type;
    }

    public async Task UpdateAsync(LeaveType type)
    {
        _db.LeaveTypes.Update(type);
        await _db.SaveChangesAsync();
    }

    public async Task ReplaceDaysChangesAsync(LeaveType type, IEnumerable<LeaveTypeDaysChange> changes)
    {
        var existing = await _db.LeaveTypeDaysChanges.Where(c => c.LeaveTypeId == type.Id).ToListAsync();
        _db.LeaveTypeDaysChanges.RemoveRange(existing);
        type.DaysChanges.Clear();
        foreach (var change in changes)
        {
            change.LeaveTypeId = type.Id;
            change.OrganizationId = type.OrganizationId;
            _db.LeaveTypeDaysChanges.Add(change);
            // EF's fix-up adds it when the type is tracked; a detached type
            // still needs it in its list.
            if (!type.DaysChanges.Contains(change)) type.DaysChanges.Add(change);
        }
        await _db.SaveChangesAsync();
    }
}

public class LeaveApplicationRepository : ILeaveApplicationRepository
{
    private readonly AppDbContext _db;

    public LeaveApplicationRepository(AppDbContext db) => _db = db;

    public Task<List<LeaveApplication>> GetAllAsync() =>
        _db.LeaveApplications.OrderByDescending(a => a.StartDate).ToListAsync();

    public Task<LeaveApplication?> GetByIdAsync(string id) =>
        _db.LeaveApplications.FirstOrDefaultAsync(a => a.Id == id);

    public Task<List<LeaveApplication>> GetByEmployeeAsync(string employeeId) =>
        _db.LeaveApplications
            .Where(a => a.EmployeeId == employeeId)
            .OrderByDescending(a => a.StartDate)
            .ToListAsync();

    public Task<LeaveApplication?> GetByXeroFileIdAsync(string xeroFileId) =>
        _db.LeaveApplications.FirstOrDefaultAsync(a => a.XeroFileId == xeroFileId);

    public async Task<LeaveApplication> AddAsync(LeaveApplication application)
    {
        _db.LeaveApplications.Add(application);
        await _db.SaveChangesAsync();
        return application;
    }

    public async Task UpdateAsync(LeaveApplication application)
    {
        _db.LeaveApplications.Update(application);
        await _db.SaveChangesAsync();
    }

    // On MySQL this is ONE guarded UPDATE … WHERE Id AND Status = 'PENDING'
    // AND CurrentStep = 0 (ExecuteUpdateAsync), atomic under InnoDB's row
    // locks, setting only the edited columns. The EF in-memory provider can't
    // run ExecuteUpdate, so there the same guard is checked against the stored
    // row first — the same result, minus the cross-request atomicity an
    // in-memory test can't exercise anyway. Same approach as
    // OrganizationSignatureRepository.
    public async Task<bool> SaveEditIfUntouchedAsync(LeaveApplication edited)
    {
        var entry = _db.Entry(edited);
        var untouched = _db.LeaveApplications.Where(a =>
            a.Id == edited.Id && a.Status == LeaveStatus.PENDING && a.CurrentStep == 0);

        if (_db.Database.IsRelational())
        {
            var affected = await untouched.ExecuteUpdateAsync(set => set
                .SetProperty(a => a.LeaveTypeId, edited.LeaveTypeId)
                .SetProperty(a => a.StartDate, edited.StartDate)
                .SetProperty(a => a.EndDate, edited.EndDate)
                .SetProperty(a => a.Duration, edited.Duration)
                .SetProperty(a => a.TotalDays, edited.TotalDays)
                .SetProperty(a => a.Reason, edited.Reason)
                .SetProperty(a => a.XeroFileId, edited.XeroFileId)
                .SetProperty(a => a.AttachmentUrl, edited.AttachmentUrl)
                .SetProperty(a => a.AttachmentName, edited.AttachmentName)
                .SetProperty(a => a.UpdatedAt, edited.UpdatedAt));

            // The statement already wrote the row (or refused to). Either way
            // the tracked copy must never be flushed by a later SaveChanges in
            // this request — that would be the unconditional write again — so
            // it is let go; the caller keeps the object for its response.
            entry.State = EntityState.Detached;
            return affected > 0;
        }

        if (!await untouched.AsNoTracking().AnyAsync())
        {
            entry.State = EntityState.Detached;
            return false;
        }

        if (entry.State == EntityState.Detached) _db.LeaveApplications.Attach(edited);
        foreach (var name in EditedColumns) entry.Property(name).IsModified = true;
        await _db.SaveChangesAsync();
        return true;
    }

    private static readonly string[] EditedColumns =
    [
        nameof(LeaveApplication.LeaveTypeId), nameof(LeaveApplication.StartDate),
        nameof(LeaveApplication.EndDate), nameof(LeaveApplication.Duration),
        nameof(LeaveApplication.TotalDays), nameof(LeaveApplication.Reason),
        nameof(LeaveApplication.XeroFileId), nameof(LeaveApplication.AttachmentUrl),
        nameof(LeaveApplication.AttachmentName), nameof(LeaveApplication.UpdatedAt),
    ];
}

public class LeaveEntitlementRepository : ILeaveEntitlementRepository
{
    private readonly AppDbContext _db;

    public LeaveEntitlementRepository(AppDbContext db) => _db = db;

    public Task<List<LeaveEntitlement>> GetByYearAsync(int year) =>
        _db.LeaveEntitlements.Where(e => e.Year == year).ToListAsync();

    public Task<List<LeaveEntitlement>> GetForEmployeeYearAsync(string employeeId, int year) =>
        _db.LeaveEntitlements
            .Where(e => e.EmployeeId == employeeId && e.Year == year)
            .ToListAsync();

    // Carried days that have lapsed and not yet been swept.
    public Task<List<LeaveEntitlement>> GetCarryExpiringAsync(DateTime asOf) =>
        _db.LeaveEntitlements
            .Where(e => !e.CarriedExpired
                        && e.CarriedDays > 0
                        && e.CarriedExpiresAt != null
                        && e.CarriedExpiresAt <= asOf)
            .ToListAsync();

    public async Task AddAsync(LeaveEntitlement entitlement) =>
        await _db.LeaveEntitlements.AddAsync(entitlement);

    // Tracked entities are flushed in one batch — the crons touch many rows.
    public Task SaveAsync() => _db.SaveChangesAsync();
}

public class LeaveCreditRequestRepository : ILeaveCreditRequestRepository
{
    private readonly AppDbContext _db;

    public LeaveCreditRequestRepository(AppDbContext db) => _db = db;

    public Task<List<LeaveCreditRequest>> GetAllAsync() =>
        _db.LeaveCreditRequests.OrderByDescending(r => r.CreatedAt).ToListAsync();

    public Task<List<LeaveCreditRequest>> GetPendingAsync() =>
        _db.LeaveCreditRequests
            .Where(r => r.Status == LeaveStatus.PENDING)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync();

    public Task<List<LeaveCreditRequest>> GetByEmployeeAsync(string employeeId) =>
        _db.LeaveCreditRequests
            .Where(r => r.EmployeeId == employeeId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();

    public Task<LeaveCreditRequest?> GetByIdAsync(string id) =>
        _db.LeaveCreditRequests.FirstOrDefaultAsync(r => r.Id == id);

    public Task<LeaveCreditRequest?> GetByXeroFileIdAsync(string xeroFileId) =>
        _db.LeaveCreditRequests.FirstOrDefaultAsync(r => r.XeroFileId == xeroFileId);

    public async Task AddAsync(LeaveCreditRequest request)
    {
        _db.LeaveCreditRequests.Add(request);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateAsync(LeaveCreditRequest request)
    {
        _db.LeaveCreditRequests.Update(request);
        await _db.SaveChangesAsync();
    }

    public async Task ApproveWithCreditAsync(LeaveCreditRequest request, LeaveCredit credit)
    {
        _db.LeaveCreditRequests.Update(request);
        _db.LeaveCredits.Add(credit);
        await _db.SaveChangesAsync();
    }

    public Task<bool> AnyLiveForWorkedDateAsync(string employeeId, DateTime workedDate)
    {
        var day = workedDate.Date;
        // An approved request whose credit an admin took back no longer
        // claims the day: it can be paid as overtime, or asked for again.
        return _db.LeaveCreditRequests.AnyAsync(r =>
            r.EmployeeId == employeeId
            && r.WorkedDate == day
            && (r.Status == LeaveStatus.PENDING
                || (r.Status == LeaveStatus.APPROVED
                    && !_db.LeaveCredits.Any(c => c.RequestId == r.Id && c.RevokedAt != null))));
    }
}

public class LeaveCreditRepository : ILeaveCreditRepository
{
    private readonly AppDbContext _db;

    public LeaveCreditRepository(AppDbContext db) => _db = db;

    public Task<List<LeaveCredit>> GetAllAsync() =>
        _db.LeaveCredits.OrderBy(c => c.EarnedOn).ToListAsync();

    public Task<List<LeaveCredit>> GetByEmployeeAsync(string employeeId) =>
        _db.LeaveCredits
            .Where(c => c.EmployeeId == employeeId)
            .OrderBy(c => c.EarnedOn)
            .ToListAsync();

    public Task<LeaveCredit?> GetByIdAsync(string id) =>
        _db.LeaveCredits.FirstOrDefaultAsync(c => c.Id == id);

    public async Task AddAsync(LeaveCredit credit)
    {
        _db.LeaveCredits.Add(credit);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateAsync(LeaveCredit credit)
    {
        _db.LeaveCredits.Update(credit);
        await _db.SaveChangesAsync();
    }
}
