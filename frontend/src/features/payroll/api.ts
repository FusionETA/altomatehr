import {
  ApiError,
  apiDelete,
  apiGet,
  apiGetFile,
  apiPostFile,
  apiPost,
  apiPostForm,
  apiPatch,
  apiPut,
} from "@/shared/lib/api-client";
import type { PayslipPasswordHistoryEntry } from "@/shared/components/PayslipPasswordHistory";

// Mirrors the backend Payroll module (later: generate this from the OpenAPI
// spec). Money arrives as a number; the backend computes in decimal and
// rounds before serialising, so nothing here should do arithmetic on it
// beyond display — see `lib/payroll-format`.

// ─── Settings ─────────────────────────────────────────────────────────

// The ÷ divisor for the ordinary rate of pay (EA s.60I). It does NOT govern
// incomplete-month proration — s.18A overrides that with calendar days.
export type WorkingDaysRule = "CALENDAR" | "TWENTY_SIX";

export const workingDaysRuleLabels: Record<WorkingDaysRule, string> = {
  CALENDAR: "Calendar days in the month",
  TWENTY_SIX: "26 days (Malaysian convention)",
};

export type PayrollSettings = {
  workingDaysRule: WorkingDaysRule;
  defaultEpfEmployeeRate: number;
  defaultEpfEmployerRate: number;
  hrdfEnabled: boolean;
  hrdfRate: number | null;
  autoApplySocsoEisRelief: boolean;
  // Dock unpaid leave approved in the Leave module. Off for a company whose
  // unpaid leave comes as pay lines on the run (e.g. from ABPay's timesheet).
  dockApprovedUnpaidLeave: boolean;
  // Payslip layout: Earnings shows one total per pay type, and the lines
  // behind each (one per outlet, an OT line's hours and rate) are listed in a
  // Breakdown section below. Off: every line in Earnings by its own name.
  payslipEarningsByType: boolean;
  // Payslip passwords — saved on their own (savePayslipPassword), never with
  // the rest of the settings. Each employee has their own password.
  lockPayslips: boolean;
  // What employees are told opens the PDF. Never the password itself.
  payslipPasswordHint: string;
  syncClaimsToXeroOnSubmit: boolean;
  syncPayrollToXeroOnSubmit: boolean;
  xeroMappingJson: string | null;
  payrollBankName: string | null;
  payorAccountHolderName: string | null;
  payorOrganisationCode: string | null;
  ecpPayorAccountNo: string | null;
  ecpPayorBic: string | null;
  // Read-only: the company is connected to ABPay (an active API key named
  // "ABPay…"), so the AB Pay timesheet export is offered. Never saved.
  abPayEnabled: boolean;
  // Read-only: the Payroll Vault is on — payslip passwords then stay on.
  payrollVaultEnabled: boolean;
  // False until the org saves for the first time. The GET returns the
  // statutory defaults rather than 404, so the form always has something to
  // render — this is what tells it whether those are real settings.
  isConfigured: boolean;
  updatedAt: string | null;
};

export type SavePayrollSettings = Omit<
  PayrollSettings,
  | "isConfigured"
  | "updatedAt"
  | "abPayEnabled"
  | "payrollVaultEnabled"
  | "lockPayslips"
  | "payslipPasswordHint"
>;

// Turn payslip passwords on or off. What opens each PDF is that employee's
// own payslip password — random until they change it on their Payslips page.
export const savePayslipPassword = (lockPayslips: boolean) =>
  apiPut<PayrollSettings>("/payroll/settings/payslip-password", { lockPayslips });

// One employee's payslip password (the same for all their payslips), for a
// payroll admin on a run they're on. Audited on the server.
export const getPayslipPdfPassword = (runId: string, employeeProfileId: string) =>
  apiGet<{ password: string }>(`/payroll/runs/${runId}/payslips/${employeeProfileId}/pdf-password`);

// One employee's previous payslip passwords (the last 5), newest first —
// dates only; each on request, audited on the server.
export const getPayslipPasswordHistory = (runId: string, employeeProfileId: string) =>
  apiGet<PayslipPasswordHistoryEntry[]>(
    `/payroll/runs/${runId}/payslips/${employeeProfileId}/pdf-password/history`,
  );
export const getPreviousPayslipPdfPassword = (runId: string, employeeProfileId: string, entryId: string) =>
  apiGet<{ password: string }>(
    `/payroll/runs/${runId}/payslips/${employeeProfileId}/pdf-password/history/${entryId}`,
  );

// Who on a run has a payslip password (profile ids, never the passwords) —
// for the run's table while locking is off: copies sent while it was on still
// need one.
export const getPayslipPasswordHolders = (runId: string) =>
  apiGet<{ employeeProfileIds: string[] }>(`/payroll/runs/${runId}/payslip-passwords`);

// Replaces it with a new random one — for someone who forgot theirs — and
// returns it so the admin can pass it on. Audited on the server.
export const resetPayslipPdfPassword = (runId: string, employeeProfileId: string) =>
  apiPost<{ password: string }>(`/payroll/runs/${runId}/payslips/${employeeProfileId}/pdf-password/reset`);

export const getPayrollSettings = () =>
  apiGet<PayrollSettings>("/payroll/settings");

export const savePayrollSettings = (settings: SavePayrollSettings) =>
  apiPut<PayrollSettings>("/payroll/settings", settings);

// ─── Company info ─────────────────────────────────────────────────────

export type IdType = "NRIC" | "PASSPORT" | "ARMY" | "POLICE";

// The employer's filing identity. Every statutory body issues its own
// registration, which is why these are separate fields rather than one
// "company number".
export type PayrollCompanyInfo = {
  employerName: string | null;
  employerTin: string | null;
  registrationNo: string | null;
  // The employer's own income-tax file: type code ("03 - C") and number.
  referenceType: string | null;
  referenceNo: string | null;
  // Form E / CP8D particulars, stored in LHDN's coded wording.
  employerCategory: string | null;
  employerStatus: string | null;
  cp8dFurnishType: string | null;
  perkesoEmployerCode: string | null;
  epfEmployerNo: string | null;
  hrdfEmployerNo: string | null;
  zakatNumber: string | null;
  addressLine1: string | null;
  addressLine2: string | null;
  postcode: string | null;
  city: string | null;
  state: string | null;
  country: string | null;
  phone: string | null;
  handphone: string | null;
  email: string | null;
  taxAgentName: string | null;
  taxAgentTin: string | null;
  taxAgentLicenceNo: string | null;
  taxAgentPhone: string | null;
  taxAgentEmail: string | null;
  taxAgentFirmName: string | null;
  taxAgentFirmAddressLine1: string | null;
  taxAgentFirmAddressLine2: string | null;
  taxAgentFirmPostcode: string | null;
  taxAgentFirmCity: string | null;
  taxAgentFirmState: string | null;
  declarantName: string | null;
  declarantIdType: IdType | null;
  declarantIdNumber: string | null;
  declarantPosition: string | null;
  isConfigured: boolean;
  updatedAt: string | null;
};

export type SavePayrollCompanyInfo = Omit<
  PayrollCompanyInfo,
  "isConfigured" | "updatedAt"
>;

export const getPayrollCompanyInfo = () =>
  apiGet<PayrollCompanyInfo>("/payroll/company-info");

export const savePayrollCompanyInfo = (info: SavePayrollCompanyInfo) =>
  apiPut<PayrollCompanyInfo>("/payroll/company-info", info);

// ─── Runs ─────────────────────────────────────────────────────────────

export type PayrollRunStatus = "DRAFT" | "PENDING_APPROVAL" | "SUBMITTED";

// COMPUTED came out of the calc engine. IMPORTED was seeded from a YTD
// migration and its figures were taken as typed, never recomputed.
export type PayrollRunSource = "COMPUTED" | "IMPORTED";

export type XeroSyncStatus = "NOT_SYNCED" | "SYNCED" | "ERROR";

