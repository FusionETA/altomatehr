using System.Text;

namespace AltomateHR.Api.Modules.Payroll;

// PCB / MTD TXT — LHDN's CP39 batch submission format.
//
// One header row then one row per employee, fixed width, CRLF.
//
// HEADER (57 chars):
//   001      "H"
//   002-011  HQ employer number      10 numeric, zero-pad
//   012-021  Branch employer number  10 numeric, zero-pad
//   022-025  Deduction year          4 numeric
//   026-027  Deduction month         2 numeric, 01–12
//   028-037  Total PCB, sen          10 numeric, zero-pad
//   038-042  PCB record count        5 numeric, zero-pad
//   043-052  Total CP38, sen         10 numeric, zero-pad
//   053-057  CP38 record count       5 numeric, zero-pad
//
// DETAIL (136 chars):
//   001      "D"
//   002-011  Tax reference           10 numeric, zero-pad, no SG/OG prefix
//   012      Wife code               0, or 1–9 for a jointly-assessed wife
//   013-072  Employee name           60 alphanumeric, left
//   073-084  Old IC                  12 alphanumeric, left — blank
//   085-096  New IC                  12 numeric — blank for a foreigner
//   097-108  Passport number         12 alphanumeric — blank for a local
//   109-110  Country code            2 alpha — blank for a local
//   111-118  PCB amount, sen         8 numeric, zero-pad
//   119-126  CP38 amount, sen        8 numeric, zero-pad
//   127-136  Employee/payroll number 10 alphanumeric, left
//
// Notes carried over from the reference, all deliberate:
//
//   • Old IC is left BLANK. The code this was ported from wrote the New IC
//     into both slots, which is wrong — an employee with no old-format IC
//     would be filed as having one.
//   • The PCB field carries Pcb + VoluntaryPcb (Additional PCB), which has
//     no column of its own.
//   • CP38 is a court-ordered arrears instalment and is filed SEPARATELY
//     from PCB. A row with CP38 but no PCB still belongs in the file, which
//     is why the skip test below checks both.
public static class PcbCp39Txt
{
    public const string ContentType = "text/plain";

    private const int HeaderWidth = 57;
    private const int DetailWidth = 136;

