import { useCallback, useEffect, useState } from "react";
import { AlertTriangle, ChevronDown, ChevronRight, LoaderCircle, Plus } from "lucide-react";
import {
  cancelEmployeeLoan,
  deleteEmployeeLoan,
  getEmployeeLoans,
  getPayrollEmployees,
  reactivateEmployeeLoan,
  removeLoanRepayment,
  type EmployeeLoan,
  type LoanRepayment,
  type LoanType,
} from "../api";
import {
  loanStatusLabels,
  loanStatusTone,
  loanTypeLabels,
  loanTypeNoun,
  rm,
} from "../lib/payroll-format";
import {
  BADGE,
  BUTTON,
  BUTTON_DANGER_SM,
  BUTTON_GHOST_SM,
  CARD,
  ERROR_PANEL,
  FOCUS_RING,
  HINT,
  NOTE_PANEL,
  TD,
  TD_NUM,
  TH,
  TH_NUM,
} from "../lib/ui";
import { LoanChangeForm, type LoanChangeKind } from "./LoanChangeForm";
import { LoanForm } from "./LoanForm";
import { LoanRepaymentForm } from "./LoanRepaymentForm";
import { useConfirm } from "@/shared/components/ConfirmDialog";
import { usePayrollSupportView } from "@/features/payroll-vault/lib/support-view";
import { TableSkeleton } from "./TableSkeleton";
import { Skeleton } from "@/shared/components/Skeleton";
import { useCachedQuery } from "@/shared/lib/use-cached-query";

