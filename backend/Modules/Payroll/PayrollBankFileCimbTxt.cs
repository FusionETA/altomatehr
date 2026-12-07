using System.Text;
using AltomateHR.Api.Modules.Payroll.Pdf;

namespace AltomateHR.Api.Modules.Payroll;

// BizChannel@CIMB bulk payroll — the fixed-width "Autopay TXT" file, uploaded
// at BizChannel@CIMB → Bulk Payments → Payroll with File Format "Autopay TXT"
// (File Type: Non Encrypted). It is what CIMB's BizConverter produces from
// their Excel template.
//
// The upload screen takes only Autopay TXT / DAT (and MT 101). From October
// to December 2026 this download was the Excel template itself, and BizChannel
// refused it: "APR-1110038 - File extension does not match". The template is
// BizConverter's INPUT, not something BizChannel accepts.
//
// Three record types, CRLF-terminated:
//   01 header  — org code + company name + payment date
//   02 detail  — one per employee
//   03 trailer — record count + total amount
//
// ── Field layout ────────────────────────────────────────────────────────
// Header (73 chars)
//   1-2     2  Record type "01"
//   3-7     5  Autopay Organisation Code (issued by CIMB)
//   8-47   40  Company name
//   48-55   8  Payment date DDMMYYYY
//   56-71  16  Zero-filled (see UNVERIFIED)
//   72-73   2  Blank
//
// Detail (127 chars)
//   1-2     2  Record type "02"
//   3-4     2  BNM bank code
//   5-20   16  Beneficiary account number
//   21-25   5  Blank (see UNVERIFIED)
//   26-65  40  Beneficiary name
//   66-76  11  Payment amount in SEN (no decimal point)
//   77-106 30  Reference number
//   107-126 20 Beneficiary ID — left blank (see below)
//   127     1  ID type — blank with it
//
// Trailer (21 chars)
//   1-2     2  Record type "03"
//   3-8     6  Record count
//   9-21   13  Total amount in SEN
//
// ── Beneficiary ID is blank for everyone ────────────────────────────────
// It is optional in CIMB's template, and the customer's working template
// leaves it blank — so what BizConverter makes from it has a blank ID too.
// That is what lets an NRIC holder and a passport holder go in the same file:
// the template's ID column takes an NRIC or business registration number and
// has no passport option, so filling it for some and not others would either
// invent a passport type the format doesn't have or leave foreign workers out
// to be paid by hand (both of which this file did before October 2026).
//
// ── UNVERIFIED ──────────────────────────────────────────────────────────
// The layout was reverse-engineered from a BizConverter-produced sample plus
// the template's column widths; CIMB doesn't publish the fixed-width spec.
// Two positions are emitted exactly as the sample had them and only a real
// upload confirms them:
//   • Header 56-71 — sixteen '0's in the sample.
//   • Detail 21-25 — blank in the sample.
public static class PayrollBankFileCimbTxt
{
    public const string ContentType = "text/plain";

    private const int HeaderOrgCode = 5;
    private const int HeaderCompanyName = 40;
    private const int DetailAccount = 16;
    private const int DetailGap = 5;
    private const int DetailName = 40;
    private const int DetailAmount = 11;
    private const int DetailReference = 30;
    private const int DetailBeneId = 20;
    private const int TrailerCount = 6;
    private const int TrailerTotal = 13;

