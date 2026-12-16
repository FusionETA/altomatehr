import { useState } from "react";
import { Plus, TriangleAlert, X } from "lucide-react";
import {
  changeInForce,
  currentLeaveYear,
  hasStarted,
  type LeaveDaysChange,
} from "@/features/leave/lib/leave-days-changes";

const SMALL_INPUT =
  "h-9 rounded-xl border border-border bg-card px-2.5 text-sm text-foreground shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary disabled:opacity-50";

// The dated changes to one leave-day figure: "From 2027: [14] days", each
// future one removable, plus a row to add one. Changes whose year has started
// keep their days editable (that is how the year in force is changed) but
// can't be removed.
export function LeaveDaysChangesEditor({
  changes,
  onChange,
  disabled,
}: {
  changes: LeaveDaysChange[];
  onChange: (next: LeaveDaysChange[]) => void;
  disabled?: boolean;
}) {
  const thisYear = currentLeaveYear();
  const [adding, setAdding] = useState(false);
  const [year, setYear] = useState(String(thisYear + 1));
  const [days, setDays] = useState("");

  const sorted = [...changes].sort((a, b) => a.fromYear - b.fromYear);
  const yearNumber = Number(year);
  const yearProblem =
    !Number.isInteger(yearNumber) || yearNumber <= thisYear
      ? `Start ${thisYear + 1} or later. To change ${thisYear}, edit the days themselves.`
      : yearNumber > 2100
        ? "Pick a year up to 2100."
        : changes.some((c) => c.fromYear === yearNumber)
          ? `There is already a change from ${yearNumber}.`
          : null;
  const daysValid = days.trim() !== "" && Number(days) >= 0 && Number(days) <= 365;

  function add() {
    if (yearProblem || !daysValid) return;
    onChange([...changes, { fromYear: yearNumber, defaultDays: Number(days) }]);
    setAdding(false);
    setDays("");
    setYear(String(Math.max(thisYear + 1, yearNumber + 1)));
  }

  return (
    <div className="space-y-2">
      {sorted.map((c) => {
        const started = hasStarted(c, thisYear);
        return (
          <div key={c.fromYear} className="flex flex-wrap items-center gap-2 text-sm">
            <span className="w-24 text-muted-foreground">From {c.fromYear}</span>
            <input
              type="number"
              min="0"
              max="365"
              step="0.5"
              aria-label={`Days from ${c.fromYear}`}
              disabled={disabled}
              value={c.defaultDays}
              onChange={(e) =>
                onChange(
                  changes.map((x) =>
                    x.fromYear === c.fromYear ? { ...x, defaultDays: Number(e.target.value) || 0 } : x,
                  ),
                )
              }
              className={`${SMALL_INPUT} w-20`}
            />
            <span className="text-muted-foreground">days</span>
            {started ? (
              <span className="text-xs text-muted-foreground">in force — can't be removed</span>
            ) : (
              <button
                type="button"
                disabled={disabled}
                aria-label={`Remove the change from ${c.fromYear}`}
                onClick={() => onChange(changes.filter((x) => x.fromYear !== c.fromYear))}
                className="flex h-7 w-7 items-center justify-center rounded-full text-muted-foreground transition hover:bg-muted hover:text-foreground disabled:opacity-50"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            )}
          </div>
        );
      })}

      {sorted.some((c) => !hasStarted(c, thisYear)) ? (
        <p className="text-xs text-muted-foreground">
          Anyone whose balance for that year is already open (say, they've booked leave in it early) keeps the
          figure it opened with. Use Reset on their row under Balances to give them the new one.
        </p>
      ) : null}

      {adding ? (
        <div className="space-y-1">
          <div className="flex flex-wrap items-center gap-2 text-sm">
            <span className="text-muted-foreground">From</span>
            <input
              type="number"
              min={thisYear + 1}
              max="2100"
              aria-label="From year"
              value={year}
              onChange={(e) => setYear(e.target.value)}
              className={`${SMALL_INPUT} w-24`}
            />
            <input
              type="number"
              min="0"
              max="365"
              step="0.5"
              aria-label="Days from that year"
              placeholder="Days"
              value={days}
              onChange={(e) => setDays(e.target.value)}
              className={`${SMALL_INPUT} w-20`}
            />
            <span className="text-muted-foreground">days</span>
            <button
              type="button"
              disabled={!!yearProblem || !daysValid}
              onClick={add}
              className="rounded-full bg-primary px-3 py-1.5 text-xs font-semibold text-primary-foreground hover:opacity-90 disabled:opacity-50"
            >
              Add
            </button>
            <button
              type="button"
              onClick={() => setAdding(false)}
              className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground"
            >
              Cancel
            </button>
          </div>
          {year.trim() && yearProblem ? <p className="text-xs text-destructive">{yearProblem}</p> : null}
        </div>
      ) : (
        <button
          type="button"
          disabled={disabled}
          onClick={() => setAdding(true)}
          className="inline-flex items-center gap-1 text-xs font-semibold text-primary hover:underline disabled:opacity-50"
        >
          <Plus className="h-3.5 w-3.5" />
          Change from a year
        </button>
      )}
    </div>
  );
}

// Shown once the base figure has been edited: it moves every year not yet
// opened for someone (this year included), so a change "from next year" is
// usually what's meant.
export function BaseDaysWarning({ changes }: { changes: LeaveDaysChange[] }) {
  const thisYear = currentLeaveYear();
  const inForce = changeInForce(changes, thisYear);
  return (
    <p className="flex items-start gap-2 rounded-2xl border border-warning bg-warning/40 px-3 py-2 text-xs font-medium text-warning-foreground">
      <TriangleAlert className="mt-0.5 h-3.5 w-3.5 shrink-0" />
      {inForce ? (
        <span>
          This base figure now only covers years before {inForce.fromYear} that aren't opened yet. To change{" "}
          {thisYear}, edit the "from {inForce.fromYear}" figure.
        </span>
      ) : (
        <span>
          This applies to every year not yet opened for an employee — including {thisYear} for anyone whose{" "}
          {thisYear} balance isn't opened yet. To change only from {thisYear + 1}, use "Change from a year" instead.
        </span>
      )}
    </p>
  );
}
