using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Common.Tabular;
using AltomateHR.Api.Modules.Payroll.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Modules.Payroll;

// Payroll runs and the payslips they produce.
//
// Admin-only. An employee's view of their own payslip is a separate, narrower
// surface (phase 8) — these routes return the whole org's pay, so there is no
// employee-facing read here.
[ApiController]
[Route("payroll/runs")]
// An admin limited to some policies runs payroll for their own people: they
// may change and file a run only when everyone on it is on their policies.
// Any other run they VIEW, seeing only their people's payslips. The run's
// files below are gated individually, reads included; the month-wide summary
// still needs every employee.
[PayrollRunInScope]
[EmployeeInScope("employeeProfileId")]
[RequireModule(OrgModules.Payroll)]
[Authorize(Roles = "Admin,Owner")]
[RequiresUnlockedVault]
public class PayrollRunsController : ControllerBase
{
    private readonly IPayrollRunService _runs;
    private readonly IPayrollRunAdjustmentService _adjustments;
    private readonly IPayrollAdjustmentImportService _adjustmentImport;
    private readonly IPayrollRunClaimService _claims;
    private readonly IStatutoryFileService _statutory;
    private readonly IPayrollXeroSyncService _xero;
    private readonly ISalaryChangeService _salaryChanges;
    private readonly IPayslipEmailService _payslipEmail;
    private readonly ITp1FormService _tp1;
    private readonly IPayslipPasswordService _passwords;

    public PayrollRunsController(
        IPayrollRunService runs,
        IPayrollRunAdjustmentService adjustments,
        IPayrollAdjustmentImportService adjustmentImport,
        IPayrollRunClaimService claims,
        IStatutoryFileService statutory,
        IPayrollXeroSyncService xero,
        ISalaryChangeService salaryChanges,
        IPayslipEmailService payslipEmail,
        ITp1FormService tp1,
        IPayslipPasswordService passwords)
    {
        _passwords = passwords;
        _tp1 = tp1;
        _salaryChanges = salaryChanges;
        _runs = runs;
        _adjustments = adjustments;
        _adjustmentImport = adjustmentImport;
        _claims = claims;
        _statutory = statutory;
        _xero = xero;
        _payslipEmail = payslipEmail;
    }

    [RequireScope("payroll:read")]
    [SupportCanView]
    [HttpGet]
    public async Task<IActionResult> GetAll() => Ok(await _runs.GetAllAsync());

    // Policies + their payable employees, for the "Start a payroll run" picker.
    // With a period, each employee already in another run that month is marked
    // with that run (exceptRunId leaves one run out of that). Literal segment,
    // so it wins over the {id} route below.
    [RequireScope("payroll:read")]
    [SupportCanView]
    [HttpGet("picker")]
    public async Task<IActionResult> GetPicker(
        [FromQuery] int? year, [FromQuery] int? month, [FromQuery] string? exceptRunId) =>
        Ok(await _runs.GetPickerAsync(year, month, exceptRunId));