export type PayrollRun = {
  id: string;
  periodYear: number;
  periodMonth: number;
  periodLabel: string;
  // A month can be split into runs, one per staff group. Every run after the
  // month's first is named; `label` is "October 2026 – Workers" (just the
  // month when unnamed) — show it wherever runs of one month sit together.
  name: string | null;
  label: string;
  runNumber: number;
  status: PayrollRunStatus;
  source: PayrollRunSource;
  // Pay figures are final (an ABPay import): joiners and leavers are paid as
  // sent rather than prorated a second time.
  skipProration: boolean;
  // For an admin limited to some policies: the run has people outside them,
  // so they can view it but not change it. Always false for everyone else.
  hasPeopleOutsideYourAccess: boolean;
  employeeCount: number;
  totalGross: number;
  /** Gross less deductions the company keeps — what's shown as Gross (PayrollPanda's figure). */
  totalGrossShown: number;
  totalNet: number;
  totalEmployeeEpf: number;
  totalEmployerEpf: number;
  totalEmployeeSocso: number;
  totalEmployerSocso: number;
  totalEmployeeEis: number;
  totalEmployerEis: number;
  totalEmployeeSkbbk: number;
  totalPcb: number;
  totalCp38: number;
  totalZakat: number;
  totalHrdf: number;
  employeesSubjectToHrdf: number;
  totalWagesSubjectToHrdf: number;
  totalCostToEmployer: number;
  generatedAt: string | null;
  submittedForApprovalAt: string | null;
  submittedForApprovalById: string | null;
  submittedAt: string | null;
  submittedById: string | null;
  // When the approved payslips were released to employees, and by whom.
  // Approval alone doesn't show them on anyone's Payslips page.
  payslipsReleasedAt: string | null;
  payslipsReleasedById: string | null;
  // Can the employees see this run's payslips? True for an imported month.
  payslipsReleased: boolean;
  approvalRejectionReason: string | null;
  // The run's inputs have changed since its payslips were generated, so what
  // is on screen is behind what it would produce. Blocks submission.
  isStale: boolean;
  xeroManualJournalId?: string | null;
  xeroJournalNumber?: string | null;
  xeroSyncStatus?: XeroSyncStatus;
  xeroSyncError?: string | null;
  xeroSyncedAt?: string | null;
  // LHDN's receipts for this month's MTD (CP39) and CP38 payments, printed on
  // each employee's PCB 2(II). Recorded once the month is approved and paid.
  pcbReceiptNo?: string | null;
  pcbReceiptDate?: string | null;
  cp38ReceiptNo?: string | null;
  cp38ReceiptDate?: string | null;
  createdAt: string;
  updatedAt: string;
};

export type SalaryType = "MONTHLY" | "HOURLY";

export type PayslipLineKind = "ALLOWANCE" | "DEDUCTION" | "REIMBURSEMENT";

export type PayslipLineItem = {
  id: string;
  kind: PayslipLineKind;
  label: string;
  amount: number;
  category: string | null;
  // What of this line actually feeds the PCB base — an allowance under its
  // annual exemption ceiling carries less than its full amount.
  pcbTaxableAmount: number | null;
  claimId: string | null;
  subjectToEpf: boolean;
  subjectToSocso: boolean;
  subjectToEis: boolean;
  subjectToPcb: boolean;
};

export type Payslip = {
  id: string;
  employeeProfileId: string;
  userId: string;
  // Snapshots: what was true at generation. A later salary edit must not
  // rewrite what a filed month paid.
  snapshotName: string;
  snapshotEmployeeNumber: string | null;
  snapshotPosition: string | null;
  snapshotNationality: string | null;
  snapshotIsResident: boolean;
  snapshotSalaryType: SalaryType;
  snapshotMonthlySalary: number | null;
  snapshotHourlyRate: number | null;
  totalWorkingDays: number;
  proratedDays: number;
  prorationDaysInPeriod: number;
  proratedFactor: number;
  workedHours: number | null;
  expectedHours: number | null;
  unpaidLeaveDays: number | null;
  basicPay: number;
  proratedPay: number;
  otNormalHours: number;
  otRestHours: number;
  otPublicHours: number;
  // The company's own overtime types paid, named and rated as at generation.
  otCustom: PayslipOvertimeLine[];
  otPay: number;
  totalAllowances: number;
  totalReimbursements: number;
  totalDeductions: number;
  totalBenefitsInKind: number;
  epfEmployee: number;
  epfEmployer: number;
  socsoEmployee: number;
  socsoEmployer: number;
  eisEmployee: number;
  eisEmployer: number;
  skbbkEmployee: number;
  skbbkWage: number;
  pcb: number;
  pcbNormal: number;
  pcbAdditional: number;
  pcbCalculationJson: string | null;
  cp38: number;
  // Additional PCB (Employment Income). Kept off `pcb` so next month's
  // formula ignores it, but withheld and filed WITH it — show `pcb + voluntaryPcb`.
  voluntaryPcb: number;
  zakat: number;
  hrdf: number;
  hrdfWage: number;
  grossPay: number;
  /** Gross less deductions the company keeps — what the run table shows as Gross
   *  (PayrollPanda's figure). grossPay stays the statutory figure. */
  grossShown: number;
  netPay: number;
  totalCostToEmployer: number;
  // The part of `pcb` the company paid instead of deducting it ("PCB borne by
  // employer"); 0 otherwise. Not taken from net pay.
  pcbBorneByEmployer: number;
  // Missing TIN / EPF / SOCSO numbers, recorded at generation. The
  // readiness guard reads the same facts before a submission is accepted.
  statutoryWarnings: string[];
  lineItems: PayslipLineItem[];
  // What the payslip LISTS — the PDF prints the same. One overtime row per
  // multiplier; empty when there is nothing to break down.
  overtimeRows: PayslipOvertimeRow[];
  // The named lines under Earnings / Deductions. Null when they don't add up
  // to the total (an imported payslip): show the totals instead.
  earningLines: PayslipDisplayLine[] | null;
  deductionLines: PayslipDisplayLine[] | null;
  // With earnings shown by type (payroll setting), the lines behind each
  // total in earningLines. Null when the setting is off or nothing itemises.
  earningBreakdown: PayslipBreakdownGroup[] | null;
  // On the payslip but not in pay: benefits in kind and TP1 reliefs.
  notInPayLines: PayslipDisplayLine[];
};

export type PayslipOvertimeRow = {
  label: string; // "1.5 TIMES"
  multiplier: number;
  rate: number; // pay for one hour at this multiplier
  hours: number;
  amount: number;
};

export type PayslipDisplayLine = {
  label: string;
  amount: number; // negative when it comes off gross
};

export type PayslipBreakdownGroup = {
  label: string; // the pay type: "Commission"
  total: number;
  lines: PayslipDisplayLine[];
};

export type PayrollRunDetail = {
  run: PayrollRun;
  payslips: Payslip[];
  // The roster chosen when the draft was created. Empty = a pre-picker run,
  // which covers everyone on the payroll.
  memberEmployeeProfileIds?: string[];
  // True when the run has a roster even if the list above is empty — a
  // limited admin only gets their own people, so a run of someone else's
  // staff comes back with none.
  hasRoster?: boolean;
};

export type SkippedEmployee = {
  employeeProfileId: string;
  name: string;
  reason: string;
};

export type GenerateResult = {
  detail: PayrollRunDetail;
  payslipCount: number;
  // Who was left out and why — an archived profile, no salary on file, a
  // leave date before the period. Shown rather than silently dropped.
  skippedEmployees: SkippedEmployee[];
};

export const getPayrollRuns = () => apiGet<PayrollRun[]>("/payroll/runs");

export const getPayrollRun = (id: string) =>
  apiGet<PayrollRunDetail>(`/payroll/runs/${id}`);

// The "Start a payroll run" picker: policies and the payable employees under
// each, so the admin can scope a draft before creating it.
export type PayrollPickerMember = {
  employeeProfileId: string;
  name: string;
  employeeId: string;
  jobTitle: string;
  // Already in another run this month — a person is paid in one run a month,
  // so they're shown but can't be picked.
  takenByRunId?: string | null;
  takenByRunLabel?: string | null;
};

export type PayrollPickerPolicy = {
  id: string;
  name: string;
  isDefault: boolean;
  members: PayrollPickerMember[];
};

export type PayrollRunPicker = {
  policies: PayrollPickerPolicy[];
  // The month already has an unnamed run (counting ones this admin can't
  // see), so the new run needs a name.
  monthHasUnnamedRun?: boolean;
};

// For the month being started: someone archived is still listed when their
// last day falls in or after it — they're owed that month up to that day.
export const getPayrollRunPicker = (year: number, month: number) =>
  apiGet<PayrollRunPicker>(`/payroll/runs/picker?year=${year}&month=${month}`);

// Rename a run (any status — it's a label). "" clears the name, which the
// server refuses while another run in the month is unnamed.
export const renamePayrollRun = (id: string, name: string) =>
  apiPatch<PayrollRun>(`/payroll/runs/${id}`, { name });

export type CreatePayrollRunInput = {
  periodYear: number;
  periodMonth: number;
  // Needed when the month already has a run — it tells the runs apart.
  name?: string;
  // The ticked policies and the individually-unticked employees. Omitted by
  // callers with no scope, which the backend reads as "the whole roster".
  policyIds?: string[];
  excludedEmployeeProfileIds?: string[];
  skipProration?: boolean;
};

export const createPayrollRun = (input: CreatePayrollRunInput) =>
  apiPost<PayrollRun>("/payroll/runs", input);

// Draft only. Changing it on a generated run makes the run ask for a re-run.
export const setPayrollRunSkipProration = (id: string, skipProration: boolean) =>
  apiPatch<PayrollRun>(`/payroll/runs/${id}`, { skipProration });

export const generatePayrollRun = (id: string) =>
  apiPost<GenerateResult>(`/payroll/runs/${id}/generate`);

export const deletePayrollRun = (id: string) =>
  apiDelete<void>(`/payroll/runs/${id}`);

// ─── The status machine ───────────────────────────────────────────────

