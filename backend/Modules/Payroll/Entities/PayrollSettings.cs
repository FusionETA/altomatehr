using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.Payroll.Entities;

// The org's operational payroll rules — one row per organization.
//
// Deliberately separate from PayrollCompanyInfo: this is HOW payroll runs, that
// is WHO the employer is for filing purposes. They change on completely
// different cadences.
public class PayrollSettings : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant — one row per org

    // ---- Statutory basis ----

    // The s.60I ordinary-rate divisor. Does NOT govern incomplete-month
    // proration — s.18A overrides that with calendar days. See PayPeriod.
    public WorkingDaysRule WorkingDaysRule { get; set; } = WorkingDaysRule.TWENTY_SIX;

    // Org-level defaults for new employees. The employee's own profile wins once
    // set, and the statutory branch wins over both — an employee on Part E pays
    // 0% whatever is configured here.
    [Precision(5, 2)] public decimal DefaultEpfEmployeeRate { get; set; } = 11.00m;
    [Precision(5, 2)] public decimal DefaultEpfEmployerRate { get; set; } = 13.00m;

    // HRD Corp levy. Only Malaysian citizens count toward it.
    public bool HrdfEnabled { get; set; }
    [Precision(5, 2)] public decimal? HrdfRate { get; set; }

    // Auto-apply the RM 350 PERKESO relief to PCB without waiting for a Form
    // TP1. On by default — the employer already knows the exact figure, so
    // there's no declaration to wait for. See PcbReliefs.PerkesoCap.
    public bool AutoApplySocsoEisRelief { get; set; } = true;

    // Dock unpaid leave approved in AltomateHR's Leave module. On by default.
    // A company whose pay comes from its own timesheet (Ayu Borneo, through
    // ABPay) turns it off: its unpaid leave arrives as a pay line on the run,
    // priced the way its timesheet prices it, and leave records — imported
    // history, say — must not take pay a second way. Off leaves the records
    // alone (balances, the Leave module); it only stops them reducing pay.
    // Days an admin types on the run still apply.
    public bool DockApprovedUnpaidLeave { get; set; } = true;

    // ---- Year-end forms ----

    // When this company started running its payroll here, if that was part-way
    // through a year: a new employer, or one staff were transferred into. The
    // year-end forms (EA, CP8D, Form E) then only wait for the months from
    // here through December in that year (EaYear).
    //
    // Null = January — the safe default. A company that paid January–June in
    // another system and moved here in July must import those months (YTD
    // import) rather than set this, or its forms would under-declare what it
    // paid. Only an admin who knows the company didn't pay anyone before then
    // should set it.
    public int? PayrollStartYear { get; set; }
    public int? PayrollStartMonth { get; set; }

    // The first month the year-end forms wait for in `year`: the start month
    // in the start year, January in later years. Earlier years had no payroll
    // here, so nothing is required beyond what was actually run (13).
    public int YearEndStartMonth(int year) =>
        PayrollStartYear is not { } startYear || PayrollStartMonth is not { } startMonth ? 1
        : year > startYear ? 1
        : year == startYear ? startMonth
        : 13;

    // ---- Payslip password ----

    // Every payslip PDF that leaves the app — downloaded by an admin or the
    // employee, inside a ZIP, emailed, or fetched over the API — is locked
    // with that employee's own payslip password
    // (EmployeeProfile.PayslipPasswordEncrypted, PayslipLock). Off by
    // default. A display setting, not a payroll input: changing it doesn't
    // make drafts stale.
    public bool LockPayslips { get; set; }

    // ---- Payroll Vault ----

    // The company's payroll figures are kept encrypted with a key only its
    // admins and owners hold (Modules/PayrollVault). Off by default; turned
    // on by an owner (PayrollVaultService.TurnOnAsync), which also turns
    // LockPayslips on and keeps it on — an encrypted database is pointless if
    // the payslips leave it as open PDFs.
    public bool PayrollVaultEnabled { get; set; }

    // An owner has turned the vault off and the decrypt job is putting the
    // figures back in their columns. Payroll stays locked for everyone until
    // it finishes; then PayrollVaultEnabled goes off and the keys are deleted.
    // Nothing is sealed while this is set (AppDbContext.Vault.cs).
    public bool PayrollVaultTurningOff { get; set; }

    // Payslip layout. On: Earnings shows ONE total per pay type (Overtime,
    // Commission, Meal Allowance …) and the lines behind each total are
    // listed in a "Breakdown" section under it, the way SQL Payroll's payslip
    // reads. For a company whose pay arrives as several lines of one type —
    // Ayu Borneo's ABPay timesheet posts a line per outlet ("Comm (SA / OUT)",
    // "OT 60 hrs @ RM 22.31/hr (BB / OUT)"). Off (the default): every line
    // sits in Earnings under its own name, as before. Display only — the
    // figures, and what they total, are the same either way.
    public bool PayslipEarningsByType { get; set; }

    // ---- Xero ----

    // Both are gated in the UI behind an active Xero connection.
    public bool SyncClaimsToXeroOnSubmit { get; set; }
    public bool SyncPayrollToXeroOnSubmit { get; set; }

    // Account and tracking-category mapping for the payroll journal. Null means
    // the admin hasn't configured Xero sync, and the sync paths skip with a
    // prompt rather than guessing an account.
    public string? XeroMappingJson { get; set; }

    // ---- Disbursement bank ----

    // Which bank's bulk-payroll format the run downloads produce. Matches an
    // entry in the Malaysian bank list.
    [MaxLength(120)] public string? PayrollBankName { get; set; }
    [MaxLength(160)] public string? PayorAccountHolderName { get; set; }
    [MaxLength(60)] public string? PayorOrganisationCode { get; set; }

    // Public Bank ECP specifics: the 10-digit debiting account that pays the
    // run, and the payor's SWIFT/BIC.
    [MaxLength(20)] public string? EcpPayorAccountNo { get; set; }
    [MaxLength(20)] public string? EcpPayorBic { get; set; }

    // When an admin first saved these settings (General) or set them in
    // onboarding. "Configured" is this, NOT "a row exists": the row also holds
    // things saved from elsewhere (the year-end start month), and creating it
    // for one of those must not tell the admin the EPF / working-days / HRDF
    // defaults have been reviewed when nobody has looked at them.
    public DateTime? ConfiguredAt { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
