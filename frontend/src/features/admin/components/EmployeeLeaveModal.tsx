import { useEffect, useMemo, useRef, useState } from "react";
import { Download, FileText, LoaderCircle, Sparkles, UserPlus, X } from "lucide-react";
import {
  exportEmployeeLeaveSummary,
  exportEmployeeLeaveSummaryPdf,
  getEmployeeLeaveBalances,
  getLeaveSummaryReport,
  resetLeaveEntitlement,
  seedLeaveEntitlements,
  setLeaveEntitlement,
  type EmployeeLeaveBalances,
  type LeaveAccrualMethod,
  type LeaveApplication,
  type LeaveBalance,
  type LeaveType,
} from "@/features/leave/api";
import { personName } from "@/features/employee-portal/lib/employee-formatters";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";
import { ApplyOnBehalfModal } from "./ApplyOnBehalfModal";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { Skeleton } from "@/shared/components/Skeleton";
import { currentLeaveYear } from "@/features/leave/lib/leave-days-changes";
import { isEarnedType } from "@/features/leave/lib/earned-leave";
import { EmployeeEarnedDays } from "./EmployeeEarnedDays";

const CARD = "rounded-[22px] border border-border/70 bg-card/70 p-5";
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

function message(err: unknown, fallback: string) {
  return err instanceof Error ? err.message : fallback;
}