// Staff loans and salary advances, and how far through each one is.
//
// Progress is not stored: an installment is paid when its period has an
// APPROVED run. That is the only durable evidence the money was actually
// deducted, and it means reverting a month un-pays its installment with no
// separate bookkeeping to get wrong.
export function PayrollLoansTab() {
  const [expanded, setExpanded] = useState<string | null>(null);
  const [editing, setEditing] = useState<EmployeeLoan | null>(null);
  const [changing, setChanging] = useState<{ loan: EmployeeLoan; kind: LoanChangeKind } | null>(
    null,
  );
  const [adding, setAdding] = useState(false);
  const [repaying, setRepaying] = useState<EmployeeLoan | null>(null);
  const [filter, setFilter] = useState<LoanType | "ALL">("ALL");
  const [confirm, confirmDialog] = useConfirm();
  // Support viewing a Payroll Vault company: the loans, amounts hidden, and
  // no way to record or change one (lib/support-view.ts).
  const supportView = usePayrollSupportView();
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  // Cached. These were read fresh on every mount with `loading` starting true,
  // so the tab emptied itself to a skeleton on every visit and filled back in a
  // round trip later — the same rows, redrawn, which reads as a blink.
  const loansQuery = useCachedQuery("/payroll/loans", () => getEmployeeLoans());
  const employeesQuery = useCachedQuery("/payroll/employees", () => getPayrollEmployees());

  const loans = loansQuery.data ?? [];
  const employees = employeesQuery.data ?? [];
  const loading = loansQuery.loading || employeesQuery.loading;

  // Writes invalidate /payroll*, so both reads come back on their own; this is
  // what the action handlers await.
  const load = useCallback(
    () => Promise.all([loansQuery.refresh(), employeesQuery.refresh()]),
    [loansQuery.refresh, employeesQuery.refresh],
  );

  useEffect(() => {
    const first = loansQuery.error ?? employeesQuery.error;
    if (first) setError(first);
  }, [loansQuery.error, employeesQuery.error]);

  async function act(key: string, action: () => Promise<unknown>) {
    setBusy(key);
    setError(null);
    try {
      await action();
      await load();
    } catch (err) {
      setError(err instanceof Error ? err.message : "That action did not go through.");
    } finally {
      setBusy(null);
    }
  }

  if (changing) {
    return (
      <LoanChangeForm
        loan={changing.loan}
        kind={changing.kind}
        onSaved={() => {
          setChanging(null);
          void load();
        }}
        onCancel={() => setChanging(null)}
      />
    );
  }

  if (repaying) {
    return (
      <LoanRepaymentForm
        loan={repaying}
        onSaved={() => {
          setRepaying(null);
          void load();
        }}
        onCancel={() => setRepaying(null)}
      />
    );
  }

  if (adding || editing) {
    return (
      <LoanForm
        employees={employees}
        existing={editing}
        loans={loans}
        onSaved={() => {
          setAdding(false);
          setEditing(null);
          void load();
        }}
        onCancel={() => {
          setAdding(false);
          setEditing(null);
        }}
      />
    );
  }

  const outstanding = (type: LoanType) =>
    loans
      // Paused is still owed — it is only waiting to restart.
      .filter((loan) => loan.type === type && (loan.status === "ACTIVE" || loan.status === "PAUSED"))
      .reduce((total, loan) => total + loan.remainingAmount, 0);
  const shown = filter === "ALL" ? loans : loans.filter((loan) => loan.type === filter);

  async function removeRepayment(loan: EmployeeLoan, repayment: LoanRepayment) {
    const ok = await confirm({
      title: "Remove this repayment?",
      message: `RM ${rm(repayment.amount)} repaid on ${shortDate(repayment.paidOn)} goes back on the end of ${loan.employeeName}'s plan, and payroll will deduct it again.`,
      confirmLabel: "Remove",
      destructive: true,
    });
    if (ok) await act(`repayment-${repayment.id}`, () => removeLoanRepayment(loan.id, repayment.id));
  }

  return (
    <div className="space-y-6">
      {error ? <section className={ERROR_PANEL}>Error: {error}</section> : null}

      <section className={CARD}>
        <div className="flex flex-wrap items-center justify-between gap-4">
          <div>
            <h2 className="text-base font-semibold text-foreground">Loans and advances</h2>
            {loading ? (
              <Skeleton className="mt-1.5 h-3 w-56" />
            ) : (
              <p className={HINT}>
                {loans.length} on record · Outstanding: loans RM {rm(outstanding("LOAN"))}, advances RM{" "}
                {rm(outstanding("ADVANCE"))}
              </p>
            )}
          </div>

          {supportView ? null : (
            <button type="button" className={BUTTON} onClick={() => setAdding(true)}>
              <Plus className="size-4" aria-hidden />
              Record a loan or advance
            </button>
          )}
        </div>

        {loans.length > 0 ? (
          <div role="group" aria-label="Show" className="mt-4 flex flex-wrap gap-2">
            {(
              [
                { id: "ALL", label: "All" },
                { id: "LOAN", label: "Loans" },
                { id: "ADVANCE", label: "Advances" },
              ] as const
            ).map((option) => (
              <button
                key={option.id}
                type="button"
                aria-pressed={filter === option.id}
                onClick={() => setFilter(option.id)}
                className={[
                  "rounded-full border px-4 py-1.5 text-xs font-semibold transition",
                  FOCUS_RING,
                  filter === option.id
                    ? "border-primary bg-primary/10 text-primary"
                    : "border-border/60 bg-card text-muted-foreground hover:text-foreground",
                ].join(" ")}
              >
                {option.label}
              </button>
            ))}
          </div>
        ) : null}
      </section>

      {loading ? (
        <section className={`${CARD}`}>
          <TableSkeleton columns={7} label="Loading loans" />
        </section>
      ) : loans.length === 0 ? (
        <section className={NOTE_PANEL}>
          No loans or advances on record. Recording one deducts it from the employee's pay automatically,
          from the month you choose onwards.
        </section>
      ) : shown.length === 0 ? (
        <section className={NOTE_PANEL}>
          No {filter === "ADVANCE" ? "advances" : "loans"} on record.
        </section>
      ) : (
        <section className={`${CARD} overflow-x-auto p-0 sm:p-0`}>
          {/* Six columns rather than eight — lent + per month, and period +
              progress, each read as one fact — so the table fits a normal
              screen without scrolling sideways to reach its buttons. On a
              narrow one the actions column stays pinned right, so Edit and
              Cancel never sit off-screen behind a scrollbar. */}
          <table className="w-full min-w-[760px] border-collapse">
            <thead>
              <tr className="border-b border-border/70">
                <th className={TH}>Employee</th>
                <th className={TH_NUM}>Amount</th>
                <th className={TH}>Repayment</th>
                <th className={TH_NUM}>Outstanding</th>
                <th className={TH}>Status</th>
                <th className={`${TH} ${PINNED}`} aria-label="Actions" />
              </tr>
            </thead>
            <tbody>
              {shown.map((loan) => (
                <Row
                  key={loan.id}
                  loan={loan}
                  expanded={expanded === loan.id}
                  busy={busy}
                  onToggle={() => setExpanded(expanded === loan.id ? null : loan.id)}
                  onEdit={() => setEditing(loan)}
                  onRepay={() => setRepaying(loan)}
                  onRemoveRepayment={(repayment) => void removeRepayment(loan, repayment)}
                  onChange={(kind) => setChanging({ loan, kind })}
                  onCancel={() => void act(`cancel-${loan.id}`, () => cancelEmployeeLoan(loan.id))}
                  onReactivate={() =>
                    void act(`reactivate-${loan.id}`, () => reactivateEmployeeLoan(loan.id))
                  }
                  onDelete={() => void act(`delete-${loan.id}`, () => deleteEmployeeLoan(loan.id))}
                  readOnly={supportView}
                />
              ))}
            </tbody>
          </table>
        </section>
      )}
      {confirmDialog}
    </div>
  );
}

