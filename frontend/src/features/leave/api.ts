import type { BulkResult } from "@/shared/lib/use-bulk-selection";
import type { LeaveDaysChange } from "@/features/leave/lib/leave-days-changes";
import {
  apiGet,
  apiGetBlob,
  apiGetFresh,
  apiPost,
  apiPostForm,
  apiPut,
} from "@/shared/lib/api-client";

export type LeaveStatus = "PENDING" | "APPROVED" | "REJECTED" | "CANCELLED";

// A request to cancel APPROVED leave. The leave stays APPROVED (days still
// taken) while this is PENDING; APPROVED here means it has been cancelled.
export type LeaveCancellationStatus = "PENDING" | "APPROVED" | "REJECTED" | "WITHDRAWN";

export type LeaveType = {
  id: string;
  code: string;
  name: string;
  paid: boolean;
  /** The base figure: years before the earliest of defaultDaysChanges. */
  defaultDays: number;
  /** "From year Y: N days", oldest first. */
  defaultDaysChanges: LeaveDaysChange[];
  isArchived: boolean;
  accrualMethod: "LUMP_SUM" | "PRO_RATED";
  carryForward: boolean;
  carryExpiryMonth: number | null;
  maxCarryForwardDays: number | null;
  prorateFirstYear: boolean;
  /** Who may take it: null = everyone. Maternity is FEMALE and paternity MALE
   *  by default. Someone with no gender on their profile can take either. */
  eligibleGender: LeaveEligibleGender | null;
  /** YEARLY: a set allowance each year. EARNED: none until days are granted
   *  (an approved request for days, or an admin adding them). Fixed once the
   *  type exists. The grant* fields only apply to EARNED. */
  daysSource: LeaveDaysSource;
  /** Days one grant gives; null = the person says how many. */
  grantDays: number | null;
  /** A grant lapses this many days after it was earned; null = never. */
  grantExpiryDays: number | null;
  grantLimit: LeaveGrantLimit;
  maxGrantsPerYear: number | null;
  grantNeedsAttachment: boolean;
  /** Staff can't ask; only an admin adds days. */
  grantAdminOnly: boolean;
  /** WORKED_OFF_DAY = replacement leave: a rest day or public holiday worked. */
  grantRule: LeaveGrantRule;
};
export type LeaveEligibleGender = "FEMALE" | "MALE";
export type LeaveDaysSource = "YEARLY" | "EARNED";
export type LeaveGrantLimit = "NONE" | "PER_YEAR" | "ONCE";
export type LeaveGrantRule = "NONE" | "WORKED_OFF_DAY";
export type SaveLeaveType = {
  code: string;
  name: string;
  paid: boolean;
  defaultDays: number;
  // Omit to leave the type's dated changes as they are; a list replaces them.
  defaultDaysChanges?: LeaveDaysChange[];
  // Backend restricts PRO_RATED and carryForward=true to the ANNUAL code —
  // omit these and it defaults to LUMP_SUM / no carry-forward.
  accrualMethod?: "LUMP_SUM" | "PRO_RATED";
  carryForward?: boolean;
  carryExpiryMonth?: number | null;
  maxCarryForwardDays?: number | null;
  prorateFirstYear?: boolean;
  // Saving is a full replace: omit this and the type becomes open to everyone.
  eligibleGender?: LeaveEligibleGender | null;
  daysSource?: LeaveDaysSource;
  grantDays?: number | null;
  grantExpiryDays?: number | null;
  grantLimit?: LeaveGrantLimit;
  maxGrantsPerYear?: number | null;
  grantNeedsAttachment?: boolean;
  grantAdminOnly?: boolean;
  grantRule?: LeaveGrantRule;
};

export type LeaveApplication = {
  id: string;
  employeeId: string;
  employeeEmail: string | null; // populated for team/approver views
  /** Real name from the directory; null when none is set. */
  employeeName?: string | null;
  leaveTypeId: string;
  startDate: string; // yyyy-MM-dd
  endDate: string;
  totalDays: number;
  reason: string | null;
  status: LeaveStatus;
  reviewNotes: string | null;
  decidedAt: string | null;
  cancellationStatus?: LeaveCancellationStatus | null;
  cancellationReason?: string | null;
  cancellationRequestedAt?: string | null;
  createdAt: string;
  /** Supporting document (MC, hospital slip) when one was attached. */
  attachmentName: string | null;
  attachmentUrl: string | null;
  /** FULL_DAY, or a half day (same start and end date, counts as 0.5). */
  duration?: LeaveDuration;
  /** Still pending with no approver action yet — the server would take an edit. */
  canEdit?: boolean;
};
export type LeaveDuration = "FULL_DAY" | "MORNING" | "AFTERNOON";
export type CreateLeaveApplication = {
  leaveTypeId: string;
  startDate: string;
  endDate: string;
  /** Omitted = FULL_DAY. An edit sends the request's own, so a half day stays one. */
  duration?: LeaveDuration;
  reason?: string;
  /** From uploadLeaveAttachment. Optional — most leave has no document. */
  attachmentUrl?: string;
  attachmentName?: string;
  /** From uploadLeaveAttachment when the file went to Xero Files. Sent with
   *  the url: the attachment proxy finds the file by this id. */
  xeroFileId?: string;
};

