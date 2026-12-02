import { apiDelete, apiGet, apiGetFile, apiGetFresh, apiPost, apiPostForm, apiPut } from "@/shared/lib/api-client";
import type { SalaryChangeReason } from "@/features/payroll/api";

export type Employee = {
  id: string;
  email: string;
  // The person's real name, stored on the global User. The app derived names
  // from email addresses for a long time because this was never read.
  name: string;
  avatarUrl: string | null;
  role: string;
  /**
   * Do they work here: "Employee" / "Supervisor", or null for an admin who
   * is admin only. Equals role for staff; for an Admin or Owner it says
   * whether they are ALSO on the staff (Employee & admin). See user-kind.ts.
   */
  employmentRole?: string | null;
  employeeNumber: string | null;
  jobTitle: string | null;
  /** What colleagues call them here; shown beside the name, never instead of it. */
  nickname?: string | null;
  /** First day in THIS org. Drives pro-rated leave accrual. */
  joinDate: string | null;
  otTimeBalanceMin: number;
  policyId: string | null;
  shiftId: string | null;
  /** Per-admin module grant. null = full access. */
  modules: string[] | null;
};

// Name, employee number, job title and join date PATCH: omit to leave
// unchanged, send an empty string to clear (the join date can only be
// corrected, not blanked). Role is always required.
//
// shiftId and modules do NOT patch, and can't: null is a real value for both
// — "fall back to the project's default shift" and "full access" — so there is
// no spare value left to mean "leave this alone". They are written on every
// update, which is why a caller must build the payload with toUpdateEmployee
// rather than by hand.
export type UpdateEmployee = {
  role: string;
  /** Admin/Owner only: "Employee"/"Supervisor" = also on the staff, "" =
   *  admin only, omitted = unchanged. Owner's call. */
  employmentRole?: string;
  name?: string;
  email?: string;
  employeeNumber?: string;
  jobTitle?: string;
  nickname?: string;
  joinDate?: string | null;
  policyId?: string | null;
  shiftId?: string | null;
  modules?: string[] | null;
};

/**
 * The employee's current state as an update payload, ready to be edited.
 *
 * The patch fields are omitted where the employee has no value: under the
 * backend's semantics an empty string CLEARS, so sending "" for a field that
 * was already empty would be a pointless write, and sending null is not
 * expressible. shiftId and modules are always carried, because they don't
 * patch — see UpdateEmployee.
 */
export const toUpdateEmployee = (employee: Employee): UpdateEmployee => ({
  role: employee.role,
  name: employee.name,
  email: employee.email,
  employeeNumber: employee.employeeNumber ?? undefined,
  jobTitle: employee.jobTitle ?? undefined,
  nickname: employee.nickname ?? undefined,
  joinDate: employee.joinDate,
  policyId: employee.policyId,
  shiftId: employee.shiftId,
  modules: employee.modules,
});

export const ROLES = ["Employee", "Supervisor", "Admin", "Owner"] as const;

// The staff roles Manage User assigns. Admin and Owner are admin ACCESS,
// given from a user's Admin access tab — never picked from this list.
export const STAFF_ROLES = ["Employee", "Supervisor"] as const;

export const getEmployees = () => apiGet<Employee[]>("/employees");
export const updateEmployee = (id: string, body: UpdateEmployee) =>
  apiPut<Employee>(`/employees/${id}`, body);

export type CreateEmployee = {
  /** Required for a brand-new account unless a password is typed: the first
   *  password is the email followed by this as MMDD. */
  dateOfBirth?: string;
  /** Opt-in. Nothing is sent by the XLSX import. */
  sendWelcomeEmail?: boolean;
  email: string;
  // Only needed for a brand-new account; ignored if the email already exists (multi-org reuse).
  password?: string;
  // Required for a new account; ignored when reusing an existing identity,
  // since that person keeps the name they already have.
  name?: string;
  employeeNumber?: string;
  jobTitle?: string;
  nickname?: string;
  joinDate?: string | null;
  role: string;
  /** With role Admin/Owner: "Employee"/"Supervisor" makes them Employee &
   *  admin; omitted = admin only. */
  employmentRole?: string;
  policyId?: string | null;
  // Per-admin module grant, set at creation. null/omitted = full access (within
  // the org's plan). Only meaningful for Admin accounts.
  modules?: string[] | null;
};

