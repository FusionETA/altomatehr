using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using Microsoft.EntityFrameworkCore;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Modules.Payroll.Entities;

// What an admin typed for ONE employee on ONE run.
//
// This table exists for exactly one reason: GENERATION IS DESTRUCTIVE. Pressing
// Generate discards the run's payslips and line items and rebuilds them from
// the employees' current profiles, so anything hand-entered has to live
// somewhere the rebuild does not touch. Overtime hours, one-off allowances and
// deductions, and per-run tweaks to the profile's recurring rows all land here
// and are re-applied on every generation.
//
// At most one row per (run, employee) — the unique index enforces it. A row is
// created on first save and deleted outright when cleared; there is no "empty"
// row, so its absence and its emptiness are the same thing.
public class PayrollRunAdjustment : ITenantScoped, IVaultSealedEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)]
    public string PayrollRunId { get; set; } = string.Empty;

    [MaxLength(40)]
    public string EmployeeProfileId { get; set; } = string.Empty;

    // ---- Overtime ----
    // Hours only. The multipliers come from the employee's policy at generation
    // time, and are NOT snapshotted here: a policy rate correction should reach
    // a draft run's next generation, and once the run is SUBMITTED the payslip
    // holds the resulting money anyway.
    [Precision(8, 2)] public decimal OtNormalHours { get; set; }
    [Precision(8, 2)] public decimal OtRestHours { get; set; }
    [Precision(8, 2)] public decimal OtPublicHours { get; set; }

    // Hours for the company's CUSTOM overtime types, as a JSON object of
    // overtime type id → hours. Empty object, never null. Any hours here or
    // above replace ALL the approved overtime, as the three built-in boxes do.
    public string OtCustomHoursJson { get; set; } = "{}";

    // ---- One-off rows ----
    // JSON array of `ManualLineItem`. Empty array, never null.
    [VaultSealed] public string ManualLineItemsJson { get; set; } = "[]";

    // JSON object of index → `FixedAllowanceOverride`. Empty object, never null.
    [VaultSealed] public string FixedAllowanceOverridesJson { get; set; } = "{}";

    // ---- Attendance overrides ----
    // Null = use the figure derived from attendance. For MONTHLY staff these
    // are display-only (pay is day-based); for HOURLY staff `WorkedHours` IS
    // the paid quantity, so an override here moves real money.
    [Precision(8, 2)] public decimal? WorkedHours { get; set; }
    [Precision(8, 2)] public decimal? ExpectedHours { get; set; }

    // This month's basic pay, in place of the profile salary — for a run whose
    // pay comes from an outside timesheet (ABPay) that already cut a joiner's
    // or leaver's Basic to the days they worked. It is a figure for THIS run
    // only: the salary on the profile, and its history, stay as they are, so
    // next month, overtime rates and unpaid-leave rates still use the real
    // monthly salary. Never prorated again. MONTHLY staff only; null = use the
    // profile salary as usual.
    [VaultSealed] [Precision(12, 2)] public decimal? BasicPayOverride { get; set; }

    // Unpaid days typed for this run, for staff whose unpaid leave isn't in the
    // Leave module. Null = use the approved unpaid leave from the Leave module;
    // a number REPLACES it (so days applied for there aren't docked twice).
    // Priced exactly as approved unpaid leave is: monthly salary ÷ the
    // company's day basis × days. Monthly-paid staff only.
    [Precision(6, 2)] public decimal? UnpaidLeaveDays { get; set; }

    // The employer's HRD Corp levy for this person this month, as entered.
    // Null = computed (levy rate × HRDF wages, citizens only); an amount
    // REPLACES it — the entered figure is the final answer, as in PayrollPanda.
    // For a month the levy was agreed or paid differently from the formula.
    [VaultSealed] [Precision(10, 2)] public decimal? HrdfLevy { get; set; }

    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // Payroll Vault: the [VaultSealed] values, sealed with the company key,
    // while this company has the vault on — their own columns then hold empty
    // values. Null for every other company. See AppDbContext.Vault.cs.
    public string? VaultSealed { get; set; }
}
