import { CircleSlash, ExternalLink, Info, TriangleAlert, UserX } from "lucide-react";
import { employeeFieldUrl } from "@/features/employees/lib/profile-link";
import type { PayrollReadiness, Payslip, SkippedEmployee } from "../api";
import { rm } from "../lib/payroll-format";
import { usePayrollSupportView } from "@/features/payroll-vault/lib/support-view";
import { CARD, HINT, TD, TH } from "../lib/ui";

// Everything standing between this run and a filing, in one place.
//
// Three different problems, kept apart because the fix differs: a negative
// net pay is a deduction to correct, a missing field is data entry, and an
// excluded employee may be correct. Pooling them into one list would make the
// admin work out which is which. A RM 0 net pay is noted but not a problem —
// it submits (as the previous system allowed) and the bank file skips it.
export function PayrollRunAttention({
  readiness,
  payslips,
  skipped,
}: {
  readiness: PayrollReadiness | null;
  payslips: Payslip[];
  skipped: SkippedEmployee[];
}) {
  // Generation produces a payslip either way, so a negative net is only
  // visible here — and it is the one that blocks submission outright.
  //
  // Support view: every figure arrives as 0, so both lists would name
  // everyone. Neither can be judged without the amounts.
  const supportView = usePayrollSupportView();
  const negativeNet = supportView ? [] : payslips.filter((payslip) => payslip.netPay < 0);
  const zeroNet = supportView ? [] : payslips.filter((payslip) => payslip.netPay === 0);

  return (
    <div className="space-y-4">
      {negativeNet.length > 0 ? (
        <section className="rounded-[28px] border border-destructive/25 bg-destructive/5 p-5 sm:p-6">
          <h3 className="flex items-center gap-2 text-[15px] font-semibold text-destructive">
            <CircleSlash className="size-4" aria-hidden />
            {negativeNet.length} employee(s) would take home less than nothing
          </h3>
          <p className="mt-1 text-xs text-destructive/80">
            The run cannot be submitted while anyone's net pay is negative — their
            deductions exceed their pay.
          </p>

          <ul className="mt-3 space-y-1">
            {negativeNet.map((payslip) => (
              <li
                key={payslip.id}
                className="flex items-baseline justify-between gap-3 text-sm"
              >
                <span className="font-medium text-foreground">
                  {payslip.snapshotName}
                </span>
                <span className="tabular-nums text-muted-foreground">
                  gross {rm(payslip.grossPay)} · net {rm(payslip.netPay)}
                </span>
              </li>
            ))}
          </ul>
        </section>
      ) : null}

      {/* Not a blocker: a RM 0 month is real (a director paid nothing). Said
          anyway, because it is also what a salary missing from a profile
          looks like. */}
      {zeroNet.length > 0 ? (
        <section className={CARD}>
          <h3 className="flex items-center gap-2 text-[15px] font-semibold text-foreground">
            <Info className="size-4 text-muted-foreground" aria-hidden />
            {zeroNet.length} employee(s) on RM 0.00 net pay
          </h3>
          <p className={HINT}>
            They can be submitted, and the bank file leaves them out. Check the salary
            on their profile if they should have been paid.
          </p>
          <ul className="mt-3 space-y-1">
            {zeroNet.map((payslip) => (
              <li key={payslip.id} className="flex items-baseline justify-between gap-3 text-sm">
                <span className="font-medium text-foreground">{payslip.snapshotName}</span>
                <span className="tabular-nums text-muted-foreground">gross {rm(payslip.grossPay)}</span>
              </li>
            ))}
          </ul>
        </section>
      ) : null}

      {readiness && !readiness.ok ? (
        <section className={CARD}>
          <h3 className="flex items-center gap-2 text-[15px] font-semibold text-foreground">
            <TriangleAlert className="size-4 text-amber-600 dark:text-amber-400" aria-hidden />
            {readiness.totalMissingCount} field(s) the statutory files need
          </h3>
          <p className={HINT}>
            Each one is required by a file this run has to produce. Submission is
            refused until they are filled. Click a field to open it on that person&apos;s
            record in a new tab, then come back and re-run payroll.
          </p>

          {readiness.orgIssues.length > 0 ? (
            <p className="mt-3 text-sm">
              <span className="font-medium text-foreground">Company Info</span>{" "}
              <span className="text-muted-foreground">
                is missing {readiness.orgIssues.join(", ")} — Settings → Form E (LHDN).
              </span>
            </p>
          ) : null}

          {readiness.employeeIssues.length > 0 ? (
            <div className="mt-3 overflow-x-auto">
              <table className="w-full min-w-[420px] border-collapse">
                <thead>
                  <tr className="border-b border-border/70">
                    <th className={TH}>Employee</th>
                    <th className={TH}>Missing</th>
                  </tr>
                </thead>
                <tbody>
                  {readiness.employeeIssues.map((issue) => (
                    <tr
                      key={`${issue.employeeCode}-${issue.name}`}
                      className="border-b border-border/40 last:border-0"
                    >
                      <td className={TD}>
                        {issue.userId ? (
                          <a
                            href={employeeFieldUrl(issue.userId)}
                            target="_blank"
                            rel="noopener"
                            className="font-medium text-foreground hover:text-primary hover:underline"
                          >
                            {issue.name}
                          </a>
                        ) : (
                          <span className="font-medium text-foreground">{issue.name}</span>
                        )}
                        {issue.employeeCode ? (
                          <span className="ml-2 text-xs text-muted-foreground">
                            {issue.employeeCode}
                          </span>
                        ) : null}
                      </td>
                      <td className={`${TD} text-muted-foreground`}>
                        {/* Each gap opens that person's record at the field,
                            in a new tab — the run stays here for the re-run. */}
                        {issue.missing.map((gap, i) => (
                          <span key={gap}>
                            {i > 0 ? ", " : null}
                            {issue.userId ? (
                              <a
                                href={employeeFieldUrl(issue.userId, gap)}
                                target="_blank"
                                rel="noopener"
                                title={`Open ${issue.name}'s record at this field`}
                                className="inline-flex items-center gap-1 font-medium text-primary hover:underline"
                              >
                                {gap}
                                <ExternalLink className="size-3" aria-hidden />
                              </a>
                            ) : (
                              gap
                            )}
                          </span>
                        ))}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          ) : null}
        </section>
      ) : null}

      {/* Not necessarily a problem — an archived leaver SHOULD be left out.
          Listed so the exclusion is a decision rather than a silent drop. */}
      {skipped.length > 0 ? (
        <section className={CARD}>
          <h3 className="flex items-center gap-2 text-[15px] font-semibold text-foreground">
            <UserX className="size-4 text-muted-foreground" aria-hidden />
            {skipped.length} employee(s) left out of this run
          </h3>
          <p className={HINT}>
            Generation skipped them for the reason given. Often correct — a leaver, or
            someone who joined after the period.
          </p>

          <ul className="mt-3 space-y-1 text-sm">
            {skipped.map((employee) => (
              <li
                key={employee.employeeProfileId}
                className="flex items-baseline justify-between gap-3"
              >
                <span className="font-medium text-foreground">{employee.name}</span>
                <span className="text-muted-foreground">{employee.reason}</span>
              </li>
            ))}
          </ul>
        </section>
      ) : null}
    </div>
  );
}
