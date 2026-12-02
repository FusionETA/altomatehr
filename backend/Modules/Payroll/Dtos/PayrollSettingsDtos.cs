using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll.Dtos;

public class PayrollSettingsDto
{
    public WorkingDaysRule WorkingDaysRule { get; set; }

    public decimal DefaultEpfEmployeeRate { get; set; }
    public decimal DefaultEpfEmployerRate { get; set; }

    public bool HrdfEnabled { get; set; }
    public decimal? HrdfRate { get; set; }

    public bool AutoApplySocsoEisRelief { get; set; }

    public bool DockApprovedUnpaidLeave { get; set; }

    // Payslip password (PayslipLock). Saved on its own endpoint —
    // PUT /payroll/settings/payslip-password — not with the rest, so a
    // client that doesn't know about it can never switch it off.
    // Each employee's own password (EmployeeProfile.PayslipPasswordEncrypted).
    public bool LockPayslips { get; set; }
    // What employees are told opens the PDF. Never the password itself.
    public string PayslipPasswordHint { get; set; } = string.Empty;

    // Payslip layout: one total per pay type in Earnings, the lines behind it
    // in a Breakdown section (PayrollSettings.PayslipEarningsByType).
    public bool PayslipEarningsByType { get; set; }

    public bool SyncClaimsToXeroOnSubmit { get; set; }
    public bool SyncPayrollToXeroOnSubmit { get; set; }
    public string? XeroMappingJson { get; set; }

    public string? PayrollBankName { get; set; }
    public string? PayorAccountHolderName { get; set; }
    public string? PayorOrganisationCode { get; set; }
    public string? EcpPayorAccountNo { get; set; }
    public string? EcpPayorBic { get; set; }

    // Read-only: the company is connected to ABPay (an active API key named
    // "ABPay…"), so the AB Pay timesheet export is offered. Not saved — it
    // follows the API keys.
    public bool AbPayEnabled { get; set; }

    // Read-only: the Payroll Vault is on (PayrollSettings.PayrollVaultEnabled).
    // Turned on from the vault's own endpoints, never by saving settings; while
    // it is on, LockPayslips can't be turned off.
    public bool PayrollVaultEnabled { get; set; }

    // False until the admin saves for the first time — the GET returns the
    // statutory defaults rather than 404, and the UI uses this to show whether
    // it is looking at real configuration or a starting point.
    public bool IsConfigured { get; set; }

    public DateTime? UpdatedAt { get; set; }
}

public class SavePayrollSettingsDto
{
    [Required]
    public WorkingDaysRule WorkingDaysRule { get; set; } = WorkingDaysRule.TWENTY_SIX;

    // The employee floor is statutory (11% under Part A) and the calculator
    // clamps up to it regardless, but rejecting an out-of-range figure here
    // stops a confusing value being stored and echoed back.
    [Range(0, 100)] public decimal DefaultEpfEmployeeRate { get; set; } = 11.00m;
    [Range(0, 100)] public decimal DefaultEpfEmployerRate { get; set; } = 13.00m;

    public bool HrdfEnabled { get; set; }

    // HRD Corp's levy is 1% (Part I) or 0.5% (Part II); the range is wider so a
    // future rate change doesn't need a code deploy.
    [Range(0, 100)] public decimal? HrdfRate { get; set; }

    public bool AutoApplySocsoEisRelief { get; set; } = true;

    // Defaults to on, so a client that doesn't send it keeps today's
    // behaviour rather than silently stopping unpaid-leave deductions.
    public bool DockApprovedUnpaidLeave { get; set; } = true;

    // Payslip layout only (PayrollSettings.PayslipEarningsByType). Off when a
    // client doesn't send it: every line in Earnings by its own name.
    public bool PayslipEarningsByType { get; set; }

    public bool SyncClaimsToXeroOnSubmit { get; set; }
    public bool SyncPayrollToXeroOnSubmit { get; set; }

    public string? XeroMappingJson { get; set; }

    [MaxLength(120)] public string? PayrollBankName { get; set; }
    [MaxLength(160)] public string? PayorAccountHolderName { get; set; }
    [MaxLength(60)] public string? PayorOrganisationCode { get; set; }
    [MaxLength(20)] public string? EcpPayorAccountNo { get; set; }
    [MaxLength(20)] public string? EcpPayorBic { get; set; }
}

// Turn payslip passwords on or off. What they are is each employee's own.
public class SavePayslipPasswordDto
{
    public bool LockPayslips { get; set; }
}

// A person's payslip password, as the Show and Reset endpoints return it.
public class PayslipPdfPasswordDto
{
    public string Password { get; set; } = string.Empty;
}

// One of someone's previous payslip passwords, without the password (shown on
// request by its own endpoint): when it was in use, so they can match it to
// a PDF downloaded back then. UsedFrom is null for one set before that was kept.
public class PayslipPasswordHistoryEntryDto
{
    public string Id { get; set; } = string.Empty;
    public DateTime? UsedFrom { get; set; }
    public DateTime UsedUntil { get; set; }
}

// An employee choosing their own payslip password (PUT /payslips/password).
// The length and other checks are PayslipLock.Problem's, so the message names
// the rule that failed.
public class ChangePayslipPasswordDto
{
    [Required]
    public string NewPassword { get; set; } = string.Empty;
}

// "Payroll at this company started in <month> <year>" — for a company that
// genuinely began paying staff part-way through a year (a new employer, or one
// staff were transferred into). Both null clears it: back to January.
public class SetPayrollStartDto
{
    [Range(2000, 2100)] public int? Year { get; set; }
    [Range(1, 12)] public int? Month { get; set; }
}