export function EmployeeLeaveModal({
  employee,
  types,
  year: pageYear,
  onClose,
  onBalancesUpdated,
}: {
  employee: EmployeeLeaveBalances;
  types: LeaveType[];
  year: number;
  onClose: () => void;
  onBalancesUpdated: (employeeId: string, balances: LeaveBalance[]) => void;
}) {
  // Year tabs: the year the Balances page is on, this year and next — so an
  // admin can set someone's whole set of days for next year ahead of time.
  const thisYear = currentLeaveYear();
  const yearTabs = [...new Set([pageYear, thisYear, thisYear + 1])].sort((a, b) => a - b);
  const [year, setYear] = useState(pageYear);
  const [balances, setBalances] = useState<LeaveBalance[]>(employee.balances);
  const [loadingYear, setLoadingYear] = useState(false);
  // leaveTypeId -> what the admin has typed for this year (the whole set is saved at once).
  const [drafts, setDrafts] = useState<Record<string, Draft>>({});
  // Rows the admin has typed into and not saved: a reload (another row's
  // Reset, a seed, leave applied on their behalf) must not wipe them.
  const dirty = useRef(new Set<string>());
  const [savingSet, setSavingSet] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [busyTypeId, setBusyTypeId] = useState<string | null>(null);
  const [seeding, setSeeding] = useState(false);
  const [applyOnBehalfOpen, setApplyOnBehalfOpen] = useState(false);
  const [exporting, setExporting] = useState(false);
  const employeeLabel = personName(employee.name, employee.email);

  // Keyed on both employee and year, so reopening the same person's report —
  // which an admin does repeatedly while comparing people — is instant.
  const reportQuery = useCachedQuery(
    `/leave/summary-report?employeeId=${employee.userId}&year=${year}`,
    () => getLeaveSummaryReport(employee.userId, year),
  );
  const loadingReport = reportQuery.loading;
  // Derived: nothing mutates it, so it needn't be a copy that an effect fills
  // in a frame after the screen has already been drawn from the default.
  const report = reportQuery.data ?? null;

  useEffect(() => {
    if (reportQuery.error) setError(reportQuery.error);
  }, [reportQuery.error]);

  function balanceFor(typeId: string) {
    return balances.find((b) => b.leaveTypeId === typeId);
  }

  async function refreshBalances(forYear = year) {
    const result = await getEmployeeLeaveBalances(employee.userId, forYear);
    setBalances(result.data);
    // The Balances grid behind this shows the page's year only.
    if (forYear === pageYear) onBalancesUpdated(employee.userId, result.data);
  }

  async function switchYear(next: number) {
    if (next === year) return;
    dirty.current.clear();   // another year's set: nothing typed carries over
    setYear(next);
    setError(null);
    setLoadingYear(true);
    try {
      await refreshBalances(next);
    } catch (e) {
      setError(message(e, `Could not load ${next}.`));
    } finally {
      setLoadingYear(false);
    }
  }

  // The drafts follow what is stored whenever the balances reload — except
  // rows with unsaved typing.
  useEffect(() => {
    setDrafts((current) =>
      Object.fromEntries(
        balances.map((b) => [
          b.leaveTypeId,
          dirty.current.has(b.leaveTypeId) && current[b.leaveTypeId]
            ? current[b.leaveTypeId]
            : { days: String(b.entitlementDays), method: (b.accrualMethod as LeaveAccrualMethod) ?? "LUMP_SUM" },
        ]),
      ),
    );
  }, [balances]);

  const isAnnualType = (t: LeaveType) => t.code.toUpperCase() === "ANNUAL";

  // The year's whole set in one go: every leave type whose days (or, for
  // annual leave, accrual) the admin changed. Unchanged ones aren't written,
  // so a year not opened yet keeps following the policy for them.
  async function handleSaveSet() {
    const changed = entitlementTypes.filter((t) => {
      const d = drafts[t.id];
      const b = balanceFor(t.id);
      if (!d) return false;
      if (!b) return d.days.trim() !== "";
      return Number(d.days) !== b.entitlementDays || (isAnnualType(t) && d.method !== b.accrualMethod);
    });
    if (changed.length === 0) return;
    setSavingSet(true);
    setError(null);
    try {
      for (const t of changed) {
        const d = drafts[t.id];
        await setLeaveEntitlement(
          employee.userId,
          t.id,
          { entitledDays: Number(d.days) || 0, accrualMethod: isAnnualType(t) ? d.method : null },
          year,
        );
        dirty.current.delete(t.id);
      }
      await refreshBalances();
    } catch (e) {
      setError(message(e, `Could not save the ${year} entitlements.`));
      await refreshBalances().catch(() => undefined);
    } finally {
      setSavingSet(false);
    }
  }

  async function handleReset(typeId: string) {
    setBusyTypeId(typeId);
    setError(null);
    try {
      await resetLeaveEntitlement(employee.userId, typeId, year);
      await refreshBalances();
    } catch (e) {
      setError(message(e, "Could not reset this entitlement."));
    } finally {
      setBusyTypeId(null);
    }
  }

  async function handleSeed() {
    setSeeding(true);
    setError(null);
    try {
      await seedLeaveEntitlements(employee.userId, year);
      await refreshBalances();
    } catch (e) {
      setError(message(e, "Could not seed entitlements."));
    } finally {
      setSeeding(false);
    }
  }

  async function handleExport(kind: "pdf" | "csv" | "xlsx") {
    setExporting(true);
    try {
      if (kind === "pdf") await exportEmployeeLeaveSummaryPdf(employee.userId, year);
      else await exportEmployeeLeaveSummary(employee.userId, kind, year);
    } catch (e) {
      setError(message(e, "Could not export this report."));
    } finally {
      setExporting(false);
    }
  }

  const activeTypes = useMemo(() => types.filter((t) => !t.isArchived), [types]);
  // The server lists only the types that are for this employee (maternity for
  // women, paternity for men) — plus any they already have leave of, marked
  // not eligible. Follow it, so the admin isn't shown maternity for a man.
  const shownTypes = useMemo(
    () =>
      balances.length === 0
        ? activeTypes
        : activeTypes.filter((t) => balances.some((b) => b.leaveTypeId === t.id)),
    [activeTypes, balances],
  );
  const onBehalfTypes = useMemo(
    () => shownTypes.filter((t) => balances.find((b) => b.leaveTypeId === t.id)?.eligible !== false),
    [shownTypes, balances],
  );
  // Yearly entitlements only: earned types (replacement leave) have no
  // yearly figure — their days are added below, one grant at a time.
  const entitlementTypes = useMemo(() => shownTypes.filter((t) => !isEarnedType(t)), [shownTypes]);
  const earnedTypes = useMemo(() => shownTypes.filter(isEarnedType), [shownTypes]);
  const anyUnopened =
    balances.some((b) => !b.isOpened) || balances.filter((b) => b.daysSource !== "EARNED").length < entitlementTypes.length;

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-background/80 p-4 backdrop-blur-sm">
      <div className="nice-scrollbar max-h-[90vh] w-full max-w-[760px] overflow-y-auto rounded-[28px] border border-white/40 bg-card/95 p-6 shadow-[0_18px_48px_rgba(76,26,134,0.14)] backdrop-blur-xl sm:p-8">
        <div className="flex items-start justify-between gap-4">
          <div className="min-w-0">
            <p className="text-xs font-semibold uppercase tracking-[0.18em] text-muted-foreground">
              {employee.role} · {year}
            </p>
            <h2 className="mt-1 truncate text-2xl font-black text-foreground">{employeeLabel}</h2>
            <p className="text-sm text-muted-foreground">{employee.email}</p>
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

        {error ? (
          <p className="mt-4 rounded-2xl border border-destructive/20 bg-destructive/5 px-4 py-3 text-sm text-destructive">
            {error}
          </p>
        ) : null}

        <div className="mt-5 flex flex-wrap gap-2">
          <button
            type="button"
            onClick={() => setApplyOnBehalfOpen(true)}
            className="inline-flex items-center gap-2 rounded-full bg-primary px-4 py-2 text-xs font-bold text-primary-foreground shadow-sm transition hover:opacity-90"
          >
            <UserPlus className="h-3.5 w-3.5" />
            Apply on behalf
          </button>
          <button
            type="button"
            disabled={exporting}
            onClick={() => handleExport("pdf")}
            className="inline-flex items-center gap-2 rounded-full border border-border/60 bg-card px-4 py-2 text-xs font-bold text-muted-foreground transition hover:text-foreground disabled:opacity-50"
          >
            <FileText className="h-3.5 w-3.5" />
            PDF
          </button>
          <button
            type="button"
            disabled={exporting}
            onClick={() => handleExport("csv")}
            className="inline-flex items-center gap-2 rounded-full border border-border/60 bg-card px-4 py-2 text-xs font-bold text-muted-foreground transition hover:text-foreground disabled:opacity-50"
          >
            <Download className="h-3.5 w-3.5" />
            CSV
          </button>
          <button
            type="button"
            disabled={exporting}
            onClick={() => handleExport("xlsx")}
            className="inline-flex items-center gap-2 rounded-full border border-border/60 bg-card px-4 py-2 text-xs font-bold text-muted-foreground transition hover:text-foreground disabled:opacity-50"
          >
            <Download className="h-3.5 w-3.5" />
            XLSX
          </button>
        </div>

        <section className={`mt-4 ${CARD}`}>
          <div role="tablist" className="mb-3 flex flex-wrap gap-2">
            {yearTabs.map((y) => (
              <button
                key={y}
                type="button"
                role="tab"
                aria-selected={y === year}
                disabled={loadingYear || savingSet}
                onClick={() => switchYear(y)}
                className={`rounded-full px-3 py-1.5 text-xs font-semibold transition disabled:opacity-50 ${
                  y === year
                    ? "bg-primary text-primary-foreground"
                    : "border border-border/60 bg-card text-muted-foreground hover:text-foreground"
                }`}
              >
                {y}
                {y === thisYear + 1 ? <span className="ml-1 opacity-75">· next year</span> : null}
              </button>
            ))}
          </div>
          <div className="flex flex-wrap items-center justify-between gap-3">
            <p className="text-xs font-semibold uppercase tracking-[0.18em] text-muted-foreground">
              Entitlements — {year}
            </p>
            {anyUnopened ? (
              <button
                type="button"
                disabled={seeding}
                onClick={handleSeed}
                className="inline-flex items-center gap-1.5 rounded-full bg-secondary px-3 py-1.5 text-xs font-bold text-secondary-foreground transition hover:opacity-90 disabled:opacity-50"
              >
                {seeding ? <LoaderCircle className="h-3 w-3 animate-spin" /> : <Sparkles className="h-3 w-3" />}
                Seed defaults for {year}
              </button>
            ) : null}
          </div>

          {year > thisYear ? (
            <p className="mt-2 text-xs text-muted-foreground">
              Setting {year} now opens just the leave types you change; the rest are opened from the policy at the
              January rollover, which also adds any days carried forward from {year - 1}.
            </p>
          ) : null}

          <div className="mt-3 space-y-3">
            {loadingYear ? (
              <Skeleton className="h-16 w-full" />
            ) : (
              entitlementTypes.map((type) => (
                <EntitlementRow
                  key={type.id}
                  type={type}
                  balance={balanceFor(type.id)}
                  draft={drafts[type.id] ?? { days: String(type.defaultDays), method: "LUMP_SUM" }}
                  busy={busyTypeId === type.id || savingSet}
                  onChange={(d) => {
                    dirty.current.add(type.id);
                    setDrafts((m) => ({ ...m, [type.id]: d }));
                  }}
                  onReset={() => {
                    dirty.current.delete(type.id);
                    handleReset(type.id);
                  }}
                />
              ))
            )}
          </div>

          <button
            type="button"
            disabled={savingSet || loadingYear}
            onClick={handleSaveSet}
            className="mt-4 inline-flex items-center gap-2 rounded-full bg-primary px-4 py-2 text-xs font-bold text-primary-foreground shadow-sm transition hover:opacity-90 disabled:opacity-50"
          >
            {savingSet ? <LoaderCircle className="h-3.5 w-3.5 animate-spin" /> : null}
            Save {year} entitlements
          </button>
        </section>

        {earnedTypes.length > 0 ? (
          <EmployeeEarnedDays
            employeeId={employee.userId}
            types={earnedTypes}
            balances={balances}
            className={`mt-4 ${CARD}`}
            onChanged={() => refreshBalances().catch(() => undefined)}
          />
        ) : null}

        <section className={`mt-4 ${CARD}`}>
          <p className="text-xs font-semibold uppercase tracking-[0.18em] text-muted-foreground">
            Report — {year}
          </p>
          {loadingReport ? (
            <div className="mt-3 space-y-2">
              <Skeleton className="h-3 w-48" />
              <Skeleton className="h-3 w-40" />
              <Skeleton className="h-3 w-52" />
            </div>
          ) : !report ? (
            <p className="mt-3 text-sm text-muted-foreground">No report available.</p>
          ) : (
            <>
              <div className="mt-3 overflow-x-auto">
                <table className="w-full min-w-[760px] text-xs">
                  <thead>
                    <tr className="border-b border-border/60 text-left text-muted-foreground">
                      <th className="py-2 pr-3 font-bold uppercase tracking-[0.1em]">Type</th>
                      {MONTHS.map((m) => (
                        <th key={m} className="px-2 py-2 text-right font-bold">
                          {m}
                        </th>
                      ))}
                      <th className="px-2 py-2 text-right font-bold">Total</th>
                      <th className="py-2 pl-2 text-right font-bold">Balance</th>
                    </tr>
                  </thead>
                  <tbody>
                    {report.monthlyRows.map((row) => (
                      <tr key={row.leaveTypeName} className="border-b border-border/40">
                        <td className="py-2 pr-3 font-semibold text-foreground">{row.leaveTypeName}</td>
                        {row.monthly.map((value, idx) => (
                          <td key={idx} className="px-2 py-2 text-right tabular-nums text-muted-foreground">
                            {value ?? "—"}
                          </td>
                        ))}
                        <td className="px-2 py-2 text-right font-semibold tabular-nums text-foreground">
                          {row.total}
                        </td>
                        <td className="py-2 pl-2 text-right font-semibold tabular-nums text-foreground">
                          {row.balance}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>

              <div className="mt-4">
                <p className="text-xs font-semibold uppercase tracking-[0.18em] text-muted-foreground">
                  Detail
                </p>
                {report.detailRows.length === 0 ? (
                  <p className="mt-2 text-sm text-muted-foreground">No leave taken this year.</p>
                ) : (
                  <ul className="mt-2 space-y-1.5">
                    {report.detailRows.map((row, idx) => (
                      <li
                        key={idx}
                        className="flex flex-wrap items-center justify-between gap-2 rounded-xl bg-surface-low/70 px-3 py-2 text-xs"
                      >
                        <span className="font-semibold text-foreground">{row.leaveTypeName}</span>
                        <span className="text-muted-foreground">
                          {new Date(row.from).toLocaleDateString("en-GB", { day: "2-digit", month: "short" })}
                          {" – "}
                          {new Date(row.to).toLocaleDateString("en-GB", { day: "2-digit", month: "short" })}
                          {" · "}
                          {row.days}d{row.reason ? ` · ${row.reason}` : ""}
                        </span>
                      </li>
                    ))}
                  </ul>
                )}
              </div>
            </>
          )}
        </section>
      </div>

      {applyOnBehalfOpen ? (
        <ApplyOnBehalfModal
          employeeId={employee.userId}
          employeeLabel={employeeLabel}
          types={onBehalfTypes}
          onClose={() => setApplyOnBehalfOpen(false)}
          onCreated={(_app: LeaveApplication) => {
            refreshBalances();
          }}
        />
      ) : null}
    </div>
  );
}

type Draft = { days: string; method: LeaveAccrualMethod };

function EntitlementRow({
  type,
  balance,
  draft,
  busy,
  onChange,
  onReset,
}: {
  type: LeaveType;
  balance: LeaveBalance | undefined;
  draft: Draft;
  busy: boolean;
  onChange: (draft: Draft) => void;
  onReset: () => void;
}) {
  const isAnnual = type.code.toUpperCase() === "ANNUAL";
  const days = draft.days;
  const method = draft.method;

  return (
    <div className="flex flex-col gap-3 rounded-2xl bg-surface-low p-4 sm:flex-row sm:items-center sm:justify-between">
      <div className="min-w-0">
        <p className="text-sm font-bold text-foreground">{type.name}</p>
        <p className="text-xs text-muted-foreground">
          {balance ? (
            <>
              {balance.remainingDays} remaining · {balance.takenDays} taken
              {balance.pendingDays > 0 ? ` · ${balance.pendingDays} pending` : ""}
              {!balance.isOpened ? " · projected, not opened yet" : ""}
            </>
          ) : (
            "Not opened for this year"
          )}
        </p>
        {balance?.raisedToStatutoryMinimum ? (
          <p className="text-xs text-muted-foreground">
            Raised to the Employment Act minimum of {balance.statutoryMinimumDays} days for their years of service.
          </p>
        ) : balance?.statutoryMinimumDays != null && balance.entitlementDays < balance.statutoryMinimumDays ? (
          <p className="text-xs text-destructive">
            Below the Employment Act minimum of {balance.statutoryMinimumDays} days. Reset to apply it.
          </p>
        ) : null}
      </div>

      <div className="flex flex-wrap items-center gap-2">
        <input
          type="number"
          min="0"
          step="0.5"
          aria-label={`${type.name} days`}
          value={days}
          onChange={(e) => onChange({ ...draft, days: e.target.value })}
          className="h-10 w-24 rounded-xl border border-border bg-card px-3 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary"
        />
        {isAnnual ? (
          <Select value={method} onValueChange={(v) => onChange({ ...draft, method: v as LeaveAccrualMethod })}>
            <SelectTrigger className="h-10 w-[140px]">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="LUMP_SUM">Lump sum</SelectItem>
              <SelectItem value="PRO_RATED">Pro-rated</SelectItem>
            </SelectContent>
          </Select>
        ) : null}
        <button
          type="button"
          disabled={busy}
          onClick={onReset}
          className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground transition hover:text-foreground disabled:opacity-50"
        >
          Reset
        </button>
      </div>
    </div>
  );
}
