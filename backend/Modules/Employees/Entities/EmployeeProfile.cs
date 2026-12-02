using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Policies.Entities;   // SalaryType (reused)
using Microsoft.EntityFrameworkCore;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Modules.Employees.Entities;

// The rich per-org employee record — the .NET home of the monolith's PayrollProfile.
// One row per (User, Organization): a person can have different statutory/salary
// details in each org they work for, so this is tenant-scoped. The lean login
// identity stays on User; role/supervisor/job-title stay on OrganizationMembership.
//
// NOTE: statutory/salary fields are pure STORAGE for now — there's no payroll
// calculation engine yet. They exist so the employee record is complete and so the
// eventual payroll module has its inputs; nothing computes off them today.
public class EmployeeProfile : ITenantScoped, IVaultSealedEntity, IVaultEmployeeCopy
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)]
    public string UserId { get; set; } = string.Empty;           // FK → User (one profile per user per org)

    // ---- Personal / demographic ----
    [MaxLength(40)] public string? Phone { get; set; }
    [MaxLength(120)] public string? AlternateEmail { get; set; }
    public Gender? Gender { get; set; }
    public DateTime? DateOfBirth { get; set; }
    [MaxLength(60)] public string? Nationality { get; set; }
    [MaxLength(60)] public string? Race { get; set; }
    public bool HasPr { get; set; }
    public IdType? IdType { get; set; }
    [MaxLength(40)] public string? IdNumber { get; set; }         // IC / passport number
    public MaritalStatus? MaritalStatus { get; set; }
    public bool IsResident { get; set; } = true;
    public bool IsOku { get; set; }                              // person with disability

    // Home address
    [MaxLength(160)] public string? AddressLine1 { get; set; }
    [MaxLength(160)] public string? AddressLine2 { get; set; }
    [MaxLength(120)] public string? City { get; set; }
    [MaxLength(20)] public string? Postcode { get; set; }
    [MaxLength(60)] public string? State { get; set; }

    // Emergency contact
    [MaxLength(120)] public string? EmergencyContactName { get; set; }
    [MaxLength(40)] public string? EmergencyContactPhone { get; set; }
    [MaxLength(60)] public string? EmergencyContactRelation { get; set; }

    // ---- Employment placement ----
    public DateTime? JoinDate { get; set; }
    public DateTime? LeaveDate { get; set; }
    [MaxLength(120)] public string? Department { get; set; }
    [MaxLength(120)] public string? Location { get; set; }
    [MaxLength(120)] public string? WorkSchedule { get; set; }

    // The project that carries this person's pay in the payroll journal, for
    // someone on teams in more than one project. Their whole pay posts under
    // it (tagged with its Xero tracking option). Only honoured while they are
    // still on a team in it; otherwise — or unset — a multi-project person's
    // pay posts under "(No project)" and the journal says so. Someone on one
    // project needs nothing here: that project is used.
    [MaxLength(40)] public string? MainProjectId { get; set; }

    // Employment terms, reported on CP8D (fields 5 and 6). Null status reads
    // as permanent; a contract end is the date the contract runs to.
    public EmploymentStatus? EmploymentStatus { get; set; }
    public DateTime? ContractEndDate { get; set; }

    // Probation length in months, and the date employment was (or will be)
    // confirmed. Printed on offer and confirmation letters (Documents module);
    // nothing calculates off them.
    public int? ProbationMonths { get; set; }
    public DateTime? ConfirmationDate { get; set; }

    // ---- Spouse / tax relief ----
    public bool? SpouseWorking { get; set; }
    public bool? SpouseDisabled { get; set; }
    [MaxLength(40)] public string? SpousePcbNumber { get; set; }
    [MaxLength(40)] public string? SpouseIdNumber { get; set; }
    public string? ChildReliefJson { get; set; }                 // JSON (structure owned by payroll)

    // ---- Prior-employment YTD (for tax) ----
    public int? PrevEmploymentYear { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal? PrevRemuneration { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal? PrevEpf { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal? PrevAllowableDeductions { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal? PrevPcb { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal? PrevZakat { get; set; }
    public bool PrevIncludesPriorThisOrgPeriod { get; set; }

    // The previous employer's figures ITEM BY ITEM — [{category, amount}] —
    // for what has a yearly limit: tax-exempt allowances (travel for official
    // duty, RM 6,000) and TP1 reliefs (lifestyle, RM 2,500 …). The totals
    // above cannot say how much of each limit is already used, so without
    // this the whole limit was granted again here. Structure owned by payroll.
    [VaultSealed] public string? PrevByCategoryJson { get; set; }

    // ---- EPF ----
    public bool ContributeToEpf { get; set; } = true;
    [MaxLength(40)] public string? EpfNumber { get; set; }
    [Precision(6, 4)] public decimal EpfEmployeeRate { get; set; }
    [Precision(12, 2)] public decimal EpfEmployeeVoluntary { get; set; }
    [Precision(12, 2)] public decimal EpfEmployerVoluntary { get; set; }
    // Non-Malaysian, non-PR employees who joined EPF before 1 Aug 1998 stay on
    // the standard Part A/C rates instead of dropping to Part F (2%/2%).
    public bool EpfMemberBefore1998 { get; set; }

    // ---- SOCSO / EIS / SKBBK ----
    [MaxLength(40)] public string? SocsoNumber { get; set; }
    public SocsoScheme? SocsoScheme { get; set; }
    public bool ContributeToEis { get; set; } = true;
    public bool ContributeToSkbbk { get; set; }

    // ---- Income tax ----
    [MaxLength(40)] public string? IncomeTaxNumber { get; set; }

    // A 15% approval, and the months it covers (first of the month; null ends
    // mean open). Approvals are time-limited — REP runs five years — so a run
    // outside the range computes at the normal resident rates.
    public SpecialTaxScheme? SpecialTaxScheme { get; set; }
    public DateTime? SpecialTaxFrom { get; set; }
    public DateTime? SpecialTaxTo { get; set; }
    public bool PcbBorneByEmployer { get; set; }
    [MaxLength(40)] public string? SsfwNumber { get; set; }

    // A foreign worker's Immigration work permit (PLKS) — a separate document
    // from the SSFW/SOCSO number above. Kept so HR can see when it lapses.
    [MaxLength(40)] public string? WorkPermitNumber { get; set; }
    public DateTime? WorkPermitExpiry { get; set; }

    // When a foreign worker's passport lapses. The passport NUMBER is IdNumber
    // (ID type Passport); only the date lives here. Reminders go out 30 days
    // before and on the day — see Modules/DocumentExpiry.
    public DateTime? PassportExpiry { get; set; }

    // ---- Bank / payment ----
    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.BANK_TRANSFER;
    [MaxLength(120)] public string? BankName { get; set; }
    [MaxLength(120)] public string? BankAccountHolderName { get; set; }
    [VaultSealed] [MaxLength(60)] public string? BankAccountNumber { get; set; }

    // ---- Salary ----
    public SalaryType SalaryType { get; set; } = SalaryType.MONTHLY;
    [VaultSealed] [Precision(12, 2)] public decimal? MonthlySalary { get; set; }
    [VaultSealed] [Precision(12, 2)] public decimal? HourlyRate { get; set; }
    [VaultSealed] public string? FixedAllowancesJson { get; set; }             // JSON list (owned by payroll)

    // ---- Payroll config ----
    [MaxLength(80)] public string? PayrollPolicy { get; set; }
    [MaxLength(40)] public string? PayrollCycle { get; set; }
    public string? LeaveEntitlementJson { get; set; }            // JSON (owned by payroll/leave)
    public string? PayrollDocumentsJson { get; set; }            // JSON list of document refs

    // The password that opens this person's payslip PDFs when the company
    // locks them (PayrollSettings.LockPayslips). ONE per person per company:
    // random to begin with (PayslipLock.NewRandomPassword, made the first
    // time it's needed), then whatever the employee changes it to on their
    // Payslips page. Every copy of every payslip is locked with the current
    // one. Encrypted with ISecretBox, never hashed — it has to be applied to
    // the file. Read and written only by PayslipPasswordService.
    [MaxLength(512)] public string? PayslipPasswordEncrypted { get; set; }

    // When the current payslip password was set (made, changed or reset),
    // UTC. A PDF already handed out keeps the password it was locked with —
    // a file can't be re-locked once it has left — so the Payslips page says
    // "current password since …": anything downloaded before then needs the
    // password they had at the time. Null for one set before this was kept.
    public DateTime? PayslipPasswordChangedAt { get; set; }

    // ---- Lifecycle ----
    public bool IsArchived { get; set; }
    public DateTime? ArchivedAt { get; set; }
    [MaxLength(200)] public string? ArchiveReason { get; set; }
    public DateTime? TemporaryReviewDate { get; set; }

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
