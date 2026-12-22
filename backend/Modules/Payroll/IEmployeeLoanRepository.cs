using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

public interface IEmployeeLoanRepository
{
    Task<List<EmployeeLoan>> GetAllAsync(string? employeeProfileId = null);

    Task<EmployeeLoan?> GetByIdAsync(string id);

    // Every loan in the org that can still deduct in some month — ACTIVE,
    // PAUSED, or CANCELLED from a known month — for a generation pass. One
    // query for the whole run rather than one per employee.
    Task<List<EmployeeLoan>> GetActiveAsync();

    Task<EmployeeLoan> AddAsync(EmployeeLoan loan);
    Task UpdateAsync(EmployeeLoan loan);
    Task DeleteAsync(EmployeeLoan loan);

    // The repayment and the loan's shortened (or lengthened) schedule, saved
    // together — one without the other collects the wrong amount.
    Task AddRepaymentAsync(EmployeeLoan loan, EmployeeLoanRepayment repayment);
    Task RemoveRepaymentAsync(EmployeeLoan loan, EmployeeLoanRepayment repayment);
}