export const createEmployee = (body: CreateEmployee) => apiPost<Employee>("/employees", body);

// What a blank employee ID is assigned on create: the next number in this
// company's own pattern ("GE-0043" after "GE-0042"). Admins get none.
export const getNextEmployeeNumber = () =>
  apiGetFresh<{ employeeNumber: string }>("/employees/next-number");

/**
 * Overwrite an employee's login password with one the admin types.
 *
 * For the person who can no longer receive the reset code — a returning
 * employee, or one whose personal address is gone. The server refuses the
 * caller themselves, any Owner account, and anyone outside the active company;
 * `id` here is the employee's user id, which is what Employee.id already is.
 */
export const setEmployeePassword = (id: string, newPassword: string) =>
  apiPost<void>(`/employees/${id}/password`, { newPassword });

/** Send the welcome email again — where to sign in and how their password works. */
export const resendWelcomeEmail = (id: string) => apiPost<void>(`/employees/${id}/welcome-email`, {});

// ---- Transfer to another company ----
//
// Moves an employee to another company the signed-in admin also runs. The
// server lists the targets (only companies where this admin is Admin/Owner and
// that have a policy) and enforces every rule; on the effective date the
// profile here is archived and one is created — or, on a return, reopened —
// at the target. Personal details always go across; payroll setup and this
// year's YTD go across when `copyPayrollInfo` is on.

export type TransferStatus = "PENDING" | "EXECUTED" | "CANCELLED" | "FAILED";

export type TransferTarget = {
  id: string;
  name: string;
  /** This employee already works there — can't be transferred or duplicated into it. */
  employeeActiveHere: boolean;
  policies: { id: string; name: string; isDefault: boolean }[];
};

export type EmployeeTransfer = {
  id: string;
  userId: string;
  targetOrganizationId: string;
  targetOrganizationName: string;
  targetPolicyId: string;
  effectiveDate: string;
  copyPayrollInfo: boolean;
  notes: string | null;
  status: TransferStatus;
  errorMessage: string | null;
  createdAt: string;
  executedAt: string | null;
};

export type TransferOptions = {
  targets: TransferTarget[];
  /** The queued transfer (PENDING, or FAILED and retrying), if any. */
  pending: EmployeeTransfer | null;
};

export type CreateTransfer = {
  targetOrganizationId: string;
  targetPolicyId: string;
  /** yyyy-mm-dd. Today runs it now; a later day queues it. */
  effectiveDate: string;
  copyPayrollInfo: boolean;
  notes: string | null;
};

export const getTransferOptions = (id: string) =>
  apiGet<TransferOptions>(`/employees/${id}/transfer`);

/** Every queued transfer in this company, for the employee list. */
export const getOpenTransfers = () => apiGet<EmployeeTransfer[]>("/employees/transfers");

export const createTransfer = (id: string, body: CreateTransfer) =>
  apiPost<{ transfer: EmployeeTransfer; executedImmediately: boolean }>(
    `/employees/${id}/transfer`,
    body,
  );

// One tenure at this company. The profile keeps only the CURRENT join and
// leave dates; a return (transfer back, restore) overwrites them, and this keeps
// what was overwritten.
export type EmploymentPeriod = {
  joinDate: string | null;
  leaveDate: string | null;
  /** "Transferred from X", "Restored"; null = joined. */
  startReason: string | null;
  /** "Transferred to X", "Resigned", "Leave date passed"; null while current. */
  endReason: string | null;
  isCurrent: boolean;
};

export const getEmploymentHistory = (id: string) =>
  apiGet<EmploymentPeriod[]>(`/employees/${id}/history`);

// "Duplicate": add the same person to another company this admin runs while
// they KEEP working here (concurrent employment). Same login. Personal details
// always go across; statutory numbers + bank when `copyStatutoryAndBank`.
// Salary never does (each company pays its own), nor YTD (concurrent jobs are
// taxed by each employer separately).
export type DuplicateEmployee = {
  targetOrganizationId: string;
  targetPolicyId: string;
  /** yyyy-mm-dd — their first day at the other company. */
  joinDate: string;
  copyStatutoryAndBank: boolean;
};