export type LeaveBalance = {
  leaveTypeId: string;
  code: string;
  name: string;
  paid: boolean;
  entitlementDays: number;
  accruedDays: number;
  carriedDays: number;
  accrualMethod: string; // "LUMP_SUM" | "PRO_RATED"
  year: number;
  isOpened: boolean;
  takenDays: number;
  pendingDays: number;
  remainingDays: number;
  /** False for a type that isn't for them (e.g. maternity for a man), listed
   *  only because they already have leave of it this year. Don't offer it. */
  eligible: boolean;
  /** Employment Act 1955 minimum for this type at their years of service
   *  (annual / sick leave, join date on file); null otherwise. */
  statutoryMinimumDays?: number | null;
  /** The policy figure was below that minimum and was lifted to it. */
  raisedToStatutoryMinimum?: boolean;
  /** "EARNED": entitlementDays is the days granted this year, remainingDays
   *  every unexpired grant less approved leave. */
  daysSource?: LeaveDaysSource;
  /** EARNED only: granted days that lapsed unused. */
  expiredDays?: number;
  /** EARNED only: the soonest lapse among what remains, and its days. */
  nextExpiresAt?: string | null;
  nextExpiringDays?: number;
};

/** A request to be granted days of an EARNED leave type. */
export type LeaveCreditRequest = {
  id: string;
  employeeId: string;
  employeeName: string | null;
  employeeEmail: string | null;
  leaveTypeId: string;
  leaveTypeName: string;
  /** yyyy-MM-dd — the rest day or public holiday worked (replacement leave). */
  workedDate: string | null;
  days: number;
  /** What the last approver granted; null until approved. */
  grantedDays: number | null;
  reason: string | null;
  attachmentName: string | null;
  attachmentUrl: string | null;
  status: LeaveStatus;
  currentStep: number;
  reviewNotes: string | null;
  decidedAt: string | null;
  createdAt: string;
};
export type CreateLeaveCreditRequest = {
  leaveTypeId: string;
  workedDate?: string;
  days?: number;
  reason?: string;
  attachmentUrl?: string;
  attachmentName?: string;
  xeroFileId?: string;
};
/** One grant of days, and how much of it is left. */
export type LeaveCredit = {
  id: string;
  employeeId: string;
  leaveTypeId: string;
  leaveTypeName: string;
  days: number;
  usedDays: number;
  leftDays: number;
  earnedOn: string;
  expiresAt: string | null;
  expired: boolean;
  source: "REQUEST" | "ADMIN";
  requestId: string | null;
  grantedByName: string | null;
  note: string | null;
  revokedAt: string | null;
};
export type GrantLeaveCredit = {
  leaveTypeId: string;
  days: number;
  earnedOn?: string;
  note?: string;
};

export type OnLeaveToday = {
  employeeId: string;
  email: string | null;
  name?: string | null;
  leaveTypeId: string;
  leaveTypeCode: string;
  leaveTypeName: string;
  startDate: string;
  endDate: string;
  totalDays: number;
};

// --- Admin: overview & org-wide balances ---
export type LeaveOverview = {
  year: number;
  totals: { pending: number; approved: number; rejected: number; cancelled: number };
  daysUsedByType: { leaveTypeId: string; code: string; name: string; paid: boolean; daysUsed: number }[];
  onLeaveToday: OnLeaveToday[];
  recentApplications: LeaveApplication[];
};

export type EmployeeLeaveBalances = {
  userId: string;
  email: string;
  name?: string | null;
  role: string;
  balances: LeaveBalance[];
  // Only set on the supervisor "team balances" screen — which team this row is
  // shown under, for the team switcher. Null on the admin org-wide grid, and
  // null here too for a direct report not on any team the caller supervises.
  teamId?: string | null;
  teamName?: string | null;
  projectId?: string | null;
  projectName?: string | null;
};

