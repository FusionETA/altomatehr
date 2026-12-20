import { useEffect, useState } from "react";
import { createPortal } from "react-dom";
import { LoaderCircle } from "lucide-react";
import {
  approveCreditRequest,
  getTeamCreditRequests,
  openLeaveAttachment,
  rejectCreditRequest,
  type LeaveCreditRequest,
} from "../api";
import { formatDate, relativeDaysAgo } from "../lib/leave-formatters";
import { formatDays } from "../lib/earned-leave";
import { personName } from "@/features/employee-portal/lib/employee-formatters";
import { useBodyScrollLock } from "@/shared/lib/use-body-scroll-lock";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { useRealtimeEvent } from "@/shared/lib/use-realtime";

const CARD = "rounded-[28px] border border-border/70 bg-card/90 shadow-ambient backdrop-blur-sm";

type Deciding = { request: LeaveCreditRequest; mode: "reject" | "adjust" };

// Requests for days of earned leave (replacement leave) waiting on the
// caller. Sits above the leave queue on the Approvals screen; renders nothing
// when there are none, which is most of the time.
export function DayRequestApprovals() {
  const query = useCachedQuery("/leave/credit-requests/team", getTeamCreditRequests);
  const [rows, setRows] = useState<LeaveCreditRequest[]>(() => query.data ?? []);
  const [busyId, setBusyId] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [deciding, setDeciding] = useState<Deciding | null>(null);

  useEffect(() => {
    if (query.data) setRows(query.data);
  }, [query.data]);
  useRealtimeEvent(["LEAVE"], () => query.refresh());

  if (rows.length === 0) return null;

  async function decide(id: string, call: () => Promise<LeaveCreditRequest>) {
    setBusyId(id);
    setError(null);
    try {
      await call();
      setRows((cur) => cur.filter((r) => r.id !== id));
      setDeciding(null);
      query.refresh();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not save the decision.");
    } finally {
      setBusyId(null);
    }
  }

  return (
    <section className={`mb-4 ${CARD} p-5 sm:mb-6 sm:p-6`}>
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h2 className="text-lg font-black text-foreground">Requests for days</h2>
        <p className="text-sm text-muted-foreground">
          <span className="font-semibold text-foreground">{rows.length}</span> pending
        </p>
      </div>
      <p className="mt-0.5 text-xs text-muted-foreground">
        Approving adds the days to their balance. They apply for the leave itself separately.
      </p>
      {error ? <p className="mt-3 text-sm font-medium text-destructive">{error}</p> : null}

      <ul className="mt-3 divide-y divide-border/60">
        {rows.map((r) => {
          const busy = busyId === r.id;
          return (
            <li key={r.id} className="flex flex-wrap items-center justify-between gap-3 py-3">
              <div className="min-w-0">
                <p className="text-sm font-bold text-foreground">
                  {personName(r.employeeName, r.employeeEmail, "—")} · {formatDays(r.days)} day
                  {r.days === 1 ? "" : "s"} of {r.leaveTypeName}
                </p>
                <p className="text-xs text-muted-foreground">
                  {r.workedDate ? `Worked ${formatDate(r.workedDate)} · ` : ""}
                  Asked {relativeDaysAgo(r.createdAt)}
                  {r.reason ? ` · ${r.reason}` : ""}
                </p>
                {r.attachmentUrl ? (
                  <button
                    type="button"
                    onClick={() => void openLeaveAttachment(r.attachmentUrl!)}
                    className="mt-1 text-xs font-semibold text-primary hover:underline"
                  >
                    {r.attachmentName ?? "View attachment"}
                  </button>
                ) : null}
              </div>
              <div className="flex items-center gap-2">
                <button
                  type="button"
                  disabled={busy}
                  onClick={() => void decide(r.id, () => approveCreditRequest(r.id))}
                  className="inline-flex items-center gap-1.5 rounded-full bg-secondary px-3 py-1.5 text-xs font-semibold text-secondary-foreground transition hover:opacity-90 disabled:opacity-50"
                >
                  {busy ? <LoaderCircle className="h-3 w-3 animate-spin" /> : null}
                  Approve
                </button>
                {r.days > 0.5 ? (
                  <button
                    type="button"
                    disabled={busy}
                    onClick={() => setDeciding({ request: r, mode: "adjust" })}
                    className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-foreground transition hover:border-primary/50 disabled:opacity-50"
                  >
                    Grant fewer
                  </button>
                ) : null}
                <button
                  type="button"
                  disabled={busy}
                  onClick={() => setDeciding({ request: r, mode: "reject" })}
                  className="rounded-full bg-destructive/10 px-3 py-1.5 text-xs font-semibold text-destructive transition hover:bg-destructive/20 disabled:opacity-50"
                >
                  Reject
                </button>
              </div>
            </li>
          );
        })}
      </ul>

      {deciding ? (
        <DecideDialog
          deciding={deciding}
          busy={busyId === deciding.request.id}
          onClose={() => setDeciding(null)}
          onReject={(notes) =>
            void decide(deciding.request.id, () => rejectCreditRequest(deciding.request.id, notes))
          }
          onGrant={(days) =>
            void decide(deciding.request.id, () => approveCreditRequest(deciding.request.id, days))
          }
        />
      ) : null}
    </section>
  );
}