export const duplicateEmployee = (id: string, body: DuplicateEmployee) =>
  apiPost<{ targetOrganizationId: string; targetOrganizationName: string }>(
    `/employees/${id}/duplicate`,
    body,
  );

export const cancelTransfer = (id: string, transferId: string) =>
  apiDelete<EmployeeTransfer>(`/employees/${id}/transfer/${transferId}`);

// ---- Full HR profile ----
//
// The backend has carried this since the module landed and nothing reached it:
// GET/PUT /employees/{id}/profile, 67 properties across twelve sections. Typed
// here in the slices the UI actually edits, so a field can't be silently
// dropped on save — see saveEmployeeProfile.

export type Gender = "MALE" | "FEMALE";
export type IdType = "NRIC" | "PASSPORT" | "ARMY_NO" | "POLICE_NO";
export type MaritalStatus = "SINGLE" | "MARRIED" | "DIVORCED" | "WIDOWED";
// The three approvals taxed at a flat 15% instead of the resident bands.
export type SpecialTaxScheme = "RETURNING_EXPERT" | "KNOWLEDGE_WORKER" | "C_SUITE";

export const SPECIAL_TAX_SCHEMES: SpecialTaxScheme[] = [
  "RETURNING_EXPERT",
  "KNOWLEDGE_WORKER",
  "C_SUITE",
];

export const SPECIAL_TAX_SCHEME_LABELS: Record<SpecialTaxScheme, string> = {
  RETURNING_EXPERT: "Returning Expert Programme (REP)",
  KNOWLEDGE_WORKER: "Knowledge worker — specified region",
  C_SUITE: "C-suite — resident non-citizen",
};

// NOT_COVERED = deliberately outside SOCSO (e.g. a director). Left unset,
// payroll uses the scheme suggested from age instead of deducting nothing.
export type SocsoScheme = "EMPLOYMENT_INJURY_INVALIDITY" | "EMPLOYMENT_INJURY_ONLY" | "NOT_COVERED";
// BANK_TRANSFER = a Malaysian bank, paid through the bank payroll file.
// OTHER_TRANSFER = a bank or e-wallet the file can't reach (Merchantrade, an
// overseas bank) — like Cash and Cheque, paid by hand from the run's Manual
// payments sheet.
export type PaymentMethod = "BANK_TRANSFER" | "OTHER_TRANSFER" | "CASH" | "CHEQUE";
export type SalaryType = "HOURLY" | "MONTHLY";

export const GENDERS: Gender[] = ["MALE", "FEMALE"];
export const ID_TYPES: IdType[] = ["NRIC", "PASSPORT", "ARMY_NO", "POLICE_NO"];
export const MARITAL_STATUSES: MaritalStatus[] = ["SINGLE", "MARRIED", "DIVORCED", "WIDOWED"];

// LHDN's C.P.8D "Status Pekerja". Management = directors, principal officers,
// partners and the like.
export type EmploymentStatus =
  | "MANAGEMENT"
  | "PERMANENT"
  | "CONTRACT"
  | "PART_TIME"
  | "INDUSTRIAL_TRAINEE"
  | "OTHER";
export const EMPLOYMENT_STATUSES: { value: EmploymentStatus; label: string }[] = [
  { value: "PERMANENT", label: "Permanent" },
  { value: "CONTRACT", label: "Contract" },
  { value: "PART_TIME", label: "Part-time" },
  { value: "INDUSTRIAL_TRAINEE", label: "Industrial trainee (intern)" },
  { value: "MANAGEMENT", label: "Management (director / principal officer)" },
  { value: "OTHER", label: "Other" },
];

export const SOCSO_SCHEMES: SocsoScheme[] = [
  "EMPLOYMENT_INJURY_INVALIDITY",
  "EMPLOYMENT_INJURY_ONLY",
  "NOT_COVERED",
];
export const PAYMENT_METHODS: PaymentMethod[] = ["BANK_TRANSFER", "OTHER_TRANSFER", "CASH", "CHEQUE"];
export const SALARY_TYPES: SalaryType[] = ["MONTHLY", "HOURLY"];