    public static StatutoryFileResult Render(StatutoryRunPayload payload)
    {
        var employerNo = StatutoryFileFields.DigitsOnly(payload.CompanyInfo?.EmployerTin);
        if (employerNo.Length == 0)
        {
            return StatutoryFileResult.Refused(
                "Employer LHDN E-number is missing. Set it in Payroll Settings → Company Info "
                + "before generating the PCB file.");
        }

        // A seeded demo value passes the missing check and is caught only by
        // LHDN, which failed a whole submission on "No E (HQ) 1234567890 not
        // exist" — the header, so not one row but the file.
        if (StatutoryFileFields.LooksLikePlaceholderId(employerNo))
        {
            return StatutoryFileResult.Refused(
                $"Employer LHDN E-number \"{payload.CompanyInfo?.EmployerTin}\" looks like a "
                + "placeholder. Enter the real E-number in Payroll Settings → Company Info — it "
                + "goes in the file header, so LHDN rejects the whole submission rather than a row.");
        }

        // No separate HQ field is captured yet. LHDN's guidance for a
        // single-branch employer is that branch and HQ are the same number.
        var hqNo = employerNo;

        var details = new StringBuilder();
        long pcbTotalSen = 0, cp38TotalSen = 0;
        int pcbCount = 0, cp38Count = 0;

        // Collected rather than thrown on the first bad row: an admin fixing
        // nine employees should not need nine downloads to find them.
        var problems = new List<string>();

        foreach (var row in payload.Rows)
        {
            // Additional PCB has no CP39 column of its own — LHDN takes it in
            // the standard PCB field, as the previous system filed it. CP38
            // keeps its own column below.
            var pcbSen = StatutoryFileFields.ToSen(row.Payslip.Pcb + row.Payslip.VoluntaryPcb);
            var cp38Sen = StatutoryFileFields.ToSen(row.Payslip.Cp38);

            // Nothing withheld this month. Still filed — as RM 0.00 — for
            // someone who had MTD earlier in the year (a non-resident turned
            // resident whose X now covers the year's tax): LHDN's answer on
            // the 2026 MTD test is that the row "must be in text file even the
            // amount is 0". Someone never taxed this year is not subject to
            // MTD and stays out.
            if (pcbSen <= 0 && cp38Sen <= 0 && !row.HadMtdThisYear) continue;

            var refusal = Validate(row, out var taxRef, out var newIc, out var passport);
            if (refusal is not null) { problems.Add(refusal); continue; }

            // "Total MTD Records … must be tally with employees whom subject to
            // MTD" (Exhibit 5, item 7) — so a RM 0.00 row counts too.
            // A CP38-only row is not an MTD record, as before.
            var zeroMtdRow = pcbSen <= 0 && cp38Sen <= 0;
            if (pcbSen > 0 || zeroMtdRow) { pcbTotalSen += pcbSen; pcbCount++; }
            if (cp38Sen > 0) { cp38TotalSen += cp38Sen; cp38Count++; }

            var detail = new StringBuilder(DetailWidth)
                .Append('D')
                // Positions 2-12 are ONE 11-digit TIN slot. Splitting it into a
                // 10-digit reference plus a separately-derived wife code is
                // what invented digits. Validate() left-pads a 9- or 10-digit
                // IG number to 11 and never appends anything.
                .Append(taxRef)
                .Append(StatutoryFileFields.PadRight(row.EmployeeName, 60))
                .Append(StatutoryFileFields.PadRight(string.Empty, 12))   // Old IC — see above
                .Append(StatutoryFileFields.PadRight(newIc, 12))
                .Append(StatutoryFileFields.PadRight(passport, 12))
                // Country code belongs to the passport: blank for a local, as
                // the previous system filed it.
                .Append(StatutoryFileFields.PadRight(
                    IsMalaysian(row) ? string.Empty
                        : StatutoryFileFields.CountryCodeForNationality(row.Nationality), 2))
                .Append(StatutoryFileFields.PadZero(pcbSen, 8))
                .Append(StatutoryFileFields.PadZero(cp38Sen, 8))
                .Append(StatutoryFileFields.PadRight(row.EmployeeCode.Trim(), 10));

            details.Append(Exactly(detail.ToString(), DetailWidth))
                   .Append(StatutoryFileFields.LineEnding);
        }

        if (problems.Count > 0)
        {
            return StatutoryFileResult.Refused(
                $"{problems.Count} employee(s) cannot be filed:{StatutoryFileFields.LineEnding}"
                + string.Join(StatutoryFileFields.LineEnding, problems.Select(p => $"• {p}")));
        }

        // Nobody to file: everyone was RM 0.00 and none had MTD earlier in the
        // year (a part-timer run, say). The file would be a header alone with
        // a record count of 00000, which LHDN's e-PCB and the bank portals
        // (CIMB, Dec 2026) reject as "Line 1 : Line Length is too short" and
        // "PCB total record is not valid". Refuse rather than hand over a file
        // that can only bounce; in a combined download this run simply adds
        // no rows.
        if (pcbCount == 0 && cp38Count == 0)
        {
            return StatutoryFileResult.Refused(
                "No PCB or CP38 to file: nobody on this run had tax withheld, so there is no "
                + "PCB file to upload for it. LHDN rejects a file with no employee records. "
                + "If another run this month has PCB, upload that run's file.");
        }

        // The header carries the totals, so it can only be written once the
        // detail rows are known.
        var header = new StringBuilder(HeaderWidth)
            .Append('H')
            .Append(StatutoryFileFields.PadZero(hqNo, 10))
            .Append(StatutoryFileFields.PadZero(employerNo, 10))
            .Append(StatutoryFileFields.PadZero(payload.Run.PeriodYear, 4))
            .Append(payload.Run.PeriodMonth.ToString("D2"))
            .Append(StatutoryFileFields.PadZero(pcbTotalSen, 10))
            .Append(StatutoryFileFields.PadZero(pcbCount, 5))
            .Append(StatutoryFileFields.PadZero(cp38TotalSen, 10))
            .Append(StatutoryFileFields.PadZero(cp38Count, 5));

        var text = Exactly(header.ToString(), HeaderWidth)
                   + StatutoryFileFields.LineEnding
                   + details;

        // The 10-digit employer number, the month, then the year — the order of
        // LHDN MTD Spec 2026, Exhibit 4 ("xxxxxxxxxxmm_yyyy.txt") but WITHOUT
        // its underscore: the e-PCB upload refuses any name that isn't letters
        // and digits ("Please use only file name with alphanumeric
        // characters"), so the spec's underscore never got through.
        var fileName =
            $"{StatutoryFileFields.PadZero(employerNo, 10)}{payload.Run.PeriodMonth:D2}{payload.Run.PeriodYear:D4}.txt";
        return StatutoryFileResult.Text(fileName, text, ContentType);
    }

