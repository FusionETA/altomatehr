import { useMemo, useState } from "react";
import { Download, FileText, LoaderCircle, LockKeyhole } from "lucide-react";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { saveFile } from "@/shared/lib/api-client";
import { OverflowTabList } from "@/shared/components/OverflowTabList";
import { SkeletonCards } from "@/shared/components/Skeleton";
import { rmWithUnit, shortDate } from "@/features/payroll/lib/payroll-format";
import {
  downloadMyPayslipPdf,
  downloadMyTp1Form,
  getMyPayslipPassword,
  getMyPayslipPasswordHistory,
  getMyPayslips,
  getMyPreviousPayslipPassword,
  type PayslipSummary,
} from "../api";
import { PayslipPasswordButton, PayslipPasswordRow } from "@/shared/components/PayslipPasswordRow";
import { PayslipPasswordHistory } from "@/shared/components/PayslipPasswordHistory";
import { ChangePayslipPasswordModal } from "./ChangePayslipPasswordModal";
import { EaFormsCard } from "./EaFormsCard";
import { LoansCard } from "./LoansCard";
import { PayslipDetailModal } from "./PayslipDetailModal";
import { OwnPayslipsGate } from "@/features/payroll-vault/components/OwnPayslipsGate";

const CARD =
  "rounded-[28px] border border-border/70 bg-card/90 shadow-ambient backdrop-blur-sm";

// The employee's own payslip history.
//
// Net pay leads, because that is the number anyone opens this screen for.
// Gross and the statutory deductions sit under it — an employee checking a
// payslip is usually reconciling what left their pay, not what it started as.
export function PayslipsView() {
  // In a Payroll Vault company the payslips open with the employee's own
  // key; the gate asks for their password when it isn't open this session.
  return (
    <OwnPayslipsGate>
      <PayslipsList />
    </OwnPayslipsGate>
  );
}

