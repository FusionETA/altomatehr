import { useEffect, useState } from "react";
import { Download, LoaderCircle } from "lucide-react";
import { ApiError, saveFile } from "@/shared/lib/api-client";
import { Skeleton } from "@/shared/components/Skeleton";
import { useEnabledModules } from "@/features/settings/lib/module-access";
import {
  downloadEmployeeYearPayslips,
  getEmployeeYearPayslips,
  type EmployeeYearPayslips,
} from "@/features/payroll/api";
import { Field, Picker } from "./profile-fields";

const CARD = "rounded-[28px] border border-border/70 bg-card/90 shadow-ambient backdrop-blur-sm";

function message(err: unknown, fallback: string) {
  return err instanceof Error ? err.message : fallback;
}

// One employee's approved payslips for a year, as one ZIP of the same
// per-month PDFs the run's "All payslips" download holds — on their admin
// record (Manage User → Documents). Release to employees doesn't matter here:
// this is the admin's copy.
//
// Hidden without the Payroll module, for someone with no payroll profile, and
// while the Payroll Vault is locked for this admin. The profile's own
// `payrollLocked` only says that row couldn't be read — an admin's own record
// (opened with their employee copy) or a row not sealed yet reads fine while
// payroll is still locked for them — so the server's answer decides too:
// 423 (vault locked) or 403 (support in a vault company, or no payroll
// access) hides the card rather than showing a dead one.
export function YearPayslipsCard({
  employeeProfileId,
  payrollLocked,
}: {
  employeeProfileId: string | null;
  payrollLocked: boolean;
}) {
  const enabled = useEnabledModules();
  // null = let the server pick their latest year with payslips.
  const [year, setYear] = useState<number | null>(null);
  const [data, setData] = useState<EmployeeYearPayslips | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [downloading, setDownloading] = useState(false);
  const [refused, setRefused] = useState(false);
  // Bumped by picking a year, so picking the same year again after a failed
  // load retries it (setYear alone would be a no-op).
  const [attempt, setAttempt] = useState(0);

  const hidden =
    (enabled !== null && !enabled.has("payroll")) || !employeeProfileId || payrollLocked || refused;

  useEffect(() => {
    setYear(null);
    setData(null);
    setRefused(false);
  }, [employeeProfileId]);

  useEffect(() => {
    if (hidden || !employeeProfileId) return;
    let cancelled = false;
    setLoading(true);
    setError(null);
    getEmployeeYearPayslips(employeeProfileId, year)
      .then((d) => {
        if (!cancelled) setData(d);
      })
      .catch((e: unknown) => {
        if (cancelled) return;
        if (e instanceof ApiError && (e.status === 423 || e.status === 403)) setRefused(true);
        else setError(message(e, "Could not load their payslips."));
      })
      .finally(() => {
        if (!cancelled) setLoading(false);
      });
    return () => {
      cancelled = true;
    };
  }, [employeeProfileId, year, attempt, hidden]);

  if (hidden || !employeeProfileId) return null;

  async function handleDownload() {
    if (!data || !employeeProfileId) return;
    setDownloading(true);
    setError(null);
    try {
      saveFile(await downloadEmployeeYearPayslips(employeeProfileId, data.year));
    } catch (e: unknown) {
      setError(message(e, "Could not download their payslips."));
    } finally {
      setDownloading(false);
    }
  }

  const years = data ? (data.years.includes(data.year) ? data.years : [data.year, ...data.years]) : [];
  const count = data?.months.length ?? 0;

  return (
    <div className={`${CARD} p-4 sm:p-5`}>
      <h3 className="text-sm font-black text-foreground">Payslips for the year</h3>
      <p className="mt-0.5 text-xs text-muted-foreground">
        Their approved payslips for one year, as a ZIP with one PDF per month — the same files as each
        run's payslip download. Months still in draft or awaiting approval aren't included.
      </p>

      <div className="mt-4 flex flex-wrap items-end gap-3">
        <div className="w-[140px]">
          <Field label="Year">
            {data ? (
              <Picker
                value={String(data.year)}
                onChange={(v) => {
                  if (!v) return;
                  setYear(Number(v));
                  setAttempt((n) => n + 1);
                }}
                options={years.map((y) => ({ value: String(y), label: String(y) }))}
              />
            ) : (
              <Skeleton className="h-11 w-full" />
            )}
          </Field>
        </div>
        <button
          type="button"
          onClick={() => void handleDownload()}
          data-track="employees.year-payslips-download"
          disabled={loading || downloading || count === 0}
          className="inline-flex h-11 items-center gap-1.5 rounded-2xl border border-border bg-card px-4 text-sm font-bold text-foreground transition hover:border-primary hover:text-primary disabled:pointer-events-none disabled:opacity-50"
        >
          {downloading ? (
            <LoaderCircle className="h-4 w-4 animate-spin" />
          ) : (
            <Download className="h-4 w-4" />
          )}
          {!data || loading
            ? "Download ZIP"
            : count === 0
              ? `No approved payslips in ${data.year}`
              : `Download ${count} payslip${count === 1 ? "" : "s"} (ZIP)`}
        </button>
      </div>

      {error ? <p className="mt-3 text-sm font-medium text-destructive">{error}</p> : null}

      {data && !loading && count > 0 ? (
        <div className="mt-3 space-y-1.5">
          <div className="flex flex-wrap gap-1.5">
            {data.months.map((m) => (
              <span
                key={`${m.month}-${m.periodLabel}`}
                className="rounded-full bg-muted px-2.5 py-0.5 text-[11px] font-semibold text-muted-foreground"
              >
                {m.periodLabel}
                {m.imported ? " · imported" : ""}
              </span>
            ))}
          </div>
          {data.passwordProtected ? (
            <p className="text-xs text-muted-foreground">
              Each PDF is protected with their payslip password, as their single payslip downloads are.
            </p>
          ) : null}
        </div>
      ) : null}
    </div>
  );
}
