import { useCallback, useEffect, useState, type ReactNode } from "react";
import { EyeOff, LockKeyhole } from "lucide-react";
import { CARD } from "@/features/payroll/lib/ui";
import { onLocked } from "@/shared/lib/api-client";
import { TableSkeleton } from "@/features/payroll/components/TableSkeleton";
import { getVaultStatus, type VaultStatus } from "../api";
import { UnlockPayroll } from "./UnlockPayroll";
import { PayrollSupportViewContext, setPayrollFiguresHidden } from "../lib/support-view";

// Around the Payroll page. A company without the vault — every company until
// one turns it on — sees its payroll exactly as before. With it on, the page
// stays behind the unlock card until this sign-in has unlocked it; and when
// the unlock runs out mid-session (a 423 from any payroll call), the card
// comes back instead of a page of errors.
//
// Support mode can never unlock, so it gets payroll READ-ONLY instead: the
// page itself, every amount hidden and no buttons that change or download
// anything (lib/support-view.ts).
export function PayrollVaultGate({ children }: { children: ReactNode }) {
  const [status, setStatus] = useState<VaultStatus | null>(null);
  const [failed, setFailed] = useState(false);

  const load = useCallback(() => {
    getVaultStatus()
      .then((next) => {
        setStatus(next);
        setFailed(false);
      })
      // The status read failing must not take payroll down with it: carry on
      // as before, and let payroll's own calls say what's wrong.
      .catch(() => setFailed(true));
  }, []);

  useEffect(load, [load]);

  // While it is being turned off, check every few seconds: payroll opens
  // again by itself when the decrypt job is done.
  const turningOff = status?.turningOff ?? false;
  useEffect(() => {
    if (!turningOff) return;
    const timer = window.setInterval(load, 5000);
    return () => window.clearInterval(timer);
  }, [turningOff, load]);

  useEffect(
    () =>
      onLocked((code) => {
        if (code === "payroll_vault_locked") load();
      }),
    [load],
  );

  const supportView = Boolean(
    status?.enabled && !status.unlocked && status.support && !status.turningOff,
  );
  // Set during render, before the page below renders its amounts with rm().
  setPayrollFiguresHidden(supportView);
  useEffect(() => () => setPayrollFiguresHidden(false), []);

  if (failed) return <>{children}</>;
  if (!status) return <TableSkeleton columns={4} label="Loading payroll" />;
  if (supportView) {
    return (
      <PayrollSupportViewContext.Provider value>
        <div className="space-y-6">
          <SupportViewNote />
          {children}
        </div>
      </PayrollSupportViewContext.Provider>
    );
  }
  // Turning off: everyone, support included, sees the progress card — the
  // payroll opens for them too once it's decrypted.
  if (status.enabled && !status.unlocked) return <UnlockPayroll status={status} onChange={setStatus} />;
  return <>{children}</>;
}

// Above the read-only page, so nobody reads a hidden amount as a missing one.
function SupportViewNote() {
  return (
    <section className={CARD}>
      <div className="flex items-start gap-3">
        <LockKeyhole aria-hidden className="mt-0.5 size-5 shrink-0 text-muted-foreground" />
        <div className="min-w-0">
          <h2 className="flex items-center gap-2 text-[15px] font-semibold text-foreground">
            Support view: amounts hidden
            <EyeOff aria-hidden className="size-4 text-muted-foreground" />
          </h2>
          <p className="mt-1 text-sm text-muted-foreground">
            This company keeps its payroll encrypted with the Payroll Vault, and only its own admins
            and owners can open it. You can see the runs, who is in them and the settings, but not
            any amount or bank account, and you can't change or download anything here.
          </p>
        </div>
      </div>
    </section>
  );
}
