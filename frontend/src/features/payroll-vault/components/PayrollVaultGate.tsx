import { useCallback, useEffect, useState, type ReactNode } from "react";
import { LockKeyhole } from "lucide-react";
import { CARD } from "@/features/payroll/lib/ui";
import { onLocked } from "@/shared/lib/api-client";
import { TableSkeleton } from "@/features/payroll/components/TableSkeleton";
import { getVaultStatus, type VaultStatus } from "../api";
import { UnlockPayroll } from "./UnlockPayroll";

// Around the Payroll page. A company without the vault — every company until
// one turns it on — sees its payroll exactly as before. With it on, the page
// stays behind the unlock card until this sign-in has unlocked it; and when
// the unlock runs out mid-session (a 423 from any payroll call), the card
// comes back instead of a page of errors.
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

  if (failed) return <>{children}</>;
  if (!status) return <TableSkeleton columns={4} label="Loading payroll" />;
  if (status.enabled && !status.unlocked) {
    // Turning off: everyone, support included, sees the progress card — the
    // payroll opens for them too once it's decrypted.
    return status.support && !status.turningOff
      ? <SupportCantUnlock />
      : <UnlockPayroll status={status} onChange={setStatus} />;
  }
  return <>{children}</>;
}

// Support mode in a Payroll Vault company: the figures are encrypted with a
// key only the company's admins and owners hold, and support can never
// unlock them — so no password box, just what's going on.
function SupportCantUnlock() {
  return (
    <section className={`${CARD} mx-auto max-w-xl`}>
      <div className="flex items-start gap-3">
        <LockKeyhole aria-hidden className="mt-0.5 size-5 shrink-0 text-muted-foreground" />
        <div className="min-w-0">
          <h2 className="text-[15px] font-semibold text-foreground">This company's payroll is encrypted</h2>
          <p className="mt-1 text-sm text-muted-foreground">
            It uses the Payroll Vault: payroll can only be opened by the company's own admins and owners,
            with their passwords. Support can't open it. Employees, attendance, leave and claims are still
            available.
          </p>
        </div>
      </div>
    </section>
  );
}
