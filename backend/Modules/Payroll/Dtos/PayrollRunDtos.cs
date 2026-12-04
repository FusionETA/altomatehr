using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Policies.Entities;   // SalaryType

namespace AltomateHR.Api.Modules.Payroll.Dtos;

// Start a run for a period. Id, status, totals and timestamps are the server's
// to set — a client that could name them could backdate a filing.
public class CreatePayrollRunDto
{
    [Range(2000, 2100)]
    public int PeriodYear { get; set; }

    [Range(1, 12)]
    public int PeriodMonth { get; set; }

    // What sets this run apart from the month's others ("Workers"). Needed
    // when the month already has a run; optional for its first.
    [MaxLength(60)]
    public string? Name { get; set; }

    // The policies the admin ticked in the picker. Null (an API caller that
    // doesn't send a scope) means "every policy" — the whole eligible roster.
    public List<string>? PolicyIds { get; set; }

    // Individual employees the admin unticked within a selected policy.
    public List<string>? ExcludedEmployeeProfileIds { get; set; }

    // The pay figures are final (an ABPay import): don't prorate joiners and
    // leavers again. Omitted means false — a run built here prorates as usual.
    public bool SkipProration { get; set; }
}

// Change a draft run's settings. Only what is sent changes.
public class UpdatePayrollRunDto
{
    public bool? SkipProration { get; set; }

    // Rename the run. Null leaves it; "" clears it (allowed only while no
    // other run in the month is unnamed). Any status — it's a label.
    [MaxLength(60)]
    public string? Name { get; set; }
}

// A run in the list. Totals only — the payslips come with the detail.
public class PayrollRunDto
{
    public string Id { get; set; } = string.Empty;

    public int PeriodYear { get; set; }
    public int PeriodMonth { get; set; }

    // "January 2026" — rendered server-side so the month names cannot drift
    // between the run list, the payslip PDF and the submission files.
    public string PeriodLabel { get; set; } = string.Empty;

    // The run's name within its month, and "October 2026 – Workers" (just
    // the month when unnamed) — the label to show when a month has several.
    public string? Name { get; set; }
    public string Label { get; set; } = string.Empty;
    public int RunNumber { get; set; }

    public PayrollRunStatus Status { get; set; }
    public PayrollRunSource Source { get; set; }

    // Pay figures are final — joiners and leavers are not prorated.
    public bool SkipProration { get; set; }

    // For an admin limited to some policies: the run has people outside them
    // (or covers the whole company), so they may view it but not change it.
    // Always false for everyone else.
    public bool HasPeopleOutsideYourAccess { get; set; }

    public int EmployeeCount { get; set; }

    public decimal TotalGross { get; set; }
    // TotalGross less deductions the company keeps — what the screens show
    // as Gross, as PayrollPanda does. See PayrollGrossShown.
    public decimal TotalGrossShown { get; set; }
    public decimal TotalNet { get; set; }
    public decimal TotalEmployeeEpf { get; set; }
    public decimal TotalEmployerEpf { get; set; }
    public decimal TotalEmployeeSocso { get; set; }
    public decimal TotalEmployerSocso { get; set; }
    public decimal TotalEmployeeEis { get; set; }
    public decimal TotalEmployerEis { get; set; }
    public decimal TotalEmployeeSkbbk { get; set; }
    public decimal TotalPcb { get; set; }
    public decimal TotalCp38 { get; set; }
    public decimal TotalZakat { get; set; }
    public decimal TotalHrdf { get; set; }
    public int EmployeesSubjectToHrdf { get; set; }
    public decimal TotalWagesSubjectToHrdf { get; set; }
    public decimal TotalCostToEmployer { get; set; }

    public DateTime? GeneratedAt { get; set; }

