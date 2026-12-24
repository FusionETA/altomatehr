import { useState } from "react";
import { ChevronDown } from "lucide-react";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { rmWithUnit, shortDate } from "@/features/payroll/lib/payroll-format";
import { getMyLoans, type MyLoan, type MyLoanMonthState } from "../api";

const CARD =
  "rounded-[28px] border border-border/70 bg-card/90 shadow-ambient backdrop-blur-sm";

const PAYMENTS = "mt-2 divide-y divide-border/50 rounded-[18px] border border-border/60 text-xs";

const MONTH_STATE: Record<MyLoanMonthState, string> = {
  PAID: "Paid",
  UPCOMING: "Coming up",
  SKIPPED: "Skipped",
  ON_HOLD: "On hold",
};

// The employee's own loans and salary advances: what is left on each, and the
// next payment. Not shown to anyone without one.
//
// This is where the loan stands NOW. The statement in a payslip's PDF is the
// balance as that month was paid, so the two can differ.
export function LoansCard() {
  const loansQuery = useCachedQuery("/payslips/loans", getMyLoans);
  const [showFinished, setShowFinished] = useState(false);

  if (loansQuery.error) {
    return (
      <section className={`${CARD} mb-4 p-5`}>
        <p className="text-sm font-bold text-foreground">Loans &amp; advances</p>
        <p className="mt-1 text-xs font-medium text-destructive">{loansQuery.error}</p>
      </section>
    );
  }

  const loans = loansQuery.data ?? [];
  if (loans.length === 0) return null;

  const open = loans.filter((loan) => loan.state === "ACTIVE" || loan.state === "PAUSED");
  const finished = loans.filter((loan) => loan.state === "FINISHED" || loan.state === "STOPPED");

  return (
    <section className={`${CARD} mb-4 p-5`}>
      <p className="text-sm font-bold text-foreground">Loans &amp; advances</p>
      <p className="mt-0.5 text-xs text-muted-foreground">
        {open.length > 0
          ? "What you still owe the company. Payments come off your pay automatically."
          : "Nothing left to repay."}
      </p>

      {open.length > 0 ? (
        <ul className="mt-3 divide-y divide-border/50 border-t border-border/50">
          {open.map((loan) => (
            <LoanRow key={loan.id} loan={loan} />
          ))}
        </ul>
      ) : null}

      {finished.length > 0 ? (
        <div className="mt-3 border-t border-border/50 pt-3">
          <button
            type="button"
            aria-expanded={showFinished}
            onClick={() => setShowFinished((shown) => !shown)}
            className="inline-flex items-center gap-1 text-xs font-semibold text-muted-foreground transition-colors hover:text-foreground"
          >
            Finished ({finished.length})
            <Chevron open={showFinished} />
          </button>
          {showFinished ? (
            <ul className="mt-2 divide-y divide-border/50">
              {finished.map((loan) => (
                <LoanRow key={loan.id} loan={loan} />
              ))}
            </ul>
          ) : null}
        </div>
      ) : null}
    </section>
  );
}

