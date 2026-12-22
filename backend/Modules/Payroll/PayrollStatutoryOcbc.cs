using System.Globalization;
using System.Text;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// OCBC Velocity statutory payments: the month's EPF, SOCSO, EIS and PCB paid
// from the company's OCBC account, instead of on the KWSP, PERKESO and LHDN
// portals. One fixed-width TXT per agency, laid out from OCBC's "Payment File
// Format – Statutory Payment" (KWSP format 3.0, SOCSO format 5.0, LHDN) and
// checked against OCBC's own sample files and the files Gosaas asked for
// (Dec 2026).
//
// Every record is exactly 480 characters, CRLF-terminated, ASCII:
//   01  header   — the company, its OCBC account, the debit date, the agency
//   02  detail   — one per employee with something to pay
//   99  trailer  — count and totals
//
// Numeric fields are right-justified and zero-padded, text left-justified and
// space-padded. Money is in sen with no decimal point.
//
// ── What is paid ────────────────────────────────────────────────────────
// The money is the payslip snapshot, as for the portal files.
//   EPF    employer + employee shares (whole ringgit — "cents is not
//          allowed"), and the EPF wage they were worked out on.
//   SOCSO  SOCSO employer + employee + SKBBK: one amount per person, under
//          Borang 8A. SKBBK goes to PERKESO with SOCSO and this file has no
//          column of its own for it.
//   EIS    EIS employer + employee, as its own file (SOCSO type "01").
//   PCB    PCB + Additional PCB in the PCB field, CP38 in its own — as CP39.
//
// ── Months ──────────────────────────────────────────────────────────────
// KWSP's contribution month is the month AFTER the wages (November's wages
// are December's contribution), so the EPF header carries the next month.
// SOCSO, EIS and PCB carry the wage month itself.
//
// ── Test files ──────────────────────────────────────────────────────────
// KWSP and PERKESO each want one test file accepted before the first live
// one. The admin ticks "Test file" for that; EIS and LHDN have no test file
// ("Default to N").
//
// ── Hash totals ─────────────────────────────────────────────────────────
// "Not applicable to Velocity submission": left blank, as OCBC's own LHDN
// sample leaves it.
public enum OcbcStatutoryFile
{
    Epf,
    Socso,
    Eis,
    Pcb,
}

public static class PayrollStatutoryOcbc
{
    public const string ContentType = "text/plain";

    private const int RecordWidth = 480;

    // KWSP, PERKESO and LHDN's Kuala Lumpur collection code. EPF and SOCSO
    // only take this one; LHDN also has Sabah (012) and Sarawak (013).
    private const string KualaLumpur = "014";

    public static StatutoryFileResult Render(
        StatutoryRunPayload payload,
        OcbcStatutoryFile file,
        DateTime debitDate,
        string? debitAccountNo,
        string? tapeId,
        bool testFile,
        IReadOnlyDictionary<string, IReadOnlyList<PayslipLineItem>>? lineItems = null)
    {
        var account = StatutoryFileFields.DigitsOnly(debitAccountNo);
        if (account.Length < 3 || account.Length > 20)
        {
            return StatutoryFileResult.Refused(
                "No OCBC debiting account number is set. Add it under Payroll Settings → Bank "
                + "before generating OCBC's statutory payment files.");
        }

        if (!PayrollBankFileOcbc.IsKlWorkingWeekday(debitDate))
        {
            return StatutoryFileResult.Refused(
                $"OCBC only accepts a debit date on a working day in Kuala Lumpur, and "
                + $"{debitDate:dddd d MMMM yyyy} is a weekend. Pick a weekday.");
        }

        var tape = string.IsNullOrWhiteSpace(tapeId) ? "1" : tapeId.Trim();
        if (!int.TryParse(tape, NumberStyles.None, CultureInfo.InvariantCulture, out var tapeNumber)
            || tapeNumber is < 1 or > 999)
        {
            return StatutoryFileResult.Refused(
                "The Tape ID must be a number from 001 to 999. Use a different one for each file "
                + "you send OCBC for the same debit date.");
        }

        var company = PayrollBankFileOcbc.Clean(payload.CompanyInfo?.EmployerName, 30);
        if (company.Length == 0)
        {
            return StatutoryFileResult.Refused(
                "Employer name is missing. Set it in Payroll Settings → Company Info.");
        }

        var head = new Header(
            tapeNumber,
            "00" + account[..3],   // the branch, as the GIRO salary file has it
            company,
            account,
            debitDate);

        var result = file switch
        {
            OcbcStatutoryFile.Epf => Epf(payload, head, testFile, lineItems),
            OcbcStatutoryFile.Socso => Perkeso(payload, head, eis: false, testFile),
            OcbcStatutoryFile.Eis => Perkeso(payload, head, eis: true, testFile: false),
            _ => Pcb(payload, head),
        };
        if (result.Refusal is not null) return StatutoryFileResult.Refused(result.Refusal);

        var agency = file switch
        {
            OcbcStatutoryFile.Epf => "KWSP",
            OcbcStatutoryFile.Socso => "SOCSO",
            OcbcStatutoryFile.Eis => "EIS",
            _ => "LHDN",
        };
        var test = testFile && file is OcbcStatutoryFile.Epf or OcbcStatutoryFile.Socso ? "_TEST" : "";
        var fileName =
            $"OCBC_{agency}_{payload.Run.PeriodMonth:D2}{payload.Run.PeriodYear:D4}_T{tapeNumber:D3}{test}.txt";

        var content = Encoding.ASCII.GetBytes(string.Join("\r\n", result.Records!) + "\r\n");
        return new StatutoryFileResult(true, fileName, content, ContentType, null);
    }

