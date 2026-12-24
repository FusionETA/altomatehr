import { useState } from "react";
import { LoaderCircle } from "lucide-react";
import {
  createEmployeeLoan,
  updateEmployeeLoan,
  type EmployeeLoan,
  type LoanRepaymentMode,
  type LoanType,
  type PayrollEmployee,
  type SaveEmployeeLoan,
} from "../api";
import { MONTHS, loanTypeLabels, loanTypeNoun, rmWithUnit } from "../lib/payroll-format";
import { PayrollSelect } from "./PayrollSelect";
import { BUTTON, BUTTON_GHOST, CARD, HINT, INPUT, LABEL, WARN_PANEL } from "../lib/ui";

// Recording a loan or salary advance.
//
// The exact installments are NOT previewed here on purpose: the last one
// absorbs the rounding so the schedule sums to the principal exactly, and a
// client-side guess at that arithmetic would sometimes disagree with the
// server by a sen. The saved row shows the real schedule.
export function LoanForm({
  employees,
  existing,
  loans,
  onSaved,
  onCancel,
}: {
  employees: PayrollEmployee[];
  /** Everyone's, to show what the picked person already has. */
  loans: EmployeeLoan[];
  existing: EmployeeLoan | null;
  onSaved: () => void;
  onCancel: () => void;
}) {
  const now = new Date();

  const [employeeProfileId, setEmployeeProfileId] = useState(
    existing?.employeeProfileId ??
      employees.find((employee) => employee.hasPayrollProfile)?.employeeProfileId ??
      "",
  );
  const [type, setType] = useState<LoanType>(existing?.type ?? "LOAN");
  const [paidOutOn, setPaidOutOn] = useState(existing?.paidOutOn ?? "");
  const [principal, setPrincipal] = useState(String(existing?.principalAmount ?? ""));
  const [mode, setMode] = useState<LoanRepaymentMode>(existing?.mode ?? "FIXED");
  const [count, setCount] = useState(String(existing?.installmentCount ?? 12));
  const [amount, setAmount] = useState(String(existing?.installmentAmount ?? ""));
  const [year, setYear] = useState(existing?.startYear ?? now.getFullYear());
  const [month, setMonth] = useState(existing?.startMonth ?? now.getMonth() + 1);
  const [notes, setNotes] = useState(existing?.notes ?? "");

  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  // Editing a loan already deducting would restate months already filed, so
  // the server refuses it and the form says so rather than letting the admin
  // type into a field that cannot be saved.
  const locked = existing?.hasStarted ?? false;

  async function submit(event: React.FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);

    const body: SaveEmployeeLoan = {
      employeeProfileId,
      type,
      paidOutOn: paidOutOn || null,
      principalAmount: Number(principal),
      mode,
      // The server reads whichever one the mode names and works out the
      // other, so the unused field is sent as null rather than as a stale
      // number left over from switching modes.
      installmentCount: mode === "FIXED" ? Number(count) : null,
      installmentAmount: mode === "CUSTOM" ? Number(amount) : null,
      startYear: year,
      startMonth: month,
      notes: notes.trim() || null,
    };

    try {
      if (existing) {
        await updateEmployeeLoan(existing.id, body);
      } else {
        await createEmployeeLoan(body);
      }
      onSaved();
    } catch (err) {
      // Terms that cannot be repaid and edits to a started loan both come
      // back as a written reason.
      setError(err instanceof Error ? err.message : "Could not save this loan.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className={CARD}>
      <header className="mb-4">
        <h2 className="text-base font-semibold text-foreground">
          {existing ? `Edit ${loanTypeNoun[existing.type]}` : "Record a loan or advance"}
        </h2>
        <p className={HINT}>
          Deducted from each month's pay automatically, from the starting period onwards. An
          installment counts as paid once its month has been approved.
        </p>
      </header>

      {locked ? (
        <div className={`${WARN_PANEL} mb-4`}>
          Repayments have already been taken on this loan, so the amount paid out and the months
          already filed are fixed. Use Re-plan on the loans list to change what is still owed,
          or Pause to skip months.
        </div>
      ) : null}

      <form onSubmit={submit} className="space-y-4">
        <div className="grid gap-4 sm:grid-cols-2">
          <div>
            <label className={LABEL} htmlFor="loanEmployee">
              Employee
            </label>
            <PayrollSelect
              id="loanEmployee"
              value={employeeProfileId}
              disabled={existing !== null}
              onChange={(next) => next && setEmployeeProfileId(next)}
              // Someone with no saved profile is listed under a stand-in id
              // no payslip carries, so a loan against them would never deduct.
              options={employees.map((employee) => ({
                disabled: !employee.hasPayrollProfile && existing === null,
                value: employee.employeeProfileId,
                label: employee.employeeNumber
                  ? `${employee.name} (${employee.employeeNumber})`
                  : employee.name,
              }))}
            />
            {existing ? (
              <p className={HINT}>A loan cannot be moved to a different person.</p>
            ) : (
              <AlreadyOwed loans={loans.filter((l) => l.employeeProfileId === employeeProfileId)} />
            )}
          </div>

          <div>
            <label className={LABEL} htmlFor="loanType">
              Type
            </label>
            <PayrollSelect
              id="loanType"
              value={type}
              disabled={locked}
              onChange={(next) => next && setType(next as LoanType)}
              options={[
                { value: "LOAN", label: "Staff loan" },
                { value: "ADVANCE", label: "Salary advance" },
              ]}
            />
            <p className={HINT}>
              Each shows under its own name on the payslip. Both come off take-home pay only; EPF,
              SOCSO, EIS and PCB don't change.
            </p>
          </div>

          <div>
            <label className={LABEL} htmlFor="loanPaidOutOn">
              Date paid out
            </label>
            <input
              id="loanPaidOutOn"
              type="date"
              className={INPUT}
              value={paidOutOn}
              disabled={locked}
              onChange={(e) => setPaidOutOn(e.target.value)}
            />
            <p className={HINT}>Optional. The day the employee received the money.</p>
          </div>

          <div>
            <label className={LABEL} htmlFor="loanPrincipal">
              Amount paid out (RM)
            </label>
            <input
              id="loanPrincipal"
              type="number"
              step="0.01"
              min="0.01"
              required
              className={INPUT}
              value={principal}
              disabled={locked}
              onChange={(e) => setPrincipal(e.target.value)}
            />
          </div>

          <div>
            <label className={LABEL} htmlFor="loanMode">
              Repayment
            </label>
            <PayrollSelect
              id="loanMode"
              value={mode}
              disabled={locked}
              onChange={(next) => next && setMode(next as LoanRepaymentMode)}
              options={[
                { value: "FIXED", label: "Over a number of months" },
                { value: "CUSTOM", label: "A fixed amount each month" },
              ]}
            />
            <p className={HINT}>
              Either way the last installment takes up the rounding, so the total repaid is
              exactly the amount paid out.
            </p>
          </div>

          {mode === "FIXED" ? (
            <div>
              <label className={LABEL} htmlFor="loanCount">
                Number of months
              </label>
              <input
                id="loanCount"
                type="number"
                min="1"
                max="600"
                required
                className={INPUT}
                value={count}
                disabled={locked}
                onChange={(e) => setCount(e.target.value)}
              />
            </div>
          ) : (
            <div>
              <label className={LABEL} htmlFor="loanAmount">
                Deducted each month (RM)
              </label>
              <input
                id="loanAmount"
                type="number"
                step="0.01"
                min="0.01"
                required
                className={INPUT}
                value={amount}
                disabled={locked}
                onChange={(e) => setAmount(e.target.value)}
              />
            </div>
          )}

          <div>
            <label className={LABEL} htmlFor="loanMonth">
              First deduction
            </label>
            <div className="flex gap-2">
              <PayrollSelect
                id="loanMonth"
                value={String(month)}
                disabled={locked}
                onChange={(next) => next && setMonth(Number(next))}
                options={MONTHS.map((name, index) => ({
                  value: String(index + 1),
                  label: name,
                }))}
              />
              <div className="w-32 shrink-0">
                <input
                  aria-label="First deduction year"
                  type="number"
                  min={2000}
                  max={2100}
                  className={INPUT}
                  value={year}
                  disabled={locked}
                  onChange={(e) => setYear(Number(e.target.value))}
                />
              </div>
            </div>
            <p className={HINT}>
              Months already approved for this employee count as repaid. If nothing was deducted in
              them, start from the next month.
            </p>
          </div>

          <div>
            <label className={LABEL} htmlFor="loanNotes">
              Notes
            </label>
            <input
              id="loanNotes"
              type="text"
              maxLength={500}
              className={INPUT}
              placeholder="What it was for"
              value={notes}
              onChange={(e) => setNotes(e.target.value)}
            />
          </div>
        </div>

        {error ? <p className="text-sm font-medium text-destructive">{error}</p> : null}

        <div className="flex flex-wrap gap-3">
          <button type="submit" className={BUTTON} disabled={busy || employees.length === 0}>
            {busy ? <LoaderCircle className="size-4 animate-spin" aria-hidden /> : null}
            {existing ? "Save changes" : `Record ${loanTypeNoun[type]}`}
          </button>
          <button type="button" className={BUTTON_GHOST} onClick={onCancel}>
            Cancel
          </button>
        </div>
      </form>
    </section>
  );
}

// What the picked person still owes, so a second loan is a decision rather
// than a surprise. Finished and cancelled ones aren't owed.
function AlreadyOwed({ loans }: { loans: EmployeeLoan[] }) {
  const open = loans.filter(
    (loan) => (loan.status === "ACTIVE" || loan.status === "PAUSED") && !loan.fullyRepaid,
  );
  if (open.length === 0) return <p className={HINT}>No other loan or advance outstanding.</p>;

  const total = open.reduce((sum, loan) => sum + loan.remainingAmount, 0);
  return (
    <div className={`${WARN_PANEL} mt-2`}>
      <p className="font-semibold">Already owes {rmWithUnit(total)}</p>
      <ul className="mt-1 space-y-0.5">
        {open.map((loan) => (
          <li key={loan.id}>
            {loanTypeLabels[loan.type]}: {rmWithUnit(loan.remainingAmount)} of{" "}
            {rmWithUnit(loan.principalAmount)} left
            {loan.status === "PAUSED" ? ", paused" : lastPayment(loan)}
          </li>
        ))}
      </ul>
    </div>
  );
}

// Only months payroll can still take: one that passed without a payslip is
// not collected later unless the loan is re-planned.
function lastPayment(loan: EmployeeLoan): string {
  const from = loan.firstEditableYear * 12 + loan.firstEditableMonth;
  const last = loan.schedule
    .filter((month) => month.amount > 0 && month.year * 12 + month.month >= from)
    .at(-1);
  return last ? `, until ${MONTHS[last.month - 1]} ${last.year}` : ", not planned for any month";
}
