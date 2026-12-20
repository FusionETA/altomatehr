import { useState } from "react";
import { LoaderCircle, Plus } from "lucide-react";
import {
  getLeaveCredits,
  grantLeaveCredit,
  revokeLeaveCredit,
  type LeaveBalance,
  type LeaveCredit,
  type LeaveType,
} from "@/features/leave/api";
import { formatDate } from "@/features/leave/lib/leave-formatters";
import { formatDays } from "@/features/leave/lib/earned-leave";
import { businessToday } from "@/shared/lib/business-day";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { Skeleton } from "@/shared/components/Skeleton";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";

const INPUT =
  "h-10 w-full rounded-xl border border-border bg-card px-3 text-sm text-foreground shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary";

// One employee's earned days (replacement leave and the like), in the admin's
// leave modal: every grant with what's left of it, plus adding days directly
// and taking back days no leave is using.
export function EmployeeEarnedDays({
  employeeId,
  types,
  balances,
  className,
  onChanged,
}: {
  employeeId: string;
  types: LeaveType[];
  balances: LeaveBalance[];
  className: string;
  onChanged: () => void;
}) {
  const query = useCachedQuery(`/leave/credits/${employeeId}`, () => getLeaveCredits(employeeId));
  const credits = query.data ?? [];
  const [adding, setAdding] = useState(false);
  const [typeId, setTypeId] = useState(types[0]?.id ?? "");
  const [days, setDays] = useState("1");
  const [earnedOn, setEarnedOn] = useState(businessToday());
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  async function add() {
    const n = Number(days);
    if (!(n > 0) || n * 2 !== Math.round(n * 2)) return setError("Days must be in half days (0.5, 1, 1.5 …).");
    setBusy("add");
    setError(null);
    try {
      await grantLeaveCredit(employeeId, { leaveTypeId: typeId, days: n, earnedOn, note: note.trim() || undefined });
      setAdding(false);
      setNote("");
      query.refresh();
      onChanged();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not add the days.");
    } finally {
      setBusy(null);
    }
  }

  async function takeBack(credit: LeaveCredit) {
    setBusy(credit.id);
    setError(null);
    try {
      await revokeLeaveCredit(credit.id);
      query.refresh();
      onChanged();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not take the days back.");
    } finally {
      setBusy(null);
    }
  }

  return (
    <section className={className}>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <p className="text-xs font-semibold uppercase tracking-[0.18em] text-muted-foreground">Earned days</p>
        {!adding ? (
          <button
            type="button"
            onClick={() => setAdding(true)}
            className="inline-flex items-center gap-1.5 rounded-full bg-secondary px-3 py-1.5 text-xs font-bold text-secondary-foreground transition hover:opacity-90"
          >
            <Plus className="h-3 w-3" />
            Add days
          </button>
        ) : null}
      </div>

      <div className="mt-2 flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
        {types.map((t) => {
          const b = balances.find((x) => x.leaveTypeId === t.id);
          return (
            <span key={t.id}>
              <span className="font-semibold text-foreground">{t.name}:</span>{" "}
              {formatDays(b?.remainingDays ?? 0)} left
              {b && b.pendingDays > 0 ? ` · ${formatDays(b.pendingDays)} pending` : ""}
            </span>
          );
        })}
      </div>

      {adding ? (
        <div className="mt-3 grid gap-3 rounded-2xl border border-border/60 bg-surface-low p-3 sm:grid-cols-4">
          <div className="space-y-1 sm:col-span-2">
            <span className="text-xs font-semibold text-muted-foreground">Leave type</span>
            <Select value={typeId} onValueChange={setTypeId}>
              <SelectTrigger className={INPUT}>
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {types.map((t) => (
                  <SelectItem key={t.id} value={t.id}>
                    {t.name}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </div>
          <label className="space-y-1">
            <span className="text-xs font-semibold text-muted-foreground">Days</span>
            <input className={INPUT} type="number" min="0.5" step="0.5" value={days} onChange={(e) => setDays(e.target.value)} />
          </label>
          <label className="space-y-1">
            <span className="text-xs font-semibold text-muted-foreground">Earned on</span>
            <input
              className={INPUT}
              type="date"
              max={businessToday()}
              value={earnedOn}
              onChange={(e) => setEarnedOn(e.target.value)}
            />
          </label>
          <label className="space-y-1 sm:col-span-4">
            <span className="text-xs font-semibold text-muted-foreground">Note (optional)</span>
            <input
              className={INPUT}
              maxLength={1000}
              value={note}
              onChange={(e) => setNote(e.target.value)}
              placeholder="e.g. Worked Hari Raya, 31 Mar"
            />
          </label>
          <p className="text-xs text-muted-foreground sm:col-span-4">
            Expiry counts from the earned-on date. Request limits and the rest-day check don't apply here.
          </p>
          <div className="flex justify-end gap-2 sm:col-span-4">
            <button
              type="button"
              onClick={() => setAdding(false)}
              className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground"
            >
              Cancel
            </button>
            <button
              type="button"
              disabled={busy === "add" || !typeId}
              onClick={() => void add()}
              className="inline-flex items-center gap-1 rounded-full bg-primary px-3 py-1.5 text-xs font-semibold text-primary-foreground hover:opacity-90 disabled:opacity-50"
            >
              {busy === "add" ? <LoaderCircle className="h-3 w-3 animate-spin" /> : null}
              Add days
            </button>
          </div>
        </div>
      ) : null}

      {error ? <p className="mt-3 text-sm font-medium text-destructive">{error}</p> : null}

      {query.loading ? (
        <Skeleton className="mt-3 h-12 w-full" />
      ) : credits.length === 0 ? (
        <p className="mt-3 text-sm text-muted-foreground">No days granted yet.</p>
      ) : (
        <ul className="mt-3 divide-y divide-border/60">
          {credits.map((c) => (
            <li key={c.id} className="flex flex-wrap items-center justify-between gap-3 py-2.5">
              <div className="min-w-0">
                <p className={`text-sm font-semibold ${c.revokedAt ? "text-muted-foreground line-through" : "text-foreground"}`}>
                  {formatDays(c.days)} day{c.days === 1 ? "" : "s"} of {c.leaveTypeName}
                  <span className="font-normal text-muted-foreground">
                    {" "}
                    · {c.revokedAt ? "taken back" : c.expired ? `lapsed, ${formatDays(c.leftDays)} unused` : `${formatDays(c.leftDays)} left`}
                  </span>
                </p>
                <p className="text-xs text-muted-foreground">
                  Earned {formatDate(c.earnedOn)}
                  {c.expiresAt ? ` · use by ${formatDate(c.expiresAt)}` : ""}
                  {" · "}
                  {c.source === "ADMIN" ? `added by ${c.grantedByName ?? "an admin"}` : "requested"}
                  {c.note ? ` · ${c.note}` : ""}
                </p>
              </div>
              {!c.revokedAt && c.usedDays === 0 ? (
                <button
                  type="button"
                  disabled={busy === c.id}
                  onClick={() => void takeBack(c)}
                  className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground transition hover:text-destructive disabled:opacity-50"
                >
                  {busy === c.id ? "…" : "Take back"}
                </button>
              ) : null}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