    private sealed record Header(int Tape, string Branch, string Company, string Account, DateTime DebitDate);

    private sealed record Lines(IReadOnlyList<string>? Records, string? Refusal)
    {
        public static Lines Refused(string why) => new(null, why);
    }

    // Positions 1-90 are the same in all four headers; only 3-22 differs
    // (KWSP's "EPF MONTHLY FORM A", filler elsewhere).
    private static string CommonHeader(Header h, string description, string applicationId) =>
        "01"
        + Text(description, 20)
        + Number(h.Tape, 3)
        + Zero(h.Branch, 5)
        + Text(h.Company, 30)
        + Zero(h.Account, 20)
        + "D"
        + " "                                   // reversal indicator, unused
        + h.DebitDate.ToString("ddMMyyyy", CultureInfo.InvariantCulture)
        + Text(applicationId, 10);

    // ── KWSP (EPF) ─────────────────────────────────────────────────────────
    private static Lines Epf(
        StatutoryRunPayload payload,
        Header h,
        bool testFile,
        IReadOnlyDictionary<string, IReadOnlyList<PayslipLineItem>>? lineItems)
    {
        var info = payload.CompanyInfo;

        var employerNo = StatutoryFileFields.DigitsOnly(info?.EpfEmployerNo);
        if (employerNo.Length == 0 || employerNo.Length > 19
            || StatutoryFileFields.LooksLikePlaceholderId(employerNo))
        {
            return Lines.Refused(employerNo.Length == 0
                ? "KWSP employer number is missing. Set it in Payroll Settings → Company Info before "
                  + "generating OCBC's EPF file."
                : $"KWSP employer number \"{info?.EpfEmployerNo}\" isn't a real one. Correct it in "
                  + "Payroll Settings → Company Info.");
        }

        if (ContactProblem(info, out var contact, out var phone) is { } contactProblem)
            return Lines.Refused(contactProblem);

        var problems = new List<string>();
        var details = new List<string>();
        long employerSen = 0, employeeSen = 0;

        foreach (var row in payload.Rows)
        {
            var p = row.Payslip;
            if (p.EpfEmployer == 0m && p.EpfEmployee == 0m) continue;

            var who = PcbCp39Txt.Who(row);
            var member = StatutoryFileFields.DigitsOnly(row.EpfNumber);
            if (string.IsNullOrWhiteSpace(row.EpfNumber))
            {
                problems.Add($"{who} has no EPF number");
                continue;
            }
            if (EpfNumberRule.Problem(row.EpfNumber) is not null || member.Length > 19)
            {
                problems.Add($"{who} has an EPF number that isn't digits only (\"{row.EpfNumber!.Trim()}\")");
                continue;
            }

            var id = StatutoryFileFields.AlphanumericOnly(row.IdNumber);
            if (id.Length == 0 || id.Length > 15)
            {
                problems.Add(id.Length == 0
                    ? $"{who} has no IC or passport number"
                    : $"{who} has an IC or passport number longer than 15 characters");
                continue;
            }

            var er = Sen(WholeRinggit(p.EpfEmployer));
            var ee = Sen(WholeRinggit(p.EpfEmployee));
            employerSen += er;
            employeeSen += ee;

            var (line1, line2) = SplitName(PayrollBankFileOcbc.Clean(row.EmployeeName, 80).ToUpperInvariant(), 40, 40);
            var wage = PayslipEpfWage.For(p, lineItems?.GetValueOrDefault(p.Id) ?? []);

            details.Add(Record(
                "02",
                Zero(member, 19),
                Text(id, 15),
                Text(line1, 40),
                Text(line2, 40),
                Text(PayrollBankFileOcbc.Clean(row.EmployeeCode, 20), 20),
                Number(er, 17),
                Number(ee, 17),
                Number(Sen(wage), 17)));
        }

        if (problems.Count > 0) return Lines.Refused(Problems("EPF", problems));
        if (details.Count == 0)
            return Lines.Refused("No EPF to pay: nobody on this run has an EPF contribution.");

        var month = new DateTime(payload.Run.PeriodYear, payload.Run.PeriodMonth, 1).AddMonths(1);
        var header = Record(
            CommonHeader(h, "EPF MONTHLY FORM A", "KWSP"),
            Zero(employerNo, 19),
            month.ToString("MMyyyy", CultureInfo.InvariantCulture),
            KualaLumpur,
            Text(contact, 40),
            Zero(phone, 20),
            "N",                                // payment indicator
            "00",                               // sequence number
            testFile ? "Y" : "N",
            Text(string.Empty, 16));            // customer's batch reference

        var trailer = Record(
            "99",
            Number(details.Count, 7),
            Number(employerSen, 17),
            Number(employeeSen, 17),
            Text(string.Empty, 20));            // hash total

        return new Lines([header, .. details, trailer], null);
    }

