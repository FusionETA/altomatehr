using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// Everything the statutory file renderers need, loaded once.
//
// The renderers are pure functions over this — no EF, no clock, no HTTP —
// which is what makes byte-exact tests possible for formats that are parsed
// by column position.
public sealed record StatutoryRunPayload
{
    public required PayrollRun Run { get; init; }

    // Null when the org has never filled Company Info in. Each renderer
    // refuses with its own message naming the field it needed.
    public PayrollCompanyInfo? CompanyInfo { get; init; }

    // One row per payslip, ordered by employee code so regenerating a file
    // produces the same bytes.
    public IReadOnlyList<StatutoryEmployeeRow> Rows { get; init; } = [];
}

// One employee's payslip joined to the identity a submission needs.
//
// The MONEY comes from the payslip snapshot — that is the month's filed
// figure and must never move. The IDENTIFIERS are read LIVE from the employee
// profile, on purpose: an EPF number corrected after the run was generated is
// a correction to a fact about the person, not a change to what they were
// paid, and regenerating the file should pick it up.
public sealed record StatutoryEmployeeRow
{
    public required Payslip Payslip { get; init; }

    public required string EmployeeName { get; init; }

    // What colleagues call them (OrganizationMembership.Nickname), read live.
    // The payslip prints it beside the legal name, as Ayu Borneo asked; the
    // statutory files never use it — they carry the legal name only.
    public string? Nickname { get; init; }

    // The employer's own payroll number. LHDN requires it on every CP39 row.
    public string EmployeeCode { get; init; } = string.Empty;

    public string? IdNumber { get; init; }
    public IdType? IdType { get; init; }
    public string? EpfNumber { get; init; }
    public string? SocsoNumber { get; init; }
    public string? SsfwNumber { get; init; }
    public string? IncomeTaxNumber { get; init; }

    public string? Nationality { get; init; }
    public bool HasPr { get; init; }
    public Gender? Gender { get; init; }
    public MaritalStatus? MaritalStatus { get; init; }

    // ---- Payment ----
    // Where the net pay goes. The payment schedule and the bank file both
    // read these; a payslip shows the account masked.
    public PaymentMethod PaymentMethod { get; init; } = PaymentMethod.BANK_TRANSFER;
    public string? BankName { get; init; }
    public string? BankAccountNumber { get; init; }
    public string? BankAccountHolderName { get; init; }

    public DateTime? JoinDate { get; init; }

    // Where they work, read live like the identifiers above. Only the AB Pay
    // timesheet export uses these (its Group and Outlet columns).
    public string? Department { get; init; }
    public string? Location { get; init; }

    // PCB was withheld from them in another SUBMITTED month this year. Such an
    // employee stays "subject to MTD" in a month where the formula gives
    // RM 0.00, and LHDN wants that row in the CP39 file (MTD Testing 2026 Q4:
    // "must be in text file even the amount is 0").
    public bool HadMtdThisYear { get; init; }

    // PERKESO and LHDN both route on this: locals and PRs are keyed by IC,
    // everyone else by their SOCSO/foreign-worker number or passport.
    //
    // An explicit PASSPORT id type WINS over the nationality string. A profile
    // whose nationality still reads "Malaysian" while the id on file is a
    // passport would otherwise take the local branch and be filed with the
    // passport's digits in the IC column — LHDN rejected exactly that, a
    // 7-digit "IC" that was a passport with its letter stripped.
    public bool IsLocalOrPr =>
        IdType != Employees.Entities.IdType.PASSPORT
        && (HasPr || string.Equals(Nationality?.Trim(), "Malaysian", StringComparison.OrdinalIgnoreCase));
}

// A person's payslip password (PayslipPasswordService), or why not.
// Ok=false with no Error is "not found".
public sealed record PayslipPasswordResult(bool Ok, string? Password, string? Error)
{
    public static readonly PayslipPasswordResult NotFound = new(false, null, null);
}

// A generated file, or the reason one could not be produced.
//
// A missing IC is an admin's data problem with a specific fix, not an
// exceptional condition — so it comes back as a message naming the person,
// which the controller turns into a 409 rather than a 500.
public sealed record StatutoryFileResult(
    bool Ok, string? FileName, byte[]? Content, string? ContentType, string? Error)
{
    public static StatutoryFileResult Text(string fileName, string content, string contentType) =>
        new(true, fileName, System.Text.Encoding.UTF8.GetBytes(content), contentType, null);

    public static StatutoryFileResult Refused(string error) => new(false, null, null, null, error);

    // Set when the file is a password-protected payslip: what the employee is
    // told the password is (PayslipLock.Hint). Never the password.
    public string? PasswordHint { get; init; }
}
