import { useState } from "react";
import { LoaderCircle } from "lucide-react";
import { addLoanRepayment, type EmployeeLoan } from "../api";
import { loanTypeNoun, rm } from "../lib/payroll-format";
import { BUTTON, BUTTON_GHOST, CARD, HINT, INPUT, LABEL, NOTE_PANEL } from "../lib/ui";

// Recording money repaid outside payroll: cash, a bank transfer. Payroll's own
// deductions are never entered here — they come from the approved payslips.
export function LoanRepaymentForm({
  loan,
  onSaved,
  onCancel,
}: {
  loan: EmployeeLoan;
  onSaved: () => void;
  onCancel: () => void;
}) {
  const [amount, setAmount] = useState("");
  const [paidOn, setPaidOn] = useState("");
  const [notes, setNotes] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  // What payroll has not already collected or put up for approval.
  const most = loan.remainingToPlan;

  async function submit(event: React.FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await addLoanRepayment(loan.id, {
        amount: Number(amount),
        paidOn,
        notes: notes.trim() || null,
      });
      onSaved();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not record this repayment.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className={CARD}>
      <header className="mb-4">
        <h2 className="text-base font-semibold text-foreground">
          Record a repayment · {loan.employeeName}
        </h2>
        <p className={HINT}>
          For cash or a bank transfer only. Payroll deductions are counted automatically when the
          month is approved, so don't enter those here.
        </p>
      </header>

      {most <= 0 ? (
        <p className={NOTE_PANEL}>
          Nothing is left to repay outside payroll. Every remaining installment is already
          submitted or awaiting approval.
        </p>
      ) : (
        <form onSubmit={submit} className="space-y-4">
          <div className="grid gap-4 sm:grid-cols-2">
            <div>
              <label className={LABEL} htmlFor="repaymentAmount">
                Amount repaid (RM)
              </label>
              <input
                id="repaymentAmount"
                type="number"
                step="0.01"
                min="0.01"
                max={most}
                required
                className={INPUT}
                value={amount}
                onChange={(e) => setAmount(e.target.value)}
              />
              <p className={HINT}>
                Up to RM {rm(most)}. The monthly deduction stays the same and the{" "}
                {loanTypeNoun[loan.type]} finishes sooner.
              </p>
            </div>

            <div>
              <label className={LABEL} htmlFor="repaymentDate">
                Date repaid
              </label>
              <input
                id="repaymentDate"
                type="date"
                required
                className={INPUT}
                value={paidOn}
                onChange={(e) => setPaidOn(e.target.value)}
              />
            </div>

            <div className="sm:col-span-2">
              <label className={LABEL} htmlFor="repaymentNotes">
                Notes
              </label>
              <input
                id="repaymentNotes"
                type="text"
                maxLength={500}
                className={INPUT}
                placeholder="Cash, transfer reference, receipt number"
                value={notes}
                onChange={(e) => setNotes(e.target.value)}
              />
            </div>
          </div>

          <button type="submit" className={BUTTON} disabled={busy}>
            {busy ? <LoaderCircle className="size-4 animate-spin" aria-hidden /> : null}
            Record repayment
          </button>
        </form>
      )}

      {error ? <p className="mt-4 text-sm font-medium text-destructive">{error}</p> : null}

      <div className="mt-4">
        <button type="button" className={BUTTON_GHOST} onClick={onCancel}>
          Back to loans and advances
        </button>
      </div>
    </section>
  );
}