export const submitPayrollRun = (id: string) =>
  apiPost<PayrollRun>(`/payroll/runs/${id}/submit`);

export const approvePayrollRun = (id: string) =>
  apiPost<PayrollRun>(`/payroll/runs/${id}/approve`);

// Shows an approved run's payslips to its employees.
export const releasePayslips = (id: string) =>
  apiPost<PayrollRun>(`/payroll/runs/${id}/release-payslips`);

export const rejectPayrollRun = (id: string, reason: string | null) =>
  apiPost<PayrollRun>(`/payroll/runs/${id}/reject`, { reason });

export const revertPayrollRun = (id: string) =>
  apiPost<PayrollRun>(`/payroll/runs/${id}/revert`);

export type LhdnReceipts = {
  pcbReceiptNo: string | null;
  pcbReceiptDate: string | null;
  cp38ReceiptNo: string | null;
  cp38ReceiptDate: string | null;
};

// Approved runs only. A blank field clears it.
export const setPayrollRunLhdnReceipts = (id: string, body: LhdnReceipts) =>
  apiPut<PayrollRun>(`/payroll/runs/${id}/lhdn-receipts`, body);

// Reverting a month also reverts every later submitted month in the same
// year, because their year-to-date figures were computed off it. This names
// them BEFORE the admin commits.
export type RevertImpact = {
  // The period labels of the later months this revert will also take back.
  alsoReverted: string[];
};

export const getRevertImpact = (id: string) =>
  apiGet<RevertImpact>(`/payroll/runs/${id}/revert-impact`);

// ─── Readiness ────────────────────────────────────────────────────────

// What the statutory files will need that the org does not yet have.
// Enforced before a submission is accepted, so it is shown on the run page
// rather than sprung at the end.
export type PayrollReadiness = {
  ok: boolean;
  totalMissingCount: number;
  orgIssues: string[];
  // userId: whose record to open to fill the gap (missing from an older API).
  employeeIssues: { name: string; employeeCode: string; missing: string[]; userId?: string | null }[];
};

export const getPayrollReadiness = (id: string) =>
  apiGet<PayrollReadiness>(`/payroll/runs/${id}/readiness`);

// ─── Mid-cycle salary changes ─────────────────────────────────────────

export type SalaryChangeScenario =
  | "OVERPAID"
  | "UNDERPAID"
  | "MATCHED"
  | "UNKNOWN";

// The engine pays ONE salary for the whole month, so a raise effective
// mid-period leaves the payslip out by the prorated delta. This is advisory:
// it computes the correction and suggests the line, the admin decides.
export type SalaryChangeHint = {
  payslipId: string;
  employeeProfileId: string;
  employeeName: string;
  salaryChangeId: string;
  effectiveDate: string;
  previousMonthlySalary: number;
  newMonthlySalary: number;
  reasonLabel: string;
  payslipSnapshotMonthlySalary: number;
  outcome: SalaryChangeScenario;
  prorationRule: WorkingDaysRule;
  totalDaysInPeriod: number;
  daysAtOldRate: number;
  daysAtNewRate: number;
  // Always non-negative — the direction is in `outcome`.
  delta: number;
  suggestedLineItem: {
    kind: PayslipLineKind;
    category: string;
    label: string;
    amount: number;
  } | null;
  alreadyApplied: boolean;
};

export const getSalaryChangeHints = (id: string) =>
  apiGet<SalaryChangeHint[]>(`/payroll/runs/${id}/salary-change-hints`);

// ─── Salary history ───────────────────────────────────────────────────

export type SalaryChangeReason = "RAISE" | "PROMOTION" | "DEMOTION" | "RESTRUCTURE" | "OTHER";

export const SALARY_CHANGE_REASONS: SalaryChangeReason[] = [
  "RAISE",
  "PROMOTION",
  "DEMOTION",
  "RESTRUCTURE",
  "OTHER",
];

export const SALARY_CHANGE_REASON_LABELS: Record<SalaryChangeReason, string> = {
  RAISE: "Raise",
  PROMOTION: "Promotion",
  DEMOTION: "Demotion",
  RESTRUCTURE: "Restructure",
  OTHER: "Other",
};

// One real salary change (a raise, promotion …). Typo corrections are never
// recorded — the admin says which it was when saving the new salary.
export type SalaryChange = {
  id: string;
  employeeProfileId: string;
  effectiveDate: string;
  previousSalaryType: "MONTHLY" | "HOURLY";
  previousMonthlySalary: number | null;
  previousHourlyRate: number | null;
  newSalaryType: "MONTHLY" | "HOURLY";
  newMonthlySalary: number | null;
  newHourlyRate: number | null;
  reason: SalaryChangeReason;
  reasonLabel: string;
  // Null across a monthly ⇄ hourly switch.
  raisePercent: number | null;
  notes: string | null;
  changedByName: string | null;
  createdAt: string;
};

export const salaryHistoryPath = (employeeProfileId: string) =>
  `/payroll/salary-changes/${employeeProfileId}`;

// Newest first.
export const getSalaryHistory = (employeeProfileId: string) =>
  apiGet<SalaryChange[]>(salaryHistoryPath(employeeProfileId));

// ─── Salary adjustment import ─────────────────────────────────────────
// New salaries for many employees at once (an increment round), each
// recorded in the salary history with its effective date and reason.

export type SalaryAdjustmentImportResult = {
  ok: boolean;
  // A whole-file problem: unreadable, a missing column.
  message: string | null;
  errors: { row: number; message: string }[];
  // Recorded in the salary history.
  changed: number;
  // A salary set for the first time — not a change, so not recorded.
  firstSalaries: number;
  // New Salary equal to the current one.
  unchanged: number;
};

// Pre-filled with every payroll employee's current salary.
export const downloadSalaryAdjustmentTemplate = () =>
  apiGetFile("/payroll/salary-changes/import/template", "salary-adjustments.xlsx");

export function importSalaryAdjustments(file: File) {
  const form = new FormData();
  form.append("file", file);
  return apiPostForm<SalaryAdjustmentImportResult>("/payroll/salary-changes/import", form);
}

// ─── Xero ─────────────────────────────────────────────────────────────

export type XeroPreviewLine = {
  accountCode: string;
  description: string;
  // Positive debits, negative credits — Xero's own convention.
  amount: number;
  trackingOption: string | null;
  // The debit slot the line came from; null on credits.
  source?: string | null;
};

export type XeroPreview = {
  ok: boolean;
  error: string | null;
  narration: string;
  date: string;
  lines: XeroPreviewLine[];
  xeroManualJournalId: string | null;
  status: XeroSyncStatus;
  // Must be zero. Xero rejects an unbalanced journal, and one that posted
  // would misstate the books.
  balance: number;
  totalDebits: number;
  totalCredits: number;
  // AI_SPLIT when the lines are the split ones; checks then say what was
  // checked (and why it can't post when ok is false).
  journalMode?: XeroJournalMode;
  checks?: XeroSplitCheck[] | null;
};

// Current staff on teams in more than one project with no main project:
// their pay posts under "(No project)", untagged, until one is set.
export const getPeopleNeedingMainProject = () =>
  apiGet<string[]>("/payroll/settings/xero/needs-main-project");

export const getXeroPreview = (id: string) =>
  apiGet<XeroPreview>(`/payroll/runs/${id}/xero/preview`);

export type XeroSyncResult = {
  found: boolean;
  ok: boolean;
  manualJournalId: string | null;
  lineCount: number;
  alreadyPosted: boolean;
  error: string | null;
};

export const syncPayrollToXero = (id: string) =>
  apiPost<XeroSyncResult>(`/payroll/runs/${id}/xero/sync`);

// ─── Documents and statutory files ────────────────────────────────────

// Every download is a file rather than JSON, so they share one helper. The
// backend answers 409 with a specific reason when the org is missing a field
// the file needs — api-client surfaces that as the thrown message.
const download = (path: string, fallbackName: string) =>
  apiGetFile(path, fallbackName);

export const downloadPayslipPdf = (runId: string, employeeProfileId: string) =>
  download(
    `/payroll/runs/${runId}/documents/payslip/${employeeProfileId}`,
    "payslip.pdf",
  );

// Borang PCB/TP1 for one employee, and the month's list of TP1 / TP3
// claimants — both required by LHDN's MTD spec. Approved runs only.
export const downloadTp1Form = (runId: string, employeeProfileId: string) =>
  download(`/payroll/runs/${runId}/documents/tp1/${employeeProfileId}`, "TP1.pdf");

export const downloadTp1Claims = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/tp1-claims`, "TP1_TP3_Claims.pdf");

export const downloadAllPayslips = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/payslips`, "payslips.zip");

// One employee's approved payslips for a year (from their profile): which
// months there are, then those payslips as one ZIP of the run's per-month PDFs.
// With no year, the server picks their latest year with payslips.
export type EmployeeYearPayslips = {
  year: number;
  /** Years with approved payslips, newest first. */
  years: number[];
  months: { month: number; periodLabel: string; imported: boolean }[];
  passwordProtected: boolean;
};