    [RequireScope("payroll:read")]
    [SupportCanView]
    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id)
    {
        var detail = await _runs.GetAsync(id);
        return detail is null ? NotFound() : Ok(detail);
    }

    [RequireScope("payroll:write")]
    [HttpPost]
    public async Task<IActionResult> Create(CreatePayrollRunDto dto)
    {
        var result = await _runs.CreateAsync(dto);

        // A second run for a month without a name, a name the month already
        // uses, or only people already in another run that month — conflicts
        // with what exists, not a bad request.
        return result.Ok
            ? CreatedAtAction(nameof(Get), new { id = result.Run!.Id }, result.Run)
            : Conflict(new { error = result.Error });
    }

    // Change a run's settings: its name (any status), or SkipProration (draft
    // only), which an integration sets on a run that already existed when it
    // imported.
    [RequireScope("payroll:write")]
    [HttpPatch("{id}")]
    public async Task<IActionResult> Update(string id, UpdatePayrollRunDto dto)
    {
        var result = await _runs.UpdateAsync(id, dto);

        if (result.Ok) return Ok(result.Run);
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // Rebuilds every payslip on the run from the employees' current profiles,
    // discarding the previous ones. Safe to call repeatedly on a draft.
    [RequireScope("payroll:write")]
    [HttpPost("{id}/generate")]
    public async Task<IActionResult> Generate(string id)
    {
        var result = await _runs.GenerateAsync(id);

        if (result.Ok) return Ok(result.Result);

        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // ─── The status machine ─────────────────────────────────────────────
    //
    // DRAFT → PENDING_APPROVAL → SUBMITTED, with reject and revert going back.
    // A refused transition is a 409: the run is in a state the caller did not
    // expect, and the fix is to look at it rather than to resend.

    [RequireScope("payroll:write")]
    [HttpPost("{id}/submit")]
    public async Task<IActionResult> SubmitForApproval(string id)
    {
        var result = await _runs.SubmitForApprovalAsync(id);

        if (result.Ok) return Ok(result.Run);
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    [RequireScope("payroll:write")]
    [HttpPost("{id}/approve")]
    public async Task<IActionResult> Approve(string id)
    {
        var result = await _runs.ApproveAsync(id);

        if (result.Ok) return Ok(result.Run);
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // Approved payslips stay hidden from employees until this.
    [RequireScope("payroll:write")]
    [HttpPost("{id}/release-payslips")]
    public async Task<IActionResult> ReleasePayslips(string id)
    {
        var result = await _runs.ReleasePayslipsAsync(id);

        if (result.Ok) return Ok(result.Run);
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    [RequireScope("payroll:write")]
    [HttpPost("{id}/reject")]
    public async Task<IActionResult> Reject(string id, RejectPayrollRunDto dto)
    {
        var result = await _runs.RejectAsync(id, dto.Reason);

        if (result.Ok) return Ok(result.Run);
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // PUT /payroll/runs/{id}/lhdn-receipts — LHDN's receipts for the month's
    // MTD and CP38 payments, printed on each employee's PCB 2(II).
    [RequireScope("payroll:write")]
    [HttpPut("{id}/lhdn-receipts")]
    public async Task<IActionResult> SetLhdnReceipts(string id, SetLhdnReceiptsDto dto)
    {
        var result = await _runs.SetLhdnReceiptsAsync(id, dto);

        if (result.Ok) return Ok(result.Run);
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // Reverting cascades to every later submitted month in the same year, so
    // the response reports the whole set, not just the run asked for.
    [RequireScope("payroll:write")]
    [HttpPost("{id}/revert")]
    public async Task<IActionResult> Revert(string id)
    {
        var result = await _runs.RevertToDraftAsync(id);

        if (result.Ok) return Ok(new { run = result.Run, alsoReverted = result.AlsoReverted });
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // What a revert would drag back with it — for the confirm dialog, so the
    // admin is told before rather than after. Empty is the common case.
    [RequireScope("payroll:read")]
    // Only someone who may revert this run needs it.
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/revert-impact")]
    public async Task<IActionResult> RevertImpact(string id)
    {
        var run = await _runs.GetAsync(id);
        return run is null
            ? NotFound()
            : Ok(new { alsoReverted = await _runs.GetRevertImpactAsync(id) });
    }

    // Deletes the run's payslips, adjustments and claim attachments with it.
    // The claims themselves survive and become free to attach elsewhere.
    [RequireScope("payroll:write")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        var result = await _runs.DeleteDraftAsync(id);

        if (result.Ok) return NoContent();
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // ─── Statutory files ────────────────────────────────────────────────
    //
    // The monthly submissions. Each is generated on demand from the run's
    // payslips rather than stored — the payslips are the record, a file is
    // just one rendering of them.

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/files/epf")]
    public Task<IActionResult> EpfCsv(string id) => File(_statutory.RenderEpfCsvAsync(id));

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/files/socso-eis")]
    public Task<IActionResult> PerkesoTxt(string id) => File(_statutory.RenderPerkesoTxtAsync(id));

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/files/socso-eis-skbbk")]
    public Task<IActionResult> PerkesoSkbbkTxt(string id) => File(_statutory.RenderPerkesoSkbbkTxtAsync(id));

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/files/pcb")]
    public Task<IActionResult> PcbTxt(string id) => File(_statutory.RenderPcbTxtAsync(id));

    // The PCB file above with CIMB BizChannel's header, for its IRB CP39 upload.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/files/pcb-cimb")]
    public Task<IActionResult> PcbCimbTxt(string id) => File(_statutory.RenderPcbCimbTxtAsync(id));

    // GET /payroll/runs/{id}/files/statutory — the four files above in one zip.
    //
    // A file that can't be produced is left out and its key named in
    // X-Bundle-Skipped, as with the full bundle. When none can be, the 409
    // carries each file's reason under `skipped`.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/files/statutory")]
    public async Task<IActionResult> StatutoryZip(string id) =>
        Zip(await _statutory.RenderStatutoryBundleAsync(id));

    // GET /payroll/runs/{id}/documents/allowances-deductions — the two reports
    // below in one zip. Same answers as the statutory zip.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/allowances-deductions")]
    public async Task<IActionResult> LineReportsZip(string id) =>
        Zip(await _statutory.RenderLineReportsZipAsync(id));

    private IActionResult Zip(PayrollBundleResult bundle)
    {
        if (!bundle.Ok)
        {
            if (bundle.Error is null) return NotFound();
            return bundle.Skipped.Count > 0
                ? Conflict(new { error = bundle.Error, skipped = bundle.Skipped })
                : Conflict(new { error = bundle.Error });
        }

        Response.Headers["X-Bundle-File-Count"] = bundle.Included.Count.ToString();
        if (bundle.Skipped.Count > 0)
            Response.Headers["X-Bundle-Skipped"] = string.Join(",", bundle.Skipped.Keys);

        return File(bundle.Content!, "application/zip", bundle.FileName);
    }

    // What the files above still need. The run page shows this as a banner,
    // and submission refuses while it is not ok.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/readiness")]
    public async Task<IActionResult> Readiness(string id)
    {
        var readiness = await _statutory.GetReadinessAsync(id);

        return readiness is null
            ? NotFound()
            : Ok(new
            {
                ok = readiness.Ok,
                totalMissingCount = readiness.TotalMissingCount,
                orgIssues = readiness.OrgIssues,
                employeeIssues = readiness.EmployeeIssues,
            });
    }

    // ─── Documents ──────────────────────────────────────────────────────

    // One employee's payslip.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/documents/payslip/{employeeProfileId}")]
    public Task<IActionResult> Payslip(string id, string employeeProfileId) =>
        File(_statutory.RenderPayslipPdfAsync(id, employeeProfileId));

    // That person's payslip password (one per person, the same for all their
    // payslips) — so an admin can open what they download and hand it to
    // someone who doesn't use the portal. 404 for someone not on this run, or
    // with no password while payslips aren't locked. Audited; people only (no
    // integration needs it); the class's EmployeeInScope keeps a
    // policy-limited admin to their own people.
    [HumanOnly]
    [RequireScope("payroll:read")]
    [HttpGet("{id}/payslips/{employeeProfileId}/pdf-password")]
    public async Task<IActionResult> PayslipPassword(string id, string employeeProfileId) =>
        PasswordResult(await _passwords.RevealAsync(id, employeeProfileId));

    // Who on this run has a payslip password (profile ids only). The table
    // uses it while locking is off: copies sent while it was on still need one.
    [HumanOnly]
    [RequireScope("payroll:read")]
    [HttpGet("{id}/payslip-passwords")]
    public async Task<IActionResult> PayslipPasswordHolders(string id) =>
        Ok(new { employeeProfileIds = await _passwords.HoldersOnRunAsync(id) });

    // Replaces it with a new random one — for someone who forgot theirs and
    // can't reach the portal — and returns it so the admin can pass it on.
    // Copies already handed out keep opening with the old one. Audited.
    [HumanOnly]
    [RequireScope("payroll:write")]
    [HttpPost("{id}/payslips/{employeeProfileId}/pdf-password/reset")]
    public async Task<IActionResult> ResetPayslipPassword(string id, string employeeProfileId) =>
        PasswordResult(await _passwords.ResetAsync(id, employeeProfileId));

    // That person's previous payslip passwords (the last few), newest first:
    // dates only — so an admin can find what opens a copy sent back then.
    [HumanOnly]
    [RequireScope("payroll:read")]
    [HttpGet("{id}/payslips/{employeeProfileId}/pdf-password/history")]
    public async Task<IActionResult> PayslipPasswordHistory(string id, string employeeProfileId) =>
        await _passwords.HistoryOnRunAsync(id, employeeProfileId) is { } history ? Ok(history) : NotFound();

    // One of them, on request. Audited.
    [HumanOnly]
    [RequireScope("payroll:read")]
    [HttpGet("{id}/payslips/{employeeProfileId}/pdf-password/history/{entryId}")]
    public async Task<IActionResult> PreviousPayslipPassword(string id, string employeeProfileId, string entryId) =>
        PasswordResult(await _passwords.RevealPreviousAsync(id, employeeProfileId, entryId));

    private IActionResult PasswordResult(PayslipPasswordResult result) =>
        result.Ok
            ? Ok(new PayslipPdfPasswordDto { Password = result.Password! })
            : result.Error is null ? NotFound() : Conflict(new { error = result.Error });

    // Borang PCB/TP1 for one employee: each item's limit, this month and the
    // year to date, as LHDN's form lays it out.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/documents/tp1/{employeeProfileId}")]
    public Task<IActionResult> Tp1Form(string id, string employeeProfileId) =>
        File(_tp1.RenderFormAsync(id, employeeProfileId));

    // The month's list of employees who claimed TP1 or declared a previous
    // employer on TP3 — printable, as the MTD spec requires.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/tp1-claims")]
    public Task<IActionResult> Tp1Claims(string id) => File(_tp1.RenderClaimsListAsync(id));

    // Every payslip as a ZIP of individual PDFs — finance forwards them one
    // at a time, so a single concatenated document would need splitting.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/documents/payslips")]
    public Task<IActionResult> AllPayslips(string id) =>
        File(_statutory.RenderAllPayslipsZipAsync(id));

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/summary")]
    public async Task<IActionResult> Summary(string id, [FromQuery] string? format)
    {
        // ?format=pdf (the default) | xlsx — the same figures either way.
        return format?.ToLowerInvariant() switch
        {
            null or "" or "pdf" => await File(_statutory.RenderSummaryPdfAsync(id)),
            "xlsx" => await File(_statutory.RenderSummaryXlsxAsync(id)),
            _ => BadRequest(new { error = "format must be pdf or xlsx." }),
        };
    }

    // Every run in a month as one summary — for checking a month split into
    // several runs as a whole. Read-only; each run still files on its own.
    [RequireScope("payroll:read")]
    [RequireFullEmployeeScope(IncludeReads = true)]
    [HttpGet("month/{year:int}/{month:int}/summary")]
    public async Task<IActionResult> MonthSummary(int year, int month, [FromQuery] string? format)
    {
        if (month is < 1 or > 12) return BadRequest(new { error = "month must be 1–12." });

        return format?.ToLowerInvariant() switch
        {
            null or "" or "pdf" => await File(_statutory.RenderMonthSummaryAsync(year, month, xlsx: false)),
            "xlsx" => await File(_statutory.RenderMonthSummaryAsync(year, month, xlsx: true)),
            _ => BadRequest(new { error = "format must be pdf or xlsx." }),
        };
    }

    // GET /payroll/runs/month/{year}/{month}/files/{file}?runs=a,b — several of
    // the month's approved runs as ONE statutory file ("epf", "socso-eis",
    // "socso-eis-skbbk", "pcb", "pcb-cimb"), "statutory" for the four in a zip, or the
    // payroll summary of those runs ("summary", "summary-xlsx"). For a
    // company that submits some of its runs together. It holds every chosen
    // run's people, so it needs access to all employees, like the month summary.
    [RequireScope("payroll:read")]
    [RequireFullEmployeeScope(IncludeReads = true)]
    [HttpGet("month/{year:int}/{month:int}/files/{file}")]
    public async Task<IActionResult> CombinedFile(int year, int month, string file, [FromQuery] string? runs)
    {
        if (month is < 1 or > 12) return BadRequest(new { error = "month must be 1–12." });
        var ids = (runs ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (file == "statutory") return Zip(await _statutory.RenderCombinedStatutoryZipAsync(year, month, ids));
        // The payroll summary of the same runs: "summary" (PDF) or "summary-xlsx".
        if (file is "summary" or "summary-xlsx")
            return await File(_statutory.RenderCombinedSummaryAsync(year, month, ids, xlsx: file == "summary-xlsx"));
        if (!StatutoryFileService.CombinableSingleFiles.Contains(file)) return NotFound();
        return await File(_statutory.RenderCombinedFileAsync(year, month, ids, file));
    }

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/payment-schedule")]
    public Task<IActionResult> PaymentSchedule(string id) =>
        File(_statutory.RenderPaymentSchedulePdfAsync(id));

    // The LHDN MTD §E worksheet, one page per employee.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/pcb-details")]
    public Task<IActionResult> PcbDetails(string id) =>
        File(_statutory.RenderPcbDetailsPdfAsync(id));

    // GET /payroll/runs/{id}/download — every document this run produces, zipped.
    //
    // For an integration that wants the month's output in one request rather
    // than six. A document that cannot be rendered is left out and named in the
    // X-Bundle-Skipped header, with the count in X-Bundle-File-Count — so a
    // caller can tell "no bank file configured" from "the zip is fine" without
    // unpacking it first.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/download")]
    [HttpGet("{id}/download")]
    public async Task<IActionResult> Download(string id, [FromQuery] DateTime? paymentDate)
    {
        var bundle = await _statutory.RenderRunBundleAsync(id, paymentDate);

        if (!bundle.Ok)
            return bundle.Error is null ? NotFound() : Conflict(new { error = bundle.Error });

        Response.Headers["X-Bundle-File-Count"] = bundle.Included.Count.ToString();
        if (bundle.Skipped.Count > 0)
            Response.Headers["X-Bundle-Skipped"] = string.Join(",", bundle.Skipped.Keys);

        return File(bundle.Content!, "application/zip", bundle.FileName);
    }

    // The bank disbursement file, in the layout of the company's own payroll
    // bank. `paymentDate` is the value date; omitted means the last day of the
    // payroll period. `channel` applies to Hong Leong only; `recipientReference`
    // to Hong Leong (required) and OCBC (optional); `tapeId` and `idCheck` to
    // OCBC only — every other bank ignores them.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/bank-file")]
    public Task<IActionResult> BankFile(
        string id,
        [FromQuery] DateTime? paymentDate,
        [FromQuery] string? recipientReference,
        [FromQuery] HlbChannel? channel,
        [FromQuery] string? tapeId,
        [FromQuery] bool idCheck = false) =>
        File(_statutory.RenderBankFileAsync(id, paymentDate, recipientReference, channel, tapeId, idCheck));

    // OCBC Velocity statutory payments — the month's EPF ("epf"), SOCSO
    // ("socso"), EIS ("eis") or PCB ("pcb") paid from the company's OCBC
    // account. `debitDate` defaults to the 15th of the next month (the Friday
    // before, on a weekend); `testFile` marks KWSP's and PERKESO's first
    // (test) submission and is ignored for EIS and PCB.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/ocbc/{file}")]
    public Task<IActionResult> OcbcStatutory(
        string id,
        string file,
        [FromQuery] DateTime? debitDate,
        [FromQuery] string? tapeId,
        [FromQuery] bool testFile = false)
    {
        OcbcStatutoryFile? kind = file switch
        {
            "epf" => OcbcStatutoryFile.Epf,
            "socso" => OcbcStatutoryFile.Socso,
            "eis" => OcbcStatutoryFile.Eis,
            "pcb" => OcbcStatutoryFile.Pcb,
            _ => null,
        };
        if (kind is null) return Task.FromResult<IActionResult>(NotFound());
        return File(_statutory.RenderOcbcStatutoryAsync(id, kind.Value, debitDate, tapeId, testFile));
    }

    // Everyone the bank file doesn't pay (other banks / e-wallets, cash,
    // cheque, missing accounts), as an Excel sheet to pay from by hand.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/manual-payments")]
    public Task<IActionResult> ManualPayments(string id) =>
        File(_statutory.RenderManualPaymentsXlsxAsync(id));

    // The run as an AB Pay timesheet (Ayu Borneo's monthly import layout) on
    // Sheet1, with each employee's statutory figures on a second sheet.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/ab-pay-timesheet")]
    public Task<IActionResult> AbPayTimesheet(string id) =>
        File(_statutory.RenderAbPayTimesheetXlsxAsync(id));

    // One company's pay breakdown — who each person is (IC, nickname, team,
    // bank, EPF no) and one column per pay item. For ABPay, which zips every
    // company's for a month.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/pay-breakdown")]
    public Task<IActionResult> PayBreakdown(string id) =>
        File(_statutory.RenderPayBreakdownXlsxAsync(id));

    // Who received which allowance, and which non-statutory deductions came
    // off whom — one row per employee, one column per item, as Excel.
    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/allowances")]
    public Task<IActionResult> AllowanceReport(string id) =>
        File(_statutory.RenderAllowanceReportXlsxAsync(id));

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/documents/deductions")]
    public Task<IActionResult> DeductionReport(string id) =>
        File(_statutory.RenderDeductionReportXlsxAsync(id));

    // A missing employer code or IC is the admin's data to fix, so it is a 409
    // with the specific reason — not a 500, and not a silently truncated file.
    private async Task<IActionResult> File(Task<StatutoryFileResult> render)
    {
        var result = await render;

        if (result.Ok) return base.File(result.Content!, result.ContentType!, result.FileName);

        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }

    // ─── Mid-cycle salary changes ───────────────────────────────────────

    // Where this run's payslips disagree with a salary change that took
    // effect part-way through the month, and the correcting line each one
    // needs. Advisory: the engine pays one salary for the month, and whether
    // a raise was meant to be backdated is the admin's call. Applying a hint
    // means saving its suggested line through the adjustments endpoint.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/salary-change-hints")]
    public async Task<IActionResult> SalaryChangeHints(string id)
    {
        var run = await _runs.GetAsync(id);
        return run is null ? NotFound() : Ok(await _salaryChanges.GetHintsForRunAsync(id));
    }

    // ─── Xero ───────────────────────────────────────────────────────────

    // The journal that WOULD post, so an admin can check it against their
    // chart of accounts before anything reaches the ledger. Writes nothing.
    // The org's Xero tracking categories, for the mapping picker in Settings.
    // Not run-scoped, but it lives here with the rest of the payroll-to-Xero
    // surface rather than in a controller of its own.
    [RequireScope("payroll:read")]
    [HttpGet("xero/tracking-categories")]
    public async Task<IActionResult> GetXeroTrackingCategories() =>
        Ok(await _xero.GetTrackingCategoriesAsync());

    [RequireScope("payroll:read")]
    [PayrollRunInScope(IncludeReads = true)]
    [HttpGet("{id}/xero/preview")]
    public async Task<IActionResult> XeroPreview(string id)
    {
        var preview = await _xero.PreviewAsync(id);
        return preview is null ? NotFound() : Ok(preview);
    }

    // Post the run. Safe to press twice: the second call reports the journal
    // already there rather than creating another.
    [RequireScope("payroll:write")]
    [HttpPost("{id}/xero/sync")]
    public async Task<IActionResult> XeroSync(string id)
    {
        var result = await _xero.SyncAsync(id);

        if (!result.Found) return NotFound();

        // An unmapped account or an unbalanced journal is the admin's
        // configuration to fix, not a server fault — 409, with the reason.
        return result.Ok ? Ok(result) : Conflict(new { error = result.Error });
    }

    // ─── Adjustments ────────────────────────────────────────────────────
    //
    // What an admin types for one employee on one run. These outlive a
    // generation; the payslip line items they produce do not.

    // The bulk route. The per-employee editor below is right for one or two
    // people; forty is a spreadsheet.
    //
    // GET the template pre-filled with the run's payable employees and the
    // manual lines already on it — import REPLACES those lines, so anything
    // left out of the file is deleted.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/adjustments/template")]
    public async Task<IActionResult> AdjustmentTemplate(string id)
    {
        var result = await _adjustmentImport.BuildTemplateAsync(id);
        if (result is null) return NotFound();

        Response.Headers.CacheControl = "no-store";
        return File(result.Content, result.ContentType, result.FileName);
    }

    [RequireScope("payroll:write")]
    [HttpPost("{id}/adjustments/import")]
    public async Task<IActionResult> ImportAdjustments(string id, IFormFile? file)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "No file was uploaded." });
        }

        var format = Path.GetExtension(file.FileName).ToLowerInvariant() switch
        {
            ".csv" => TabularFormat.Csv,
            _ => TabularFormat.Xlsx,
        };

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer);

        var result = await _adjustmentImport.ImportAsync(id, buffer.ToArray(), format);

        if (!result.Found) return NotFound();

        // Row errors are the file's problem (400); a locked run is a state
        // conflict (409). Both leave the run exactly as it was.
        if (!result.Ok)
        {
            return result.Errors.Count > 0
                ? BadRequest(new { error = "The file has errors.", errors = result.Errors })
                : Conflict(new { error = result.Message });
        }

        return Ok(result);
    }

    [RequireScope("payroll:read")]
    [SupportCanView]
    [HttpGet("{id}/adjustments")]
    public async Task<IActionResult> GetAdjustments(string id)
    {
        var run = await _runs.GetAsync(id);
        return run is null ? NotFound() : Ok(await _adjustments.GetForRunAsync(id));
    }

    [RequireScope("payroll:read")]
    [HttpGet("{id}/adjustments/{employeeProfileId}")]
    public async Task<IActionResult> GetAdjustment(string id, string employeeProfileId)
    {
        var adjustment = await _adjustments.GetAsync(id, employeeProfileId);
        return adjustment is null ? NotFound() : Ok(adjustment);
    }

    // Everything the adjustment editor needs for one employee, in one read.
    [RequireScope("payroll:read")]
    [HttpGet("{id}/adjustments/{employeeProfileId}/context")]
    public async Task<IActionResult> GetAdjustmentContext(string id, string employeeProfileId)
    {
        var context = await _adjustments.GetContextAsync(id, employeeProfileId);
        return context is null ? NotFound() : Ok(context);
    }

    private static readonly string[] PayloadErrors =
        ["Unknown adjustment category", "Unknown overtime type", "Overtime hours must be"];

    // Replaces the row wholesale — see SavePayrollRunAdjustmentDto for why a
    // partial patch would be ambiguous.
    [RequireScope("payroll:write")]
    [HttpPut("{id}/adjustments/{employeeProfileId}")]
    public async Task<IActionResult> SaveAdjustment(
        string id, string employeeProfileId, SavePayrollRunAdjustmentDto dto)
    {
        var result = await _adjustments.SaveAsync(id, employeeProfileId, dto);

        if (!result.Found) return NotFound();

        // A non-draft run is a state conflict; an unknown category or overtime
        // type, or out-of-range overtime hours, is the client's mistake to fix
        // in the payload.
        if (!result.Ok)
        {
            return PayloadErrors.Any(p => result.Error!.StartsWith(p, StringComparison.Ordinal))
                ? BadRequest(new { error = result.Error })
                : Conflict(new { error = result.Error });
        }

        return Ok(result.Adjustment);
    }

    [RequireScope("payroll:write")]
    [HttpDelete("{id}/adjustments/{employeeProfileId}")]
    public async Task<IActionResult> ClearAdjustment(string id, string employeeProfileId)
    {
        var result = await _adjustments.ClearAsync(id, employeeProfileId);

        if (!result.Found) return NotFound();
        return result.Ok ? NoContent() : Conflict(new { error = result.Error });
    }

    // ─── Attached claims ────────────────────────────────────────────────

    [RequireScope("payroll:read")]
    [SupportCanView]
    [HttpGet("{id}/claims")]
    public async Task<IActionResult> GetClaims(string id)
    {
        var run = await _runs.GetAsync(id);
        return run is null ? NotFound() : Ok(await _claims.GetForRunAsync(id));
    }

    // Claims that could go on a run — org-wide, since a claim is eligible for
    // whichever run an admin chooses to put it on. Rows already attached come
    // back flagged rather than omitted, so the picker can say where they are.
    [RequireScope("payroll:read")]
    [SupportCanView]
    [HttpGet("{id}/claims/attachable")]
    public async Task<IActionResult> GetAttachableClaims(string id)
    {
        var run = await _runs.GetAsync(id);
        return run is null ? NotFound() : Ok(await _claims.GetAttachableAsync());
    }

    [RequireScope("payroll:write")]
    [HttpPost("{id}/claims")]
    public async Task<IActionResult> AttachClaim(string id, AttachPayrollRunClaimDto dto)
    {
        var result = await _claims.AttachAsync(id, dto.ClaimId);

        if (!result.Found) return NotFound();
        return result.Ok ? Ok(result.Attachment) : Conflict(new { error = result.Error });
    }

    [RequireScope("payroll:write")]
    [HttpDelete("{id}/claims/{claimId}")]
    public async Task<IActionResult> DetachClaim(string id, string claimId)
    {
        var result = await _claims.DetachAsync(id, claimId);

        if (!result.Found) return NotFound();
        return result.Ok ? NoContent() : Conflict(new { error = result.Error });
    }

    // ─── Emailing payslips ──────────────────────────────────────────────
    //
    // Manual, admin-triggered — never automatic. Refused unless the run is
    // SUBMITTED, same as every other document this run produces.

    [RequireScope("payroll:write")]
    [HttpPost("{id}/documents/payslip/{employeeProfileId}/email")]
    public async Task<IActionResult> EmailPayslip(string id, string employeeProfileId)
    {
        var result = await _payslipEmail.EmailPayslipAsync(id, employeeProfileId);
        if (result.NotFound) return NotFound(new { error = result.Error });
        return result.Ok ? Ok(result) : Conflict(new { error = result.Error });
    }

    [RequireScope("payroll:write")]
    [HttpPost("{id}/email-payslips")]
    public async Task<IActionResult> EmailRunPayslips(string id)
    {
        var result = await _payslipEmail.EmailPayslipsForRunAsync(id);
        if (result.NotFound) return NotFound(new { error = result.Error });
        return result.Error is null ? Ok(result) : Conflict(new { error = result.Error });
    }
}
