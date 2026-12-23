import { type FormEvent, useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { LoaderCircle, Paperclip, X } from "lucide-react";
import {
  applyLeave,
  editLeave,
  getMyCreditRequests,
  previewLeaveDays,
  uploadLeaveAttachment,
  type LeaveApplication,
  type LeaveBalance,
  type LeaveCreditRequest,
  type LeaveType,
} from "../api";
import { isEarnedType, requestableTypes } from "../lib/earned-leave";
import { RequestDaysModal } from "./RequestDaysModal";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";

const INPUT =
  "h-12 w-full rounded-2xl border border-border bg-white/80 px-4 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary";

// Inclusive CALENDAR-day span. Only a fallback for when the server's count
// can't be had — it includes weekends and holidays, so it is shown as "about"
// and never used to warn against the balance.
function calendarDaysBetween(start: string, end: string): number | null {
  if (!start || !end) return null;
  const s = new Date(`${start}T00:00:00`);
  const e = new Date(`${end}T00:00:00`);
  if (e < s) return null;
  return Math.round((e.getTime() - s.getTime()) / 86_400_000) + 1;
}

// Days read better as "12" than "12.0", but a half day has to survive.
const formatDays = (n: number) => (Number.isInteger(n) ? String(n) : n.toFixed(1));

// How long the dates must sit still before the server is asked to count them.
const PREVIEW_DEBOUNCE_MS = 300;

type Preview =
  | { key: string; state: "ready"; totalDays: number }
  | { key: string; state: "failed" };

export function ApplyLeaveModal({
  types,
  balances,
  editing = null,
  onClose,
  onCreated,
  onDaysRequested,
}: {
  /** Types to offer. When editing, include the request's own type even if it
   *  has since been archived — it is labelled so, and the server lets a
   *  request keep it (only switching TO an archived type is refused). */
  types: LeaveType[];
  /** The caller already holds these; without them this form asks people to
   *  guess how many days they have left. */
  balances: LeaveBalance[];
  /** A pending request to change instead of applying anew. Saved with PUT, so
   *  it keeps its place in the approver's queue. */
  editing?: LeaveApplication | null;
  onClose: () => void;
  /** Called with the new request — or, when editing, the updated one. */
  onCreated: (app: LeaveApplication) => void;
  /** Called when days of an earned type (replacement leave) were asked for
   *  from here. The form stays open; refresh the balances if it came back
   *  already approved. */
  onDaysRequested?: (request: LeaveCreditRequest) => void;
}) {
  // The balances come from the server already narrowed to the types this
  // person may take (maternity for women, paternity for men) — a type that
  // isn't for them is only there, marked not eligible, if they already have
  // leave of it. Offer the eligible ones, plus the request's own type when
  // editing. If no balances loaded, offer everything; the server still
  // refuses a type that isn't for them.
  const offered = useMemo(() => {
    if (balances.length === 0) return types;
    const allowed = new Set(balances.filter((b) => b.eligible !== false).map((b) => b.leaveTypeId));
    return types.filter((t) => allowed.has(t.id) || t.id === editing?.leaveTypeId);
  }, [types, balances, editing?.leaveTypeId]);

  const [leaveTypeId, setLeaveTypeId] = useState(editing?.leaveTypeId ?? offered[0]?.id ?? "");
  const [startDate, setStartDate] = useState(editing?.startDate ?? "");
  const [endDate, setEndDate] = useState(editing?.endDate ?? "");
  const [reason, setReason] = useState(editing?.reason ?? "");
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // An MC or hospital slip. Optional — most leave needs no evidence, and
  // requiring one would block annual leave on a document that doesn't exist.
  const [attachment, setAttachment] = useState<File | null>(null);
  const attachmentInput = useRef<HTMLInputElement | null>(null);
  // Earned types (replacement leave) start at 0 days: the days are asked for
  // first. People look for that here, so the form leads to it.
  const [requestingDays, setRequestingDays] = useState(false);
  const [daysRequest, setDaysRequest] = useState<LeaveCreditRequest | null>(null);

  // This form has no half-day control, so an edit carries the request's own
  // duration through unchanged — a half day stays a half day (0.5) as long as
  // it stays on one date; the server refuses a half day across several.
  const duration = editing?.duration ?? "FULL_DAY";
  const halfDay = duration !== "FULL_DAY";

  const datesValid = startDate !== "" && endDate !== "" && endDate >= startDate;
  const halfDayAcrossDates = halfDay && datesValid && startDate !== endDate;

  // An edit that leaves the type and dates alone keeps the request's stored
  // day count — the server doesn't recompute it — so that figure is the
  // honest one until they change.
  const unchangedEdit =
    editing !== null &&
    leaveTypeId === editing.leaveTypeId &&
    startDate === editing.startDate &&
    endDate === editing.endDate;

  // The server counts the days (working days only, holidays skipped), so the
  // figure here is the one it will charge rather than a calendar-day guess.
  const previewKey = datesValid && !halfDayAcrossDates && !unchangedEdit
    ? `${startDate}|${endDate}|${duration}`
    : null;
  const [preview, setPreview] = useState<Preview | null>(null);

  useEffect(() => {
    if (previewKey === null) return;
    const [start, end] = previewKey.split("|");
    let stale = false;
    const timer = window.setTimeout(() => {
      previewLeaveDays(start, end, duration)
        .then((r) => {
          if (!stale) setPreview({ key: previewKey, state: "ready", totalDays: r.totalDays });
        })
        .catch(() => {
          if (!stale) setPreview({ key: previewKey, state: "failed" });
        });
    }, PREVIEW_DEBOUNCE_MS);
    return () => {
      stale = true;
      window.clearTimeout(timer);
    };
  }, [previewKey, duration]);

  // Only a preview for the CURRENT dates counts; an older one is stale.
  const current = preview !== null && preview.key === previewKey ? preview : null;

  // The server's figure when known: the stored one for an unchanged edit, the
  // preview otherwise. Null while counting, or when the count failed.
  const days: number | null = unchangedEdit
    ? (editing?.totalDays ?? null)
    : current?.state === "ready"
      ? current.totalDays
      : null;
  const counting = previewKey !== null && current === null;
  const countFailed = current?.state === "failed";
  const noWorkingDays = days === 0;
  const calendarSpan = countFailed ? calendarDaysBetween(startDate, endDate) : null;

  const balanceByType = useMemo(
    () => new Map(balances.map((b) => [b.leaveTypeId, b])),
    [balances],
  );
  const selectedBalance = balanceByType.get(leaveTypeId) ?? null;

  const requestable = useMemo(() => requestableTypes(offered), [offered]);
  // Asked for before this form was opened, so it doesn't tell someone who is
  // already waiting on an approver to ask again.
  const creditRequestsQuery = useCachedQuery("/leave/credit-requests", getMyCreditRequests, {
    enabled: editing === null,
  });
  const hasPendingRequest = (id: string) =>
    (daysRequest?.leaveTypeId === id && daysRequest.status === "PENDING") ||
    (creditRequestsQuery.data ?? []).some((r) => r.leaveTypeId === id && r.status === "PENDING");
  // A once-only type already granted or asked for would always be refused. A
  // grant from an earlier year isn't visible here; the server still refuses it.
  const canRequestDays = (id: string) => {
    if (editing !== null) return false;
    const t = requestable.find((x) => x.id === id);
    if (!t) return false;
    return (
      t.grantLimit !== "ONCE" ||
      ((balanceByType.get(id)?.entitlementDays ?? 0) <= 0 && !hasPendingRequest(id))
    );
  };
  const selectedType = offered.find((t) => t.id === leaveTypeId) ?? null;
  const noEarnedDays =
    editing === null &&
    selectedType !== null &&
    isEarnedType(selectedType) &&
    selectedBalance !== null &&
    selectedBalance.remainingDays <= 0;
  const sentRequest = daysRequest?.leaveTypeId === leaveTypeId ? daysRequest : null;
  // One line on where the days stand, or null when there is nothing to say.
  const earnedDaysNote =
    sentRequest?.status === "APPROVED"
      ? "Your days are approved and in your balance. You can apply for the leave now."
      : sentRequest
        ? "Request sent. Once it's approved, the days are added to your balance and you can apply for the leave here."
        : !noEarnedDays
          ? null
          : hasPendingRequest(leaveTypeId)
            ? "Your request for days is awaiting approval. Once it's approved, you can apply for the leave here."
            : canRequestDays(leaveTypeId)
              ? `You have no days of this leave right now. Request them first; once approved, come back here to apply.${
                  selectedType?.grantLimit === "ONCE"
                    ? " This leave is granted once only."
                    : selectedType?.grantLimit === "PER_YEAR" && selectedType.maxGrantsPerYear
                      ? ` This leave is granted up to ${selectedType.maxGrantsPerYear}× a year.`
                      : ""
                }`
              : selectedType?.grantAdminOnly
                ? "You have no days of this leave right now. Your admin adds them."
                : "You have no days of this leave left, and it is granted once only.";
  const mustRequestFirst =
    noEarnedDays && !sentRequest && canRequestDays(leaveTypeId) && !hasPendingRequest(leaveTypeId);

  function openRequestDays() {
    // A refusal for having no days would contradict the outcome shown on return.
    setError(null);
    setRequestingDays(true);
  }

  // The server refuses an application that exceeds the balance. Saying so here
  // means the refusal isn't the first time somebody learns it — but it stays a
  // warning, not a block: the balance shown is today's, and the server decides
  // against the start date, which can differ on a pro-rated type. Only warned
  // on the server's own count, never on a calendar-day guess.
  const overBalance =
    selectedBalance !== null &&
    selectedBalance.paid &&
    days !== null &&
    days > selectedBalance.remainingDays;

  async function handleSubmit(e: FormEvent) {
    e.preventDefault();
    if (!leaveTypeId || !startDate || !endDate) return;
    setSaving(true);
    setError(null);
    try {
      // Uploaded first and separately: a file the server refuses (wrong type,
      // too big) then costs a retry rather than a half-written application.
      const uploaded = attachment ? await uploadLeaveAttachment(attachment) : null;

      const body = {
        leaveTypeId,
        startDate,
        endDate,
        reason: reason.trim() || undefined,
        attachmentUrl: uploaded?.attachmentUrl,
        attachmentName: uploaded?.attachmentName,
        // A Xero-hosted file is served by its id, so it travels with the url.
        xeroFileId: uploaded?.xeroFileId ?? undefined,
      };
      const app = editing
        ? await editLeave(editing.id, { ...body, duration })
        : await applyLeave(body);
      onCreated(app);
      onClose();
    } catch (err) {
      setError(
        err instanceof Error
          ? err.message
          : editing
            ? "Could not save your changes."
            : "Could not submit your leave.",
      );
    } finally {
      setSaving(false);
    }
  }

  // In place of this form, not on top of it; what was typed here is kept.
  if (requestingDays) {
    return (
      <RequestDaysModal
        types={requestable}
        initialTypeId={leaveTypeId}
        onClose={() => setRequestingDays(false)}
        onCreated={(created) => {
          setLeaveTypeId(created.leaveTypeId);
          setDaysRequest(created);
          setRequestingDays(false);
          onDaysRequested?.(created);
        }}
      />
    );
  }

  return createPortal(
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-background/80 p-4 backdrop-blur-sm">
      <div className="w-full max-w-[520px] overflow-hidden rounded-[32px] border border-white/40 bg-card/95 shadow-panel backdrop-blur-xl">
        <form onSubmit={handleSubmit} className="nice-scrollbar max-h-[90vh] overflow-y-auto p-6 sm:p-8">
          <div className="flex items-start justify-between gap-4 border-b border-border/60 pb-4">
            <div>
              <h2 className="text-2xl font-black text-foreground">
                {editing ? "Edit leave" : "Apply for leave"}
              </h2>
              <p className="mt-1 text-sm text-muted-foreground">
                {editing
                  ? "Change the type, dates or reason. It stays pending for your approver."
                  : "Pick a type and your dates."}
              </p>
            </div>
            <button
              type="button"
              aria-label="Close"
              onClick={onClose}
              className="flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-muted-foreground transition hover:bg-muted hover:text-foreground"
            >
              <X className="h-4 w-4" />
            </button>
          </div>

          <div className="mt-5 space-y-4">
            <div className="space-y-2">
              <span className="text-sm font-semibold text-foreground">Leave type</span>
              <Select value={leaveTypeId} onValueChange={setLeaveTypeId}>
                <SelectTrigger>
                  <SelectValue placeholder="Select a type" />
                </SelectTrigger>
                <SelectContent searchPlaceholder="Search types…">
                  {offered.map((t) => {
                    const b = balanceByType.get(t.id);
                    return (
                      <SelectItem key={t.id} value={t.id}>
                        {t.name}
                        {t.isArchived ? " (archived)" : ""}
                        {!t.paid
                          ? " (unpaid)"
                          : b && b.remainingDays <= 0 && canRequestDays(t.id)
                            ? hasPendingRequest(t.id)
                              ? " · days awaiting approval"
                              : " · request days first"
                            : b
                              ? ` · ${formatDays(b.remainingDays)} left`
                              : ""}
                      </SelectItem>
                    );
                  })}
                </SelectContent>
              </Select>

              {/* The number people actually open this form wondering about. */}
              {selectedBalance ? (
                selectedBalance.paid ? (
                  <p className="text-xs text-muted-foreground">
                    <span className="font-semibold text-foreground">
                      {formatDays(selectedBalance.remainingDays)} day
                      {selectedBalance.remainingDays === 1 ? "" : "s"} left
                    </span>{" "}
                    {selectedBalance.daysSource === "EARNED"
                      ? "of the days granted to you"
                      : `of ${formatDays(selectedBalance.entitlementDays)}`}{" "}
                    · {formatDays(selectedBalance.takenDays)} taken
                    {selectedBalance.pendingDays > 0
                      ? ` · ${formatDays(selectedBalance.pendingDays)} awaiting approval`
                      : ""}
                  </p>
                ) : (
                  <p className="text-xs text-muted-foreground">
                    Unpaid — no balance to draw down.{" "}
                    {formatDays(selectedBalance.takenDays)} day
                    {selectedBalance.takenDays === 1 ? "" : "s"} taken so far.
                  </p>
                )
              ) : null}

              {earnedDaysNote ? (
                <div className="rounded-2xl border border-border bg-muted/60 px-4 py-3">
                  <p className="text-sm text-foreground">{earnedDaysNote}</p>
                  {mustRequestFirst ? (
                    <button
                      type="button"
                      disabled={saving}
                      onClick={openRequestDays}
                      className="mt-3 rounded-2xl bg-primary px-4 py-2.5 text-sm font-semibold text-primary-foreground transition hover:bg-primary/90 disabled:opacity-50"
                    >
                      Request days
                    </button>
                  ) : null}
                </div>
              ) : null}
              {canRequestDays(leaveTypeId) && !mustRequestFirst ? (
                <button
                  type="button"
                  disabled={saving}
                  onClick={openRequestDays}
                  className="text-xs font-semibold text-primary hover:underline disabled:opacity-50"
                >
                  Need more? Request days
                </button>
              ) : null}
            </div>

            <div className="grid gap-4 sm:grid-cols-2">
              <label className="block space-y-2">
                <span className="text-sm font-semibold text-foreground">Start date</span>
                <input
                  required
                  type="date"
                  value={startDate}
                  onChange={(e) => setStartDate(e.target.value)}
                  className={INPUT}
                />
              </label>
              <label className="block space-y-2">
                <span className="text-sm font-semibold text-foreground">End date</span>
                <input
                  required
                  type="date"
                  min={startDate || undefined}
                  value={endDate}
                  onChange={(e) => setEndDate(e.target.value)}
                  className={INPUT}
                />
              </label>
            </div>

            {halfDayAcrossDates ? (
              <p className="rounded-2xl border border-warning bg-warning/40 px-4 py-3 text-sm font-medium text-warning-foreground">
                A half day has to start and end on the same date.
              </p>
            ) : noWorkingDays ? (
              <p className="rounded-2xl border border-warning bg-warning/40 px-4 py-3 text-sm font-medium text-warning-foreground">
                Those dates are all weekends or public holidays — there are no working days to take off.
              </p>
            ) : days !== null ? (
              <p className="text-sm text-muted-foreground">
                Duration:{" "}
                <span className="font-semibold text-foreground">
                  {formatDays(days)} working day{days === 1 ? "" : "s"}
                  {halfDay ? (duration === "MORNING" ? " (morning)" : " (afternoon)") : ""}
                </span>
              </p>
            ) : counting ? (
              <p className="text-sm text-muted-foreground">Counting working days…</p>
            ) : calendarSpan !== null ? (
              // The count failed: the calendar span is all that's left, so it
              // is labelled for what it is and no balance warning is drawn from it.
              <p className="text-sm text-muted-foreground">
                About {calendarSpan} calendar day{calendarSpan === 1 ? "" : "s"} — days off and public
                holidays won't be charged.
              </p>
            ) : null}

            {overBalance && selectedBalance && days !== null ? (
              <p className="rounded-2xl border border-warning bg-warning/40 px-4 py-3 text-sm font-medium text-warning-foreground">
                That's {formatDays(days)} day{days === 1 ? "" : "s"} against{" "}
                {formatDays(selectedBalance.remainingDays)} left — this will likely be refused.
              </p>
            ) : null}

            <label className="block space-y-2">
              <span className="text-sm font-semibold text-foreground">
                Reason <span className="font-normal text-muted-foreground">(optional)</span>
              </span>
              <textarea
                value={reason}
                onChange={(e) => setReason(e.target.value)}
                className="min-h-[88px] w-full rounded-2xl border border-border bg-white/80 px-4 py-3 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary"
              />
            </label>

            <div className="space-y-2">
              <span className="text-sm font-semibold text-foreground">
                Attachment <span className="font-normal text-muted-foreground">(optional)</span>
              </span>
              <input
                ref={attachmentInput}
                id="leaveAttachment"
                type="file"
                className="sr-only"
                accept="image/jpeg,image/png,image/webp,image/heic,image/heif,application/pdf"
                onChange={(e) => setAttachment(e.target.files?.[0] ?? null)}
              />
              {attachment ? (
                <div className="flex items-center gap-3 rounded-2xl border border-border bg-white/80 px-4 py-3 shadow-sm">
                  <Paperclip className="h-4 w-4 shrink-0 text-primary" />
                  <span className="min-w-0 flex-1 truncate text-sm text-foreground">
                    {attachment.name}
                  </span>
                  <button
                    type="button"
                    onClick={() => {
                      setAttachment(null);
                      // Clearing the input too, or re-picking the same file
                      // fires no change event and the chip never comes back.
                      if (attachmentInput.current) attachmentInput.current.value = "";
                    }}
                    className="shrink-0 text-xs font-semibold text-muted-foreground transition hover:text-destructive"
                  >
                    Remove
                  </button>
                </div>
              ) : editing?.attachmentName ? (
                <label
                  htmlFor="leaveAttachment"
                  className="flex cursor-pointer items-center gap-3 rounded-2xl border border-border bg-white/80 px-4 py-3 text-sm shadow-sm transition hover:border-primary/50"
                >
                  <Paperclip className="h-4 w-4 shrink-0 text-primary" />
                  <span className="min-w-0 flex-1 truncate text-foreground">{editing.attachmentName}</span>
                  {/* Kept unless a new file is picked — the edit never drops it. */}
                  <span className="shrink-0 text-xs font-semibold text-muted-foreground">Replace</span>
                </label>
              ) : (
                <label
                  htmlFor="leaveAttachment"
                  className="flex cursor-pointer items-center gap-3 rounded-2xl border border-dashed border-border bg-white/60 px-4 py-3 text-sm text-muted-foreground shadow-sm transition hover:border-primary/50"
                >
                  <Paperclip className="h-4 w-4 shrink-0" />
                  Attach an MC or supporting document
                </label>
              )}
              <p className="text-xs text-muted-foreground">
                JPG, PNG, WEBP, HEIC, HEIF or PDF, up to 8 MB.
              </p>
            </div>
          </div>

          {error ? (
            <p className="mt-4 rounded-2xl border border-destructive/20 bg-destructive/5 px-4 py-3 text-sm text-destructive">
              {error}
            </p>
          ) : null}

          <div className="mt-6 flex justify-end gap-3">
            <button
              type="button"
              onClick={onClose}
              className="rounded-2xl bg-muted px-4 py-3 text-sm font-semibold text-muted-foreground transition hover:text-foreground"
            >
              Cancel
            </button>
            <button
              type="submit"
              disabled={saving || !leaveTypeId || !datesValid || halfDayAcrossDates || noWorkingDays}
              className="inline-flex items-center justify-center gap-2 rounded-2xl bg-primary px-5 py-3 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:bg-primary/90 disabled:pointer-events-none disabled:opacity-50"
            >
              {saving ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
              {editing ? "Save changes" : "Submit"}
            </button>
          </div>
        </form>
      </div>
    </div>,
    document.body,
  );
}