export const SOCSO_SCHEME_LABELS: Record<SocsoScheme, string> = {
  EMPLOYMENT_INJURY_INVALIDITY: "Injury + invalidity (First Category)",
  EMPLOYMENT_INJURY_ONLY: "Injury only (Second Category)",
  NOT_COVERED: "Not covered by SOCSO",
};
export const PAYMENT_METHOD_LABELS: Record<PaymentMethod, string> = {
  BANK_TRANSFER: "Bank transfer (Malaysian bank)",
  OTHER_TRANSFER: "Other bank / e-wallet (paid manually)",
  CASH: "Cash (paid manually)",
  CHEQUE: "Cheque (paid manually)",
};

export const ID_TYPE_LABELS: Record<IdType, string> = {
  NRIC: "NRIC",
  PASSPORT: "Passport",
  ARMY_NO: "Army number",
  POLICE_NO: "Police number",
};

// Only the fields this screen edits are named. The rest of the profile —
// statutory, payroll, tax relief — rides along untouched as `unknown` so a save
// from here can't wipe what another screen owns.
export type EmployeeProfile = {
  // Read-only context, server-set.
  id: string;
  /** The profile record's own id (payroll keys on it); null until first saved. */
  employeeProfileId?: string | null;
  email: string;
  name: string;

  // Sent with a save that changes the salary — never read back. A real change
  // is recorded in the salary history with this reason and effective date; a
  // correction (the old figure was a typo) is not.
  salaryChangeIsCorrection?: boolean;
  salaryChangeReason?: SalaryChangeReason | null;
  salaryChangeEffectiveDate?: string | null;
  salaryChangeNotes?: string | null;

  // Personal / demographic
  phone: string | null;
  alternateEmail: string | null;
  gender: Gender | null;
  dateOfBirth: string | null;          // ISO
  nationality: string | null;
  race: string | null;
  hasPr: boolean;
  idType: IdType | null;
  idNumber: string | null;
  maritalStatus: MaritalStatus | null;
  isResident: boolean;
  isOku: boolean;
  addressLine1: string | null;
  addressLine2: string | null;
  city: string | null;
  postcode: string | null;
  state: string | null;
  emergencyContactName: string | null;
  emergencyContactPhone: string | null;
  emergencyContactRelation: string | null;

  // Employment placement
  joinDate: string | null;
  leaveDate: string | null;
  department: string | null;
  location: string | null;
  workSchedule: string | null;
  /** For someone on teams in two or more projects: the project their pay is
   *  charged to in the payroll journal (Xero). Ignored once they leave it;
   *  someone on one project needs none. */
  mainProjectId: string | null;
  // Reported on CP8D. Null status is treated as permanent.
  employmentStatus: EmploymentStatus | null;
  contractEndDate: string | null;
  /** Printed on offer and confirmation letters (Documents). */
  probationMonths: number | null;
  confirmationDate: string | null;

  // Spouse / tax relief
  spouseWorking: boolean | null;
  spouseDisabled: boolean | null;
  spousePcbNumber: string | null;
  spouseIdNumber: string | null;

  // Prior-employment YTD, for a mid-year joiner's PCB
  prevEmploymentYear: number | null;
  prevRemuneration: number | null;
  prevEpf: number | null;
  prevAllowableDeductions: number | null;
  prevPcb: number | null;
  prevZakat: number | null;
  prevIncludesPriorThisOrgPeriod: boolean;
  /** JSON [{category, amount}]: the previous employer's figures item by item
   *  for what has a yearly limit (exempt allowances, TP1 reliefs). */
  prevByCategoryJson: string | null;

  // EPF. Rates are FRACTIONS on the wire (0.11), shown as percentages.
  contributeToEpf: boolean;
  epfNumber: string | null;
  epfEmployeeRate: number;
  epfEmployeeVoluntary: number;
  epfEmployerVoluntary: number;
  /** Non-Malaysian, non-PR employees who joined EPF before 1 Aug 1998 stay on
   * the standard Part A/C rates instead of dropping to Part F (2%/2%). */
  epfMemberBefore1998: boolean;

  // SOCSO / EIS / SKBBK
  socsoNumber: string | null;
  socsoScheme: SocsoScheme | null;
  contributeToEis: boolean;
  contributeToSkbbk: boolean;

  // Income tax
  incomeTaxNumber: string | null;
  /** A 15% approval (LHDN MTD Spec 2026 D.b.3–5) and the months it covers —
   * first-of-month dates; a null end is open. Outside the range, normal rates. */
  specialTaxScheme: SpecialTaxScheme | null;
  specialTaxFrom: string | null;
  specialTaxTo: string | null;
  pcbBorneByEmployer: boolean;
  ssfwNumber: string | null;
  /** A foreign worker's Immigration work permit (PLKS) — not the SSFW number. */
  workPermitNumber: string | null;
  workPermitExpiry: string | null;
  passportExpiry: string | null;

  // Bank / payment
  paymentMethod: PaymentMethod;
  bankName: string | null;
  bankAccountHolderName: string | null;
  bankAccountNumber: string | null;

  // Read-only: the company's Payroll Vault is locked for this admin, so the
  // salary, allowance, bank account and previous-employer fields are empty
  // because they can't be read — not because none are set.
  payrollLocked?: boolean;

  // Salary
  salaryType: SalaryType;
  monthlySalary: number | null;
  hourlyRate: number | null;
  /** JSON list of FixedAllowance — read it with parseFixedAllowances. */
  fixedAllowancesJson: string | null;

  // Payroll config
  payrollPolicy: string | null;
  payrollCycle: string | null;

  /** JSON list of ChildRelief — read it with parseChildRelief. */
  childReliefJson: string | null;

  // Lifecycle
  isArchived: boolean;
  archivedAt: string | null;
  archiveReason: string | null;
  temporaryReviewDate: string | null;
} & Record<string, unknown>;


