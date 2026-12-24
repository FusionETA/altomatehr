using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll.Dtos;

// STOPPED: the company cancelled the rest, so nothing more is deducted.
public enum MyLoanState { ACTIVE, PAUSED, FINISHED, STOPPED }

// SKIPPED: nothing is taken that month. ON_HOLD: waiting for a pause to end.
public enum MyLoanMonthState { PAID, UPCOMING, SKIPPED, ON_HOLD }

// The employee's own loan or salary advance (GET /payslips/loans). No admin
// notes and no warnings — those are written for the admin.
public class MyLoanDto
{
    public string Id { get; set; } = string.Empty;
    public EmployeeLoanType Type { get; set; }
    public MyLoanState State { get; set; }
    public DateOnly? PaidOutOn { get; set; }

    public decimal PrincipalAmount { get; set; }
    // Deducted on payslips released to them.
    public decimal PaidAmount { get; set; }
    public decimal RepaidOutsideAmount { get; set; }
    public decimal RemainingAmount { get; set; }
    public int PaymentsLeft { get; set; }
    // Still owed, but no month will take it until an admin re-plans the loan:
    // they weren't on payroll in a month that had a payment.
    public decimal NotPlannedAmount { get; set; }

    // The next and last month payroll deducts. Null unless ACTIVE with one to come.
    public string? NextPeriodLabel { get; set; }
    public decimal? NextAmount { get; set; }
    public string? LastPeriodLabel { get; set; }

    public IReadOnlyList<MyLoanMonthDto> Months { get; set; } = [];
    public IReadOnlyList<MyLoanRepaymentDto> OutsideRepayments { get; set; } = [];
}

public class MyLoanMonthDto
{
    public string PeriodLabel { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public MyLoanMonthState State { get; set; }
}

public class MyLoanRepaymentDto
{
    public decimal Amount { get; set; }
    public DateOnly PaidOn { get; set; }
}