    // ── PERKESO (SOCSO, Borang 8A — and EIS, type 01) ───────────────────────
    private static Lines Perkeso(StatutoryRunPayload payload, Header h, bool eis, bool testFile)
    {
        var info = payload.CompanyInfo;
        var what = eis ? "EIS" : "SOCSO";

        var employerCode = StatutoryFileFields.NormaliseEmployerCode(info?.PerkesoEmployerCode);
        if (employerCode.Length == 0)
        {
            return Lines.Refused(
                $"PERKESO Employer Code is missing. Set it in Payroll Settings → Company Info before "
                + $"generating OCBC's {what} file.");
        }
        if (employerCode.Length > 12 || StatutoryFileFields.LooksLikePlaceholderId(employerCode))
        {
            return Lines.Refused(
                $"PERKESO Employer Code \"{info?.PerkesoEmployerCode}\" isn't a real one. Enter the code "
                + "from PERKESO in Payroll Settings → Company Info.");
        }

        var myCoId = StatutoryFileFields.NormaliseEmployerCode(info?.RegistrationNo);
        if (myCoId.Length > 20) myCoId = string.Empty;   // optional; never shift the columns

        var (from, to) = PeriodBounds(payload.Run);
        var problems = new List<string>();
        var details = new List<string>();
        long totalSen = 0;

        foreach (var row in payload.Rows)
        {
            var p = row.Payslip;
            var amount = eis
                ? p.EisEmployer + p.EisEmployee
                : p.SocsoEmployer + p.SocsoEmployee + p.SkbbkEmployee;
            if (amount == 0m) continue;

            // Locals and PRs by IC. Everyone else by what OCBC's spec names —
            // the Social Security Foreign Workers (SSFW) number — then the SOCSO
            // number. SSFW comes first: Gosaas keeps the passport in the SOCSO
            // field and the real PERKESO number in SSFW.
            var isLocalOrPr = StatutoryFileFields.IsMalaysianNationality(row.Nationality) || row.HasPr;
            var id = isLocalOrPr
                ? StatutoryFileFields.DigitsOnly(row.IdNumber)
                : StatutoryFileFields.AlphanumericOnly(
                    FirstNonBlank(row.SsfwNumber, row.SocsoNumber, StatutoryFileFields.DigitsOnly(row.IdNumber)));
            var who = PcbCp39Txt.Who(row);
            if (id.Length == 0 || id.Length > 12)
            {
                problems.Add(id.Length == 0
                    ? $"{who} has no {(isLocalOrPr ? "IC" : "SOCSO")} number"
                    : $"{who}'s {(isLocalOrPr ? "IC" : "SOCSO")} number is longer than 12 characters");
                continue;
            }

            // Joined this month = new (B), left this month = quit (H), with
            // that date. Anyone else is current: status blank, start date.
            var left = row.LeaveDate is { } l && l.Date >= from && l.Date <= to;
            var joined = row.JoinDate is { } j && j.Date >= from && j.Date <= to;
            var (status, date) = left ? ("H", row.LeaveDate)
                : joined ? ("B", row.JoinDate)
                : (" ", row.JoinDate);

            var sen = Sen(amount);
            totalSen += sen;
            details.Add(Record(
                "02",
                Text(string.Empty, 9),
                Text(id, 12),
                Text(PayrollBankFileOcbc.Clean(row.EmployeeName, 45), 45),
                Text(string.Empty, 4),
                Text(myCoId, 20),
                date is { } d ? d.ToString("ddMMyyyy", CultureInfo.InvariantCulture) : Text(string.Empty, 8),
                status,
                Number(sen, 14)));
        }

        if (problems.Count > 0) return Lines.Refused(Problems(what, problems));
        if (details.Count == 0)
            return Lines.Refused($"No {what} to pay: nobody on this run has a {what} contribution.");

        var header = Record(
            CommonHeader(h, string.Empty, "SOCSO"),
            Text(string.Empty, 9),
            $"{payload.Run.PeriodMonth:D2}{payload.Run.PeriodYear:D4}",
            KualaLumpur,
            testFile ? "Y" : "N",
            Text(string.Empty, 16),             // customer's batch reference
            eis ? "01" : "8A",
            Text(myCoId, 20),
            Text(employerCode, 12));

        var trailer = Record(
            "99",
            Number(details.Count, 5),
            Number(totalSen, 14),
            Text(string.Empty, 20));            // hash total

        return new Lines([header, .. details, trailer], null);
    }