// ---- The two JSON columns the UI owns ----
//
// Both are stored as a JSON *string* on the profile, with the shape the
// previous system settled on — kept byte-compatible so payroll reads what it
// already expects rather than a second dialect of the same data.

/**
 * One dependent child, for the PCB child relief (QC) calculation per LHDN
 * Public Ruling 5/2019 §7.3. Only two amounts exist under the ruling — RM
 * 2,000 or RM 8,000 per child — so `currentlyStudying` doubles as the age
 * bracket: UNDER_18 is a fixed RM 2,000, and the other three values are all
 * 18+, split by education so Form E / CP8D can report the two RM 8,000
 * cohorts (Malaysia vs abroad) separately. There is no separate `age` field —
 * it was never referenced by any calc.
 */
export type ChildRelief = {
  abilityStatus: "NORMAL" | "DISABLED";
  currentlyStudying: "UNDER_18" | "PRE_UNIVERSITY" | "DIPLOMA_MALAYSIA" | "DEGREE_ABROAD";
  /** What share of the PCB relief is claimed for this child. */
  pcbDeduction: "FULL" | "HALF" | "NONE";
};

export const CHILD_ABILITY: ChildRelief["abilityStatus"][] = ["NORMAL", "DISABLED"];
export const CHILD_ABILITY_LABELS: Record<ChildRelief["abilityStatus"], string> = {
  NORMAL: "Non-disabled",
  DISABLED: "Disabled (OKU)",
};

export const CHILD_STUDYING: ChildRelief["currentlyStudying"][] = [
  "UNDER_18",
  "PRE_UNIVERSITY",
  "DIPLOMA_MALAYSIA",
  "DEGREE_ABROAD",
];
export const CHILD_STUDYING_LABELS: Record<ChildRelief["currentlyStudying"], string> = {
  UNDER_18: "Not applicable (under 18)",
  PRE_UNIVERSITY: "Pre-university or lower — RM 2,000",
  DIPLOMA_MALAYSIA: "Diploma or higher (Malaysia) — RM 8,000",
  DEGREE_ABROAD: "Degree or higher (Abroad) — RM 8,000",
};

/** True for the three "18 and above" studying levels. */
export const isAdultChild = (child: ChildRelief) =>
  child.currentlyStudying === "PRE_UNIVERSITY" ||
  child.currentlyStudying === "DIPLOMA_MALAYSIA" ||
  child.currentlyStudying === "DEGREE_ABROAD";

