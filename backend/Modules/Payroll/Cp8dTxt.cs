using System.Globalization;
using System.Text;

namespace AltomateHR.Api.Modules.Payroll;

// The two pipe-delimited files LHDN's e-CP8D upload takes: an employer master
// record (M) and the per-employee particulars (P).
//
// Pure functions over `PayrollAnnualPayload`. Unlike the monthly submission
// files these are delimited rather than fixed-width, so a short field does not
// shift the ones after it — but the COLUMN COUNT and their order are still the
// contract, and a missing column silently re-reads every later value as the
// wrong field. The tests therefore assert on split positions, not substrings.
public static class Cp8dTxt
{
    // LHDN's parsers are Windows-era and reject a file whose last line has no
    // terminator, so every row ends CRLF including the final one.
    private const string LineEnd = "\r\n";

    // ─── M — the employer master ────────────────────────────────────────

    // One line: {employerNo}|{employerName}|{year}
    public static StatutoryFileResult RenderEmployer(PayrollAnnualPayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.EmployerNo))
        {
            return StatutoryFileResult.Refused(
                "The employer's LHDN E-number is missing. Set it under Payroll Settings → "
                + "Company Info before generating the CP8D upload files.");
        }

        if (EmployerNumberProblem(payload.EmployerNo) is { } problem) return StatutoryFileResult.Refused(problem);

        var employerName = Field(payload.CompanyInfo?.EmployerName ?? payload.OrganizationName);

        var line = $"{PayrollAnnualReports.Cp8dEmployerNumber(payload.EmployerNo)}|{employerName}|{payload.Year}{LineEnd}";

        return Ok(PayrollAnnualReportKind.CP8D_EMPLOYER_TXT, payload, line);
    }

    // ─── P — the employee particulars ───────────────────────────────────

    // LHDN's "Susun Atur Maklumat C.P.8D - Pin. 2025": twenty-two pipe-
    // separated fields per employee, plus a trailing pipe. Money comes from the
    // same line-by-line figures as Form EA (FormEaLines), so an employee's EA
    // and their CP8D row can never disagree.
    //
    //    1  Name, uppercase, at most 60 characters             (mandatory)
    //    2  Income tax number (TIN), at most 11 digits; blank if none
    //    3  New IC (digits) — or the passport as written, at most 12;
    //       000000000000 if none                               (mandatory)
    //    4  Tax category 1 / 2 / 3                             (mandatory)
    //    5  Employee status 1–6                                (mandatory)
    //    6  Retirement / contract-end date, dd-MM-yyyy; the cessation date for
    //       someone who left in the year                       (mandatory)
    //    7  Tax borne by employer: 1 = yes, 2 = no             (mandatory)
    //    8  Qualifying children
    //    9  Child relief, whole ringgit
    //   10  Gross remuneration, whole ringgit: EA's TOTAL. It INCLUDES 11–13
    //       and earlier years' arrears — LHDN's Form E notes 2025, field 10:
    //       "LAYAK DIKENAKAN CUKAI TERMASUK manfaat berupa barangan, nilai
    //       tempat kediaman, skim opsyen saham pekerja, tunggakan ..."
    //   11  Benefits in kind          12  Living accommodation
    //   13  ESOS                      14  Tax-exempt allowances / perquisites (EA F)
    //   15  TP1 relief claims (whole ringgit)
    //   16  TP1 zakat, other than via salary (with sen)
    //   17  EPF, employee share (whole ringgit)
    //   18  Zakat via salary deduction (with sen)
    //   19  PCB — all MTD remitted (with sen)
    //   20  CP38 (with sen)
    //   21  Medical insurance via salary deduction — not recorded, left blank
    //   22  PERKESO via salary deduction: SOCSO (with SKBBK) and EIS
    //
    // An optional amount that is nil is left empty, as LHDN's own example
    // does; EPF and PCB are always written.
    //
    // EVERY employee paid in the year has a row, with or without a tax number
    // or PCB: LHDN asks for all of them, and leaves field 2 blank for someone
    // who has no number.
    public static StatutoryFileResult RenderEmployees(PayrollAnnualPayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.EmployerNo))
        {
            return StatutoryFileResult.Refused(
                "The employer's LHDN E-number is missing. Set it under Payroll Settings → "
                + "Company Info before generating the CP8D upload files.");
        }

        if (EmployerNumberProblem(payload.EmployerNo) is { } employerProblem)
            return StatutoryFileResult.Refused(employerProblem);

        // Checked before anything is written: one bad row has the whole upload
        // refused, and by then nobody can tell whose row it was.
        if (EmployeeProblems(payload) is { } employeeProblems)
            return StatutoryFileResult.Refused(employeeProblems);

        var builder = new StringBuilder();

        foreach (var employee in payload.Employees)
        {
            var ea = employee.Ea;
            string[] columns =
            [
                Name(employee.EmployeeName),
                TaxNumber(employee),
                IdentityNumber(employee),
                employee.Cp8dCategoryOverride
                    ?? PayrollAnnualReports.TaxCategory(
                        employee.MaritalStatus, employee.SpouseWorking, employee.QualifyingChildren),
                (employee.Cp8dStatusOverride ?? DefaultStatus).ToString(CultureInfo.InvariantCulture),
                RetirementOrCessation(employee, payload.Year),
                employee.PcbBorneByEmployer ? "1" : "2",
                employee.QualifyingChildren.ToString(CultureInfo.InvariantCulture),
                Ringgit(employee.AnnualChildRelief),
                Ringgit(ea.Total),
                OptionalRinggit(ea.B3),
                OptionalRinggit(ea.B4),
                OptionalRinggit(ea.B1e),
                OptionalRinggit(ea.F),
                OptionalRinggit(ea.D5aTp1Relief),
                OptionalSen(ea.D5bZakatSelfPaid),
                Ringgit(employee.TotalEpfEmployee),
                OptionalSen(ea.D3ZakatViaSalary),
                Sen(employee.TotalMtdRemitted),
                OptionalSen(employee.TotalCp38),
                string.Empty,
                OptionalRinggit(employee.TotalSocsoEmployee + employee.TotalEisEmployee),
            ];

            builder.Append(string.Join('|', columns)).Append('|').Append(LineEnd);
        }

        return Ok(PayrollAnnualReportKind.CP8D_EMPLOYEE_TXT, payload, builder.ToString());
    }

    // Field 5 — "Tetap" (permanent) unless recorded otherwise. The profile has
    // no employment status yet; the converter can set one per row.
    public const int DefaultStatus = 2;

    // Malaysia's statutory minimum retirement age (Minimum Retirement Age Act
    // 2012), for field 6 when no contract end is recorded.
    public const int RetirementAge = 60;

    // ─── LHDN's field limits ────────────────────────────────────────────

    private const int MaxNameLength = 60;
    private const int MaxTaxNumberLength = 11;
    private const int MaxIdentityLength = 12;

    // How many problems a refusal lists before it says "and N more".
    private const int MaxProblemsListed = 10;

    // A value that is safe between pipes: a "|" inside a name would read as a
    // field break and shift every column after it.
    private static string Field(string value) =>
        string.Join(' ', new string([.. value.Select(c => c == '|' || char.IsControl(c) ? ' ' : c)])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    // Field 1. A longer name is cut: LHDN matches on fields 2 and 3.
    private static string Name(string value)
    {
        var name = Field(value);
        return name.Length > MaxNameLength ? name[..MaxNameLength].TrimEnd() : name;
    }

    // Field 2: digits only. Unlike the monthly PCB file, "/" and "." go too.
    private static string TaxNumber(AnnualEmployeeRow e) => StatutoryFileFields.DigitsOnly(e.IncomeTaxNumber);

    private static string? EmployerNumberProblem(string employerNo) =>
        employerNo.Length <= PayrollAnnualReports.EmployerNumberLength
            ? null
            : $"The employer's LHDN E-number has {employerNo.Length} digits; LHDN's has at most "
              + $"{PayrollAnnualReports.EmployerNumberLength}. Correct it before generating the CP8D upload files.";

    // What LHDN would refuse that cannot be put right by trimming: cutting a
    // number short would file somebody else's. Names the person and what is
    // wrong, never the number itself.
    private static string? EmployeeProblems(PayrollAnnualPayload payload)
    {
        var problems = new List<string>();
        foreach (var e in payload.Employees)
        {
            var wrong = new List<string>();
            if (Name(e.EmployeeName).Length == 0) wrong.Add("no name");
            if (TaxNumber(e).Length > MaxTaxNumberLength)
                wrong.Add($"income tax number is longer than {MaxTaxNumberLength} digits");
            if (IdentityNumber(e).Length > MaxIdentityLength)
                wrong.Add($"IC / passport number is longer than {MaxIdentityLength} characters");
            if (RetirementOrCessation(e, payload.Year).Length == 0)
                wrong.Add("no date of birth or contract end date to work out the retirement date from");

            if (wrong.Count > 0) problems.Add($"{e.EmployeeName.Trim()}: {string.Join(", ", wrong)}");
        }

        if (problems.Count == 0) return null;

        var more = problems.Count > MaxProblemsListed ? $"; and {problems.Count - MaxProblemsListed} more" : "";
        return "LHDN would refuse the CP8D file. Correct these first — "
            + string.Join("; ", problems.Take(MaxProblemsListed)) + more + ".";
    }

    // Field 3: the new IC as 12 digits; a passport (or police / army number)
    // as written — stripping it to digits would file someone else's number.
    // LHDN asks for twelve zeros when there is no identity number at all.
    private static string IdentityNumber(AnnualEmployeeRow e)
    {
        var id = (e.IdNumber ?? string.Empty).Trim();
        var written = e.IdType is null or Employees.Entities.IdType.NRIC
            ? StatutoryFileFields.DigitsOnly(id)
            : new string([.. id.ToUpperInvariant().Where(char.IsLetterOrDigit)]);
        return written.Length == 0 ? "000000000000" : written;
    }

    // Field 6: a cessation in the year wins (LHDN: "isi tarikh pemberhentian
    // pada tahun saraan"); otherwise the contract end as typed; otherwise the
    // day the employee reaches the retirement age. Blank only when there is no
    // date of birth to work from, which EmployeeProblems refuses.
    private static string RetirementOrCessation(AnnualEmployeeRow e, int year)
    {
        DateTime? date = e.LeaveDate is { } left && left.Year <= year
            ? left
            : e.Cp8dRetirementDateOverride
              ?? e.DateOfBirth?.AddYears(RetirementAge);
        return date?.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture) ?? string.Empty;
    }

    // The whole-ringgit columns DROP the sen, as C.P.8D Pin. 2025 asks
    // (50,000.70 is 50000). Never rounded up.
    private static string Ringgit(decimal amount) =>
        decimal.Truncate(amount).ToString("0", CultureInfo.InvariantCulture);

    private static string OptionalRinggit(decimal amount) =>
        decimal.Truncate(amount) == 0m ? string.Empty : Ringgit(amount);

    private static string Sen(decimal amount) =>
        amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string OptionalSen(decimal amount) => amount == 0m ? string.Empty : Sen(amount);

    private static StatutoryFileResult Ok(
        PayrollAnnualReportKind kind, PayrollAnnualPayload payload, string content)
    {
        var meta = PayrollAnnualReports.All[kind];

        return new StatutoryFileResult(
            true,
            PayrollAnnualReports.FileName(kind, payload.Year, payload.EmployerNo),
            // UTF-8 without a BOM, as the previous system wrote it: a byte-order
            // mark at the head of the first field is read as part of the
            // employer number, and ASCII would turn an accented name into "?".
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content),
            meta.MimeType,
            null);
    }
}