// --- Admin: entitlements ---
export type LeaveAccrualMethod = "LUMP_SUM" | "PRO_RATED";
export type SetEntitlement = {
  entitledDays: number;
  accrualMethod?: LeaveAccrualMethod | null;
};

// --- Reports & audit ---
export type LeaveMonthlyRow = {
  leaveTypeName: string;
  entitledDays: number;
  carriedDays: number;
  monthly: (number | null)[]; // Jan-Dec
  total: number;
  balance: number;
};
export type LeaveDetailRow = {
  from: string;
  to: string;
  leaveTypeName: string;
  days: number;
  reason: string | null;
  attachmentName: string | null;
};
export type LeaveSummaryReport = {
  organizationName: string;
  employeeLabel: string;
  year: number;
  reportDate: string;
  monthlyRows: LeaveMonthlyRow[];
  detailRows: LeaveDetailRow[];
};

export type LeaveApprovalEntry = {
  step: number;
  approverId: string;
  // APPROVED | AUTO_APPROVED | REJECTED | WITHDRAWN | ADMIN_APPLIED | ADMIN_CANCELLED | ADMIN_EDITED | IMPORTED
  // | CANCELLATION_REQUESTED | CANCELLATION_APPROVED | CANCELLATION_AUTO_APPROVED
  // | CANCELLATION_REJECTED | CANCELLATION_WITHDRAWN
  decision: string;
  decidedAt: string;
  notes: string | null;
};

// --- Import ---
export type TabularImportResult = {
  imported: number;
  skipped: number;
  failed: number;
  errors: { row: number; message: string }[];
  // Values in a lookup column that matched nothing — for the leave import, the
  // leave types the org hasn't set up — once each, with how many rows asked.
  missing?: { column: string; value: string; rows: number }[];
};

// --- Leave types (admin-managed) ---
export const getLeaveTypes = () => apiGet<LeaveType[]>("/leave-types");
export const createLeaveType = (body: SaveLeaveType) => apiPost<LeaveType>("/leave-types", body);
export const updateLeaveType = (id: string, body: SaveLeaveType) =>
  apiPut<LeaveType>(`/leave-types/${id}`, body);
export const archiveLeaveType = (id: string) => apiPost<LeaveType>(`/leave-types/${id}/archive`);
export const restoreLeaveType = (id: string) => apiPost<LeaveType>(`/leave-types/${id}/restore`);

// --- Applications + balances ---
export const getMyLeave = () => apiGet<LeaveApplication[]>("/leave");
export const getTeamLeave = () => apiGet<LeaveApplication[]>("/leave/team");
export const getLeaveBalances = () => apiGet<LeaveBalance[]>("/leave/balances");
export const applyLeave = (body: CreateLeaveApplication) =>
  apiPost<LeaveApplication>("/leave", body);
// Your own request, while it's pending and no approver has acted. An omitted
// attachment keeps the one already on it.
export const editLeave = (id: string, body: CreateLeaveApplication) =>
  apiPut<LeaveApplication>(`/leave/${id}`, body);

// What these dates would cost — the server's own count (working days only,
// public holidays skipped), the same one apply and edit charge. Fresh rather
// than cached: holidays and the working week can change under it.
export const previewLeaveDays = (start: string, end: string, duration: LeaveDuration = "FULL_DAY") =>
  apiGetFresh<{ totalDays: number }>(
    `/leave/preview-days?start=${encodeURIComponent(start)}&end=${encodeURIComponent(end)}&duration=${duration}`,
  );

// Uploaded before the application is submitted, so a rejected file (wrong type,
// too big) costs nothing but a retry and never a half-written application.
export type LeaveAttachmentUpload = {
  attachmentUrl: string;
  attachmentName: string;
  /** Set when the file was stored in Xero Files; null for a local file. */
  xeroFileId: string | null;
};

export function uploadLeaveAttachment(file: File) {
  const formData = new FormData();
  formData.append("file", file);
  return apiPostForm<LeaveAttachmentUpload>("/leave/attachments", formData);
}

// Served from an authenticated route, so it can't be a plain link — fetch the
// blob and hand the browser an object URL. Same shape as the claim receipts.
export async function openLeaveAttachment(attachmentUrl: string) {
  const blob = await apiGetBlob(attachmentUrl);
  const objectUrl = URL.createObjectURL(blob);
  window.open(objectUrl, "_blank", "noopener,noreferrer");
  window.setTimeout(() => URL.revokeObjectURL(objectUrl), 60_000);
}
export const approveLeave = (id: string) => apiPost<LeaveApplication>(`/leave/${id}/approve`);

