import { useState } from "react";
import { Plus, TriangleAlert } from "lucide-react";
import { currentLeaveYear, setLabel } from "@/features/leave/lib/leave-days-changes";

const SMALL_INPUT =
  "h-9 rounded-xl border border-border bg-card px-2.5 text-sm text-foreground shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary";

// Year tabs over a whole set of leave days — every leave type at once:
// "Up to 2026" (the base set), "From 2027", … and "+ From a year". A set
// applies from its year until the next one. A set for a year that hasn't
// started can be removed; one that has started can be edited, not removed.
// The parent owns the sets; adding one asks it to copy the figures in force.
export function LeaveYearTabs({
  years,
  selected,
  onSelect,
  onAdd,
  onRemove,
  disabled,
}: {
  years: number[];
  selected: number | null;
  onSelect: (year: number | null) => void;
  onAdd: (year: number) => void;
  onRemove: (year: number) => void;
  disabled?: boolean;
}) {
  const thisYear = currentLeaveYear();
  const sorted = [...years].sort((a, b) => a - b);
  const [adding, setAdding] = useState(false);
  const [year, setYear] = useState("");

  const suggested = Math.max(thisYear + 1, (sorted.at(-1) ?? thisYear) + 1);
  const yearNumber = Number(year);
  const problem =
    !Number.isInteger(yearNumber) || yearNumber <= thisYear
      ? `Start ${thisYear + 1} or later. To change ${thisYear}, edit the days in force.`
      : yearNumber > 2100
        ? "Pick a year up to 2100."
        : sorted.includes(yearNumber)
          ? `There are already days from ${yearNumber}.`
          : null;

  function startAdding() {
    setYear(String(suggested));
    setAdding(true);
  }

  function add() {
    if (problem) return;
    onAdd(yearNumber);
    setAdding(false);
  }

  const tab = (value: number | null) => {
    const active = selected === value;
    const started = value !== null && value <= thisYear;
    return (
      <button
        key={value ?? "base"}
        type="button"
        role="tab"
        aria-selected={active}
        disabled={disabled}
        onClick={() => onSelect(value)}
        className={`rounded-full px-3 py-1.5 text-xs font-semibold transition disabled:opacity-50 ${
          active ? "bg-primary text-primary-foreground" : "border border-border/60 bg-card text-muted-foreground hover:text-foreground"
        }`}
      >
        {setLabel(value, sorted)}
        {started ? <span className="ml-1 opacity-75">· in force</span> : null}
      </button>
    );
  };

  return (
    <div className="space-y-2">
      <div role="tablist" className="flex flex-wrap items-center gap-2">
        {tab(null)}
        {sorted.map((y) => tab(y))}
        {adding ? (
          <span className="inline-flex flex-wrap items-center gap-2">
            <span className="text-xs text-muted-foreground">From</span>
            <input
              type="number"
              min={thisYear + 1}
              max="2100"
              aria-label="From year"
              value={year}
              onChange={(e) => setYear(e.target.value)}
              className={`${SMALL_INPUT} w-24`}
            />
            <button
              type="button"
              disabled={!!problem}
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
          </span>
        ) : (
          <button
            type="button"
            disabled={disabled}
            onClick={startAdding}
            className="inline-flex items-center gap-1 rounded-full px-2 py-1.5 text-xs font-semibold text-primary hover:underline disabled:opacity-50"
          >
            <Plus className="h-3.5 w-3.5" />
            From a year
          </button>
        )}
      </div>
      {adding && year.trim() && problem ? <p className="text-xs text-destructive">{problem}</p> : null}

      {selected !== null ? (
        <div className="flex flex-wrap items-start justify-between gap-2 text-xs text-muted-foreground">
          <p className="max-w-xl">
            {selected <= thisYear
              ? `In force since ${selected}: you can change these days, but not remove them.`
              : `These days apply from ${selected} until a later year's. Anyone whose ${selected} balance is already open (say, they've booked leave in it early) keeps the figure it opened with; use Reset on their row under Balances to give them the new one.`}
          </p>
          {selected > thisYear ? (
            <button
              type="button"
              disabled={disabled}
              onClick={() => onRemove(selected)}
              className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-destructive disabled:opacity-50"
            >
              Remove {selected}
            </button>
          ) : null}
        </div>
      ) : null}
    </div>
  );
}

// Shown once the base set has been edited: it moves every year not yet opened
// for someone (this year included, unless a later set is in force), so a set
// "from next year" is usually what's meant.
export function BaseDaysWarning({ years }: { years: number[] }) {
  const thisYear = currentLeaveYear();
  const started = years.filter((y) => y <= thisYear);
  const inForce = started.length ? Math.max(...started) : null;
  return (
    <p className="flex items-start gap-2 rounded-2xl border border-warning bg-warning/40 px-3 py-2 text-xs font-medium text-warning-foreground">
      <TriangleAlert className="mt-0.5 h-3.5 w-3.5 shrink-0" />
      {inForce ? (
        <span>
          These days now only cover years before {inForce} that aren't opened yet. To change {thisYear}, edit the
          "From {inForce}" days.
        </span>
      ) : (
        <span>
          This applies to every year not yet opened for an employee — including {thisYear} for anyone whose{" "}
          {thisYear} balance isn't opened yet. To change only from {thisYear + 1}, add "From a year" instead.
        </span>
      )}
    </p>
  );
}