    // Null when the row can be filed. Every message names the person, because
    // the admin's next action is to open that employee's profile.
    //
    // These are checked ONLY for employees who actually have tax withheld —
    // a new joiner whose TIN has not been issued yet does not block the file
    // if nothing was deducted from them.
    private static string? Validate(
        StatutoryEmployeeRow row, out string taxRef, out string newIc, out string passport)
    {
        taxRef = StatutoryFileFields.NormaliseTaxRef(row.IncomeTaxNumber);
        newIc = IsMalaysian(row) ? StatutoryFileFields.DigitsOnly(row.IdNumber) : string.Empty;
        passport = IsMalaysian(row)
            ? string.Empty
            : StatutoryFileFields.AlphanumericOnly(row.IdNumber);

        var who = string.IsNullOrWhiteSpace(row.EmployeeCode)
            ? row.EmployeeName
            : $"{row.EmployeeName} ({row.EmployeeCode.Trim()})";

        if (taxRef.Length == 0) return $"{who} has no income tax number.";

        // Positions 2-12 are one fixed-width, 11-digit field. An IG number is
        // NOT always 11 digits: when LHDN swapped SG/OG for IG in 2023 it kept
        // the old digits, so 9- and 10-digit TINs are real (IG115002000,
        // IG4040080091). The profile keeps the TIN exactly as MyTax shows it;
        // only this file zero-pads it on the LEFT to fill the slot, which
        // leaves the number itself unchanged.
        //
        // Never on the right: the Aug 2026 rejection ("Tax Identification
        // Number ... does not exist", nine rows) came from appending a wife
        // code guessed from gender to a 10-digit TIN, shifting every digit.
        if (!taxRef.All(char.IsAsciiDigit))
        {
            return $"{who} has an income tax number with characters other than digits "
                 + $"({row.IncomeTaxNumber}); enter it exactly as MyTax shows it, e.g. IG4040080091.";
        }

        if (taxRef.Length is < MinTaxRefDigits or > TaxRefWidth)
        {
            return $"{who} has a {taxRef.Length}-digit income tax number ({row.IncomeTaxNumber}); "
                 + $"the PCB file takes {MinTaxRefDigits} to {TaxRefWidth} digits. "
                 + "Check it against MyTax.";
        }

        taxRef = taxRef.PadLeft(TaxRefWidth, '0');

        if (IsMalaysian(row) && newIc.Length == 0) return $"{who} has no IC number.";

        // A new IC is always 12 digits. A shorter one here is a passport with
        // its letter stripped, which is how a 7-digit "IC" reached LHDN.
        if (IsMalaysian(row) && newIc.Length != 12)
        {
            return $"{who} has a {newIc.Length}-digit IC number ({row.IdNumber}); a Malaysian IC "
                 + "is 12 digits. If this is a passport, set the ID type to Passport.";
        }

        if (!IsMalaysian(row) && passport.Length == 0) return $"{who} has no passport number.";
        if (string.IsNullOrWhiteSpace(row.EmployeeCode))
        {
            return $"{row.EmployeeName} has no employee number.";
        }

        return null;
    }

    // Local (New IC) vs foreign (passport + country code), by the previous
    // system's exact PCB rule: a PASSPORT id type wins, then PR or a
    // nationality of exactly "malaysian" (any case, NOT trimmed). Narrower
    // than `IsLocalOrPr`, which trims — kept apart so this file's bytes match
    // what was filed before.
    // The CP39 detail's TIN slot, and the shortest real IG number (LHDN's own
    // examples run 9 to 11 digits). Anything shorter is a typo, not a TIN.
    private const int TaxRefWidth = 11;
    private const int MinTaxRefDigits = 9;

    private static bool IsMalaysian(StatutoryEmployeeRow row) =>
        row.IdType != Employees.Entities.IdType.PASSPORT
        && (row.HasPr || (row.Nationality ?? string.Empty).ToLowerInvariant() == "malaysian");

    private static string Exactly(string line, int width) =>
        line.Length == width ? line : line.PadRight(width, ' ')[..width];
}
