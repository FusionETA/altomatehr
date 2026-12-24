using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Policies.Entities;   // SalaryType
using Microsoft.EntityFrameworkCore;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Modules.Payroll.Entities;

// One employee's pay for one run.
//
// Everything a payslip asserts about the employee is SNAPSHOTTED here at
// generation. Raising someone's salary in March must not rewrite what January
// paid them, and a statutory filing has to stay reproducible years later, when
// the profile it came from may have been edited or archived.
//
// `EmployeeProfileId` is kept as a plain string rather than a foreign key for
// the same reason: the payslip outlives the profile.
//
// ⚠️ This carries its own `OrganizationId`. The reference schema keys payslips
// off `employeeProfileId` alone, which would leave the row outside the tenant
// filter — see the tenancy note in the module's CLAUDE.md.
public class Payslip : ITenantScoped, IVaultSealedEntity, IVaultEmployeeCopy
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)] public string PayrollRunId { get; set; } = string.Empty;
    [MaxLength(40)] public string EmployeeProfileId { get; set; } = string.Empty;

    // The run's month, copied here so the database can hold the rule a month
    // with several runs depends on: one payslip per person per month
    // (unique on org + month + employee). Nobody is paid twice for a month,
    // whichever run they are on.
    public int PeriodYear { get; set; }
    public int PeriodMonth { get; set; }

    // The user the profile belonged to. Kept so the employee portal can find its
    // own payslips (phase 8) without walking a profile that may since be gone.
    [MaxLength(40)] public string UserId { get; set; } = string.Empty;

    // ---- Identity snapshot ----

    [MaxLength(160)] public string SnapshotName { get; set; } = string.Empty;
    [MaxLength(40)] public string? SnapshotEmployeeNumber { get; set; }
    [MaxLength(120)] public string? SnapshotPosition { get; set; }
    [MaxLength(60)] public string? SnapshotNationality { get; set; }
    public bool SnapshotIsResident { get; set; } = true;

    // ---- Salary snapshot ----

    public SalaryType SnapshotSalaryType { get; set; } = SalaryType.MONTHLY;
    [VaultSealed] [Precision(12, 2)] public decimal? SnapshotMonthlySalary { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal? SnapshotHourlyRate { get; set; }

    // The EPF percentages and ringgit split that actually applied, as JSON. The
    // branch overrides the profile's declared rate for everything outside Part
    // A, so storing the profile's number would misdescribe the deduction.
    public string? SnapshotEpfRatesJson { get; set; }

    // ---- Hours and proration ----
    //
    // Two divisors, two statutes, and they must not be read as one pair:
    //
    //   TotalWorkingDays      — s.60I ordinary-rate basis (26, or the calendar
    //                           month, per the org's rule). Drives the hourly
    //                           rate, hence overtime. NOT a proration divisor.
    //   ProratedDays          — calendar days actually employed in the period.
    //   ProrationDaysInPeriod — calendar days in the period.
    //
    // s.18A opens "Notwithstanding section 60I" precisely to override the ÷26
    // basis for an incomplete month, so ProratedFactor is the second pair over
    // itself and never involves TotalWorkingDays. Storing all three keeps the
    // snapshot self-describing: ProratedFactor ≈ ProratedDays ÷
    // ProrationDaysInPeriod, and nothing has to be inferred later.

    public int TotalWorkingDays { get; set; }
    public int ProratedDays { get; set; }
    public int ProrationDaysInPeriod { get; set; }

    [Precision(9, 6)] public decimal ProratedFactor { get; set; } = 1m;

    // Attendance figures, display-only — pay is day-based, not hours-based, for
    // monthly staff. For HOURLY staff WorkedHours IS the paid quantity.
    [Precision(8, 2)] public decimal? WorkedHours { get; set; }
    [Precision(8, 2)] public decimal? ExpectedHours { get; set; }
    [Precision(5, 2)] public decimal? UnpaidLeaveDays { get; set; }

    // Generated with UnpaidLeaveSettlement records: every unpaid leave this
    // payslip docked is recorded, so one with no record wasn't docked. False
    // on payslips from before the records existed. See UnpaidLeaveCarryForward.
    public bool TracksUnpaidLeave { get; set; }

    // Whether this payslip's unpaid leave came from the Leave module
    // (PayrollSettings.DockApprovedUnpaidLeave was on). False: it came from
    // the run's own lines (an ABPay timesheet), so leave records never
    // revisit this month — turning docking back on later must not treat its
    // leave as owed and dock it a second time.
    public bool UnpaidLeaveFromLeaveModule { get; set; } = true;

    // The PCB the company paid instead of deducting it ("PCB borne by
    // employer" was on for this month); 0 otherwise. Still inside `Pcb` and
    // remitted with it, but not taken from net pay — and the year's total is
    // added as a perquisite on the person's first run of the next year.
    [VaultSealed] [Precision(12, 2)] public decimal PcbBorneByEmployer { get; set; }

    // ---- Earnings ----

    [VaultSealed] [Precision(12, 2)] public decimal BasicPay { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal ProratedPay { get; set; }

    [Precision(8, 2)] public decimal OtNormalHours { get; set; }
    [Precision(8, 2)] public decimal OtRestHours { get; set; }
    [Precision(8, 2)] public decimal OtPublicHours { get; set; }

    // The company's CUSTOM overtime types paid this month, as a JSON array of
    // `PayslipOvertimeLine` — name and multiplier SNAPSHOTTED, so renaming or
    // re-rating a type later doesn't rewrite what this payslip says. Inside
    // OtPay. Empty array, never null.
    [VaultSealed] public string OtCustomJson { get; set; } = "[]";

    // What the overtime above was priced at, snapshotted for the payslip's
    // Overtime table (PayslipOvertimeBreakdown): the hourly rate the
    // multipliers applied to — unrounded, as the calculation used it — and
    // the three built-in multipliers. Null on payslips generated before these
    // were kept (and on imported ones); those show overtime as one total.
    [VaultSealed] [Precision(14, 6)] public decimal? OtHourlyRate { get; set; }
    [Precision(4, 2)] public decimal? OtRateNormal { get; set; }
    [Precision(4, 2)] public decimal? OtRateRest { get; set; }
    [Precision(4, 2)] public decimal? OtRatePublicHoliday { get; set; }

    [VaultSealed] [Precision(12, 2)] public decimal OtPay { get; set; }

    [VaultSealed] [Precision(12, 2)] public decimal TotalAllowances { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal TotalReimbursements { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal TotalDeductions { get; set; }

    // Non-cash benefits. Taxable and disclosed on Form EA, but deliberately
    // outside gross and net — the employee never receives the amount.
    [VaultSealed] [Precision(12, 2)] public decimal TotalBenefitsInKind { get; set; }

    // ---- Statutory ----

    [VaultSealed] [Precision(12, 2)] public decimal EpfEmployee { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal EpfEmployer { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal SocsoEmployee { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal SocsoEmployer { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal EisEmployee { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal EisEmployer { get; set; }

    // SKBBK (Skim LINDUNG 24 Jam) — employee-only, from Jun 2026. The wage is
    // persisted separately from the SOCSO wage even though they are equal today,
    // so a historical payslip stays interpretable if PERKESO ever decouples the
    // two wage definitions.
    [VaultSealed] [Precision(12, 2)] public decimal SkbbkEmployee { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal SkbbkWage { get; set; }

    // The wage EPF was contributed on: basic plus every allowance flagged
    // subject to EPF, less base-reducing deductions. No overtime (EPF Act 1991
    // s.2), no reimbursed claims. It is the "Member Wage" KWSP's i-Akaun file
    // asks for — NOT GrossPay, which carries claims and OT.
    //
    // Null on payslips generated before it was stored; PayslipEpfWage rebuilds
    // those from the snapshotted line items.
    [VaultSealed] [Precision(12, 2)] public decimal? EpfWage { get; set; }

    // The wage SOCSO and EIS were contributed on: basic, overtime, and every
    // allowance flagged subject to SOCSO, less base-reducing deductions. No
    // reimbursed claims. It is the "Employee salary" PERKESO's ASSIST file asks
    // for. (SOCSO and EIS share one wage definition — every catalogue category
    // flags the two alike.)
    //
    // Null on payslips generated before it was stored; PayslipSocsoWage
    // rebuilds those from the snapshotted line items. Not SkbbkWage: rows
    // migrated from v1 carry v1's value there, which may be zero.
    [VaultSealed] [Precision(12, 2)] public decimal? SocsoWage { get; set; }

    [VaultSealed] [Precision(12, 2)] public decimal Pcb { get; set; }

    // Court-ordered tax arrears, held apart from Pcb. The MTD spec's X —
    // accumulated PCB paid this year — excludes tax instalments, so folding CP38
    // into Pcb would suppress next month's withholding. It is also remitted
    // through CP39's own CP38 column.
    [VaultSealed] [Precision(12, 2)] public decimal Cp38 { get; set; }

    // Additional PCB (Employment Income), from `deduct_additional_pcb` rows.
    // Held apart from Pcb because the MTD spec's X excludes "additional Monthly
    // Tax Deduction requested by the employee" — folding it in would suppress
    // next month's withholding. CP39 has no column for it: the PCB field
    // carries Pcb + VoluntaryPcb.
    [VaultSealed] [Precision(12, 2)] public decimal VoluntaryPcb { get; set; }

    [VaultSealed] [Precision(12, 2)] public decimal Zakat { get; set; }

    [VaultSealed] [Precision(12, 2)] public decimal Hrdf { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal HrdfWage { get; set; }

    // The normal / additional split behind Pcb, for the CP39 file.
    [VaultSealed] [Precision(12, 2)] public decimal PcbNormal { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal PcbAdditional { get; set; }

    // The line-by-line LHDN decomposition (Y, K, P, M, R, B, Z, X…) that
    // produced Pcb, snapshotted so the Detailed Calculations PDF can always show
    // the formula that yielded the amount actually deducted — see PcbBreakdown.
    //
    // Nullable only because payslips generated before phase 6 have none. Every
    // payslip written from now on carries it.
    [VaultSealed] public string? PcbCalculationJson { get; set; }

    // The person's loans and advances as they stood after this month
    // (LoanStatementLine[]), for the loan statement page after the payslip.
    // Saved, not worked out on print, so January keeps January's balance.
    // Null for someone with none, and for payslips from before it existed.
    [VaultSealed] public string? LoanStatementJson { get; set; }

    // ---- Aggregates ----

    [VaultSealed] [Precision(12, 2)] public decimal GrossPay { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal NetPay { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal TotalCostToEmployer { get; set; }

    // Missing statutory identifiers, as a comma-separated list of stable codes.
    // The calc still runs — the MTD spec never gates it on having a TIN — but
    // the submission files need these, so the admin has to clear them before the
    // run is filed.
    [MaxLength(300)] public string? StatutoryWarnings { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // Payroll Vault: the [VaultSealed] values, sealed with the company key,
    // while this company has the vault on — their own columns then hold empty
    // values. Null for every other company. See AppDbContext.Vault.cs.
    public string? VaultSealed { get; set; }

    // The same values sealed to the employee's OWN key ("{their public
    // key}.{blob}"), so they can open their payslips without the company key.
    // Null until they have a key pair. See AppDbContext.Vault.cs.
    public string? VaultEmployeeCopy { get; set; }
}
