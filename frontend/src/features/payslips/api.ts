import { apiGet, apiGetFile, apiPut } from "@/shared/lib/api-client";
import type { PayslipPasswordHistoryEntry } from "@/shared/components/PayslipPasswordHistory";
import type { LoanType, Payslip } from "@/features/payroll/api";

// The employee's OWN payslips. Every read here is scoped to the caller's
// profile by the server — there is deliberately no "whose" parameter, because
// reading someone else's pay happens through the role-gated admin surfaces
// under /payroll/runs.
//
// Only SUBMITTED runs come back. A draft is still being edited, and showing
// someone a figure that may still move is worse than showing them nothing.

export type PayslipSummary = {
  id: string;
  periodYear: number;
  periodMonth: number;
  periodLabel: string;
  grossPay: number;
  netPay: number;
  /** What the employee themselves paid — the figures they check first. */
  epfEmployee: number;
  socsoEmployee: number;
  eisEmployee: number;
  pcb: number;
  /** When the run went live: the date this payslip became real. */
  submittedAt: string | null;
  /** The PDF has a loan statement page after the payslip, which can be left
   *  out of the download. */
  hasLoanStatement: boolean;
  /** Set when the PDF is password-protected (or was, for copies already
   *  downloaded): opened with the employee's payslip password, shown on
   *  request via getMyPayslipPassword. The same on every row. */
  pdfPasswordHint: string | null;
  /** When their current payslip password was set (made, changed or reset).
   *  A PDF already downloaded keeps the password it had then. Null until
   *  there is one. The same on every row. */
  pdfPasswordChangedAt: string | null;
};

export const getMyPayslips = () => apiGet<PayslipSummary[]>("/payslips");

// My payslip password: one for all my payslip PDFs. Random until I change it.
// Fetched on request, not with the list.
export const getMyPayslipPassword = () => apiGet<{ password: string }>("/payslips/password");

// My previous payslip passwords (the last 5), newest first — dates only; each
// password on request. A PDF downloaded back then still opens with its own.
export const getMyPayslipPasswordHistory = () =>
  apiGet<PayslipPasswordHistoryEntry[]>("/payslips/password/history");
export const getMyPreviousPayslipPassword = (entryId: string) =>
  apiGet<{ password: string }>(`/payslips/password/history/${entryId}`);

// Matches the server's rule (PayslipLock.Problem); the server has the final say.
export const PAYSLIP_PASSWORD_MIN_LENGTH = 8;
export const PAYSLIP_PASSWORD_MAX_LENGTH = 64;

// Choose my own. Payslips downloaded from now on open with it; copies I
// already have keep the old one.
export const changeMyPayslipPassword = (newPassword: string) =>
  apiPut<void>("/payslips/password", { newPassword });

// The full breakdown, same shape the admin run detail uses.
export const getMyPayslip = (id: string) => apiGet<Payslip>(`/payslips/${id}`);

// `loanStatement` false leaves out the loan page, for a payslip going to
// someone else.
export const downloadMyPayslipPdf = (id: string, label: string, loanStatement = true) =>
  apiGetFile(
    `/payslips/${id}/pdf${loanStatement ? "" : "?loanStatement=false"}`,
    `payslip-${label}.pdf`,
  );

// ON_HOLD: waiting for a pause to end. SKIPPED: nothing is taken that month.
export type MyLoanMonthState = "PAID" | "UPCOMING" | "SKIPPED" | "ON_HOLD";

/** One of my loans or salary advances, as it stands now. */
export type MyLoan = {
  id: string;
  type: LoanType;
  /** STOPPED: the company cancelled the rest. */
  state: "ACTIVE" | "PAUSED" | "FINISHED" | "STOPPED";
  paidOutOn: string | null;
  principalAmount: number;
  paidAmount: number;
  repaidOutsideAmount: number;
  remainingAmount: number;
  paymentsLeft: number;
  /** Still owed, but in no month's plan until an admin re-plans the loan. */
  notPlannedAmount: number;
  /** Null unless ACTIVE with a payment to come. */
  nextPeriodLabel: string | null;
  nextAmount: number | null;
  lastPeriodLabel: string | null;
  months: { periodLabel: string; amount: number; state: MyLoanMonthState }[];
  outsideRepayments: { amount: number; paidOn: string }[];
};

export const getMyLoans = () => apiGet<MyLoan[]>("/payslips/loans");

// The employee's own Borang PCB/TP1 for that month — the reliefs claimed,
// this month and year to date. LHDN requires the employee can print and save it.
export const downloadMyTp1Form = (id: string, label: string) =>
  apiGetFile(`/payslips/${id}/tp1`, `TP1-${label}.pdf`);

// A year the employee was paid in, for their own Form EA. The form covers
// the company's whole year, so it is downloadable only once its payroll is
// approved through December (EaYear) — until then `available` is false.
export type EaFormYear = {
  year: number;
  available: boolean;
  /** How many of the months the form waits for are approved so far. */
  approvedMonths: number;
  /** How many months it waits for: the company's first run of the year through December. */
  requiredMonths: number;
  /** Why it isn't ready yet, from the server. Null when available. */
  notReadyReason: string | null;
};

export const getMyEaForms = () => apiGet<EaFormYear[]>("/payslips/ea-forms");

export const downloadMyEaForm = (year: number) =>
  apiGetFile(`/payslips/ea-forms/${year}`, `Form_EA_${year}.pdf`);
