namespace AltomateHR.Api.Modules.Payroll;

// The monthly submission files: KWSP's EPF CSV, PERKESO's combined SOCSO/EIS
// (/SKBBK) TXT, and LHDN's CP39 PCB TXT.
//
// All three read the run's PAYSLIPS for the money — those are the filed
// figures and never move — and the employees' CURRENT profiles for the
// identifiers, so a corrected EPF number reaches the next regeneration.
public interface IStatutoryFileService
{
    Task<StatutoryFileResult> RenderEpfCsvAsync(string runId);

    // SOCSO + EIS, PERKESO spec v1.0.
    Task<StatutoryFileResult> RenderPerkesoTxtAsync(string runId);

    // SOCSO + EIS + SKBBK, ASSIST 2.0 — offered beside the one above, as before.
    Task<StatutoryFileResult> RenderPerkesoSkbbkTxtAsync(string runId);

    Task<StatutoryFileResult> RenderPcbTxtAsync(string runId);

    // The same CP39 file with CIMB BizChannel's longer header, for a company
    // that pays its PCB through CIMB rather than LHDN's e-PCB.
    Task<StatutoryFileResult> RenderPcbCimbTxtAsync(string runId);

    // What the files above will need but the run does not yet have. Surfaced
    // on the run page, and enforced before a submission is accepted.
    Task<PayrollRunReadiness.Result?> GetReadinessAsync(string runId);

    // ---- Documents ----

    // One employee's payslip.
    Task<StatutoryFileResult> RenderPayslipPdfAsync(
        string runId, string employeeProfileId, bool loanStatement = true);

    // Every payslip on the run, as a ZIP of one PDF per employee. Finance
    // teams forward these individually, so a single concatenated PDF would
    // have to be split before it was usable.
    Task<StatutoryFileResult> RenderAllPayslipsZipAsync(string runId);

    // One employee's approved payslips in a year: which months there are
    // (each from whichever run held them that month), for the profile's
    // download button. Defaults keep hand-written test doubles compiling.
    Task<Dtos.EmployeeYearPayslipsDto> GetEmployeeYearPayslipsAsync(string employeeProfileId, int? year) =>
        Task.FromResult(new Dtos.EmployeeYearPayslipsDto());

    // ...and those payslips as a ZIP of the same per-month PDFs, with the same
    // names and the same password lock as the run's own payslip downloads.
    Task<StatutoryFileResult> RenderEmployeeYearPayslipsZipAsync(string employeeProfileId, int year) =>
        Task.FromResult(new StatutoryFileResult(false, null, null, null, null));

    // The run on one sheet: gross, deductions and net per employee, totalled.
    Task<StatutoryFileResult> RenderSummaryPdfAsync(string runId);

    // The same summary as an Excel workbook, same gating and figures.
    // (Default keeps hand-written test doubles compiling.)
    Task<StatutoryFileResult> RenderSummaryXlsxAsync(string runId) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    // The whole month — every run in it — as one summary, for checking a
    // month split into several runs. Read-only: nothing is filed from it.
    Task<StatutoryFileResult> RenderMonthSummaryAsync(int year, int month, bool xlsx) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    // Who is paid what, into which account — the sheet an approver checks
    // against the bank file before releasing it.
    Task<StatutoryFileResult> RenderPaymentSchedulePdfAsync(string runId);