// Per-id success/failure, so the response is a report rather than one pass/fail
// for the batch. Same shape as the claims, overtime and attendance bulk calls —
// see shared/lib/use-bulk-selection.
export type LeaveBulkResult = BulkResult;

// Approve-only on purpose: rejection needs a remark about THAT request, so it
// stays one at a time. See BulkApproveLeaveDto on the server.
export const bulkApproveLeave = (ids: string[]) =>
  apiPost<LeaveBulkResult>("/leave/bulk/approve", { ids });
export const rejectLeave = (id: string, reviewNotes?: string) =>
  apiPost<LeaveApplication>(`/leave/${id}/reject`, { reviewNotes });
export const cancelLeave = (id: string) => apiPost<LeaveApplication>(`/leave/${id}/cancel`);
// Admin/owner only: cancel any live leave — pending, approved, or approved
// with a cancellation under review. Approved days return to the balance;
// `reason` goes on the trail and in the employee's notification.
export const adminCancelLeave = (id: string, reason?: string) =>
  apiPost<LeaveApplication>(`/leave/${id}/admin-cancel`, { reason });

// ---- Cancelling APPROVED leave: the employee asks, the approval chain decides ----

export const requestLeaveCancellation = (id: string, reason?: string) =>
  apiPost<LeaveApplication>(`/leave/${id}/cancellation`, { reason });
export const withdrawLeaveCancellation = (id: string) =>
  apiPost<LeaveApplication>(`/leave/${id}/cancellation/withdraw`);
export const approveLeaveCancellation = (id: string) =>
  apiPost<LeaveApplication>(`/leave/${id}/cancellation/approve`);
export const rejectLeaveCancellation = (id: string, reviewNotes?: string) =>
  apiPost<LeaveApplication>(`/leave/${id}/cancellation/reject`, { reviewNotes });

// An approved leave with a cancellation waiting on a reviewer.
export const isCancellationUnderReview = (a: LeaveApplication) =>
  a.status === "APPROVED" && a.cancellationStatus === "PENDING";

// `date` is a yyyy-MM-dd string; omit for today.
export const getMyCreditRequests = () => apiGet<LeaveCreditRequest[]>("/leave/credit-requests");
export const getTeamCreditRequests = () =>
  apiGet<LeaveCreditRequest[]>("/leave/credit-requests/team");
export const getAllCreditRequests = () => apiGet<LeaveCreditRequest[]>("/leave/credit-requests/all");
export const requestLeaveCredit = (body: CreateLeaveCreditRequest) =>
  apiPost<LeaveCreditRequest>("/leave/credit-requests", body);
export const approveCreditRequest = (id: string, grantedDays?: number) =>
  apiPost<LeaveCreditRequest>(`/leave/credit-requests/${id}/approve`, { grantedDays });
export const rejectCreditRequest = (id: string, reviewNotes?: string) =>
  apiPost<LeaveCreditRequest>(`/leave/credit-requests/${id}/reject`, { reviewNotes });
export const cancelCreditRequest = (id: string) =>
  apiPost<LeaveCreditRequest>(`/leave/credit-requests/${id}/cancel`);
export const getLeaveCredits = (employeeId: string) =>
  apiGet<LeaveCredit[]>(`/leave/credits/${employeeId}`);
export const grantLeaveCredit = (employeeId: string, body: GrantLeaveCredit) =>
  apiPost<LeaveCredit>(`/leave/credits/${employeeId}`, body);
export const revokeLeaveCredit = (creditId: string, reason?: string) =>
  apiPost<LeaveCredit>(`/leave/credits/${creditId}/revoke`, { reason });

export const getOnLeaveToday = (date?: string) =>
  apiGet<OnLeaveToday[]>(`/leave/on-leave-today${date ? `?date=${date}` : ""}`);

// --- Admin: overview & org-wide balances ---
// Every application in the org, newest first — the admin history screen. The
// overview's recentApplications stops at ten, which a filterable history can't
// be built on.
export const getAllLeaveApplications = () => apiGet<LeaveApplication[]>("/leave/all");

export const getLeaveOverview = (year?: number) =>
  apiGet<LeaveOverview>(`/leave/overview${year ? `?year=${year}` : ""}`);
