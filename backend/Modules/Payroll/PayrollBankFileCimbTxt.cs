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
// From the CIMB Autopay bulk payment (payroll) file specification — the
// record table with the BNM code list "as of 28-April-2014", as published by
// payroll vendors (UBS Software). Before December 2026 this file followed a
// layout guessed from one BizConverter sample, which split the 7-digit BNM
// code into "35" + 5 blanks and left the Transaction Type blank; BizChannel
// rejected every detail line: "Invalid BNM Code" and "Transaction Type is
// mandatory". The header and trailer were accepted.
//
// Header (73 chars)
//   1-2     2  Record type "01"
//   3-7     5  Organisation Code (allocated by CIMB)
//   8-47   40  Organisation name, left-justified, space-filled
//   48-55   8  Crediting date DDMMYYYY (payday)
//   56-71  16  Security Code — all zeros
//   72-73   2  Filler — spaces
//
// Detail (127 chars)
//   1-2     2  Record type "02"
//   3-9     7  BNM Code — the 2-digit IBG bank code, left-justified and
//              zero-filled ("3500000" for CIMB)
//   10-25  16  Account number, left-justified, space-filled, no '-' or '/'
//   26-65  40  Beneficiary name, left-justified, no '-' or '/'
//   66-76  11  Payment amount in SEN, leading zeros (RM 500 → 00000050000)
//   77-106 30  Reference number (optional), no '-' or '/'
//   107-126 20 Beneficiary ID (optional) — left blank (see below)
//   127     1  Transaction Type — always "2"
//   (128-147 20  Payment Description, optional — not written, as in CIMB's
//              own BizConverter output, which ends at 127.)
//
// Trailer (21 chars)
//   1-2     2  Record type "03"
//   3-8     6  Number of detail records, leading zeros
//   9-21   13  Total amount in SEN, leading zeros
//
// ── Beneficiary ID is blank for everyone ────────────────────────────────
// It is optional, and the customer's working template leaves it blank. That
// keeps NRIC and passport holders in the same file, the same way, with no
// identity check for a passport number to fail on.
public static class PayrollBankFileCimbTxt
{
    public const string ContentType = "text/plain";

    private const int HeaderOrgCode = 5;
    private const int HeaderCompanyName = 40;
    private const int DetailBnmCode = 7;
    private const int DetailAccount = 16;
    private const int DetailName = 40;
    private const int DetailAmount = 11;
    private const int DetailReference = 30;
    private const int DetailBeneId = 20;
    private const int TrailerCount = 6;
    private const int TrailerTotal = 13;

    // Detail position 127. The spec allows only "2" — it is what CIMB's own
    // sample output had on every row.
    private const string TransactionType = "2";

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
                row.Bank.BnmCode.PadRight(DetailBnmCode, '0'),   // "35" → "3500000"
                row.Account.PadRight(DetailAccount),   // digits only, checked ≤ 16 above
                TextNoSeparators(PayrollBankRows.PayeeName(row.Source), DetailName),
                ZeroPad(sen, DetailAmount),
                TextNoSeparators(reference, DetailReference),
                new string(' ', DetailBeneId),          // Beneficiary ID: blank (see above)
                TransactionType));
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
