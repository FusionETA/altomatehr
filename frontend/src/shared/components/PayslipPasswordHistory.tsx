import { useState } from "react";
import { ChevronDown, ChevronRight, LoaderCircle } from "lucide-react";
import { PayslipPasswordRow } from "./PayslipPasswordRow";

// One of someone's previous payslip passwords, as the server lists it: dates
// only — the password itself is fetched on Show.
export type PayslipPasswordHistoryEntry = {
  id: string;
  usedFrom: string | null;
  usedUntil: string;
};

// "Previous passwords": a PDF downloaded before a change or reset keeps the
// password of its day, so this lists the last few with when each was in use,
// each shown on request. Closed until asked for, and fetched only then.
//
// Shared by the employee's Payslips page and the admin run table; `loadList`
// and `loadOne` are the fetches for whichever side it's on. Remount with a new
// `key` after a change so it re-reads.
export function PayslipPasswordHistory({
  loadList,
  loadOne,
  className = "",
}: {
  loadList: () => Promise<PayslipPasswordHistoryEntry[]>;
  loadOne: (id: string) => Promise<{ password: string }>;
  className?: string;
}) {
  const [open, setOpen] = useState(false);
  const [entries, setEntries] = useState<PayslipPasswordHistoryEntry[] | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function toggle() {
    const next = !open;
    setOpen(next);
    if (!next || entries !== null) return;
    setLoading(true);
    setError(null);
    try {
      setEntries(await loadList());
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : "Could not load previous passwords.");
    } finally {
      setLoading(false);
    }
  }

  return (
    <div className={`text-xs ${className}`}>
      <button
        type="button"
        onClick={() => void toggle()}
        aria-expanded={open}
        className="inline-flex items-center gap-1 font-semibold text-muted-foreground transition-colors hover:text-foreground"
      >
        {open ? <ChevronDown aria-hidden className="h-3.5 w-3.5" /> : <ChevronRight aria-hidden className="h-3.5 w-3.5" />}
        Previous passwords
        {loading ? <LoaderCircle aria-hidden className="h-3 w-3 animate-spin" /> : null}
      </button>
      {open ? (
        <div className="mt-1.5 space-y-1.5 pl-4">
          {error ? <p className="font-medium text-destructive">{error}</p> : null}
          {entries !== null && entries.length === 0 ? (
            <p className="text-muted-foreground">None yet — the password has never been changed.</p>
          ) : null}
          {entries?.map((entry) => (
            <PayslipPasswordRow
              key={entry.id}
              load={() => loadOne(entry.id)}
              label={usedLabel(entry)}
            />
          ))}
          {entries !== null && entries.length > 0 ? (
            <p className="text-muted-foreground">
              For PDFs downloaded while that password was in use. Only the last 5 are kept.
            </p>
          ) : null}
        </div>
      ) : null}
    </div>
  );
}

function usedLabel(entry: PayslipPasswordHistoryEntry): string {
  const until = day(entry.usedUntil);
  return entry.usedFrom ? `Used ${day(entry.usedFrom)} – ${until}` : `Used until ${until}`;
}

const day = (value: string) =>
  new Date(value).toLocaleDateString("en-MY", { day: "numeric", month: "short", year: "numeric" });