    // ── LHDN (PCB / CP38) ─────────────────────────────────────────────────
    private static Lines Pcb(StatutoryRunPayload payload, Header h)
    {
        var info = payload.CompanyInfo;
        var employerNo = StatutoryFileFields.DigitsOnly(info?.EmployerTin);
        if (employerNo.Length == 0 || employerNo.Length > 10
            || StatutoryFileFields.LooksLikePlaceholderId(employerNo))
        {
            return Lines.Refused(employerNo.Length == 0
                ? "Employer LHDN E-number is missing. Set it in Payroll Settings → Company Info before "
                  + "generating OCBC's PCB file."
                : employerNo.Length > 10
                    ? $"Employer LHDN E-number \"{info?.EmployerTin}\" has {employerNo.Length} digits; an "
                      + "E-number is E followed by 10 digits. Correct it in Payroll Settings → Company Info."
                    : $"Employer LHDN E-number \"{info?.EmployerTin}\" looks like a placeholder. Enter the "
                      + "real one in Payroll Settings → Company Info.");
        }

        var problems = new List<string>();
        var details = new List<string>();
        long pcbTotal = 0, cp38Total = 0;
        int pcbCount = 0, cp38Count = 0;

        foreach (var row in payload.Rows)
        {
            var pcbSen = StatutoryFileFields.ToSen(row.Payslip.Pcb + row.Payslip.VoluntaryPcb);
            var cp38Sen = StatutoryFileFields.ToSen(row.Payslip.Cp38);
            if (pcbSen <= 0 && cp38Sen <= 0) continue;

            var who = PcbCp39Txt.Who(row);

            // OCBC's layout takes 0 for someone with no tax number yet — the
            // IC or passport identifies them.
            if (PcbCp39Txt.TaxRefSlot(row, out var taxSlot) is { } taxProblem)
            {
                problems.Add(taxProblem);
                continue;
            }

            var local = PcbCp39Txt.IsMalaysian(row);
            var newIc = local ? StatutoryFileFields.DigitsOnly(row.IdNumber) : string.Empty;
            var passport = local ? string.Empty : StatutoryFileFields.AlphanumericOnly(row.IdNumber);
            var country = local ? "MY" : StatutoryFileFields.CountryCodeForNationality(row.Nationality);
            if (local && newIc.Length != 12)
            {
                problems.Add(newIc.Length == 0
                    ? $"{who} has no IC number"
                    : $"{who} has a {newIc.Length}-digit IC number; a Malaysian IC is 12 digits");
                continue;
            }
            if (!local && (passport.Length == 0 || passport.Length > 12))
            {
                problems.Add(passport.Length == 0
                    ? $"{who} has no passport number"
                    : $"{who}'s passport number is longer than 12 characters");
                continue;
            }
            if (!local && country.Length != 2)
            {
                problems.Add($"{who} has no nationality LHDN recognises (needed for the country code)");
                continue;
            }

            if (pcbSen > 0) { pcbTotal += pcbSen; pcbCount++; }
            if (cp38Sen > 0) { cp38Total += cp38Sen; cp38Count++; }

            var (line1, line2) = SplitName(PayrollBankFileOcbc.Clean(row.EmployeeName, 60), 40, 20);
            details.Add(Record(
                "02",
                taxSlot[..10],                  // employee's LHDN number
                taxSlot[10..],                  // wife code
                Text(newIc, 12),
                Text(string.Empty, 12),         // old IC
                Text(passport, 12),
                Text(line1, 40),
                Text(line2, 20),
                Text(PayrollBankFileOcbc.Clean(row.EmployeeCode, 10), 10),
                Number(pcbSen, 8),
                Number(cp38Sen, 8),
                country));
        }

        if (problems.Count > 0) return Lines.Refused(Problems("PCB", problems));
        if (details.Count == 0)
        {
            return Lines.Refused(
                "No PCB or CP38 to pay: nobody on this run had tax withheld, so there is no PCB "
                + "file for it.");
        }

        var header = Record(
            CommonHeader(h, string.Empty, "LHDN"),
            Zero(employerNo, 10),
            Zero(employerNo, 10),               // "Input the same Ref No for both fields"
            $"{payload.Run.PeriodMonth:D2}{payload.Run.PeriodYear:D4}",
            LhdnRegion(info?.State),
            "N",                                // LHDN has no test file
            Text(string.Empty, 16));            // customer's batch reference

        var trailer = Record(
            "99",
            Number(pcbCount, 5),
            Number(pcbTotal, 10),
            Number(cp38Count, 5),
            Number(cp38Total, 10),
            Text(string.Empty, 20));            // hash total

        return new Lines([header, .. details, trailer], null);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    // KWSP's header names who to call: Form E's declarant and contact phone,
    // the same two CIMB's PCB file carries.
    private static string? ContactProblem(PayrollCompanyInfo? info, out string contact, out string phone)
    {
        contact = PayrollBankFileOcbc.Clean(info?.DeclarantName, 40);
        phone = PcbCp39Txt.CimbPhone(info?.Phone);
        if (phone.Length == 0)
        {
            return "Contact phone is missing. OCBC's EPF file carries it in the header — set it in "
                   + "Payroll Settings → Form E (LHDN) → Employer details.";
        }
        if (phone.Length > 20)
        {
            return $"Contact phone \"{info?.Phone}\" is longer than the 20 digits OCBC's EPF file takes. "
                   + "Correct it in Payroll Settings → Form E (LHDN) → Employer details.";
        }
        if (contact.Length == 0)
        {
            return "Declarant name is missing. OCBC's EPF file carries it in the header as the contact "
                   + "person — set it in Payroll Settings → Form E (LHDN) → Form E declarant and tax agent.";
        }
        return null;
    }

    // LHDN collects in three regions; a company in Sabah or Sarawak pays
    // into its own.
    private static string LhdnRegion(string? state)
    {
        var s = (state ?? string.Empty).Trim().ToLowerInvariant();
        return s.Contains("sabah") ? "012" : s.Contains("sarawak") ? "013" : KualaLumpur;
    }

    private static (DateTime From, DateTime To) PeriodBounds(PayrollRun run)
    {
        var from = new DateTime(run.PeriodYear, run.PeriodMonth, 1);
        return (from, from.AddMonths(1).AddDays(-1));
    }

    private static string Problems(string what, List<string> problems) =>
        $"OCBC's {what} file can't include: " + string.Join("; ", problems)
        + ". Fix these on each employee's profile, then download again — no need to re-run payroll.";

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    // A name too long for line 1 continues on line 2.
    private static (string, string) SplitName(string name, int first, int second) =>
        name.Length <= first
            ? (name, string.Empty)
            : (name[..first], name[first..].TrimStart() is var rest && rest.Length > second ? rest[..second] : rest);

    private static decimal WholeRinggit(decimal amount) =>
        Math.Round(amount, 0, MidpointRounding.AwayFromZero);

    private static long Sen(decimal ringgit) => StatutoryFileFields.ToSen(ringgit);

    private static string Record(params string[] fields) =>
        string.Concat(fields).PadRight(RecordWidth);

    private static string Text(string? value, int width) => StatutoryFileFields.PadRight(value, width);

    private static string Zero(string value, int width) => StatutoryFileFields.PadZero(value, width);

    private static string Number(long value, int width) => StatutoryFileFields.PadZero(value, width);
}
