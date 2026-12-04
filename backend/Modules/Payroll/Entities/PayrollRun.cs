using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using Microsoft.EntityFrameworkCore;

// XeroSyncStatus is shared with Claims — one vocabulary for "has this
// reached Xero" across the app.
using AltomateHR.Api.Modules.Claims.Entities;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Modules.Payroll.Entities;

// One payroll run for one organization and month.
//
// A month can be split into several runs — one per staff group, each prepared,
// approved, filed and paid on its own — but a person is in at most one of them
// (the unique per-person-per-month indexes on Payslip and PayrollRunMember).
// Every run after the month's first carries a Name, so its files can't be
// mistaken for another's.
//
// The totals are denormalised sums over the run's payslips, recomputed on each
// generation. They exist so the runs list can render without loading thousands
// of payslips, not as a second source of truth: a payslip is always the answer
// when the two disagree.
public class PayrollRun : ITenantScoped, IVaultSealedEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    public int PeriodYear { get; set; }
    public int PeriodMonth { get; set; }                         // 1–12

    // What tells this run apart from the month's others: "Workers",
    // "Management". Optional while a run is alone in its month.
    [MaxLength(60)]
    public string? Name { get; set; }

    // 1 for the month's first run, 2 for the next, … Never reused while a
    // later run exists. Keeps bank batch IDs unique per run without putting
    // a free-text name into a fixed-width field.
    public int RunNumber { get; set; } = 1;

    public PayrollRunStatus Status { get; set; } = PayrollRunStatus.DRAFT;
    public PayrollRunSource Source { get; set; } = PayrollRunSource.COMPUTED;

    // The pay figures on this run are final: an external timesheet (ABPay)
    // already reduced joiners and leavers to the days they worked, so
    // generation must not prorate them again. Per run rather than per org, so
    // a run an admin builds by hand in the same company still prorates.
    // DRAFT-only to change; it is regenerated with the run.
    public bool SkipProration { get; set; }

    // ---- The roster the admin chose (see PayrollRunMember) ----
    // The policies picked and the people unticked when the draft was created,
    // as JSON arrays. Kept so "Re-run payroll" can add someone who became
    // payable on those policies AFTER the draft was made — a transfer in, a
    // new joiner — instead of silently leaving them out. Null on runs made
    // before this was recorded: their roster stays exactly as frozen.
    public string? ScopePolicyIdsJson { get; set; }
    public string? ScopeExcludedProfileIdsJson { get; set; }

    // ---- Totals across the run's payslips ----

    public int EmployeeCount { get; set; }

    [VaultSealed] [Precision(14, 2)] public decimal TotalGross { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalNet { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalEmployeeEpf { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalEmployerEpf { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalEmployeeSocso { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalEmployerSocso { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalEmployeeEis { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalEmployerEis { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalEmployeeSkbbk { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalPcb { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalCp38 { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalZakat { get; set; }

    // HRDF is levied on Malaysian citizens only (PSMB Act 2001 s.2), so the
    // headcount and wage base for it are tracked apart from the run's totals —
    // the levy return asks for exactly these two figures.
    [VaultSealed] [Precision(14, 2)] public decimal TotalHrdf { get; set; }
    public int EmployeesSubjectToHrdf { get; set; }
    [VaultSealed] [Precision(14, 2)] public decimal TotalWagesSubjectToHrdf { get; set; }

    // The part of TotalPcb the company paid for staff ("PCB borne by
    // employer"). Inside TotalCostToEmployer, never inside TotalGross.
    [VaultSealed] [Precision(14, 2)] public decimal TotalPcbBorneByEmployer { get; set; }

    // Gross + employer EPF + employer SOCSO + employer EIS + HRDF + PCB the
    // company paid for staff.
    [VaultSealed] [Precision(14, 2)] public decimal TotalCostToEmployer { get; set; }

    // ---- Approval trail ----
    //
    // Two steps, two actors, recorded separately. The person who proposes a
    // month's pay and the person who puts it live are the ones an auditor asks
    // about, and collapsing them into one "submitted by" loses the question.
    //
    // Nullable throughout: a run that has never left DRAFT has none of this,
    // and a revert clears it so a re-submission records who did it THIS time.

    public DateTime? SubmittedForApprovalAt { get; set; }

    // 64 fits an API-key caller's "apikey:<guid>" as well as a user id.
    [MaxLength(64)]
    public string? SubmittedForApprovalById { get; set; }

    // When the run went live. This is the timestamp every later run's YTD
    // depends on, because GetYtdByEmployeeAsync counts SUBMITTED runs only.
    public DateTime? SubmittedAt { get; set; }

    [MaxLength(64)]
    public string? SubmittedById { get; set; }

    // Why an approver sent a pending run back. Kept on the run after it
    // returns to DRAFT so the original submitter can see what to fix; cleared
    // on the next submission.
    public string? ApprovalRejectionReason { get; set; }

    // ---- Release to employees ----
    //
    // Approval makes the figures final; release is what lets the employees see
    // them. Separate so an admin can download and check the payslips after
    // approval before anyone's Payslips page shows them. Null while unreleased.
    // A revert clears it. Imported months need none (see PayslipRelease).
    public DateTime? PayslipsReleasedAt { get; set; }

    [MaxLength(64)]
    public string? PayslipsReleasedById { get; set; }

    // ---- Generation / staleness ----

    // When payslips were last generated. Null means the run exists but has never
    // been generated.
    public DateTime? GeneratedAt { get; set; }

    // Last content mutation that has NOT been folded into the payslips — set
    // when an adjustment or claim changes (phase 4), cleared on generation. The
    // run is stale while this is non-null, which is the signal the detail page
    // needs to warn that the figures on screen are behind their inputs.
    public DateTime? LastMutatedAt { get; set; }

    // ---- Xero ----

    // The manual journal this run posted, once it has. Unique so the same run
    // can never be recorded against two journals, and the presence of a value
    // is what stops a second post.
    [MaxLength(80)]
    public string? XeroManualJournalId { get; set; }

    // Echoed back from Xero so an admin can find the entry there by name
    // rather than by id.
    [MaxLength(200)]
    public string? XeroJournalNumber { get; set; }

    public XeroSyncStatus XeroSyncStatus { get; set; } = XeroSyncStatus.NOT_SYNCED;

    // Why the last attempt failed. Cleared by a retry that succeeds — a stale
    // error beside a posted journal reads as a problem that is not there.
    public string? XeroSyncError { get; set; }

    public DateTime? XeroSyncedAt { get; set; }

    // When the journal posted with the AI split: the prompt and rules it used
    // ({ splitPrompt, splitRules, postedAt }). The org's rules can change
    // later; this is what THIS month was split by. Null for a standard post.
    public string? XeroSplitSnapshotJson { get; set; }

    // ---- LHDN remittance receipts ----

    // The receipt LHDN issued for this month's MTD (CP39) payment and for its
    // CP38 payment. Printed on every employee's PCB 2(II). Recorded after the
    // money is paid, so editable on a SUBMITTED run — none of it touches a
    // payslip, and it does not make the run stale.
    [MaxLength(60)]
    public string? PcbReceiptNo { get; set; }
    public DateTime? PcbReceiptDate { get; set; }

    [MaxLength(60)]
    public string? Cp38ReceiptNo { get; set; }
    public DateTime? Cp38ReceiptDate { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // Payroll Vault: the [VaultSealed] values, sealed with the company key,
    // while this company has the vault on — their own columns then hold empty
    // values. Null for every other company. See AppDbContext.Vault.cs.
    public string? VaultSealed { get; set; }
}