    // Everyone the bank file doesn't pay — other banks / e-wallets, cash,
    // cheque, missing accounts — as an Excel sheet to pay from by hand.
    // (Default keeps hand-written test doubles compiling.)
    Task<StatutoryFileResult> RenderManualPaymentsXlsxAsync(string runId) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));


    // The run in Ayu Borneo's monthly timesheet layout — the sheet the ABPay
    // companion app imports — plus a second sheet of statutory figures.
    // Approved runs only. (Default keeps hand-written test doubles compiling.)
    Task<StatutoryFileResult> RenderAbPayTimesheetXlsxAsync(string runId) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    // One company's pay breakdown for the run (who each person is, one column
    // per pay item), for ABPay. ABPay-connected companies only. (Default keeps
    // hand-written test doubles compiling.)
    Task<StatutoryFileResult> RenderPayBreakdownXlsxAsync(string runId) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    // Every allowance / every non-statutory deduction on the run, one row per
    // employee and one column per item, as Excel.
    Task<StatutoryFileResult> RenderAllowanceReportXlsxAsync(string runId) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));
    Task<StatutoryFileResult> RenderDeductionReportXlsxAsync(string runId) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    // The LHDN MTD §E worksheet — one page per employee showing the whole PCB
    // calculation, so an employee or an officer can re-derive the deduction by
    // hand. Reads the payslip's stored breakdown; never recomputes it.
    Task<StatutoryFileResult> RenderPcbDetailsPdfAsync(string runId);

    // The bank disbursement file itself, in the layout of the company's own
    // payroll bank. `paymentDate` is the value date the bank should act on;
    // null means the last day of the payroll period.
    //
    // The last two are needed only by Hong Leong, which publishes TWO upload
    // channels taking different files and requires a statement reference that
    // no payroll data implies. Every other bank ignores them.
    // Everything a finalised run produces, in one zip: the bank file, the
    // summary, the payslips and the three statutory uploads.
    //
    // For an integration that wants the month's output in one request rather
    // than six. A document that cannot be rendered — a bank file with no payor
    // account, say — is SKIPPED rather than failing the bundle, and named in
    // `Skipped` so the caller knows what is absent instead of guessing from a
    // short file list.
    Task<PayrollBundleResult> RenderRunBundleAsync(string runId, DateTime? paymentDate);

    // The four statutory uploads alone — EPF, both SOCSO/EIS layouts and PCB —
    // in one zip, for the admin who files them all at month end. Same rules as
    // the bundle above: a file that can't be produced (a missing field) is
    // left out and named in `Skipped` with its reason. If none can be, the
    // result is a refusal carrying every reason, not an empty zip.
    Task<PayrollBundleResult> RenderStatutoryBundleAsync(string runId);

    // Several of a month's runs filed as ONE submission — e.g. three runs, two
    // of which go to KWSP / PERKESO / LHDN together. `file` is "epf",
    // "socso-eis", "socso-eis-skbbk", "pcb" or "pcb-cimb". The runs must all be this
    // month's, approved, not imported, and at least two. A person is in one
    // run a month, so nobody appears twice.
    Task<StatutoryFileResult> RenderCombinedFileAsync(int year, int month, IReadOnlyList<string> runIds, string file) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    // The payroll summary of those runs (PDF, or Excel), so what's checked
    // matches what's filed. Drafts are watermarked, as the month summary's.
    Task<StatutoryFileResult> RenderCombinedSummaryAsync(int year, int month, IReadOnlyList<string> runIds, bool xlsx) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    // The four files above for those runs, in one zip.
    Task<PayrollBundleResult> RenderCombinedStatutoryZipAsync(int year, int month, IReadOnlyList<string> runIds) =>
        Task.FromResult(new PayrollBundleResult(false, null, null, [], new Dictionary<string, string>(), "Not available."));

    // The Allowance and Deduction reports in one zip, by the same rules. A
    // run with only one of the two zips that one, naming the other in
    // `Skipped`; with neither it is a refusal.
    Task<PayrollBundleResult> RenderLineReportsZipAsync(string runId);

    // OCBC Velocity statutory payment file — EPF, SOCSO, EIS or PCB paid from
    // the company's OCBC account (PayrollStatutoryOcbc). Approved runs only,
    // and only for a company whose payroll bank is OCBC. `debitDate` null
    // means the 15th of the month after the run's, or the Friday before.
    // (Default keeps hand-written test doubles compiling.)
    Task<StatutoryFileResult> RenderOcbcStatutoryAsync(
        string runId, OcbcStatutoryFile file, DateTime? debitDate, string? tapeId, bool testFile) =>
        Task.FromResult(StatutoryFileResult.Refused("Not available."));

    Task<StatutoryFileResult> RenderBankFileAsync(
        string runId,
        DateTime? paymentDate,
        string? recipientReference = null,
        HlbChannel? channel = null,
        string? tapeId = null,
        bool idCheck = false);
}

// A zip, plus what did not make it in and why. Ok=false with Error → the whole
// bundle was refused (run not approved, or not found); a bundle that merely
// lost a document is still Ok.
public record PayrollBundleResult(
    bool Ok,
    string? FileName,
    byte[]? Content,
    IReadOnlyList<string> Included,
    IReadOnlyDictionary<string, string> Skipped,
    string? Error);