function LoanRow({ loan }: { loan: MyLoan }) {
  const [open, setOpen] = useState(false);
  const name = loan.type === "ADVANCE" ? "Salary advance" : "Staff loan";
  const done = loan.state === "FINISHED" || loan.state === "STOPPED";
  const repaid = loan.principalAmount - loan.remainingAmount;
  const percent =
    loan.principalAmount > 0 ? Math.min(100, (repaid / loan.principalAmount) * 100) : 0;

  return (
    <li className="py-4">
      <div className="flex items-start justify-between gap-4">
        <div className="min-w-0">
          <p className="text-sm font-semibold text-foreground">
            {name}
            {loan.state === "PAUSED" ? (
              <span className="ml-2 rounded-full border border-amber-500/30 bg-amber-500/10 px-2 py-0.5 text-[11px] font-semibold text-amber-700 dark:text-amber-400">
                Paused
              </span>
            ) : null}
          </p>
          <p className="mt-0.5 text-xs text-muted-foreground">
            {rmWithUnit(loan.principalAmount)}
            {loan.paidOutOn ? ` received ${shortDate(loan.paidOutOn)}` : ""}
          </p>
        </div>
        <div className="shrink-0 text-right">
          <p className="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
            {loan.state === "STOPPED" ? "Not repaid" : "Left to pay"}
          </p>
          <p className="text-lg font-black tabular-nums text-foreground">
            {rmWithUnit(loan.remainingAmount)}
          </p>
        </div>
      </div>

      {done ? null : (
        <div aria-hidden className="mt-3 h-1.5 overflow-hidden rounded-full bg-muted">
          <div className="h-full rounded-full bg-primary" style={{ width: `${percent}%` }} />
        </div>
      )}

      <p className="mt-2 text-xs text-muted-foreground">{summary(loan)}</p>

      <button
        type="button"
        aria-expanded={open}
        onClick={() => setOpen((shown) => !shown)}
        className="mt-2 inline-flex items-center gap-1 text-xs font-semibold text-muted-foreground transition-colors hover:text-foreground"
      >
        {open ? "Hide payments" : "See each payment"}
        <Chevron open={open} />
      </button>

      {open ? (
        <>
          {loan.months.length > 0 ? (
            <dl className={PAYMENTS}>
              {loan.months.map((month) => (
                <Payment
                  key={month.periodLabel}
                  label={month.periodLabel}
                  note={MONTH_STATE[month.state]}
                  amount={month.state === "SKIPPED" ? null : month.amount}
                  paid={month.state === "PAID"}
                />
              ))}
            </dl>
          ) : null}
          {/* On their own: a day in December listed after next October reads
              as a mistake. */}
          {loan.outsideRepayments.length > 0 ? (
            <>
              <p className="mt-3 text-xs font-semibold text-muted-foreground">
                Paid in cash or by transfer
              </p>
              <dl className={PAYMENTS}>
                {loan.outsideRepayments.map((repayment, i) => (
                  <Payment
                    key={`${repayment.paidOn}-${i}`}
                    label={shortDate(repayment.paidOn)}
                    note="Paid"
                    amount={repayment.amount}
                    paid
                  />
                ))}
              </dl>
            </>
          ) : null}
        </>
      ) : null}
    </li>
  );
}

function Payment({
  label,
  note,
  amount,
  paid,
}: {
  label: string;
  note: string;
  amount: number | null;
  paid: boolean;
}) {
  return (
    <div className="flex items-baseline justify-between gap-4 px-4 py-2">
      <dt className="min-w-0">
        <span className="font-semibold text-foreground">{label}</span>
        <span className="ml-2 text-muted-foreground">{note}</span>
      </dt>
      <dd
        className={`shrink-0 tabular-nums ${paid ? "font-semibold text-foreground" : "text-muted-foreground"}`}
      >
        {rmWithUnit(amount)}
      </dd>
    </div>
  );
}

function Chevron({ open }: { open: boolean }) {
  return (
    <ChevronDown
      aria-hidden
      className={`h-3.5 w-3.5 transition-transform ${open ? "rotate-180" : ""}`}
    />
  );
}

function summary(loan: MyLoan): string {
  const left = `${loan.paymentsLeft} ${loan.paymentsLeft === 1 ? "payment" : "payments"} left`;
  switch (loan.state) {
    case "FINISHED":
      return "Fully repaid.";
    case "STOPPED":
      return "Stopped by the company. Nothing more comes off your pay.";
    case "PAUSED":
      return `Paused, so nothing comes off your pay for now. ${left}.`;
    case "ACTIVE": {
      const unplanned =
        loan.notPlannedAmount > 0
          ? `${rmWithUnit(loan.notPlannedAmount)} isn't planned for any month yet. Your payroll admin will set when.`
          : "";
      if (!loan.nextPeriodLabel) return unplanned;
      const next = `Next: ${rmWithUnit(loan.nextAmount)} in ${loan.nextPeriodLabel}`;
      const plan =
        loan.paymentsLeft === 1
          ? `${next}, the last payment.`
          : `${next} · ${left}, the last in ${loan.lastPeriodLabel}.`;
      return unplanned ? `${plan} ${unplanned}` : plan;
    }
  }
}