export const CHILD_DEDUCTION: ChildRelief["pcbDeduction"][] = ["FULL", "HALF", "NONE"];
export const CHILD_DEDUCTION_LABELS: Record<ChildRelief["pcbDeduction"], string> = {
  FULL: "100%",
  HALF: "50%",
  NONE: "None",
};

// Rows written before this model was simplified carried an `age` number and a
// five-level `currentlyStudying` (NONE/PRESCHOOL/PRIMARY/SECONDARY/HIGHER_ED).
// Mapped on read so old data lands on a valid option instead of leaving the
// picker blank — NONE/PRESCHOOL/PRIMARY/SECONDARY all meant "under 18"
// (RM 2,000); HIGHER_ED meant RM 8,000, mapped to the Malaysia cohort as the
// safer default. Rewritten to the current shape the next time it's saved.
const LEGACY_CHILD_STUDYING: Record<string, ChildRelief["currentlyStudying"]> = {
  NONE: "UNDER_18",
  PRESCHOOL: "UNDER_18",
  PRIMARY: "UNDER_18",
  SECONDARY: "UNDER_18",
  HIGHER_ED: "DIPLOMA_MALAYSIA",
};

function normalizeChildRelief(raw: Record<string, unknown>): ChildRelief {
  const studying = typeof raw.currentlyStudying === "string" ? raw.currentlyStudying : "";
  return {
    abilityStatus: raw.abilityStatus === "DISABLED" ? "DISABLED" : "NORMAL",
    currentlyStudying: (CHILD_STUDYING as string[]).includes(studying)
      ? (studying as ChildRelief["currentlyStudying"])
      : (LEGACY_CHILD_STUDYING[studying] ?? "UNDER_18"),
    pcbDeduction:
      raw.pcbDeduction === "HALF" || raw.pcbDeduction === "NONE" ? raw.pcbDeduction : "FULL",
  };
}

/** A fixed adjustment applied on every payroll run. */
export type FixedAllowance = {
  category: string;
  name: string;
  amount: number | null;
};

// Parsing is deliberately forgiving: these columns are written by payroll too,
// and a shape we don't recognise must not blank the form or throw on render.
function parseList<T>(json: string | null | undefined): T[] {
  if (!json) return [];
  try {
    const parsed: unknown = JSON.parse(json);
    return Array.isArray(parsed) ? (parsed as T[]) : [];
  } catch {
    return [];
  }
}

export const parseChildRelief = (json: string | null | undefined) =>
  parseList<Record<string, unknown>>(json).map(normalizeChildRelief);
export const parseFixedAllowances = (json: string | null | undefined) =>
  parseList<FixedAllowance>(json);

/** One previous-employer TP3 figure for an item with a yearly limit. */
export type PreviousEmployerItem = { category: string; amount: number | null };

export const parsePreviousEmployerItems = (json: string | null | undefined) =>
  parseList<PreviousEmployerItem>(json);

/** An empty list is stored as null, not "[]" — nothing there means nothing there. */
export const serializeList = (rows: unknown[]) =>
  rows.length === 0 ? null : JSON.stringify(rows);

export const getEmployeeProfile = (id: string) =>
  apiGet<EmployeeProfile>(`/employees/${id}/profile`);

// PUT replaces the whole profile, so the previously-fetched object must be
// spread underneath the edits. Sending only the edited fields would null every
// statutory and payroll value the payroll screens own.
export const saveEmployeeProfile = (id: string, profile: EmployeeProfile) =>
  apiPut<EmployeeProfile>(`/employees/${id}/profile`, profile);

// ---- Documents ----
//
// Files attached to the employee's profile (ID scan, contract, certificate,
// etc). The server stores the bytes and returns only metadata — there's no
// public URL, since the file is served through an authenticated download
// route keyed by id.

export type EmployeeDocument = {
  id: string;
  name: string;
  mimeType: string;
  sizeBytes: number;
  uploadedAt: string;
};

export const getEmployeeDocuments = (id: string) =>
  apiGet<EmployeeDocument[]>(`/employees/${id}/documents`);

export const uploadEmployeeDocument = (id: string, file: File) => {
  const form = new FormData();
  form.append("file", file);
  return apiPostForm<EmployeeDocument>(`/employees/${id}/documents`, form);
};