function PayslipsList() {
  const [selected, setSelected] = useState<PayslipSummary | null>(null);
  const [downloading, setDownloading] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const [year, setYear] = useState<string | null>(null);

  // The payslip password: the Change form, and a count that remounts the row
  // so it goes back to hidden (and fetches the new one) after a change.
  const [changingPassword, setChangingPassword] = useState(false);
  const [passwordVersion, setPasswordVersion] = useState(0);
  const [passwordSaved, setPasswordSaved] = useState(false);

  const payslipsQuery = useCachedQuery("/payslips", getMyPayslips);
  const payslips = useMemo(() => payslipsQuery.data ?? [], [payslipsQuery.data]);
  const changedAt = payslips[0]?.pdfPasswordChangedAt ?? null;

  // One tab per year that has a payslip, newest first. Opens on the latest
  // year rather than every payslip ever — after a few years the full list is
  // a long scroll to reach this month. Falls back to the latest year if the
  // picked one is no longer in the data.
  const years = useMemo(
    () =>
      [...new Set(payslips.map((p) => String(p.periodYear)))].sort(
        (a, b) => Number(b) - Number(a),
      ),
    [payslips],
  );
  const activeYear = year && years.includes(year) ? year : (years[0] ?? null);
  const shown = payslips.filter((p) => String(p.periodYear) === activeYear);

  async function download(payslip: PayslipSummary, loanStatement: boolean) {
    setDownloading(loanStatement ? payslip.id : `only-${payslip.id}`);
    setError(null);
    try {
      // apiGetFile only FETCHES the file — handing it to the browser is
      // saveFile's job. Without it the PDF was downloaded into memory and
      // dropped, so the button spun and then nothing happened.
      saveFile(
        await downloadMyPayslipPdf(
          payslip.id,
          payslip.periodLabel.replace(/\s+/g, "-").toLowerCase(),
          loanStatement,
        ),
      );
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not download that payslip.");
    } finally {
      setDownloading(null);
    }
  }

  async function downloadTp1(payslip: PayslipSummary) {
    setDownloading(`tp1-${payslip.id}`);
    setError(null);
    try {
      saveFile(
        await downloadMyTp1Form(payslip.id, payslip.periodLabel.replace(/\s+/g, "-").toLowerCase()),
      );
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not download that TP1 form.");
    } finally {
      setDownloading(null);
    }
  }

  if (payslipsQuery.loading) return <SkeletonCards />;

  if (payslipsQuery.error) {
    return (
      <section className={`${CARD} p-6 text-sm font-medium text-destructive`}>
        {payslipsQuery.error}
      </section>
    );
  }

  if (payslips.length === 0) {
    return (
      <>
        {/* A loan can be recorded before the first payslip. */}
        <LoansCard />
        <section className={`${CARD} p-8 text-center`}>
          <FileText className="mx-auto h-6 w-6 text-muted-foreground" />
          <p className="mt-3 text-sm font-bold text-foreground">No payslips yet</p>
          {/* Says WHY there is nothing rather than just that there is nothing:
              a payslip appears when the month is finalised, not when it is run,
              so "nothing here" is often simply "not yet". */}
          <p className="mt-1 text-xs text-muted-foreground">
            A payslip appears here once payroll finalises the month it belongs to.
          </p>
        </section>
      </>
    );
  }

  return (
    <>
      {error ? <p className="mb-4 text-sm font-medium text-destructive">{error}</p> : null}

      <LoansCard />

      <EaFormsCard />

      {years.length > 1 && activeYear ? (
        <OverflowTabList
          items={years.map((y) => ({ id: y, label: y }))}
          value={activeYear}
          onChange={setYear}
          variant="segmented"
          className="mb-4"
          ariaLabel="Payslip year"
        />
      ) : null}

      {/* The payslip password: one for every payslip PDF, so it sits once
          at the top rather than on each card. Random until they change it. */}
      {payslips[0]?.pdfPasswordHint ? (
        <section className="mb-4 rounded-2xl border border-border/60 bg-muted/40 px-4 py-3 text-sm text-muted-foreground">
          <p className="flex items-start gap-2">
            <LockKeyhole aria-hidden className="mt-0.5 h-4 w-4 shrink-0" />
            <span>
              Your payslip PDFs are password-protected. The same password opens all of them.
            </span>
          </p>
          <PayslipPasswordRow
            key={passwordVersion}
            load={async () => {
              const shown = await getMyPayslipPassword();
              // The first Show can be what makes it: re-read the list so
              // the "since" date appears.
              if (!changedAt) payslipsQuery.refresh();
              return shown;
            }}
            label="Payslip password"
            className="mt-2 pl-6"
          >
            <PayslipPasswordButton
              data-track="payslips.password-change"
              onClick={() => {
                setPasswordSaved(false);
                setChangingPassword(true);
              }}
            >
              Change
            </PayslipPasswordButton>
          </PayslipPasswordRow>
          {/* A PDF can't be re-locked once it's downloaded, so say which
              password an older copy needs. */}
          {changedAt ? (
            <p className="mt-2 pl-6 text-xs">
              {passwordSaved ? "Saved. " : null}
              Current password since {shortDate(changedAt)}. PDFs you downloaded before then open
              with the password you had at the time.
            </p>
          ) : passwordSaved ? (
            <p className="mt-2 pl-6 text-xs">
              Saved. Payslips you download from now on open with your new password; copies you
              already have still open with the old one.
            </p>
          ) : null}
          <PayslipPasswordHistory
            key={`history-${passwordVersion}`}
            loadList={getMyPayslipPasswordHistory}
            loadOne={getMyPreviousPayslipPassword}
            className="mt-2 pl-6"
          />
        </section>
      ) : null}

      <ul className="space-y-3">
        {shown.map((payslip) => (
          <li key={payslip.id}>
            <div className={`${CARD} p-5`}>
              <div className="flex flex-wrap items-start justify-between gap-4">
                <div className="min-w-0">
                  <p className="text-sm font-bold text-foreground">{payslip.periodLabel}</p>
                  <p className="mt-0.5 text-xs text-muted-foreground">
                    Paid {shortDate(payslip.submittedAt)}
                  </p>
                </div>
                <div className="shrink-0 text-right">
                  <p className="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
                    Net pay
                  </p>
                  <p className="text-xl font-black tabular-nums text-foreground">
                    {rmWithUnit(payslip.netPay)}
                  </p>
                </div>
              </div>

              <dl className="mt-4 grid grid-cols-2 gap-x-4 gap-y-2 border-t border-border/50 pt-3 text-xs sm:grid-cols-5">
                <Figure label="Gross" value={payslip.grossPay} />
                <Figure label="EPF" value={payslip.epfEmployee} />
                <Figure label="SOCSO" value={payslip.socsoEmployee} />
                <Figure label="EIS" value={payslip.eisEmployee} />
                <Figure label="PCB" value={payslip.pcb} />
              </dl>

              <div className="mt-4 flex flex-wrap gap-2">
                <button
                  type="button"
                  onClick={() => setSelected(payslip)}
                  className="rounded-full border border-border/60 bg-card px-4 py-1.5 text-xs font-semibold text-muted-foreground transition-colors hover:text-foreground"
                >
                  View breakdown
                </button>
                {/* With a loan, the payslip can go to a bank or landlord
                    without the page saying what they owe. */}
                {payslip.hasLoanStatement ? (
                  <button
                    type="button"
                    onClick={() => void download(payslip, false)}
                    data-track="payslips.download"
                    disabled={downloading === `only-${payslip.id}`}
                    className="inline-flex items-center gap-1.5 rounded-full border border-border/60 bg-card px-4 py-1.5 text-xs font-semibold text-muted-foreground transition-colors hover:text-foreground disabled:opacity-50"
                  >
                    {downloading === `only-${payslip.id}` ? (
                      <LoaderCircle className="h-3.5 w-3.5 animate-spin" />
                    ) : (
                      <Download className="h-3.5 w-3.5" />
                    )}
                    Payslip only
                  </button>
                ) : null}
                <button
                  type="button"
                  onClick={() => void download(payslip, true)}
                  data-track="payslips.download"
                  disabled={downloading === payslip.id}
                  className="inline-flex items-center gap-1.5 rounded-full border border-border/60 bg-card px-4 py-1.5 text-xs font-semibold text-muted-foreground transition-colors hover:text-foreground disabled:opacity-50"
                >
                  {downloading === payslip.id ? (
                    <LoaderCircle className="h-3.5 w-3.5 animate-spin" />
                  ) : (
                    <Download className="h-3.5 w-3.5" />
                  )}
                  {payslip.hasLoanStatement ? "Payslip with loan statement" : "PDF"}
                </button>
                {/* Borang PCB/TP1: the tax reliefs claimed for this month. */}
                <button
                  type="button"
                  onClick={() => void downloadTp1(payslip)}
                  data-track="payslips.tp1-download"
                  disabled={downloading === `tp1-${payslip.id}`}
                  className="inline-flex items-center gap-1.5 rounded-full border border-border/60 bg-card px-4 py-1.5 text-xs font-semibold text-muted-foreground transition-colors hover:text-foreground disabled:opacity-50"
                >
                  {downloading === `tp1-${payslip.id}` ? (
                    <LoaderCircle className="h-3.5 w-3.5 animate-spin" />
                  ) : (
                    <Download className="h-3.5 w-3.5" />
                  )}
                  TP1
                </button>
              </div>
            </div>
          </li>
        ))}
      </ul>

      {selected ? (
        <PayslipDetailModal summary={selected} onClose={() => setSelected(null)} />
      ) : null}

      {changingPassword ? (
        <ChangePayslipPasswordModal
          onClose={() => setChangingPassword(false)}
          onChanged={() => {
            setChangingPassword(false);
            setPasswordVersion((v) => v + 1);
            setPasswordSaved(true);
            // The "since" date moves to today.
            payslipsQuery.refresh();
          }}
        />
      ) : null}
    </>
  );
}

function Figure({ label, value }: { label: string; value: number }) {
  return (
    <div>
      <dt className="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
        {label}
      </dt>
      <dd className="mt-0.5 font-bold tabular-nums text-foreground">{rmWithUnit(value)}</dd>
    </div>
  );
}
