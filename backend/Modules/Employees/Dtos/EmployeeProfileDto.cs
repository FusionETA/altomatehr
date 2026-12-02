using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Policies.Entities;   // SalaryType

namespace AltomateHR.Api.Modules.Employees.Dtos;

// The full per-org employee profile. Used for BOTH read (GET) and write (PUT):
// on read every field is populated; on write the client sends the editable fields
// and the three context fields (Id/Email/Name) are ignored (they come from the
// route + User). Enums serialize as strings (global JsonStringEnumConverter).
public class EmployeeProfileDto
{
    // Read-only. The company's Payroll Vault is locked for the caller: the
    // salary, hourly rate, bank account number, fixed allowances and
    // previous-employer figures below are empty because they can't be read,
    // not because none are set. Saving leaves them as they are on file.
    public bool PayrollLocked { get; set; }

    // ---- Context (read-only; server-set) ----
    public string Id { get; set; } = string.Empty;        // the user id
    // The profile record's own id — what payroll keys on (salary history,
    // payslips). Null until the profile is first saved. Read-only.
    public string? EmployeeProfileId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    // ---- Personal / demographic ----
    public string? Phone { get; set; }
    public string? AlternateEmail { get; set; }
    public Gender? Gender { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? Nationality { get; set; }
    public string? Race { get; set; }
    public bool HasPr { get; set; }
    public IdType? IdType { get; set; }
    public string? IdNumber { get; set; }
    public MaritalStatus? MaritalStatus { get; set; }
    public bool IsResident { get; set; } = true;
    public bool IsOku { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? Postcode { get; set; }
    public string? State { get; set; }
    public string? EmergencyContactName { get; set; }
    public string? EmergencyContactPhone { get; set; }
    public string? EmergencyContactRelation { get; set; }

    // ---- Employment placement ----
    public DateTime? JoinDate { get; set; }
    public DateTime? LeaveDate { get; set; }
    public string? Department { get; set; }
    public string? Location { get; set; }
    public string? WorkSchedule { get; set; }
    // See EmployeeProfile.MainProjectId. Only meaningful for someone on teams
    // in two or more live projects; the employee page offers just those.
    [MaxLength(40)] public string? MainProjectId { get; set; }
    public EmploymentStatus? EmploymentStatus { get; set; }
    public DateTime? ContractEndDate { get; set; }
    [Range(0, 120)] public int? ProbationMonths { get; set; }
    public DateTime? ConfirmationDate { get; set; }

    // ---- Spouse / tax relief ----
    public bool? SpouseWorking { get; set; }
    public bool? SpouseDisabled { get; set; }
    public string? SpousePcbNumber { get; set; }
    public string? SpouseIdNumber { get; set; }
    public string? ChildReliefJson { get; set; }

    // ---- Prior-employment YTD ----
    public int? PrevEmploymentYear { get; set; }
    public decimal? PrevRemuneration { get; set; }
    public decimal? PrevEpf { get; set; }
    public decimal? PrevAllowableDeductions { get; set; }
    public decimal? PrevPcb { get; set; }
    public decimal? PrevZakat { get; set; }
    public bool PrevIncludesPriorThisOrgPeriod { get; set; }
    public string? PrevByCategoryJson { get; set; }

    // ---- EPF ----
    public bool ContributeToEpf { get; set; } = true;
    public string? EpfNumber { get; set; }
    public decimal EpfEmployeeRate { get; set; }
    public decimal EpfEmployeeVoluntary { get; set; }
    public decimal EpfEmployerVoluntary { get; set; }
    public bool EpfMemberBefore1998 { get; set; }

    // ---- SOCSO / EIS / SKBBK ----
    public string? SocsoNumber { get; set; }
    public SocsoScheme? SocsoScheme { get; set; }
    public bool ContributeToEis { get; set; } = true;
    public bool ContributeToSkbbk { get; set; }

    // ---- Income tax ----
    public SpecialTaxScheme? SpecialTaxScheme { get; set; }
    public DateTime? SpecialTaxFrom { get; set; }
    public DateTime? SpecialTaxTo { get; set; }
    public string? IncomeTaxNumber { get; set; }
    public bool PcbBorneByEmployer { get; set; }
    public string? SsfwNumber { get; set; }
    [MaxLength(40)] public string? WorkPermitNumber { get; set; }
    public DateTime? WorkPermitExpiry { get; set; }
    public DateTime? PassportExpiry { get; set; }

    // ---- Bank / payment ----
    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.BANK_TRANSFER;
    public string? BankName { get; set; }
    public string? BankAccountHolderName { get; set; }
    public string? BankAccountNumber { get; set; }

    // ---- Salary ----
    public SalaryType SalaryType { get; set; } = SalaryType.MONTHLY;
    public decimal? MonthlySalary { get; set; }
    public decimal? HourlyRate { get; set; }

    // ---- Salary-change trail ----
    //
    // Supplied alongside a salary edit. A change row is written only when the
    // salary actually moved, so sending these on an unrelated edit is
    // harmless. The before/after figures are taken from the profile itself,
    // never from the client, so the trail cannot disagree with what was saved.
    //
    // Null effective date means today. Recording a typo CORRECTION is not
    // what this is for — see SalaryChange.
    public DateTime? SalaryChangeEffectiveDate { get; set; }
    public Payroll.Entities.SalaryChangeReason? SalaryChangeReason { get; set; }
    public string? SalaryChangeNotes { get; set; }

    // The admin said the old figure was a TYPO: the salary is corrected but
    // no history entry is written, as the previous system did. A real change
    // (raise, promotion …) is recorded with the reason and date above.
    public bool SalaryChangeIsCorrection { get; set; }
    public string? FixedAllowancesJson { get; set; }

    // ---- Payroll config ----
    public string? PayrollPolicy { get; set; }
    public string? PayrollCycle { get; set; }
    public string? LeaveEntitlementJson { get; set; }
    public string? PayrollDocumentsJson { get; set; }

    // ---- Lifecycle ----
    public bool IsArchived { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public string? ArchiveReason { get; set; }
    public DateTime? TemporaryReviewDate { get; set; }
}

// Values to write into an employee's record ONLY where it is empty today (see
// IEmployeeProfileService.FillMissingFieldsAsync). Null = not supplied.
public class FillEmployeeFieldsDto
{
    [MaxLength(40)] public string? IdNumber { get; set; }

    // A whole address typed as one block; stored in AddressLine1, and only
    // when every address part is empty.
    [MaxLength(160)] public string? Address { get; set; }

    [MaxLength(120)] public string? JobTitle { get; set; }
    [MaxLength(120)] public string? Department { get; set; }
    [MaxLength(120)] public string? Location { get; set; }
    [Range(0, 120)] public int? ProbationMonths { get; set; }
    public DateTime? ConfirmationDate { get; set; }
}