function DecideDialog({
  deciding,
  busy,
  onClose,
  onReject,
  onGrant,
}: {
  deciding: Deciding;
  busy: boolean;
  onClose: () => void;
  onReject: (notes: string) => void;
  onGrant: (days: number) => void;
}) {
  useBodyScrollLock();
  const { request, mode } = deciding;
  const [notes, setNotes] = useState("");
  const [days, setDays] = useState(String(Math.max(0.5, request.days - 0.5)));
  const [error, setError] = useState<string | null>(null);

  function submit() {
    if (mode === "reject") {
      if (!notes.trim()) return setError("Say why, so they know what to fix.");
      return onReject(notes.trim());
    }
    const n = Number(days);
    if (!(n > 0) || n > request.days || n * 2 !== Math.round(n * 2))
      return setError(`Enter half days between 0.5 and ${formatDays(request.days)}.`);
    onGrant(n);
  }

  return createPortal(
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-black/50 px-4 py-5 backdrop-blur-md">
      <section className="w-full max-w-md rounded-[28px] border border-border/70 bg-card p-5 shadow-[0_24px_70px_rgba(32,10,55,0.24)] sm:p-6">
        <h2 className="text-xl font-black text-foreground">
          {mode === "reject" ? "Reject this request?" : "Grant fewer days"}
        </h2>
        <p className="mt-1 text-sm text-muted-foreground">
          {personName(request.employeeName, request.employeeEmail, "—")} asked for {formatDays(request.days)} day
          {request.days === 1 ? "" : "s"} of {request.leaveTypeName}
          {request.workedDate ? ` for working on ${formatDate(request.workedDate)}` : ""}.
        </p>

        {mode === "reject" ? (
          <label className="mt-4 block space-y-2">
            <span className="text-sm font-bold text-foreground">Remark</span>
            <textarea
              value={notes}
              maxLength={1000}
              onChange={(e) => setNotes(e.target.value)}
              className="min-h-24 w-full resize-none rounded-[18px] border border-border bg-card px-4 py-3 text-sm text-foreground shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
            />
          </label>
        ) : (
          <label className="mt-4 block space-y-2">
            <span className="text-sm font-bold text-foreground">Days to grant</span>
            <input
              type="number"
              min={0.5}
              max={request.days}
              step={0.5}
              value={days}
              onChange={(e) => setDays(e.target.value)}
              className="h-11 w-full rounded-[18px] border border-border bg-card px-4 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
            />
            <span className="block text-xs text-muted-foreground">
              With more than one approver, the last one's figure is what's granted.
            </span>
          </label>
        )}
        {error ? <p className="mt-2 text-sm font-semibold text-destructive">{error}</p> : null}

        <div className="mt-5 grid gap-2 sm:grid-cols-2">
          <button
            type="button"
            disabled={busy}
            onClick={submit}
            className={`flex h-11 items-center justify-center gap-2 rounded-full text-sm font-bold transition hover:opacity-90 disabled:opacity-60 ${
              mode === "reject" ? "bg-destructive text-destructive-foreground" : "bg-primary text-primary-foreground"
            }`}
          >
            {busy ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
            {mode === "reject" ? "Reject" : "Approve"}
          </button>
          <button
            type="button"
            disabled={busy}
            onClick={onClose}
            className="h-11 rounded-full border border-border bg-card text-sm font-bold text-foreground transition hover:bg-secondary/50 disabled:opacity-60"
          >
            Back
          </button>
        </div>
      </section>
    </div>,
    document.body,
  );
}