export const employeeYearPayslipsPath = (employeeProfileId: string, year: number | null) =>
  `/payroll/employees/${employeeProfileId}/payslips${year === null ? "" : `?year=${year}`}`;

export const getEmployeeYearPayslips = (employeeProfileId: string, year: number | null) =>
  apiGet<EmployeeYearPayslips>(employeeYearPayslipsPath(employeeProfileId, year));

export const downloadEmployeeYearPayslips = (employeeProfileId: string, year: number) =>
  download(`/payroll/employees/${employeeProfileId}/payslips/${year}/download`, `Payslips_${year}.zip`);

export const downloadPayrollSummary = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/summary`, "payroll-summary.pdf");

// The same summary as an Excel workbook — same figures, one row per employee,
// plus the totals block and each employee's itemised pay on their own sheets.
export const downloadPayrollSummaryXlsx = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/summary?format=xlsx`, "payroll-summary.xlsx");

// Every run in a month as one summary — for checking a split month as a
// whole. Read-only; each run still files and pays on its own.
export const downloadMonthSummary = (year: number, month: number, format: "pdf" | "xlsx") =>
  download(
    `/payroll/runs/month/${year}/${month}/summary${format === "xlsx" ? "?format=xlsx" : ""}`,
    `payroll-summary-${year}-${String(month).padStart(2, "0")}.${format}`,
  );

// Everyone the bank file doesn't pay — other banks / e-wallets, cash, cheque,
// and anyone missing bank details — to pay by hand.
export const downloadManualPayments = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/manual-payments`, "manual-payments.xlsx");

// The run in AB Pay's timesheet layout (Sheet1, re-importable by the ABPay
// app) with each employee's statutory figures on a second sheet.
export const downloadAbPayTimesheet = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/ab-pay-timesheet`, "ABPay timesheet.xlsx");

