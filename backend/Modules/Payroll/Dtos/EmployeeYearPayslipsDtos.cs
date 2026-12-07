namespace AltomateHR.Api.Modules.Payroll.Dtos;

// One employee's approved payslips in a year, for the "Payslips for the year"
// download on their profile (admin side). Lists what the ZIP will hold before
// it is asked for, so an empty year says so instead of downloading nothing.
public class EmployeeYearPayslipsDto
{
    public int Year { get; set; }

    // Every year this person has an approved payslip in, newest first — the
    // year picker's choices.
    public List<int> Years { get; set; } = [];

    // The months in the ZIP, January first. One per month: a person is in at
    // most one run a month, whichever run (named or not) that is.
    public List<EmployeeYearPayslipMonthDto> Months { get; set; } = [];

    // Payslip passwords are on: each PDF opens with the person's own payslip
    // password, as their single payslip download does.
    public bool PasswordProtected { get; set; }
}

public class EmployeeYearPayslipMonthDto
{
    public int Month { get; set; }

    // "January 2026" — or "January 2026 – Workers" for a named run.
    public string PeriodLabel { get; set; } = string.Empty;

    // Brought in from the previous payroll system (YTD import). Its payslip is
    // the figures as typed, rendered the same way.
    public bool Imported { get; set; }
}
