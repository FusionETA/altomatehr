using AltomateHR.Api.Modules.Leave.Entities;

namespace AltomateHR.Api.Modules.Leave;

public interface ILeaveTypeRepository
{
    Task<List<LeaveType>> GetAllAsync();
    Task<LeaveType?> GetByIdAsync(string id);
    Task<LeaveType?> GetByCodeAsync(string code);
    Task<LeaveType> AddAsync(LeaveType type);
    Task UpdateAsync(LeaveType type);
    // Replaces the type's dated day changes with `changes` (and its loaded
    // DaysChanges with them).
    Task ReplaceDaysChangesAsync(LeaveType type, IEnumerable<LeaveTypeDaysChange> changes);
}

// Entitlement rows are read by the CRONS, which run unauthenticated — so the
// tenant filter is a no-op and these see EVERY org. That's intended: the crons
// advance accrual for the whole system. Writes must therefore set
// OrganizationId explicitly (auto-stamping is also a no-op without a caller).
public interface ILeaveEntitlementRepository
{
    Task<List<LeaveEntitlement>> GetByYearAsync(int year);
    Task<List<LeaveEntitlement>> GetForEmployeeYearAsync(string employeeId, int year);
    Task<List<LeaveEntitlement>> GetCarryExpiringAsync(DateTime asOf);
    Task AddAsync(LeaveEntitlement entitlement);
    Task SaveAsync();
}

public interface ILeaveApplicationRepository
{
    Task<List<LeaveApplication>> GetAllAsync();
    Task<LeaveApplication?> GetByIdAsync(string id);
    Task<List<LeaveApplication>> GetByEmployeeAsync(string employeeId);
    Task<LeaveApplication?> GetByXeroFileIdAsync(string xeroFileId);
    Task<LeaveApplication> AddAsync(LeaveApplication application);
    Task UpdateAsync(LeaveApplication application);

    // Saves an employee's edit of their own request — type, dates, duration,
    // days, reason and attachment, nothing else — but only while the stored
    // row is still PENDING at step 0. False when an approver acted between
    // the edit's read and this save; the stored row is then left untouched.
    // UpdateAsync writes every column unconditionally, so an approval landing
    // in that gap would otherwise be overwritten back to PENDING.
    Task<bool> SaveEditIfUntouchedAsync(LeaveApplication edited);
}

// Requests for days of an EARNED leave type. Org-scoped by the query filter.
public interface ILeaveCreditRequestRepository
{
    Task<List<LeaveCreditRequest>> GetAllAsync();
    Task<List<LeaveCreditRequest>> GetPendingAsync();
    Task<List<LeaveCreditRequest>> GetByEmployeeAsync(string employeeId);
    Task<LeaveCreditRequest?> GetByIdAsync(string id);
    Task<LeaveCreditRequest?> GetByXeroFileIdAsync(string xeroFileId);
    Task AddAsync(LeaveCreditRequest request);
    Task UpdateAsync(LeaveCreditRequest request);

    // Saves the approved request and the credit it earns in ONE write, so a
    // request can't end up approved without its days, or the reverse.
    Task ApproveWithCreditAsync(LeaveCreditRequest request, LeaveCredit credit);

    // A pending or approved request for days naming this worked date — the
    // overtime check that stops one rest day being both paid and credited.
    Task<bool> AnyLiveForWorkedDateAsync(string employeeId, DateTime workedDate);
}

// Granted days of EARNED leave types. Org-scoped by the query filter.
public interface ILeaveCreditRepository
{
    // Every credit in the org, revoked ones included (callers filter).
    Task<List<LeaveCredit>> GetAllAsync();
    Task<List<LeaveCredit>> GetByEmployeeAsync(string employeeId);
    Task<LeaveCredit?> GetByIdAsync(string id);
    Task AddAsync(LeaveCredit credit);
    Task UpdateAsync(LeaveCredit credit);
}