// Every allowance / every non-statutory deduction on the run, one row per
// employee and one column per item.
export const downloadAllowanceReport = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/allowances`, "allowance-report.xlsx");

export const downloadDeductionReport = (runId: string) =>
  download(`/payroll/runs/${runId}/documents/deductions`, "deduction-report.xlsx");

// Both reports in one zip. A run with only one of the two zips that one;
// `note` then says which is missing and why.
export const downloadAllowanceDeductionZip = async (runId: string) => {
  const file = await download(
    `/payroll/runs/${runId}/documents/allowances-deductions`,
    "Allowance_Deduction_Reports.zip",
  );
  const skipped = file.headers?.get("X-Bundle-Skipped") ?? "";
  const note = skipped.includes("deductions")
    ? "Allowance report only: no deductions on this run other than EPF, SOCSO, EIS and PCB."
    : skipped.includes("allowances")
      ? "Deduction report only: no allowances on this run."
      : undefined;
  return { ...file, note };
};

export const downloadPaymentSchedule = (runId: string) =>
  download(
    `/payroll/runs/${runId}/documents/payment-schedule`,
    "payment-schedule.pdf",
  );

// ─── Emailing payslips ──────────────────────────────────────────────────
//
// Manual, admin-triggered — never automatic. Refused (409, thrown as an
// ApiError) unless the run is SUBMITTED, same gate as every download above.
// A single send either succeeds or throws — there's no partial outcome to
// report. A bulk send is different: the run-level gate still throws, but
// once past it, one employee failing does not fail the request — the 200
// body names who got sent and who didn't.

export type PayslipEmailFailure = { employeeName: string; reason: string };

export type PayslipEmailBulkResult = {
  sent: number;
  failed: PayslipEmailFailure[];
};

export const emailPayslip = (runId: string, employeeProfileId: string) =>
  apiPost<void>(
    `/payroll/runs/${runId}/documents/payslip/${employeeProfileId}/email`,
  );

export const emailRunPayslips = (runId: string) =>
  apiPost<PayslipEmailBulkResult>(`/payroll/runs/${runId}/email-payslips`);

export const downloadPcbDetails = (runId: string) =>
  download(
    `/payroll/runs/${runId}/documents/pcb-details`,
    "pcb-calculation-details.pdf",
  );

// The layout is decided by the company's own payroll bank, not by the caller
// — so there is one endpoint and the server picks. `channel` applies to Hong
// Leong only, which publishes two upload portals taking different files;
// `recipientReference` to Hong Leong and OCBC; `tapeId` and `idCheck` to OCBC.
// Every other bank ignores them.
export const downloadBankFile = (
  runId: string,
  paymentDate?: string,
  options?: { channel?: HlbChannel; recipientReference?: string; tapeId?: string; idCheck?: boolean },
) => {
  const query = new URLSearchParams();
  if (paymentDate) query.set("paymentDate", paymentDate);
  if (options?.channel) query.set("channel", options.channel);
  if (options?.recipientReference) {
    query.set("recipientReference", options.recipientReference);
  }
  if (options?.tapeId) query.set("tapeId", options.tapeId);
  if (options?.idCheck) query.set("idCheck", "true");

  return download(
    `/payroll/runs/${runId}/documents/bank-file${query.size > 0 ? `?${query}` : ""}`,
    // Only a fallback — every format names its own file, and they are not all
    // spreadsheets.
    "bank-file",
  );
};

export type HlbChannel = "ConnectFirst" | "ConnectBiz";

// OCBC Velocity statutory payments: the month's EPF, SOCSO, EIS or PCB paid
// from the company's OCBC account. `debitDate` is when OCBC debits it (the
// server defaults to the 15th of the next month); `testFile` marks KWSP's and
// PERKESO's first, test submission (ignored for EIS and PCB).
export type OcbcStatutoryFile = "epf" | "socso" | "eis" | "pcb";

export const downloadOcbcStatutory = (
  runId: string,
  file: OcbcStatutoryFile,
  options: { debitDate?: string; tapeId?: string; testFile?: boolean },
) => {
  const query = new URLSearchParams();
  if (options.debitDate) query.set("debitDate", options.debitDate);
  if (options.tapeId) query.set("tapeId", options.tapeId);
  if (options.testFile) query.set("testFile", "true");
  return download(
    `/payroll/runs/${runId}/documents/ocbc/${file}${query.size > 0 ? `?${query}` : ""}`,
    `OCBC_${file.toUpperCase()}.txt`,
  );
};

export const downloadEpfCsv = (runId: string) =>
  download(`/payroll/runs/${runId}/files/epf`, "EPF_iAkaun.csv");

export const downloadPerkesoTxt = (runId: string) =>
  download(`/payroll/runs/${runId}/files/socso-eis`, "SOCSO_EIS.txt");

export const downloadPerkesoSkbbkTxt = (runId: string) =>
  download(`/payroll/runs/${runId}/files/socso-eis-skbbk`, "SOCSO_EIS_SKBBK.txt");

export const downloadPcbTxt = (runId: string) =>
  download(`/payroll/runs/${runId}/files/pcb`, "PCB.txt");

// The same CP39 file with CIMB BizChannel's header, for its IRB CP39 upload.
// Not in the statutory zip: it's the PCB filing again, for a different portal.
export const downloadPcbCimbTxt = (runId: string) =>
  download(`/payroll/runs/${runId}/files/pcb-cimb`, "PCB_CIMB.txt");

// The four statutory uploads in one zip. A file that couldn't be produced is
// left out and its key listed in `skipped` ("epf", "socso-eis",
// "socso-eis-skbbk", "pcb"); its reason comes from downloading it alone.
export const downloadStatutoryZip = async (runId: string) => {
  const file = await download(`/payroll/runs/${runId}/files/statutory`, "Statutory.zip");
  const skipped = (file.headers?.get("X-Bundle-Skipped") ?? "")
    .split(",")
    .filter((key) => key.length > 0);
  return { file, skipped };
};

// Several of a month's approved runs filed as ONE statutory file — for a
// company that submits some of its runs together. "statutory" is all four in
// a zip (with any that couldn't be made listed in `skipped`).
export type CombinableFile =
  | "statutory"
  | "epf"
  | "socso-eis"
  | "socso-eis-skbbk"
  | "pcb"
  | "pcb-cimb"
  | "summary"
  | "summary-xlsx";

export const downloadCombinedFile = async (
  year: number,
  month: number,
  runIds: string[],
  file: CombinableFile,
) => {
  const result = await download(
    `/payroll/runs/month/${year}/${month}/files/${file}?runs=${encodeURIComponent(runIds.join(","))}`,
    file === "statutory"
      ? "Statutory.zip"
      : file === "epf"
        ? "EPF_iAkaun.csv"
        : file === "summary"
          ? "Payroll_Summary.pdf"
          : file === "summary-xlsx"
            ? "Payroll_Summary.xlsx"
            : `${file}.txt`,
  );
  const skipped = (result.headers?.get("X-Bundle-Skipped") ?? "")
    .split(",")
    .filter((key) => key.length > 0);
  return { file: result, skipped };
};

// ─── The payroll roster ───────────────────────────────────────────────

export type PaymentMethod = "BANK_TRANSFER" | "OTHER_TRANSFER" | "CASH" | "CHEQUE";

// Keyed by employeeProfileId, NOT the user id that `/employees` returns —
// payslips, loans and salary changes all reference the profile, so this is
// the id anything payroll attaches to a person needs.
export type PayrollEmployee = {
  employeeProfileId: string;
  userId: string;
  name: string;
  email: string;
  employeeNumber: string | null;
  department: string | null;
  jobTitle: string | null;

  salaryType: SalaryType;
  monthlySalary: number | null;
  hourlyRate: number | null;

  contributeToEpf: boolean;
  epfNumber: string | null;
  epfEmployeeRate: number;
  socsoNumber: string | null;
  contributeToEis: boolean;
  incomeTaxNumber: string | null;

  paymentMethod: PaymentMethod;
  bankName: string | null;
  bankAccountNumber: string | null;

  idNumber: string | null;
  idType: IdType | null;
  dateOfBirth: string | null;
  nationality: string | null;
  hasPr: boolean;
  isResident: boolean;

  joinDate: string | null;
  leaveDate: string | null;
  isArchived: boolean;

  // Why a run would leave them out. Null when they are payable.
  notPayableReason: string | null;

  // The same gaps the run readiness check reports, computed off the live
  // profile — so they can be cleared before a run exists.
  missing: string[];

  // Which profile sections ("Personal" / "Employment" / "Statutory") are short
  // of what a run needs to INCLUDE this person. Distinct from `missing`, which
  // is what the statutory files need before a run can be SUBMITTED — someone
  // can be fine on one and not the other. Empty means ready for payroll.
  profileIncompleteSections: string[];

  // False for an org member with no EmployeeProfile row at all. Distinct from
  // "these sections are short": nothing has been filled in for them yet.
  hasPayrollProfile: boolean;

  // The profile's recurring allowances and deductions, paid every run.
  fixedAllowances: FixedAllowanceRow[];
};

export const getPayrollEmployees = (includeArchived = false) =>
  apiGet<PayrollEmployee[]>(
    `/payroll/employees${includeArchived ? "?includeArchived=true" : ""}`,
  );

// ─── Bulk import / export ─────────────────────────────────────────────

export type TabularFormat = "Csv" | "Xlsx";

// Per-row, so the answer is a report rather than one pass/fail for the file.
// Skipped is not a failure: the importers are idempotent, so re-uploading a
// corrected file reports the untouched rows as skipped instead of duplicating
// them.
export type TabularImportResult = {
  imported: number;
  skipped: number;
  failed: number;
  errors: { row: number; message: string }[];
  // Imported, but worth a look — e.g. a nationality kept as typed because it
  // could not be matched to the list.
  warnings?: { row: number; message: string }[];
};


// ─── Loans ────────────────────────────────────────────────────────────

// FIXED divides the principal over a number of months; CUSTOM fixes the
// monthly amount and derives the count. Either way the LAST installment
// absorbs the rounding, so the schedule sums to the principal exactly.
export type LoanRepaymentMode = "FIXED" | "CUSTOM";

// PAUSED deducts nothing from `pausedFrom` until an admin resumes it.
export type LoanStatus = "ACTIVE" | "COMPLETED" | "CANCELLED" | "PAUSED";

// Repaid the same way; the type decides which deduction the payslip shows and
// which Xero account it credits.
export type LoanType = "LOAN" | "ADVANCE";

// Money repaid outside payroll — cash, a transfer.
export type LoanRepayment = {
  id: string;
  amount: number;
  paidOn: string; // yyyy-mm-dd
  notes: string | null;
};

export type LoanInstallment = {
  index: number;
  year: number;
  month: number;
  periodLabel: string;
  // Paid is derived from whether that period has a SUBMITTED run — never
  // stored. Reverting a month therefore un-pays its installment for free.
  paid: boolean;
  amount: number;
  // Under a pause not yet resumed, or after a cancellation — nothing is taken.
  paused: boolean;
  // Its month is submitted or awaiting approval, so it cannot change.
  locked: boolean;
};

export type EmployeeLoan = {
  id: string;
  employeeProfileId: string;
  employeeName: string;
  type: LoanType;
  // The day the money was given out, when it was recorded (yyyy-mm-dd).
  paidOutOn: string | null;
  principalAmount: number;
  mode: LoanRepaymentMode;
  installmentAmount: number;
  startYear: number;
  startMonth: number;
  installmentCount: number;
  status: LoanStatus;
  notes: string | null;
  schedule: LoanInstallment[];
  paidInstallments: number;
  // Through payroll. `remainingAmount` is also less `repaidOutsideAmount`.
  paidAmount: number;
  repaidOutsideAmount: number;
  outsideRepayments: LoanRepayment[];
  remainingAmount: number;
  endYear: number;
  endMonth: number;
  fullyRepaid: boolean;
  // Editing the terms of a loan already repaying would restate months
  // already filed, so the form locks on this.
  hasStarted: boolean;
  pausedFromYear: number | null;
  pausedFromMonth: number | null;
  // The earliest month a re-plan, skip or pause can touch.
  firstEditableYear: number;
  firstEditableMonth: number;
  // What a re-plan spreads: the amount lent less every locked installment and
  // everything repaid outside payroll.
  remainingToPlan: number;
  // Advisory — repayments past the leaving date, loans over half the salary.
  warnings: string[];
};

// Re-plan what a started loan still owes: over N months (FIXED), at RM X a
// month (CUSTOM), or month by month (remainder). Filed months never change.
export type ReplanLoan = {
  mode: LoanRepaymentMode;
  installmentCount?: number | null;
  installmentAmount?: number | null;
  remainder?: number[] | null;
};

export type SaveEmployeeLoan = {
  employeeProfileId: string;
  type: LoanType;
  paidOutOn: string | null;
  principalAmount: number;
  mode: LoanRepaymentMode;
  installmentCount: number | null;
  installmentAmount: number | null;
  startYear: number;
  startMonth: number;
  notes: string | null;
  // A hand-varied schedule — a lighter month, a lump sum at bonus time.
  // Must add up to the principal. Omitted means an equal split.
  schedule?: number[] | null;
};

export const getEmployeeLoans = (employeeProfileId?: string) =>
  apiGet<EmployeeLoan[]>(
    `/payroll/loans${employeeProfileId ? `?employeeProfileId=${employeeProfileId}` : ""}`,
  );

export const createEmployeeLoan = (body: SaveEmployeeLoan) =>
  apiPost<EmployeeLoan>("/payroll/loans", body);

export const updateEmployeeLoan = (id: string, body: SaveEmployeeLoan) =>
  apiPut<EmployeeLoan>(`/payroll/loans/${id}`, body);

// Cancelling stops future deductions while leaving the ones already taken
// explained — which is why a started loan cannot be deleted.
export const cancelEmployeeLoan = (id: string) =>
  apiPost<EmployeeLoan>(`/payroll/loans/${id}/cancel`);

export const reactivateEmployeeLoan = (id: string) =>
  apiPost<EmployeeLoan>(`/payroll/loans/${id}/reactivate`);

export const deleteEmployeeLoan = (id: string) =>
  apiDelete<void>(`/payroll/loans/${id}`);

export const replanEmployeeLoan = (id: string, body: ReplanLoan) =>
  apiPost<EmployeeLoan>(`/payroll/loans/${id}/replan`, body);

// RM 0 for `months` months from the given one; everything later moves back.
export const skipEmployeeLoanMonths = (
  id: string,
  body: { fromYear: number; fromMonth: number; months: number },
) => apiPost<EmployeeLoan>(`/payroll/loans/${id}/skip`, body);

export const pauseEmployeeLoan = (id: string, body: { fromYear: number; fromMonth: number }) =>
  apiPost<EmployeeLoan>(`/payroll/loans/${id}/pause`, body);

// The given month deducts again; the paused months become RM 0.
export const resumeEmployeeLoan = (id: string, body: { year: number; month: number }) =>
  apiPost<EmployeeLoan>(`/payroll/loans/${id}/resume`, body);

// Cash or a transfer. Comes off the end of the plan.
export const addLoanRepayment = (
  id: string,
  body: { amount: number; paidOn: string; notes: string | null },
) => apiPost<EmployeeLoan>(`/payroll/loans/${id}/repayments`, body);

// Recorded by mistake: the amount goes back on the end of the plan.
export const removeLoanRepayment = (id: string, repaymentId: string) =>
  apiDelete<EmployeeLoan>(`/payroll/loans/${id}/repayments/${repaymentId}`);

// ─── Annual filings ───────────────────────────────────────────────────

export type PayrollAnnualReportKind =
  | "FORM_EA_BULK_PDF"
  | "FORM_E_CP8D_PDF"
  | "CP8D_EMPLOYER_TXT"
  | "CP8D_EMPLOYEE_TXT"
  | "PCB2II_BULK_PDF";

export type PayrollAnnualReportMeta = {
  kind: PayrollAnnualReportKind;
  // "FORMS" for what the employer keeps or hands out, "LHDN_TXT" for the
  // e-CP8D upload pair.
  group: string;
  title: string;
  description: string;
  portal: string | null;
  extension: string;
  mimeType: string;
  // False for PCB 2(II): a statement of deductions so far, issued mid-year.
  // The returns declare the whole year and wait for it to be approved
  // through December (EaYear).
  requiresFullYear: boolean;
};

// One employee's whole year, summed across the SUBMITTED runs only. A draft
// is not remuneration that was paid, and a return built on one would be false.
export type AnnualEmployeeRow = {
  employeeProfileId: string;
  employeeName: string;
  employeeCode: string;
  jobTitle: string | null;
  idNumber: string | null;
  idType: IdType | null;
  epfNumber: string | null;
  socsoNumber: string | null;
  incomeTaxNumber: string | null;
  qualifyingChildren: number;
  annualChildRelief: number;
  pcbBorneByEmployer: boolean;
  // Salary, overtime, leave pay and taxable allowances (EA B1a/c/d/f, B6).
  // All three figures come from the Form EA lines, so together they are EA's
  // total — no reimbursed claims, no tax-exempt allowances.
  grossSalary: number;
  // Fees, commission and bonus (EA B1b) — reported apart from salary.
  bonusAndCommission: number;
  // Benefits in kind, accommodation and ESOS (EA B3, B4, B1e). Never part of
  // gross or net, but still part of the employee's reportable income.
  totalBik: number;
  totalPcb: number;
  totalCp38: number;
  totalZakat: number;
  totalEpfEmployee: number;
  totalSocsoEmployee: number;
  totalEisEmployee: number;
  totalIncome: number;
};

export type PayrollAnnualPayload = {
  year: number;
  organizationName: string;
  // The LHDN E-number with its letter and punctuation stripped. Empty when
  // unset, which the TXT renderers treat as a refusal.
  employerNo: string;
  employees: AnnualEmployeeRow[];
  // Months (1–12) with an approved run. The forms wait for every month from
  // January — or from when payroll started here, if the admin set that —
  // through December (`requiredMonths` of them); `canGenerate` once those are
  // all approved.
  submittedMonths: number[];
  requiredMonths: number;
  // "Payroll at this company started in <month> <year>". Null = January.
  payrollStartYear: number | null;
  payrollStartMonth: number | null;
  missingMonths: number[];
  canGenerate: boolean;
};

export const getAnnualReportKinds = () =>
  apiGet<PayrollAnnualReportMeta[]>("/payroll/annual/reports");

// Sets when payroll started here, for the year-end forms. Both null clears it.
export const setPayrollStart = (year: number | null, month: number | null) =>
  apiPut<void>("/payroll/annual/start", { year, month });

export const getPayrollAnnual = (year: number) =>
  apiGet<PayrollAnnualPayload>(`/payroll/annual/${year}`);

export const downloadAnnualReport = (
  year: number,
  kind: PayrollAnnualReportKind,
  extension: string,
) => download(`/payroll/annual/${year}/reports/${kind}`, `${kind}-${year}.${extension}`);

// ─── Year-to-date import ──────────────────────────────────────────────

export type YtdImportPreviewRow = {
  employeeName: string;
  employeeProfileId: string;
  months: number[];
  totalGross: number;
  totalPcb: number;
};

export type YtdImportPreview = {
  ok: boolean;
  errors: string[];
  // Columns and months that will be skipped or replaced. Not errors — the
  // import can proceed — but the admin should see them first.
  warnings: string[];
  employees: YtdImportPreviewRow[];
  // Names in the sheet that matched nobody, surfaced so the admin can fix
  // the spelling rather than wonder who was dropped.
  unmatchedNames: string[];
};

export type YtdImportResult = {
  ok: boolean;
  errors: string[];
  monthsImported: number;
  payslipsImported: number;
  unmatchedNames: string[];
  // Months left alone because this system already computed them.
  skippedMonths: string[];
};

export const downloadYtdTemplate = (year: number, format: TabularFormat) =>
  download(
    `/payroll/ytd-import/template/${year}?format=${format}`,
    `ytd-${year}-template.${format === "Csv" ? "csv" : "xlsx"}`,
  );

// A rejected file comes back as 400 carrying the SAME payload as a good one,
// with `ok: false` and the reasons filled in. That is the endpoint's contract
// rather than a failure, so both are unwrapped here and the caller only ever
// sees the report.
async function ytdPost<T extends { ok: boolean }>(path: string, file: File): Promise<T> {
  const form = new FormData();
  form.append("file", file);

  try {
    return await apiPostForm<T>(path, form);
  } catch (err) {
    if (err instanceof ApiError && err.status === 400 && isReport<T>(err.body)) {
      return err.body;
    }
    throw err;
  }
}

const isReport = <T>(body: unknown): body is T =>
  typeof body === "object" && body !== null && "ok" in body && "errors" in body;

export const previewYtdImport = (year: number, file: File) =>
  ytdPost<YtdImportPreview>(`/payroll/ytd-import/${year}/preview`, file);

export const runYtdImport = (year: number, file: File) =>
  ytdPost<YtdImportResult>(`/payroll/ytd-import/${year}`, file);

// ─── Adjustment categories ────────────────────────────────────────────

export type AdjustmentCategoryGroup =
  | "ALLOWANCE"
  | "REMUNERATION"
  | "BENEFIT_IN_KIND"
  | "DEDUCTION";

// Served by the backend rather than duplicated here: the calculator
// dispatches on these codes, and a second copy that drifted would describe a
// row's statutory treatment wrongly or offer one generation silently skips.
export type AdjustmentCategory = {
  code: string;
  label: string;
  kind: PayslipLineKind;
  subjectToEpf: boolean;
  subjectToSocso: boolean;
  subjectToEis: boolean;
  subjectToPcb: boolean;
  subjectToHrdf: boolean;
  // Annual ringgit ceiling under which the row is PCB-exempt — or, on a TP1
  // deduction, the per-item yearly cap.
  taxExemptLimit: number | null;
  reducesBase: boolean;
  reducesGross: boolean;
  cashNeutral: boolean;
  feedsLp1Relief: boolean;
  addsToCp38Field: boolean;
  addsToStandardPcb: boolean;
  isAdditionalRemuneration: boolean;
  offsetsPcb: boolean;
  // A benefit in kind: never reaches cash, still taxable income on Form EA.
  nonCash: boolean;
  group: AdjustmentCategoryGroup;
};

export const getAdjustmentCategories = () =>
  apiGet<AdjustmentCategory[]>("/payroll/adjustment-categories");

// The bank register the bank files match employees against (MalaysianBanks.cs).
export type MalaysianBank = { name: string; aliases: string[] };

export const getMalaysianBanks = () => apiGet<MalaysianBank[]>("/payroll/banks");

// ─── Per-run adjustments ──────────────────────────────────────────────

export type ManualLineItem = {
  kind: PayslipLineKind;
  category: string;
  label: string | null;
  amount: number;
  // Only meaningful on an additional-remuneration category: routes the amount
  // through the smoothed monthly PCB path instead of LHDN's one-shot formula.
  treatAsRecurring: boolean;
};

export type FixedAllowanceOverride = {
  // Null keeps the profile's amount.
  amount: number | null;
  // Zero this row out for this run only.
  skip: boolean;
};

export type PayrollRunAdjustment = {
  id: string;
  payrollRunId: string;
  employeeProfileId: string;
  otNormalHours: number;
  otRestHours: number;
  otPublicHours: number;
  // The company's own overtime types: type id → hours.
  otCustomHours: Record<string, number>;
  manualLineItems: ManualLineItem[];
  // Keyed by the profile allowance's array index, as a string.
  fixedAllowanceOverrides: Record<string, FixedAllowanceOverride>;
  workedHours: number | null;
  expectedHours: number | null;
  // This month's basic pay in place of the salary (monthly staff only), e.g.
  // a part-month Basic from an ABPay timesheet. The salary itself is unchanged.
  basicPayOverride: number | null;
  // Null = use approved unpaid leave from the Leave module; a number replaces it.
  unpaidLeaveDays: number | null;
  // Employer HRDF levy entered for this person: replaces the computed levy.
  hrdfLevy: number | null;
  notes: string | null;
  createdAt: string;
  updatedAt: string;
};

// A save REPLACES the row. A partial patch would make "I cleared the
// overtime" indistinguishable from "I did not mention the overtime".
export type SavePayrollRunAdjustment = {
  otNormalHours: number;
  otRestHours: number;
  otPublicHours: number;
  otCustomHours: Record<string, number>;
  manualLineItems: {
    category: string;
    label: string | null;
    amount: number;
    treatAsRecurring: boolean;
  }[];
  fixedAllowanceOverrides: Record<string, FixedAllowanceOverride>;
  workedHours: number | null;
  expectedHours: number | null;
  basicPayOverride: number | null;
  unpaidLeaveDays: number | null;
  // Null = computed (levy rate × HRDF wages); an amount is the final figure.
  hrdfLevy: number | null;
  notes: string | null;
};

export type FixedAllowanceRow = {
  // The array position in the profile's JSON — what the override map keys on.
  index: number;
  category: string;
  name: string | null;
  amount: number;
  treatAsRecurring: boolean;
};

export type LoanInstallmentPreview = {
  loanId: string;
  label: string;
  amount: number;
};

// Everything the editor needs for one employee, in one read.
export type PayrollAdjustmentContext = {
  employeeProfileId: string;
  employeeName: string;
  salaryType: SalaryType;
  adjustment: PayrollRunAdjustment | null;
  fixedAllowances: FixedAllowanceRow[];
  // What attendance derived — the value an empty override falls back to.
  autoWorkedHours: number | null;
  autoExpectedHours: number | null;
  // Unpaid leave the Leave module approved this month (the blank-box value),
  // and what one unpaid day docks: monthly salary ÷ the company's day basis.
  // Null rate for hourly staff.
  autoUnpaidLeaveDays: number;
  unpaidDayRate: number | null;
  unpaidMonthlySalary: number | null;
  unpaidDayBasis: number;
  unpaidDayBasisLabel: string;
  // The employer HRDF levy the formula gives, from the run's last payroll
  // (null until payroll has been run) — the greyed value behind the box.
  computedHrdfLevy?: number | null;
  // False when the policy keeps this employee off attendance; the figures
  // above are then absent rather than zero.
  attendanceApplies: boolean;
  // False when the policy banks overtime as time off or disables it, in which
  // case neither approved nor typed hours are paid in cash.
  cashOvertime: boolean;
  overtimeDisabledReason: string | null;
  // Approved overtime requests for the period, in hours by day type. Paid by
  // generation whenever all three OT fields are left at zero.
  approvedOtNormalHours: number;
  approvedOtRestHours: number;
  approvedOtPublicHours: number;
  // Every overtime box, in order: the three built-in types under the
  // company's names (key normalDay / restDay / publicHoliday), then the
  // company's own types this person's policy offers or that have hours.
  overtimeTypes: AdjustmentOvertimeType[];
  loanInstallments: LoanInstallmentPreview[];
  editable: boolean;
};

export type PayslipOvertimeLine = {
  typeId: string;
  name: string;
  hours: number;
  multiplier: number;
  amount: number;
};

export type AdjustmentOvertimeType = {
  key: string;
  name: string;
  builtIn: boolean;
  multiplier: number;
  approvedHours: number;
};

export const getRunAdjustments = (runId: string) =>
  apiGet<PayrollRunAdjustment[]>(`/payroll/runs/${runId}/adjustments`);

export const getAdjustmentContext = (runId: string, employeeProfileId: string) =>
  apiGet<PayrollAdjustmentContext>(
    `/payroll/runs/${runId}/adjustments/${employeeProfileId}/context`,
  );

export const saveAdjustment = (
  runId: string,
  employeeProfileId: string,
  body: SavePayrollRunAdjustment,
) =>
  apiPut<PayrollRunAdjustment>(
    `/payroll/runs/${runId}/adjustments/${employeeProfileId}`,
    body,
  );

export const clearAdjustment = (runId: string, employeeProfileId: string) =>
  apiDelete<void>(`/payroll/runs/${runId}/adjustments/${employeeProfileId}`);

// ─── Attached claims ──────────────────────────────────────────────────

export type ClaimCategory =
  | "TRAVEL" | "TRANSPORT" | "MEAL" | "MEDICAL"
  | "WELLNESS" | "HARDWARE" | "OFFICE" | "OTHER";

export type PayrollRunClaim = {
  id: string;
  payrollRunId: string;
  claimId: string;
  employeeProfileId: string;
  // Snapshotted at attach time, not the claim's current values — editing the
  // claim afterwards must not move a figure on a generated run.
  label: string;
  amount: number;
  employeeName: string;
  employeeNumber: string | null;
  claimNumber: string;
  createdAt: string;
};

export type AttachableClaim = {
  claimId: string;
  claimNumber: string;
  title: string;
  category: ClaimCategory;
  claimType: string;
  amount: number;
  spentAt: string;
  userId: string;
  employeeProfileId: string | null;
  employeeName: string;
  employeeNumber: string | null;
  // Null = free to attach. Otherwise the run already holding it.
  attachedToRunId: string | null;
  attachedToRunPeriod: string | null;
  // Why it cannot be attached right now. Commonest case: the submitter has no
  // employee profile, so there is nobody on the payroll to pay it to.
  blockedReason: string | null;
};

export const getRunClaims = (runId: string) =>
  apiGet<PayrollRunClaim[]>(`/payroll/runs/${runId}/claims`);

export const getAttachableClaims = (runId: string) =>
  apiGet<AttachableClaim[]>(`/payroll/runs/${runId}/claims/attachable`);

export const attachClaim = (runId: string, claimId: string) =>
  apiPost<PayrollRunClaim>(`/payroll/runs/${runId}/claims`, { claimId });

export const detachClaim = (runId: string, claimId: string) =>
  apiDelete<void>(`/payroll/runs/${runId}/claims/${claimId}`);

// ─── Statutory portal credentials ─────────────────────────────────────

export type PortalKind = "KWSP" | "PERKESO" | "LHDN";

export const portalLabels: Record<PortalKind, string> = {
  KWSP: "KWSP i-Akaun",
  PERKESO: "PERKESO ASSIST",
  LHDN: "LHDN e-PCB",
};

export const PORTALS: PortalKind[] = ["KWSP", "PERKESO", "LHDN"];

export type PortalCredential = {
  portal: PortalKind;
  portalLabel: string;
  loginId: string | null;
  // Null on the list. Populated only by an explicit reveal — a page showing
  // every password at once is one shoulder-surf from losing all three.
  password: string | null;
  hasPassword: boolean;
  image: string | null;
  secretCode: string | null;
  securityPhrase: string | null;
  passwordReminder: string | null;
  notes: string | null;
  isConfigured: boolean;
  updatedAt: string | null;
};

export type SavePortalCredential = {
  loginId: string | null;
  // Omit to leave the stored password untouched — so a typo in the login id
  // can be corrected without retyping it. Empty string clears it.
  password?: string | null;
  image: string | null;
  secretCode: string | null;
  securityPhrase: string | null;
  passwordReminder: string | null;
  notes: string | null;
};

export const getPortalCredentials = () =>
  apiGet<PortalCredential[]>("/payroll/portal-credentials");

export const revealPortalCredential = (portal: PortalKind) =>
  apiGet<PortalCredential>(`/payroll/portal-credentials/${portal}/reveal`);

export const savePortalCredential = (portal: PortalKind, body: SavePortalCredential) =>
  apiPut<PortalCredential>(`/payroll/portal-credentials/${portal}`, body);

export const deletePortalCredential = (portal: PortalKind) =>
  apiDelete<void>(`/payroll/portal-credentials/${portal}`);

// ─── Xero journal mapping ─────────────────────────────────────────────

// PER_EMPLOYEE puts one line per person per category on the journal;
// SUM_BY_PROJECT rolls them up by project. Accruals are always summed either
// way — they are one liability per agency, not one per person.
export type XeroAggregationMode = "PER_EMPLOYEE" | "SUM_BY_PROJECT";

// UNIFIED posts every allowance to one account; PER_CATEGORY gives each its
// own, and the sync then refuses rather than guessing at an unmapped one.
export type XeroLineGroupingMode = "UNIFIED" | "PER_CATEGORY";

// Stored as JSON on PayrollSettings.xeroMappingJson.
export type PayrollXeroMapping = {
  v: number;
  aggregationMode: XeroAggregationMode;
  trackingCategoryId: string | null;
  // Local chart-of-account ids (ChartOfAccount.id) keyed by the slot names below.
  accounts: Record<string, string | null>;
  allowanceMode: XeroLineGroupingMode;
  allowanceAccounts: Record<string, string | null>;
  deductionMode: XeroLineGroupingMode;
  deductionAccounts: Record<string, string | null>;
  // AI split (advanced). STANDARD posts as mapped above; AI_SPLIT re-divides
  // the debit lines by splitRules, which AI wrote from splitPrompt once.
  // Posting applies the saved rules by code — no AI call.
  journalMode: XeroJournalMode;
  splitPrompt: string | null;
  // The admin's answers to the AI's questions, kept apart from the prompt.
  splitAnswers: string[];
  splitRules: XeroSplitRule[];
};

export type XeroJournalMode = "STANDARD" | "AI_SPLIT";

// People bases take the actual amounts of the people whose detail is one of
// `match`; EVERYONE takes whoever is left. FIXED / PERCENT / REMAINDER share
// what the people rules left.
export type XeroSplitBasis =
  | "DEPARTMENT"
  | "PROJECT"
  | "JOB_TITLE"
  | "EMPLOYMENT_TYPE"
  | "ROLE"
  | "POLICY"
  | "EMPLOYEE"
  | "EVERYONE"
  | "FIXED"
  | "PERCENT"
  | "REMAINDER";

export type XeroSplitRule = {
  // salary | overtime | allowance | epfEmployer | socsoEmployer | eisEmployer
  // | hrdfEmployer | taxBorneByEmployer | deduction
  source: string;
  basis: XeroSplitBasis;
  // The values a people basis matches (department, project, job title…
  // names), or employee profile ids (EMPLOYEE).
  match: string[];
  // Allowance and deduction rules: the type codes they take ([] = all).
  // Optional so rules saved before types existed still read.
  categories?: string[];
  // RM for FIXED, a percentage for PERCENT.
  value: number | null;
  accountCode: string;
  tracking: { category: string; option: string }[];
  label: string | null;
};

export const XERO_SPLIT_SOURCE_LABELS: Record<string, string> = {
  salary: "Salary",
  overtime: "Overtime",
  allowance: "Allowances",
  epfEmployer: "EPF — employer",
  socsoEmployer: "SOCSO — employer",
  eisEmployer: "EIS — employer",
  hrdfEmployer: "HRD Corp levy",
  taxBorneByEmployer: "PCB borne by employer",
  deduction: "Deductions",
};

// warning: passed (posting isn't blocked) but worth a look — e.g. someone in
// teams under two projects, whose whole pay went to the first project rule.
export type XeroSplitCheck = {
  label: string;
  passed: boolean;
  detail: string | null;
  warning?: boolean;
};

export type XeroSplitAssignment = {
  employeeName: string;
  placements: {
    // Display labels: "Salary", "Allowances"…, and the type ("Commission").
    source: string;
    type: string | null;
    rule: string;
    // Null when it went into the pool the fixed / percentage rules share.
    accountCode: string | null;
    amount: number;
  }[];
};

export type XeroSplitPreview = {
  ok: boolean;
  runId: string | null;
  runLabel: string | null;
  replaced: XeroPreviewLine[];
  lines: XeroPreviewLine[];
  checks: XeroSplitCheck[];
  // Who went where: each person, and which rule took each of their amounts.
  assignments: XeroSplitAssignment[];
  replacedTotal: number;
  totalDebits: number;
  totalCredits: number;
};

export type XeroSplitResult = {
  ok: boolean;
  error: string | null;
  rules: XeroSplitRule[];
  summary: string | null;
  // What the AI was unsure about, each with likely answers to click.
  questions: XeroSplitQuestion[];
  // "claude" or "gemini" — which AI answered.
  provider: string | null;
  preview: XeroSplitPreview | null;
};

export type XeroSplitQuestion = { text: string; options: string[] };

// One turn after the first prompt: the AI's questions or the admin's answer.
export type XeroSplitTurn = { role: "admin" | "ai"; text: string };

// Turn the admin's words into rules (AI) and try them on the latest run.
// `conversation` carries the questions and answers since the first prompt.
// `currentRules` are the rules the AI produced last, for it to refine.
export const generateXeroSplit = (
  prompt: string,
  conversation: XeroSplitTurn[] = [],
  currentRules: XeroSplitRule[] = [],
  runId?: string | null,
) =>
  apiPost<XeroSplitResult>("/payroll/settings/xero/split/generate", {
    prompt,
    conversation,
    currentRules,
    runId: runId ?? null,
  });

// Re-try rules already in hand. No AI.
export const checkXeroSplit = (rules: XeroSplitRule[], runId?: string | null) =>
  apiPost<XeroSplitResult>("/payroll/settings/xero/split/check", { rules, runId: runId ?? null });

export const emptyXeroMapping = (): PayrollXeroMapping => ({
  v: 1,
  aggregationMode: "PER_EMPLOYEE",
  trackingCategoryId: null,
  accounts: {},
  allowanceMode: "UNIFIED",
  allowanceAccounts: {},
  deductionMode: "UNIFIED",
  deductionAccounts: {},
  journalMode: "STANDARD",
  splitPrompt: null,
  splitAnswers: [],
  splitRules: [],
});

// The slot names are JSON keys on the stored blob, so they are spelled here
// exactly as `PayrollXeroAccounts` spells them. Renaming one would orphan an
// admin's saved configuration.
export const XERO_EXPENSE_SLOTS = [
  { key: "salary", label: "Salary" },
  { key: "allowance", label: "Allowances" },
  { key: "deduction", label: "Deductions" },
  { key: "epfEmployer", label: "EPF — employer contribution" },
  { key: "socsoEmployer", label: "SOCSO — employer contribution" },
  { key: "eisEmployer", label: "EIS — employer contribution" },
  { key: "hrdfEmployer", label: "HRD Corp levy" },
  // Optional — left blank, it posts to Salary.
  { key: "taxBorneByEmployer", label: "PCB borne by employer (optional — Salary if blank)" },
] as const;

export const XERO_ACCRUAL_SLOTS = [
  { key: "accrualSalary", label: "Net pay payable" },
  { key: "accrualEpf", label: "EPF payable" },
  { key: "accrualSocso", label: "SOCSO payable" },
  { key: "accrualEis", label: "EIS payable" },
  { key: "accrualPcb", label: "PCB payable" },
  { key: "accrualHrdf", label: "HRD Corp levy payable" },
  // Optional — left blank, withheld zakat stays inside PCB payable.
  { key: "accrualZakat", label: "Zakat payable (optional — PCB payable if blank)" },
] as const;

// Deductions that can have an account of their own, keyed by adjustment
// category in `deductionAccounts`. Blank posts to the Deductions account.
export const XERO_LOAN_SLOTS = [
  { key: "deduct_loan_repayment", label: "Loan repayments (optional — Deductions if blank)" },
  {
    key: "deduct_advance_repayment",
    label: "Salary advance repayments (optional — Deductions if blank)",
  },
] as const;

export type XeroTrackingCategory = {
  trackingCategoryId: string;
  name: string;
  options: string[];
};

export const getXeroTrackingCategories = () =>
  apiGet<XeroTrackingCategory[]>("/payroll/runs/xero/tracking-categories");

// ─── CP8D converter ───────────────────────────────────────────────────
//
// Hand-entered rows rather than a year of runs: for a mid-year cutover, a
// one-off correction, or a dry run against LHDN's portal before the first real
// Jan–Dec cycle. The server renders them through the same Cp8dTxt the real
// downloads use, so a converted file and a generated one cannot drift apart —
// which is why this posts the rows instead of building the TXT in the browser.

export type Cp8dConvertRow = {
  name: string;
  taxRef: string;
  newIc: string;
  // "1" single · "2" married, sole earner · "3" both working / other.
  category: "1" | "2" | "3";
  taxBorneByEmployer: boolean;
  children: number;
  childRelief: number;
  annualGross: number;
  epf: number;
  pcb: number;
  // CP8D Pin. 2025. Status: 1 management · 2 permanent · 3 contract ·
  // 4 part-time · 5 industrial trainee · 6 other.
  status: number;
  // Retirement date, contract end, or the cessation date for someone who left
  // in the year (yyyy-mm-dd). Mandatory for LHDN.
  retirementDate: string | null;
  perkeso: number;
  // Optional amounts with fields of their own; nil is left empty in the file.
  benefitsInKind?: number;
  livingAccommodation?: number;
  esos?: number;
  taxExempt?: number;
  tp1Relief?: number;
  tp1Zakat?: number;
  zakat?: number;
  cp38?: number;
};

export type Cp8dConvertRequest = {
  employerNo: string;
  employerName: string;
  year: number;
  employees: Cp8dConvertRow[];
};

// Returns the zipped M + P pair, named by the server.
export const convertCp8d = (body: Cp8dConvertRequest) =>
  apiPostFile("/payroll/annual/cp8d/convert", `CP8D_${body.year}.zip`, body);

// ─── Adjustment import ────────────────────────────────────────────────
//
// The bulk route into a draft run's manual adjustments. The per-employee
// editor is right for one or two people; forty is a spreadsheet.

export type AdjustmentImportResult = {
  ok: boolean;
  found: boolean;
  // A whole-file problem: not a draft, unreadable, a missing column.
  message: string | null;
  errors: { row: number; message: string }[];

  employeesAffected: number;
  linesWritten: number;
  // Employees the file said nothing about, whose existing manual lines were
  // therefore removed — replace semantics, reported rather than discovered.
  employeesCleared: number;

  salaryChangesApplied: number;
  salarySkippedNotMonthly: string[];
};

// Pre-filled with the run's payable employees and the manual lines already on
// it, because importing REPLACES those lines.
export const downloadAdjustmentTemplate = (runId: string) =>
  download(
    `/payroll/runs/${runId}/adjustments/template`,
    "payroll-adjustments.xlsx",
  );

export function importAdjustments(runId: string, file: File) {
  const form = new FormData();
  form.append("file", file);
  return apiPostForm<AdjustmentImportResult>(
    `/payroll/runs/${runId}/adjustments/import`,
    form,
  );
}