export const getAllLeaveBalances = (year?: number) =>
  apiGet<{ data: EmployeeLeaveBalances[]; total: number; year: number }>(
    `/leave/balances/all${year ? `?year=${year}` : ""}`,
  );
// Supervisor view: the caller's team(s), tagged with team/project when the
// caller supervises a real Team, so the UI can offer a switcher.
export const getTeamLeaveBalances = (year?: number) =>
  apiGet<{ data: EmployeeLeaveBalances[]; total: number; year: number }>(
    `/leave/team/balances${year ? `?year=${year}` : ""}`,
  );
export const getEmployeeLeaveBalances = (employeeId: string, year?: number) =>
  apiGet<{ data: LeaveBalance[]; total: number; year: number }>(
    `/leave/balances/${employeeId}${year ? `?year=${year}` : ""}`,
  );

// --- Admin: entitlements ---
export const setLeaveEntitlement = (
  employeeId: string,
  leaveTypeId: string,
  body: SetEntitlement,
  year?: number,
) =>
  apiPut<LeaveBalance>(
    `/leave/entitlements/${employeeId}/${leaveTypeId}${year ? `?year=${year}` : ""}`,
    body,
  );
export const resetLeaveEntitlement = (employeeId: string, leaveTypeId: string, year?: number) =>
  apiPost<LeaveBalance>(
    `/leave/entitlements/${employeeId}/${leaveTypeId}/reset${year ? `?year=${year}` : ""}`,
  );
export const seedLeaveEntitlements = (employeeId: string, year?: number) =>
  apiPost<{ created: number }>(`/leave/entitlements/${employeeId}/seed${year ? `?year=${year}` : ""}`);

// --- Admin: apply on behalf (lands APPROVED immediately, bypasses the chain) ---
export const applyLeaveOnBehalf = (employeeId: string, body: CreateLeaveApplication) =>
  apiPost<LeaveApplication>(`/leave/on-behalf/${employeeId}`, body);
// An admin changes someone's pending or approved leave before it starts; the
// status stays.
export const adminEditLeave = (id: string, body: CreateLeaveApplication) =>
  apiPut<LeaveApplication>(`/leave/${id}/admin-edit`, body);

// --- Reports & audit ---
export const getLeaveSummaryReport = (employeeId: string, year?: number) =>
  apiGet<LeaveSummaryReport>(
    `/leave/summary-report?employeeId=${employeeId}${year ? `&year=${year}` : ""}`,
  );
export const getLeaveAudit = (id: string) => apiGet<LeaveApprovalEntry[]>(`/leave/${id}/audit`);

// Opens a downloaded file in a new tab — mirrors `openClaimReceipt` in claims/api.ts.
async function openLeaveFile(path: string) {
  const blob = await apiGetBlob(path);
  const objectUrl = URL.createObjectURL(blob);
  window.open(objectUrl, "_blank", "noopener,noreferrer");
  window.setTimeout(() => URL.revokeObjectURL(objectUrl), 60_000);
}

// --- Exports ---
export const exportEmployeeLeaveSummaryPdf = (employeeId: string, year?: number) =>
  openLeaveFile(`/leave/export/summary.pdf?employeeId=${employeeId}${year ? `&year=${year}` : ""}`);
export const exportEmployeeLeaveSummary = (
  employeeId: string,
  format: "csv" | "xlsx",
  year?: number,
) =>
  openLeaveFile(
    `/leave/export/summary?employeeId=${employeeId}&format=${format}${year ? `&year=${year}` : ""}`,
  );
export const exportAllLeaveSummary = (format: "csv" | "xlsx", year?: number) =>
  openLeaveFile(`/leave/export/summary/all?format=${format}${year ? `&year=${year}` : ""}`);
export const exportLeaveBulkZip = (year?: number) =>
  openLeaveFile(`/leave/export/summary-bulk.zip${year ? `?year=${year}` : ""}`);

// --- Import ---
export const getLeaveImportTemplate = (format: "csv" | "xlsx") =>
  openLeaveFile(`/leave/import/template?format=${format}`);
export function importLeave(file: File) {
  const form = new FormData();
  form.append("file", file);
  return apiPostForm<TabularImportResult>("/leave/import", form);
}

// --- Maintenance (manual triggers for the two background jobs) ---
export const runLeaveYearRollover = (year?: number) =>
  apiPost<unknown>(`/leave/cron/year-rollover${year ? `?year=${year}` : ""}`);
export const runLeaveMonthlyAccrual = () => apiPost<unknown>("/leave/cron/monthly-accrual");