export const deleteEmployeeDocument = (id: string, documentId: string) =>
  apiDelete<void>(`/employees/${id}/documents/${documentId}`);

/** Fetches the file's bytes, ready for `saveFile` (shared/lib/api-client). */
export const downloadEmployeeDocument = (id: string, doc: EmployeeDocument) =>
  apiGetFile(`/employees/${id}/documents/${doc.id}/download`, doc.name);

// ---- LHDN statutory forms ----
//
// Auto-generated per-employee PDFs (PCB 2(II), EA, CP22, CP22A, CP21, PCB/TP3),
// summarising the LHDN-required fields in our own layout — HR transcribes
// onto the official LHDN form before submission, or pastes into e-PCB.

export type LhdnFormDescriptor = {
  kind: string;
  code: string;
  title: string;
  description: string;
  needsYearPicker: boolean;
  enabled: boolean;
  disabledReason: string | null;
  /** CP22 only: "Due in N days" / "Overdue by N days" / "Overdue — file late". */
  badge: string | null;
  badgeVariant: string | null;
};

// `year` drives the year-scoped cards: EA is enabled only once that year is
// final for this employee, and says why not otherwise.
export const getLhdnForms = (id: string, year: number) =>
  apiGet<LhdnFormDescriptor[]>(`/employees/${id}/lhdn-forms?year=${year}`);

export const downloadLhdnForm = (id: string, kind: string, year: number | null) => {
  const query = year !== null ? `?year=${year}` : "";
  return apiGetFile(`/employees/${id}/lhdn-forms/${kind}/download${query}`, `${kind}.pdf`);
};

// ─── Bulk import ──────────────────────────────────────────────────────
//
// The one employee spreadsheet: adds new people and bulk-updates everyone's
// record — roster, profile, statutory and salary details. The XLSX leads with
// a READ ME sheet explaining the blank-cell choice below.

export type EmployeeImportResult = {
  ok: boolean;
  // A whole-file problem: unreadable, empty, a missing column.
  message: string | null;
  created: number;
  updated: number;
  errors: { row: number; message: string }[];
  // Imported, but worth a look — a nationality kept as typed, or payroll
  // columns ignored because this admin has no Payroll access.
  warnings: { row: number; message: string }[];

  // Shown ONCE and stored nowhere. Existing people — and anyone whose account
  // already existed in another company — are absent: they keep the password
  // they have, and the import never touches it.
  createdAccounts: { email: string; name: string; password: string }[];
};

export const downloadEmployeeImportTemplate = () =>
  apiGetFile("/employees/import/template", "employees-import-template.xlsx");

// The current roster in the import's own column order, so filling in a field
// for everyone is an edit rather than a retype.
export const downloadEmployeeExport = () =>
  apiGetFile("/employees/export", "employees.xlsx");

// ---- Employee details export ----

/** One column an export can include, under the heading the dialog lists it. */
export type EmployeeExportField = { key: string; label: string; group: string };

export type EmployeeExportFormat = "Xlsx" | "Pdf";

// What this admin may export — payroll columns only with Payroll access.
export const getEmployeeExportFields = () =>
  apiGet<EmployeeExportField[]>("/employees/export/fields");

// The chosen columns as a plain table to read, share or print. (The roster
// export above is the import's own workbook, for editing and re-importing.)
export const downloadEmployeeDetails = (
  format: EmployeeExportFormat,
  fields: string[],
  includeArchived: boolean,
) => {
  const query = new URLSearchParams({
    format,
    fields: fields.join(","),
    includeArchived: String(includeArchived),
  });
  return apiGetFile(
    `/employees/export?${query}`,
    format === "Pdf" ? "employee-details.pdf" : "employee-details.xlsx",
  );
};

// What a blank cell does to someone who already exists. A column missing from
// the file is left alone either way.
export type EmployeeImportBlankCells = "Keep" | "Erase";

export function importEmployees(file: File, blankCells: EmployeeImportBlankCells) {
  const form = new FormData();
  form.append("file", file);
  form.append("blankCells", blankCells);
  return apiPostForm<EmployeeImportResult>("/employees/import", form);
}