    // ---- Approval trail ----
    // Who proposed this month's pay and who put it live, kept apart.
    public DateTime? SubmittedForApprovalAt { get; set; }
    public string? SubmittedForApprovalById { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public string? SubmittedById { get; set; }

    // When the approved payslips were released to the employees, and by whom.
    // Null while they can't see them yet. PayslipsReleased is the answer to
    // "can employees see this run" (true for an imported month, which has no date).
    public DateTime? PayslipsReleasedAt { get; set; }
    public string? PayslipsReleasedById { get; set; }
    public bool PayslipsReleased { get; set; }

    // Why an approver last sent this run back. Survives the return to DRAFT so
    // the submitter can see what to fix; cleared on the next submission.
    public string? ApprovalRejectionReason { get; set; }

    // True when the run's inputs have changed since the payslips were built, so
    // the figures on screen are behind their sources. Written by every
    // adjustment and claim mutation, cleared by generation — and a submission
    // is refused while it is true.
    public bool IsStale { get; set; }

    // LHDN's receipts for this month's MTD and CP38 payments (PCB 2(II)).
    public string? PcbReceiptNo { get; set; }
    public DateTime? PcbReceiptDate { get; set; }
    public string? Cp38ReceiptNo { get; set; }
    public DateTime? Cp38ReceiptDate { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

// A run plus its payslips.
public class PayrollRunDetailDto
{
    public PayrollRunDto Run { get; set; } = new();
    public List<PayslipDto> Payslips { get; set; } = [];

    // The roster chosen in the "Start a payroll run" picker. Empty for a run
    // that predates the picker, which means "everyone on the payroll".
    public List<string> MemberEmployeeProfileIds { get; set; } = [];

    // Whether the run HAS a picked roster, even when none of it is visible:
    // a policy-limited admin's list above is filtered to their own people, so
    // a run of only other people's staff arrives empty — which must not read
    // as "a pre-picker run, everyone".
    public bool HasRoster { get; set; }
}

public class PayslipDto
{
    public string Id { get; set; } = string.Empty;
    public string EmployeeProfileId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;

    public string SnapshotName { get; set; } = string.Empty;
    public string? SnapshotEmployeeNumber { get; set; }
    public string? SnapshotPosition { get; set; }
    public string? SnapshotNationality { get; set; }
    public bool SnapshotIsResident { get; set; }

    public SalaryType SnapshotSalaryType { get; set; }
    public decimal? SnapshotMonthlySalary { get; set; }
    public decimal? SnapshotHourlyRate { get; set; }
    public string? SnapshotEpfRatesJson { get; set; }

    // Three separate day figures on purpose — see the note on the Payslip entity
    // for why the s.60I basis and the proration divisor must not be conflated.
    public int TotalWorkingDays { get; set; }
    public int ProratedDays { get; set; }
    public int ProrationDaysInPeriod { get; set; }
    public decimal ProratedFactor { get; set; }

    public decimal? WorkedHours { get; set; }
    public decimal? ExpectedHours { get; set; }
    public decimal? UnpaidLeaveDays { get; set; }

    public decimal BasicPay { get; set; }
    public decimal ProratedPay { get; set; }
    public decimal OtNormalHours { get; set; }
    public decimal OtRestHours { get; set; }
    public decimal OtPublicHours { get; set; }

    // The company's own overtime types paid, with the name and rate as they
    // were at generation. Inside OtPay.
    public IReadOnlyList<Entities.PayslipOvertimeLine> OtCustom { get; set; } = [];
    public decimal OtPay { get; set; }
    public decimal TotalAllowances { get; set; }
    public decimal TotalReimbursements { get; set; }
    public decimal TotalDeductions { get; set; }
    public decimal TotalBenefitsInKind { get; set; }

    public decimal EpfEmployee { get; set; }
    public decimal EpfEmployer { get; set; }
    public decimal SocsoEmployee { get; set; }
    public decimal SocsoEmployer { get; set; }
    public decimal EisEmployee { get; set; }
    public decimal EisEmployer { get; set; }
    public decimal SkbbkEmployee { get; set; }
    public decimal SkbbkWage { get; set; }
    public decimal Pcb { get; set; }
    public decimal PcbNormal { get; set; }
    public decimal PcbAdditional { get; set; }

    // The LHDN formula decomposition behind Pcb, as stored. Null only on
    // payslips generated before phase 6. See PcbBreakdown.
    public string? PcbCalculationJson { get; set; }
    public decimal Cp38 { get; set; }
    public decimal VoluntaryPcb { get; set; }
    public decimal Zakat { get; set; }
    public decimal Hrdf { get; set; }
    public decimal HrdfWage { get; set; }

    public decimal GrossPay { get; set; }
    // GrossPay less deductions the company keeps — what the run table shows
    // as Gross, as PayrollPanda does. GrossPay stays the statutory figure.
    public decimal GrossShown { get; set; }
    public decimal NetPay { get; set; }
    public decimal TotalCostToEmployer { get; set; }

    // The part of Pcb the company paid instead of deducting it; 0 unless the
    // employee's PCB is borne by the employer.
    public decimal PcbBorneByEmployer { get; set; }

    // Stable codes (MISSING_INCOME_TAX_NUMBER etc.) the admin UI maps to copy.
    // The figures are still correct — these block a filing, not the calc.
    public List<string> StatutoryWarnings { get; set; } = [];

    public List<PayslipLineItemDto> LineItems { get; set; } = [];

    // What the payslip LISTS (PayslipDisplayLines — the PDF prints the same).
    // The Overtime table: one row per multiplier; empty when there is nothing
    // to break down (no overtime, or a payslip from before the rates were kept).
    public List<PayslipOvertimeRowDto> OvertimeRows { get; set; } = [];

    // The named lines under Earnings (after basic pay and overtime) and under
    // Deductions (after the statutory ones), each by its display name. Null
    // when they don't add up to the total — an imported payslip — so the
    // client shows the plain totals instead.
    public List<PayslipDisplayLineDto>? EarningLines { get; set; }
    public List<PayslipDisplayLineDto>? DeductionLines { get; set; }

    // With PayrollSettings.PayslipEarningsByType on, EarningLines holds one
    // total per pay type and this lists the lines behind each total (one per
    // outlet, an OT line with its hours and rate). Null when the setting is
    // off or Earnings doesn't itemise (EarningLines is null).
    public List<PayslipBreakdownGroupDto>? EarningBreakdown { get; set; }

    // On the payslip but not in pay: benefits in kind and TP1 reliefs.
    public List<PayslipDisplayLineDto> NotInPayLines { get; set; } = [];
}

public class PayslipOvertimeRowDto
{
    public string Label { get; set; } = string.Empty;   // "1.5 TIMES"
    public decimal Multiplier { get; set; }
    // Pay for one hour at this multiplier, to 4 places.
    public decimal Rate { get; set; }
    public decimal Hours { get; set; }
    public decimal Amount { get; set; }
}

public class PayslipBreakdownGroupDto
{
    public string Label { get; set; } = string.Empty;   // the pay type: "Commission"
    public decimal Total { get; set; }
    public List<PayslipDisplayLineDto> Lines { get; set; } = [];
}

public class PayslipDisplayLineDto
{
    public string Label { get; set; } = string.Empty;
    // Negative for a line that comes off gross (unpaid leave, an advance).
    public decimal Amount { get; set; }
}

public class PayslipLineItemDto
{
    public string Id { get; set; } = string.Empty;
    public PayslipLineKind Kind { get; set; }
    public string Label { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? Category { get; set; }
    public decimal? PcbTaxableAmount { get; set; }
    public string? ClaimId { get; set; }
    public bool SubjectToEpf { get; set; }
    public bool SubjectToSocso { get; set; }
    public bool SubjectToEis { get; set; }
    public bool SubjectToPcb { get; set; }
}

// What a generation actually did. `SkippedEmployees` is not an error list: an
// employee who joined after the period ended or left before it started legally
// does not belong on this run, and saying so beats a silently short payslip
// count.
public class GeneratePayrollRunResultDto
{
    public PayrollRunDetailDto Detail { get; set; } = new();
    public int PayslipCount { get; set; }
    public List<SkippedEmployeeDto> SkippedEmployees { get; set; } = [];
}

public class SkippedEmployeeDto
{
    public string EmployeeProfileId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

// An approver sending a pending run back. The reason is optional but strongly
// wanted — it is the only thing the submitter sees explaining the bounce.
// The LHDN receipts for a filed month's MTD and CP38 payments. Every field is
// optional: a blank one clears it, since the payment may not have been made yet.
public class SetLhdnReceiptsDto
{
    [MaxLength(60)]
    public string? PcbReceiptNo { get; set; }
    public DateTime? PcbReceiptDate { get; set; }

    [MaxLength(60)]
    public string? Cp38ReceiptNo { get; set; }
    public DateTime? Cp38ReceiptDate { get; set; }
}

public class RejectPayrollRunDto
{
    [MaxLength(1000)]
    public string? Reason { get; set; }
}
