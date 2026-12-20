import { type FormEvent, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { LoaderCircle, Paperclip, X } from "lucide-react";
import {
  requestLeaveCredit,
  uploadLeaveAttachment,
  type LeaveCreditRequest,
  type LeaveType,
} from "../api";
import { businessToday } from "@/shared/lib/business-day";
import { formatDays, grantSummary, isReplacementLeave } from "../lib/earned-leave";
import { parseYmd, toYmd } from "../lib/leave-formatters";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";

const INPUT =
  "h-12 w-full rounded-2xl border border-border bg-white/80 px-4 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary";

// Step one of earned leave: ask to be GRANTED days (for replacement leave,
// name the rest day or public holiday worked). Once approved the days sit in
// the balance, and the leave itself is applied for as usual.
export function RequestDaysModal({
  types,
  initialTypeId,
  onClose,
  onCreated,
}: {
  /** Earned types the person may ask for (requestableTypes). */
  types: LeaveType[];
  initialTypeId?: string;
  onClose: () => void;
  onCreated: (request: LeaveCreditRequest) => void;
}) {
  const [leaveTypeId, setLeaveTypeId] = useState(initialTypeId ?? types[0]?.id ?? "");
  const [workedDate, setWorkedDate] = useState("");
  const [days, setDays] = useState("1");
  const [reason, setReason] = useState("");
  const [attachment, setAttachment] = useState<File | null>(null);
  const attachmentInput = useRef<HTMLInputElement>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const type = useMemo(() => types.find((t) => t.id === leaveTypeId) ?? null, [types, leaveTypeId]);
  const replacement = type ? isReplacementLeave(type) : false;
  const fixedDays = type?.grantDays ?? null;
  // A day worked longer ago than the expiry would earn days that have
  // already lapsed — the server refuses it, so the picker doesn't offer it.
  const earliestWorked = useMemo(() => {
    if (!type?.grantExpiryDays) return undefined;
    const d = parseYmd(businessToday());
    d.setDate(d.getDate() - type.grantExpiryDays);
    return toYmd(d);
  }, [type]);
  // One day worked earns at most one day: a whole or a half.
  const dayChoices = replacement ? ["1", "0.5"] : null;
  const daysValue = Number(days);
  const daysValid = fixedDays !== null || (Number.isFinite(daysValue) && daysValue > 0 && daysValue * 2 === Math.round(daysValue * 2));
  const ready =
    !!type && daysValid && (!replacement || !!workedDate) && (!type.grantNeedsAttachment || !!attachment);

  async function handleSubmit(event: FormEvent) {
    event.preventDefault();
    if (!type || !ready) return;
    setSaving(true);
    setError(null);
    try {
      const upload = attachment ? await uploadLeaveAttachment(attachment) : null;
      const created = await requestLeaveCredit({
        leaveTypeId: type.id,
        workedDate: replacement ? workedDate : undefined,
        days: fixedDays === null ? daysValue : undefined,
        reason: reason.trim() || undefined,
        attachmentUrl: upload?.attachmentUrl,
        attachmentName: upload?.attachmentName,
        xeroFileId: upload?.xeroFileId ?? undefined,
      });
      onCreated(created);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not send the request.");
      setSaving(false);
    }
  }

  return createPortal(
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-background/80 p-4 backdrop-blur-sm">
      <div className="w-full max-w-[520px] overflow-hidden rounded-[32px] border border-white/40 bg-card/95 shadow-panel backdrop-blur-xl">
        <form onSubmit={handleSubmit} className="nice-scrollbar max-h-[90vh] overflow-y-auto p-6 sm:p-8">
          <div className="flex items-start justify-between gap-4 border-b border-border/60 pb-4">
            <div>
              <h2 className="text-2xl font-black text-foreground">Request days</h2>
              <p className="mt-1 text-sm text-muted-foreground">
                Once approved, the days are added to your balance. Then apply for the leave as usual.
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
                <SelectContent>
                  {types.map((t) => (
                    <SelectItem key={t.id} value={t.id}>
                      {t.name}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
              {type ? <p className="text-xs text-muted-foreground">{grantSummary(type)}</p> : null}
            </div>

            {replacement ? (
              <label className="block space-y-2">
                <span className="text-sm font-semibold text-foreground">Date you worked</span>
                <input
                  required
                  type="date"
                  min={earliestWorked}
                  max={businessToday()}
                  value={workedDate}
                  onChange={(e) => setWorkedDate(e.target.value)}
                  className={INPUT}
                />
                <span className="block text-xs text-muted-foreground">
                  A rest day or public holiday you worked. It can't also be claimed as overtime.
                </span>
              </label>
            ) : null}

            {fixedDays !== null ? (
              <p className="text-sm text-muted-foreground">
                Days: <span className="font-semibold text-foreground">{formatDays(fixedDays)}</span>
              </p>
            ) : dayChoices ? (
              <div className="space-y-2">
                <span className="text-sm font-semibold text-foreground">How much of the day did you work?</span>
                <div className="grid grid-cols-2 gap-2">
                  {dayChoices.map((choice) => (
                    <button
                      key={choice}
                      type="button"
                      onClick={() => setDays(choice)}
                      className={`h-11 rounded-2xl border text-sm font-semibold transition ${
                        days === choice
                          ? "border-primary bg-primary/10 text-foreground"
                          : "border-border bg-white/80 text-muted-foreground hover:text-foreground"
                      }`}
                    >
                      {choice === "1" ? "Full day (1 day)" : "Half day (0.5 day)"}
                    </button>
                  ))}
                </div>
              </div>
            ) : (
              <label className="block space-y-2">
                <span className="text-sm font-semibold text-foreground">Days</span>
                <input
                  required
                  type="number"
                  min={0.5}
                  step={0.5}
                  value={days}
                  onChange={(e) => setDays(e.target.value)}
                  className={INPUT}
                />
              </label>
            )}

            <label className="block space-y-2">
              <span className="text-sm font-semibold text-foreground">
                Reason <span className="font-normal text-muted-foreground">(optional)</span>
              </span>
              <textarea
                value={reason}
                maxLength={1000}
                onChange={(e) => setReason(e.target.value)}
                placeholder={replacement ? "e.g. Site handover on Saturday" : undefined}
                className="min-h-[88px] w-full rounded-2xl border border-border bg-white/80 px-4 py-3 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary"
              />
            </label>

            <div className="space-y-2">
              <span className="text-sm font-semibold text-foreground">
                Attachment{" "}
                <span className="font-normal text-muted-foreground">
                  {type?.grantNeedsAttachment ? "(required)" : "(optional)"}
                </span>
              </span>
              <input
                ref={attachmentInput}
                id="creditAttachment"
                type="file"
                className="sr-only"
                accept="image/jpeg,image/png,image/webp,image/heic,image/heif,application/pdf"
                onChange={(e) => setAttachment(e.target.files?.[0] ?? null)}
              />
              {attachment ? (
                <div className="flex items-center gap-3 rounded-2xl border border-border bg-white/80 px-4 py-3 shadow-sm">
                  <Paperclip className="h-4 w-4 shrink-0 text-primary" />
                  <span className="min-w-0 flex-1 truncate text-sm text-foreground">{attachment.name}</span>
                  <button
                    type="button"
                    onClick={() => {
                      setAttachment(null);
                      if (attachmentInput.current) attachmentInput.current.value = "";
                    }}
                    className="shrink-0 text-xs font-semibold text-muted-foreground transition hover:text-destructive"
                  >
                    Remove
                  </button>
                </div>
              ) : (
                <label
                  htmlFor="creditAttachment"
                  className="flex cursor-pointer items-center gap-3 rounded-2xl border border-dashed border-border bg-white/60 px-4 py-3 text-sm text-muted-foreground shadow-sm transition hover:border-primary/50"
                >
                  <Paperclip className="h-4 w-4 shrink-0" />
                  Attach a supporting document
                </label>
              )}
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
              disabled={saving || !ready}
              className="inline-flex items-center justify-center gap-2 rounded-2xl bg-primary px-5 py-3 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:bg-primary/90 disabled:pointer-events-none disabled:opacity-50"
            >
              {saving ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
              Send request
            </button>
          </div>
        </form>
      </div>
    </div>,
    document.body,
  );
}
