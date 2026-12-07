import { useState } from "react";
import { ArrowRight, CircleAlert, Eye, LoaderCircle } from "lucide-react";
import {
  approvePayrollRun,
  deletePayrollRun,
  generatePayrollRun,
  getRevertImpact,
  rejectPayrollRun,
  releasePayslips,
  revertPayrollRun,
  setPayrollRunSkipProration,
  submitPayrollRun,
  type PayrollRun,
  type SkippedEmployee,
} from "../api";
import { BUTTON, BUTTON_DANGER, BUTTON_GHOST, HINT, LABEL, LINK_BUTTON, TEXTAREA, WARN_PANEL } from "../lib/ui";
import { CheckBox } from "./PayrollCheckbox";
import { useMyAccess } from "@/features/settings/lib/module-access";
import { usePayrollSupportView } from "@/features/payroll-vault/lib/support-view";
import { useConfirm } from "@/shared/components/ConfirmDialog";

// WARN_PANEL's colours at a single line's weight — a reason next to a button,
// not a panel of its own.
const BLOCKER_STRIP =
  "flex flex-wrap items-center gap-x-3 gap-y-1 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3.5 py-2.5 text-sm text-amber-800 dark:text-amber-300";

// What can be done to a run, given where it is.
//
//   DRAFT ──submit──▶ PENDING_APPROVAL ──approve──▶ SUBMITTED
//     ▲                      │                          │
//     └───────reject─────────┘                          │
//     └──────────────────revert──────────────────────────┘
//
// An approved run's payslips stay hidden from its employees until "Release
// payslips", so the admin can download and check them first.
//
// Only the transitions the run can actually make are rendered. Showing a
// disabled "Approve" on a draft invites the admin to hunt for why it is
// greyed out; not showing it says the same thing without the hunt.
export function PayrollRunActions({
  run,
  payslipCount,
  blockingCount,
  onChanged,
  onSkipped,
  onDeleted,
  onViewAttention,
}: {
  run: PayrollRun;
  payslipCount: number;
  // Fields the readiness guard would refuse the submission over. Used to
  // say WHICH problem is in the way, rather than greying a button out and
  // leaving the admin to hunt.
  blockingCount: number;
  onChanged: () => void;
  onSkipped: (skipped: SkippedEmployee[]) => void;
  onDeleted: () => void;
  // Jumps to the Needs attention tab. A disabled Send for approval used to
  // explain itself only in a hover title — invisible on the touch devices
  // this is opened on, and easy to miss even with a mouse — so the same
  // reason now sits in view next to the button, with a way straight to the
  // list of what is actually blocking it.
  onViewAttention: () => void;
}) {
  const [busy, setBusy] = useState<string | null>(null);
  const [confirm, confirmDialog] = useConfirm();
  const [error, setError] = useState<string | null>(null);
  // Manage on Payroll, and — for an admin limited to some policies — a run of
  // only their people. Anyone else sees the run, not its buttons (the server
  // refuses too).
  const access = useMyAccess();
  const supportView = usePayrollSupportView();
  const canRun = access.canManage("payroll") && !run.hasPeopleOutsideYourAccess && !supportView;

  // The cascade a revert will cause, fetched before it happens so the admin
  // sees which later months go back to draft with it.
  const [revertImpact, setRevertImpact] = useState<string[] | null>(null);

  // Rejecting opens an inline form rather than window.prompt. The reason is
  // kept on the run and shown to whoever picks it back up, so it deserves a
  // field that is themed, resizable and cancellable — not a native dialog
  // that cannot be styled and reads as a browser error.
  const [rejecting, setRejecting] = useState(false);
  const [reason, setReason] = useState("");

  async function run_<T>(key: string, action: () => Promise<T>) {
    setBusy(key);
    setError(null);
    try {
      return await action();
    } catch (err) {
      // Every refusal from this endpoint group is a business rule with a
      // written reason — stale figures, someone on negative net, a prior month
      // still open. Showing it verbatim is more use than a generic failure.
      setError(err instanceof Error ? err.message : "That action did not go through.");
      return null;
    } finally {
      setBusy(null);
    }
  }

  async function handleGenerate() {
    const result = await run_("generate", () => generatePayrollRun(run.id));
    if (!result) return;

    onSkipped(result.skippedEmployees);
    onChanged();
  }

  // Final figures: an ABPay timesheet already paid joiners and leavers for the
  // days they worked. Changing it on a generated run makes the run stale, and
  // the strip below then asks for a re-run.
  async function toggleSkipProration(next: boolean) {
    const result = await run_("skip-proration", () => setPayrollRunSkipProration(run.id, next));
    if (result) onChanged();
  }

  async function askRelease() {
    const ok = await confirm({
      title: `Release the ${run.label} payslips?`,
      message: `Its ${run.employeeCount === 1 ? "employee sees their payslip" : `${run.employeeCount} employees see their payslips`} on their Payslips page from now on. Download and check them first if you haven't.`,
      confirmLabel: "Release payslips",
    });
    if (!ok) return;
    const result = await run_("release", () => releasePayslips(run.id));
    if (result) onChanged();
  }

  async function askRevert() {
    const impact = await run_("revert-impact", () => getRevertImpact(run.id));
    if (impact) setRevertImpact(impact.alsoReverted);
  }

  async function confirmRevert() {
    const result = await run_("revert", () => revertPayrollRun(run.id));
    setRevertImpact(null);
    if (result) onChanged();
  }

  const spinner = (key: string) =>
    busy === key ? <LoaderCircle className="size-4 animate-spin" aria-hidden /> : null;

  // What is stopping a draft from being sent for approval, in words. Null
  // when nothing is — or when there are no payslips yet, because then the
  // button is not offered at all.
  const submitBlocker =
    run.status !== "DRAFT" || payslipCount === 0
      ? null
      : run.isStale
        ? "Something this run uses changed after payroll was run. Re-run payroll before sending for approval."
        : blockingCount > 0
          ? `${blockingCount === 1 ? "1 required field needs" : `${blockingCount} required fields need`} fixing before this can be sent for approval.`
          : null;

  if (!canRun) {
    return (
      <p className={HINT}>
        {supportView
          ? "Support view: this run can only be run, approved or changed by the company's own admins."
          : access.canManage("payroll")
          ? "This run includes people outside the policies your access covers, so you can view it and your people's payslips but not run, submit or change it."
          : "Your payroll access is view only, so this run can't be changed from your account."}
      </p>
    );
  }

  return (
    <div className="space-y-3">
      {/* Delete sits at the far end, away from the others. It destroys the
          month's work, and a destructive button shoulder-to-shoulder with
          the one you press every time gets hit by muscle memory. */}
      <div className="flex flex-wrap items-center justify-between gap-3">
        {run.status === "DRAFT" ? (
          <>
            {/* On a phone the row stacks: every button goes full width so the
                column reads as one set, and Delete drops to the bottom — the
                same distance-from-the-others rule, in the other direction. */}
            <button
              type="button"
              className={`${BUTTON_DANGER} max-sm:order-last max-sm:w-full`}
              data-track="payroll.run-delete"
              disabled={busy !== null}
              onClick={() =>
                void run_("delete", () => deletePayrollRun(run.id)).then(() => onDeleted())
              }
            >
              {spinner("delete")}
              Delete draft
            </button>

            <div className="flex flex-wrap items-center gap-3 max-sm:w-full max-sm:flex-col max-sm:items-stretch">
              <button
                type="button"
                className={BUTTON_GHOST}
                disabled={busy !== null}
                onClick={() => void handleGenerate()}
                data-track="payroll.run-generate"
              >
                {spinner("generate")}
                {/* The previous system's words: the admin runs payroll, and
                    re-runs it after something changes. */}
                {busy === "generate"
                  ? "Running payroll…"
                  : run.generatedAt
                    ? "Re-run payroll"
                    : "Run payroll"}
              </button>

              {/* Only offered once there is something to submit. A button
                  that cannot possibly apply yet is noise, not guidance. */}
              {payslipCount > 0 ? (
                <button
                  type="button"
                  className={BUTTON}
                  disabled={busy !== null || submitBlocker !== null}
                  aria-describedby={submitBlocker ? "submit-blocker" : undefined}
                  data-track="payroll.run-submit"
                  onClick={() =>
                    void run_("submit", () => submitPayrollRun(run.id)).then(
                      (r) => r && onChanged(),
                    )
                  }
                >
                  {spinner("submit")}
                  Send for approval
                </button>
              ) : null}
            </div>
          </>
        ) : null}

        {run.status === "PENDING_APPROVAL" ? (
          <>
            <button
              type="button"
              className={BUTTON_GHOST}
              disabled={busy !== null}
              onClick={() => setRejecting(true)}
              data-track="payroll.run-send-back"
            >
              Send back to draft
            </button>

            <button
              type="button"
              className={BUTTON}
              disabled={busy !== null}
              onClick={() =>
                void run_("approve", () => approvePayrollRun(run.id)).then(
                  (r) => r && onChanged(),
                )
              }
              data-track="payroll.run-approve"
            >
              {spinner("approve")}
              Approve and file
            </button>
          </>
        ) : null}

        {/* An imported month is the previous system's history: it is corrected
            by re-importing it, never reverted (the server refuses that too). */}
        {run.status === "SUBMITTED" && run.source !== "IMPORTED" ? (
          <>
            <button
              type="button"
              className={`${BUTTON_DANGER} max-sm:order-last max-sm:w-full`}
              disabled={busy !== null}
              onClick={() => void askRevert()}
              data-track="payroll.run-revert"
            >
              {spinner("revert-impact")}
              Revert to draft
            </button>

            {!run.payslipsReleased ? (
              <button
                type="button"
                className={`${BUTTON} max-sm:w-full`}
                disabled={busy !== null}
                onClick={() => void askRelease()}
                data-track="payroll.run-release-payslips"
              >
                {spinner("release") ?? <Eye className="size-4" aria-hidden />}
                Release payslips to employees
              </button>
            ) : null}
          </>
        ) : null}
      </div>

      {run.status === "SUBMITTED" && run.source !== "IMPORTED" ? (
        run.payslipsReleased ? (
          <p className={HINT}>
            Released to employees
            {run.payslipsReleasedAt
              ? ` on ${new Date(run.payslipsReleasedAt).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" })}`
              : ""}
            . They can see and download their payslips.
          </p>
        ) : (
          <div role="status" className={BLOCKER_STRIP}>
            <CircleAlert className="size-4 shrink-0" aria-hidden />
            <span className="min-w-[14rem] flex-1">
              Approved, but employees can't see these payslips yet. Download and check them, then
              release them.
            </span>
          </div>
        )
      ) : null}

      {run.status === "SUBMITTED" && run.source === "IMPORTED" ? (
        <p className={HINT}>
          Imported from your previous payroll system. To correct this month, import it again under
          “Import earlier payroll” at the foot of the Payroll runs page — that replaces it.
        </p>
      ) : null}

      {run.status === "DRAFT" ? (
        <label htmlFor="skipProration" className="flex cursor-pointer items-start gap-3">
          <CheckBox
            id="skipProration"
            checked={run.skipProration}
            disabled={busy !== null}
            onChange={(next) => void toggleSkipProration(next)}
          />
          <span>
            <span className="flex items-center gap-2 text-sm font-medium">
              Pay figures are final — don't prorate joiners and leavers
              {spinner("skip-proration")}
            </span>
            <span className={`${HINT} block`}>
              For runs imported from ABPay, where the timesheet already pays part-month staff
              for the days they worked. Prorating again would cut those days twice.
            </span>
          </span>
        </label>
      ) : run.skipProration ? (
        <p className={HINT}>
          Pay figures were used as final — joiners and leavers were not prorated.
        </p>
      ) : null}

      {/* Why Send for approval is greyed out, in view rather than in a hover
          title (invisible on a touch screen, easy to miss with a mouse). It
          sits on its own line under the buttons: tucked beneath the button
          itself, it pushed that button out of line with its neighbours. A
          missing field links straight to the tab that lists them. */}
      {submitBlocker ? (
        <div id="submit-blocker" role="status" className={BLOCKER_STRIP}>
          <CircleAlert className="size-4 shrink-0" aria-hidden />
          {/* A floor on the message's width, so on a narrow screen the link
              drops to its own line instead of crushing the sentence into a
              one-word column. */}
          <span className="min-w-[14rem] flex-1">{submitBlocker}</span>
          {!run.isStale ? (
            <button type="button" className={LINK_BUTTON} onClick={onViewAttention}>
              See what's missing
              <ArrowRight className="size-3.5" aria-hidden />
            </button>
          ) : null}
        </div>
      ) : null}

      {/* An empty reason is allowed — "send it back" is sometimes said in
          person — so the field is optional rather than validated. */}
      {rejecting ? (
        <div className={WARN_PANEL}>
          <label className={LABEL} htmlFor="rejectReason">
            Send {run.label} back to draft
          </label>
          <p className="mt-1 mb-2 text-xs">
            Whoever picks this run back up sees this note on it. Optional.
          </p>
          <textarea
            id="rejectReason"
            rows={2}
            maxLength={500}
            className={TEXTAREA}
            placeholder="What needs fixing?"
            value={reason}
            onChange={(e) => setReason(e.target.value)}
          />

          <div className="mt-3 flex flex-wrap gap-3">
            <button
              type="button"
              className={BUTTON}
              disabled={busy !== null}
              onClick={() =>
                void run_("reject", () =>
                  rejectPayrollRun(run.id, reason.trim() || null),
                ).then((r) => {
                  if (!r) return;
                  setRejecting(false);
                  setReason("");
                  onChanged();
                })
              }
            >
              {spinner("reject")}
              Send it back
            </button>
            <button
              type="button"
              className={BUTTON_GHOST}
              onClick={() => {
                setRejecting(false);
                setReason("");
              }}
            >
              Cancel
            </button>
          </div>
        </div>
      ) : null}

      {/* Reverting a month takes every later submitted month in the same year
          with it, because their year-to-date figures were computed off it.
          Naming them before the admin commits is the whole point. */}
      {revertImpact !== null ? (
        <div className={WARN_PANEL}>
          <p className="font-semibold">
            Revert {run.label} back to draft?
          </p>

          {revertImpact.length > 0 ? (
            <p className="mt-1">
              These later months were calculated from this one's year-to-date figures and will
              go back to draft as well: <strong>{revertImpact.join(", ")}</strong>. Their
              payslips are kept, so payroll can be re-run and re-approved.
            </p>
          ) : (
            <p className="mt-1">
              No later months depend on this one. Its payslips are kept, so it can be fixed and
              re-approved.
            </p>
          )}

          <div className="mt-3 flex flex-wrap gap-3">
            <button
              type="button"
              className={BUTTON_DANGER}
              disabled={busy !== null}
              onClick={() => void confirmRevert()}
            >
              {spinner("revert")}
              Yes, revert
            </button>
            <button
              type="button"
              className={BUTTON_GHOST}
              onClick={() => setRevertImpact(null)}
            >
              Cancel
            </button>
          </div>
        </div>
      ) : null}

      {error ? <p className="text-sm font-medium text-destructive">{error}</p> : null}
      {confirmDialog}
    </div>
  );
}
