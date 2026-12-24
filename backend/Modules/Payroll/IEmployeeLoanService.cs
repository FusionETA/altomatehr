using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// Staff loans and salary advances, repaid by deduction from payroll.
public interface IEmployeeLoanService
{
    Task<IReadOnlyList<EmployeeLoanDto>> GetAllAsync(string? employeeProfileId = null);

    Task<EmployeeLoanDto?> GetAsync(string id);

    Task<EmployeeLoanDto> CreateAsync(SaveEmployeeLoanDto dto);

    // Null when the loan does not exist. Throws PayrollLoanException when the
    // terms cannot be repaid, or when the loan has already started.
    Task<EmployeeLoanDto?> UpdateAsync(string id, SaveEmployeeLoanDto dto);

    Task<EmployeeLoanDto?> SetStatusAsync(string id, LoanStatus status);

    // Changing a loan that has started. Months with a submitted or
    // awaiting-approval run are locked; each throws PayrollLoanException with
    // the reason when the change would touch one, or not add up.
    Task<EmployeeLoanDto?> ReplanAsync(string id, ReplanLoanDto dto);
    Task<EmployeeLoanDto?> SkipMonthsAsync(string id, SkipLoanMonthsDto dto);
    Task<EmployeeLoanDto?> PauseAsync(string id, PauseLoanDto dto);
    Task<EmployeeLoanDto?> ResumeAsync(string id, ResumeLoanDto dto);

    // Money repaid outside payroll. Refused when it is more than payroll has
    // left to collect after the filed months. Null when the loan (or the
    // repayment) does not exist.
    Task<EmployeeLoanDto?> AddRepaymentAsync(string id, SaveLoanRepaymentDto dto);
    Task<EmployeeLoanDto?> RemoveRepaymentAsync(string id, string repaymentId);

    // False when it does not exist. A loan that has started repaying is
    // cancelled rather than deleted — deleting it would erase the explanation
    // for deductions already taken.
    Task<bool> DeleteAsync(string id);

    // What each employee owes this period. Keyed by employee profile id; one
    // query for the whole run.
    Task<IReadOnlyDictionary<string, LoanRepaymentsDue>> GetRepaymentsForPeriodAsync(int year, int month);

    // Each borrower's loans as they stand once this month is paid, for the
    // statement saved with their payslip. Keyed by employee profile id.
    Task<IReadOnlyDictionary<string, IReadOnlyList<LoanStatementLine>>> GetStatementsForPeriodAsync(int year, int month);

    // One person's loans as THEY see them: `released` is the months whose
    // payslips they can open. The caller decides whose — never from a request.
    Task<IReadOnlyList<MyLoanDto>> GetForBorrowerAsync(
        string employeeProfileId, IReadOnlyCollection<PayrollLoans.Period> released);
}

// One person's month: loans and advances apart, because each is its own line
// on the payslip and its own account in Xero.
public sealed record LoanRepaymentsDue(decimal Loans, decimal Advances)
{
    public decimal Total => Loans + Advances;
}