    public static StatutoryFileResult Render(
        PayrollDocumentModel model, DateTime paymentDate, string? organisationCode)
    {
        // "Autopay Organisation Code" in CIMB's template, issued by their
        // Business Call Centre when bulk payroll is enabled. Stored in the
        // bank-agnostic organisation-code setting (Maybank's Corporate ID).
        var orgCode = StatutoryFileFields.DigitsOnly(organisationCode ?? string.Empty);

        if (orgCode.Length == 0)
        {
            return StatutoryFileResult.Refused(
                "No CIMB Autopay Organisation Code is set. Add it in Payroll Settings → Payroll "
                + "disbursement bank → Organisation code before generating the CIMB file. CIMB issues it when "
                + "bulk payroll is set up on BizChannel.");
        }

        if (orgCode.Length > HeaderOrgCode)
        {
            return StatutoryFileResult.Refused(
                $"The CIMB Autopay Organisation Code is at most {HeaderOrgCode} digits (it "
                + $"currently has {orgCode.Length}). Correct it in Payroll Settings → Payroll disbursement bank.");
        }

        var (rows, refusal) = PayrollBankRows.Select(model);
        if (refusal is not null) return refusal;

        // The account field is 16 wide. A longer number is never cut to fit —
        // that would send the money to a different account than the one on
        // file (and on the payment schedule). Named instead.
        var tooLong = rows
            .Where(r => r.Account.Length > DetailAccount)
            .Select(r => $"{r.Source.EmployeeName} ({r.Account.Length} digits)")
            .ToList();
        if (tooLong.Count > 0)
        {
            return StatutoryFileResult.Refused(
                $"CIMB's file takes an account number of at most {DetailAccount} digits. These are longer: "
                + string.Join("; ", tooLong)
                + ". Check each account number on the employee's profile.");
        }

        var reference = PayrollBankRows.Reference(model);

        var lines = new List<string>
        {
            string.Concat(
                "01",
                orgCode.PadRight(HeaderOrgCode),
                Text(model.OrganizationName, HeaderCompanyName),
                paymentDate.ToString("ddMMyyyy", System.Globalization.CultureInfo.InvariantCulture),
                new string('0', 16),
                "  "),
        };

        long totalSen = 0;

        foreach (var row in rows)
        {
            var sen = PayrollBankRows.ToSen(row.Amount);
            totalSen += sen;

            lines.Add(string.Concat(
                "02",
                row.Bank.BnmCode,
                row.Account.PadRight(DetailAccount),   // digits only, checked ≤ 16 above
                new string(' ', DetailGap),
                TextNoSeparators(PayrollBankRows.PayeeName(row.Source), DetailName),
                ZeroPad(sen, DetailAmount),
                TextNoSeparators(reference, DetailReference),
                new string(' ', DetailBeneId),          // Beneficiary ID: blank (see above)
                " "));                                  // ID type: blank with it
        }

        lines.Add(string.Concat(
            "03", ZeroPad(rows.Count, TrailerCount), ZeroPad(totalSen, TrailerTotal)));

        // CRLF with a trailing newline, and latin1 — BizConverter is a Windows
        // tool and its own output is single-byte.
        var content = Encoding.Latin1.GetBytes(string.Join("\r\n", lines) + "\r\n");
        var fileName = $"CIMB_Payroll_{model.Run.PeriodMonth:D2}{model.Run.PeriodYear}.txt";
        return new StatutoryFileResult(true, fileName, content, ContentType, null);
    }

    // Plain fixed-width text. Anything outside printable ASCII becomes a
    // space; runs of spaces collapse. Used for the company name, which the
    // template doesn't restrict (CIMB's own sample output has a hyphen in it).
    private static string Text(string? value, int width)
    {
        var kept = (value ?? string.Empty)
            .Select(c => c is >= ' ' and <= '~' ? c : ' ')
            .ToArray();

        var collapsed = string.Join(" ", new string(kept)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

        return PayrollBankRows.Clamp(collapsed, width).PadRight(width);
    }

    // The columns the template types as "Char without '-' or '/'" —
    // Beneficiary Name and Reference Number. Those separators become a space.
    private static string TextNoSeparators(string? value, int width) =>
        Text((value ?? string.Empty).Replace('-', ' ').Replace('/', ' '), width);

    // Zero-padded, right-aligned — counts and amounts.
    private static string ZeroPad(long value, int width)
    {
        var text = value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            .PadLeft(width, '0');
        return text.Length <= width ? text : text[^width..];
    }
}
