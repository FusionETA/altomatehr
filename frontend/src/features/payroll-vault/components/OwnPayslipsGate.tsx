import { useCallback, useEffect, useState, type FormEvent, type ReactNode } from "react";
import { KeyRound, LoaderCircle, LockKeyhole } from "lucide-react";
import { BUTTON, CARD, ERROR_PANEL, INPUT, LABEL } from "@/features/payroll/lib/ui";
import { getOwnPayslipsVault, unlockOwnPayslips } from "../api";

// Around an employee's own Payslips page. A company without the Payroll Vault
// — every company until one turns it on — shows the page as before. With it,
// the employee's payslips open with their own key, which signing in with
// their password opens for the session; when it isn't open (a restart, a long
// idle, an SSO sign-in) they're asked for their password here first.
export function OwnPayslipsGate({ children }: { children: ReactNode }) {
  const [locked, setLocked] = useState<boolean | null>(null);

  const load = useCallback(() => {
    getOwnPayslipsVault()
      .then((s) => setLocked(s.locked))
      // Never block the page over the check itself.
      .catch(() => setLocked(false));
  }, []);

  useEffect(load, [load]);

  if (locked === null) return null;
  if (!locked) return <>{children}</>;
  return <UnlockOwnPayslips onUnlocked={() => setLocked(false)} />;
}

function UnlockOwnPayslips({ onUnlocked }: { onUnlocked: () => void }) {
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const result = await unlockOwnPayslips(password);
      setPassword("");
      if (!result.locked) onUnlocked();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not open your payslips.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className={`${CARD} mx-auto max-w-xl`}>
      <div className="flex items-start gap-3">
        <LockKeyhole aria-hidden className="mt-0.5 size-5 shrink-0 text-muted-foreground" />
        <div className="min-w-0">
          <h2 className="text-[15px] font-semibold text-foreground">Your payslips are encrypted</h2>
          <p className="mt-1 text-sm text-muted-foreground">
            Your company keeps payroll encrypted. Enter your AltomateHR password to open your payslips on
            this device.
          </p>
        </div>
      </div>
      <form className="mt-5 space-y-4" onSubmit={submit}>
        <div>
          <label htmlFor="own-payslips-password" className={LABEL}>
            Your password
          </label>
          <input
            id="own-payslips-password"
            type="password"
            className={INPUT}
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            autoComplete="current-password"
            required
          />
        </div>
        {error ? <p className={ERROR_PANEL}>{error}</p> : null}
        <button type="submit" className={BUTTON} disabled={busy}>
          {busy ? <LoaderCircle aria-hidden className="size-4 animate-spin" /> : <KeyRound aria-hidden className="size-4" />}
          Open my payslips
        </button>
      </form>
    </section>
  );
}
