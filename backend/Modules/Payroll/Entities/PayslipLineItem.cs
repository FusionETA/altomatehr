using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using Microsoft.EntityFrameworkCore;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Modules.Payroll.Entities;

// One allowance, deduction or reimbursement line on a payslip.
//
// ⚠️ These rows are WIPED AND REBUILT on every generation. Nothing that must
// survive a regeneration may live here alone — that is what PayrollRunAdjustment
// and PayrollRunClaim are for (phase 4). Treat this table as derived output.
public class PayslipLineItem : ITenantScoped, IVaultSealedEntity, IVaultEmployeeCopy
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)] public string PayslipId { get; set; } = string.Empty;

    public PayslipLineKind Kind { get; set; }

    public const int LabelLength = 160;

    // A longer name is shortened, never a reason to fail a save or a whole run.
    public static string FitLabel(string label) =>
        label.Length <= LabelLength ? label : label[..LabelLength].TrimEnd();

    [MaxLength(LabelLength)] public string Label { get; set; } = string.Empty;

    // Always positive. The kind decides the sign at calculation time.
    [VaultSealed] [Precision(12, 2)] public decimal Amount { get; set; }

    // The `PayrollAdjustmentCategories` code this line came from. Null for
    // free-form manual deductions and for claim reimbursements, which map to no
    // category. Snapshotted so next month's run can total the year by category
    // and enforce the annual exemption ceilings.
    [MaxLength(60)] public string? Category { get; set; }

    // How much of `Amount` is PCB-taxable, once the category's annual exemption
    // ceiling has been applied. Null means no clamp happened and readers should
    // use `Amount` — which is also what legacy rows written before this column
    // existed require. Without it, an exempted portion would leak back into next
    // month's LHDN Y accumulation.
    //
    // On a TP1 relief row it is the relief GRANTED once the item and group
    // limits applied — so ΣLP and next month's limits read what counted, not
    // an over-claim.
    [VaultSealed] [Precision(12, 2)] public decimal? PcbTaxableAmount { get; set; }

    // The claim this reimbursement came from (phase 4). Null otherwise.
    [MaxLength(40)] public string? ClaimId { get; set; }

    // Position on the payslip, in the order the calculator produced the lines:
    // recurring allowances and one-off adjustments, then attached claims, then
    // manual deductions — so a claim reads as the last earnings line, as it did
    // in the previous system. Every line of a run shares one CreatedAt, so
    // without this the lines came back in whatever order the database chose.
    // 0 on rows written before this column existed; those fall back to kind.
    public int SortOrder { get; set; }

    // Snapshotted from the category rather than re-read at query time — the
    // catalogue can change, a filed payslip cannot.
    public bool SubjectToEpf { get; set; }
    public bool SubjectToSocso { get; set; }
    public bool SubjectToEis { get; set; }
    public bool SubjectToPcb { get; set; }

    // Set on a line that settles unpaid leave from an EARLIER, already-filed
    // month of the same year: which month, and how many days (positive =
    // docked late, negative = refunded). For display and audit — what was
    // settled per leave application is UnpaidLeaveSettlement.
    public int? CarriedFromYear { get; set; }
    public int? CarriedFromMonth { get; set; }
    [Precision(6, 2)] public decimal? CarriedDays { get; set; }

    public DateTime CreatedAt { get; set; }

    // Payroll Vault: the [VaultSealed] values, sealed with the company key,
    // while this company has the vault on — their own columns then hold empty
    // values. Null for every other company. See AppDbContext.Vault.cs.
    public string? VaultSealed { get; set; }

    // The same values sealed to the employee's OWN key ("{their public
    // key}.{blob}"), so they can open their payslips without the company key.
    // Null until they have a key pair. See AppDbContext.Vault.cs.
    public string? VaultEmployeeCopy { get; set; }
}