// Pinned to the right edge so the row's buttons are always in reach, even
// when a narrow screen scrolls the table sideways. Opaque, or the figures
// scrolling underneath would show through.
const PINNED = "sticky right-0 bg-card";

// "10 Feb 2026" from "2026-02-10". Built from its parts: parsing the string
// reads it as UTC midnight, which is the day before west of Greenwich.
function shortDate(value: string): string {
  const [year, month, day] = value.split("-").map(Number);
  return new Date(year, month - 1, day).toLocaleDateString("en-MY", {
    day: "numeric",
    month: "short",
    year: "numeric",
  });
}

// "Sep 2026" — the full month names made the period the widest thing in the
// row.
function shortPeriod(year: number, month: number): string {
  return new Date(year, month - 1, 1).toLocaleDateString("en-MY", {
    month: "short",
    year: "numeric",
  });
}

function Row({
  loan,
  expanded,
  busy,
  onToggle,
  onEdit,
  onRepay,
  onRemoveRepayment,
  onChange,
  onCancel,
  onReactivate,
  onDelete,
  readOnly = false,
}: {
  loan: EmployeeLoan;
  expanded: boolean;
  busy: string | null;
  onToggle: () => void;
  onEdit: () => void;
  onRepay: () => void;
  onRemoveRepayment: (repayment: LoanRepayment) => void;
  onChange: (kind: LoanChangeKind) => void;
  onCancel: () => void;
  onReactivate: () => void;
  onDelete: () => void;
  readOnly?: boolean;
}) {
  const spinner = (key: string) =>
    busy === key ? <LoaderCircle className="size-3.5 animate-spin" aria-hidden /> : null;

  // Started = some month is submitted or awaiting approval. From then on the
  // whole loan cannot be re-termed, only what is still owed re-planned.
  const started =
    loan.firstEditableYear * 12 + loan.firstEditableMonth >
    loan.startYear * 12 + loan.startMonth;

  // The server never sets COMPLETED; a record with nothing left to collect is
  // repaid whichever way the money came in.
  const repaid = loan.fullyRepaid && loan.status !== "CANCELLED";
  const status = repaid ? "COMPLETED" : loan.status;
  const canRepay = !readOnly && !repaid && loan.status !== "CANCELLED";

  return (
    <>
      <tr className="border-b border-border/40 last:border-0">
        <td className={TD}>
          <button
            type="button"
            className={`flex items-center gap-1.5 rounded-md font-medium text-foreground transition ${FOCUS_RING}`}
            onClick={onToggle}
            aria-expanded={expanded}
          >
            {expanded ? (
              <ChevronDown className="size-4 text-muted-foreground" aria-hidden />
            ) : (
              <ChevronRight className="size-4 text-muted-foreground" aria-hidden />
            )}
            {loan.employeeName || (
              // Blank only when the person is no longer in this org's
              // directory. A blank cell made the note underneath read as
              // the name.
              <span className="italic text-muted-foreground">Employee no longer on file</span>
            )}
          </button>
          <div className="ml-5 text-xs text-muted-foreground">
            {loanTypeLabels[loan.type]}
            {loan.paidOutOn ? ` · paid out ${shortDate(loan.paidOutOn)}` : ""}
          </div>
          {loan.notes ? (
            <div className="ml-5 text-xs text-muted-foreground">{loan.notes}</div>
          ) : null}
        </td>

        <td className={TD_NUM}>
          <div>{rm(loan.principalAmount)}</div>
          <div className="text-xs text-muted-foreground">
            {rm(loan.installmentAmount)} / month
          </div>
        </td>

        <td className={TD}>
          {loan.installmentCount === 0 ? (
            <span className="text-xs text-muted-foreground">Not through payroll</span>
          ) : (
            <>
              <div className="flex items-center gap-2">
                <div className="h-1.5 w-20 shrink-0 overflow-hidden rounded-full bg-muted">
                  <div
                    className="h-full rounded-full bg-primary"
                    style={{
                      width: `${Math.round(
                        (loan.paidInstallments / Math.max(1, loan.installmentCount)) * 100,
                      )}%`,
                    }}
                  />
                </div>
                <span className="text-xs tabular-nums text-muted-foreground">
                  {loan.paidInstallments} of {loan.installmentCount}
                </span>
              </div>
              <div className="mt-1 whitespace-nowrap text-xs text-muted-foreground">
                {shortPeriod(loan.startYear, loan.startMonth)} –{" "}
                {shortPeriod(loan.endYear, loan.endMonth)}
              </div>
            </>
          )}
        </td>

        {/* A cancelled loan still has an arithmetic remainder, but nothing
            more will ever be deducted for it — shown muted so the column
            does not read as active debt next to a header that (correctly)
            counts it as nothing outstanding. */}
        <td className={TD_NUM}>
          {loan.status === "CANCELLED" ? (
            <span
              className="text-muted-foreground"
              title="Cancelled — no further deductions will be taken"
            >
              <span className="block">{rm(loan.remainingAmount)}</span>
              <span className="block text-xs">not collected</span>
            </span>
          ) : (
            <>
              <span className="block font-semibold">{rm(loan.remainingAmount)}</span>
              {loan.repaidOutsideAmount > 0 ? (
                <span className="block text-xs text-muted-foreground">
                  {rm(loan.repaidOutsideAmount)} repaid outside payroll
                </span>
              ) : null}
            </>
          )}
        </td>

        <td className={TD}>
          <span className={`${BADGE} ${loanStatusTone[status]}`}>
            {loanStatusLabels[status]}
          </span>
          {loan.status === "PAUSED" && !repaid && loan.pausedFromYear && loan.pausedFromMonth ? (
            <div className="mt-1 text-xs text-muted-foreground">
              from {shortPeriod(loan.pausedFromYear, loan.pausedFromMonth)}
            </div>
          ) : null}
        </td>

        <td className={`${TD} ${PINNED} text-right`}>
          <div className={`flex justify-end gap-2 ${readOnly ? "hidden" : ""}`}>
            {loan.status === "ACTIVE" && !repaid ? (
              <>
                {started ? (
                  <button
                    type="button"
                    className={BUTTON_GHOST_SM}
                    onClick={() => onChange("replan")}
                  >
                    Re-plan
                  </button>
                ) : (
                  <button type="button" className={BUTTON_GHOST_SM} onClick={onEdit}>
                    Edit
                  </button>
                )}
                <button type="button" className={BUTTON_GHOST_SM} onClick={() => onChange("pause")}>
                  Pause
                </button>
                <button
                  type="button"
                  className={BUTTON_DANGER_SM}
                  disabled={busy !== null}
                  onClick={onCancel}
                >
                  {spinner(`cancel-${loan.id}`)}
                  Cancel
                </button>
              </>
            ) : null}

            {loan.status === "PAUSED" && !repaid ? (
              <>
                <button type="button" className={BUTTON_GHOST_SM} onClick={() => onChange("resume")}>
                  Resume
                </button>
                <button
                  type="button"
                  className={BUTTON_DANGER_SM}
                  disabled={busy !== null}
                  onClick={onCancel}
                >
                  {spinner(`cancel-${loan.id}`)}
                  Cancel
                </button>
              </>
            ) : null}

            {loan.status === "CANCELLED" ? (
              <>
                <button
                  type="button"
                  className={BUTTON_GHOST_SM}
                  disabled={busy !== null}
                  onClick={onReactivate}
                >
                  {spinner(`reactivate-${loan.id}`)}
                  Reactivate
                </button>
                {/* Only a loan that never deducted anything can be deleted —
                    otherwise the payslips that took money would have nothing
                    explaining them. The server enforces it; this just avoids
                    offering a button that would be refused. */}
                {loan.paidAmount === 0 && loan.outsideRepayments.length === 0 ? (
                  <button
                    type="button"
                    className={BUTTON_DANGER_SM}
                    disabled={busy !== null}
                    onClick={onDelete}
                  >
                    {spinner(`delete-${loan.id}`)}
                    Delete
                  </button>
                ) : null}
              </>
            ) : null}
          </div>
        </td>
      </tr>

      {/* Advisory, so always visible rather than hidden in the schedule — an
          admin should see it before the next payroll, not after. */}
      {loan.warnings.length > 0 ? (
        <tr className="border-b border-border/40 last:border-0">
          <td colSpan={6} className="px-3 pb-3 pt-0">
            <ul className="space-y-1">
              {loan.warnings.map((warning) => (
                <li
                  key={warning}
                  className="flex items-start gap-2 text-xs text-amber-700 dark:text-amber-400"
                >
                  <AlertTriangle className="mt-0.5 size-3.5 shrink-0" aria-hidden />
                  {warning}
                </li>
              ))}
            </ul>
          </td>
        </tr>
      ) : null}

      {expanded ? (
        <tr className="border-b border-border/40 bg-muted/30 last:border-0">
          <td colSpan={6} className="px-3 py-4">
            <p className="mb-2 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
              Repayment schedule
            </p>
            {loan.schedule.length === 0 ? (
              <p className="text-sm text-muted-foreground">Nothing for payroll to deduct.</p>
            ) : null}
            <ul className="grid gap-1.5 sm:grid-cols-3 lg:grid-cols-4">
              {loan.schedule.map((installment) => {
                // Support view blanks every amount to 0, which is not a skip.
                const skipped = installment.amount === 0 && !readOnly;
                return (
                <li
                  key={installment.index}
                  className="flex items-center justify-between gap-3 rounded-xl border border-border/60 bg-card px-3 py-1.5 text-sm"
                >
                  <span className={installment.paid ? "text-muted-foreground" : "text-foreground"}>
                    {installment.periodLabel}
                  </span>
                  <span className="flex items-center gap-2">
                    <span className="tabular-nums">{rm(installment.amount)}</span>
                    {installment.paid ? (
                      <span className="text-xs font-semibold text-emerald-600 dark:text-emerald-400">
                        {skipped ? "skipped" : "paid"}
                      </span>
                    ) : installment.paused ? (
                      <span className="text-xs font-semibold text-amber-700 dark:text-amber-400">
                        {loan.status === "CANCELLED" ? "not collected" : "paused"}
                      </span>
                    ) : skipped ? (
                      <span className="text-xs text-muted-foreground">skipped</span>
                    ) : installment.locked ? (
                      <span className="text-xs text-muted-foreground">awaiting approval</span>
                    ) : null}
                  </span>
                </li>
                );
              })}
            </ul>

            {canRepay || loan.outsideRepayments.length > 0 ? (
              <>
                <div className="mb-2 mt-4 flex flex-wrap items-center gap-3">
                  <p className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                    Repaid outside payroll
                  </p>
                  {canRepay ? (
                    <button type="button" className={BUTTON_GHOST_SM} onClick={onRepay}>
                      Add repayment
                    </button>
                  ) : null}
                </div>
                {loan.outsideRepayments.length === 0 ? (
                  <p className="text-sm text-muted-foreground">
                    None. Add cash or bank transfers here so they come off the balance.
                  </p>
                ) : null}
                <ul className="space-y-1.5">
                  {loan.outsideRepayments.map((repayment) => (
                    <li
                      key={repayment.id}
                      className="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-border/60 bg-card px-3 py-1.5 text-sm"
                    >
                      <span>
                        {shortDate(repayment.paidOn)}
                        {repayment.notes ? (
                          <span className="text-muted-foreground"> · {repayment.notes}</span>
                        ) : null}
                      </span>
                      <span className="flex items-center gap-3">
                        <span className="tabular-nums">{rm(repayment.amount)}</span>
                        {readOnly || loan.status === "CANCELLED" ? null : (
                          <button
                            type="button"
                            className={BUTTON_DANGER_SM}
                            disabled={busy !== null}
                            onClick={() => onRemoveRepayment(repayment)}
                            aria-label={`Remove the ${loanTypeNoun[loan.type]} repayment of RM ${rm(repayment.amount)}`}
                          >
                            {spinner(`repayment-${repayment.id}`)}
                            Remove
                          </button>
                        )}
                      </span>
                    </li>
                  ))}
                </ul>
              </>
            ) : null}
          </td>
        </tr>
      ) : null}
    </>
  );
}
