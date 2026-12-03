import { useState, type FormEvent } from "react";
import { Clock, KeyRound, LoaderCircle, LockKeyhole } from "lucide-react";
import { BUTTON, CARD, ERROR_PANEL, HINT, INPUT, LABEL, LINK_BUTTON, NOTE_PANEL } from "@/features/payroll/lib/ui";
import { getVaultStatus, recoverVault, unlockVault, type VaultStatus } from "../api";

// What a vault company's admin sees in place of Payroll until they unlock it
// for this sign-in. Three states:
//   · has access → enter your password, unlock;
//   · waiting   → an owner has to give (or restore) access first;
//   · an owner who can't unlock → the recovery kit.
export function UnlockPayroll({
  status,
  onChange,
}: {
  status: VaultStatus;
  onChange: (next: VaultStatus) => void;
}) {
  const [mode, setMode] = useState<"password" | "recovery">("password");
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const waiting = status.myAccess === "WAITING";

  if (status.turningOff) {
    return (
      <section className={`${CARD} mx-auto max-w-xl`}>
        <div className="flex items-start gap-3">
          <LoaderCircle aria-hidden className="mt-0.5 size-5 shrink-0 animate-spin text-muted-foreground" />
          <div className="min-w-0">
            <h2 className="text-[15px] font-semibold text-foreground">The Payroll Vault is being turned off</h2>
            <p className="mt-1 text-sm text-muted-foreground">
              Payroll is being decrypted
              {status.rowsLeft > 0 ? ` — ${status.rowsLeft.toLocaleString()} records left` : ""}. It opens
              again here when that's done.
            </p>
            {!status.jobRunning ? (
              <p className={`${NOTE_PANEL} mt-4`}>
                {status.support
                  ? "Paused (the server restarted). It starts again when one of the company's admins or owners with access unlocks payroll — support can't."
                  : "Paused (the server restarted). An admin or owner with access unlocking payroll below starts it again."}
              </p>
            ) : null}
          </div>
        </div>
        {!status.jobRunning && !status.support ? <ResumeForm status={status} onChange={onChange} /> : null}
      </section>
    );
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const next = mode === "recovery" ? await recoverVault(code, password) : await unlockVault(password);
      setPassword("");
      setCode("");
      onChange(next);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not unlock payroll.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className={`${CARD} mx-auto max-w-xl`}>
      <div className="flex items-start gap-3">
        <LockKeyhole aria-hidden className="mt-0.5 size-5 shrink-0 text-muted-foreground" />
        <div className="min-w-0">
          <h2 className="text-[15px] font-semibold text-foreground">Payroll is locked</h2>
          <p className="mt-1 text-sm text-muted-foreground">
            This company keeps its payroll encrypted. Enter your AltomateHR password to open it on this
            device. It locks again after 30 minutes without use, when you sign out, or after 12 hours.
          </p>
        </div>
      </div>

      {waiting && mode === "password" ? (
        <div className={`${NOTE_PANEL} mt-5 flex items-start gap-3`}>
          <Clock aria-hidden className="mt-0.5 size-4 shrink-0" />
          <p>
            You're set up. An owner now needs to give you access in Payroll → Settings → Payslip
            password → Payroll Vault. If you've just reset your password, they need to restore it.
            {status.isOwner ? " As an owner, you can also use the recovery kit below." : ""}
          </p>
        </div>
      ) : null}

      <form className="mt-5 space-y-4" onSubmit={submit}>
        {mode === "recovery" ? (
          <div>
            <label htmlFor="vault-recovery-code" className={LABEL}>
              Recovery code
            </label>
            <input
              id="vault-recovery-code"
              className={`${INPUT} font-mono uppercase tracking-wider`}
              value={code}
              onChange={(e) => setCode(e.target.value)}
              placeholder="XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX"
              autoComplete="off"
              spellCheck={false}
              required
            />
            <p className={HINT}>From the recovery kit saved when the vault was turned on.</p>
          </div>
        ) : null}

        <div>
          <label htmlFor="vault-password" className={LABEL}>
            Your password
          </label>
          <input
            id="vault-password"
            type="password"
            className={INPUT}
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            autoComplete="current-password"
            required
          />
        </div>

        {error ? <p className={ERROR_PANEL}>{error}</p> : null}

        <div className="flex flex-wrap items-center gap-4">
          <button type="submit" className={BUTTON} disabled={busy}>
            {busy ? <LoaderCircle aria-hidden className="size-4 animate-spin" /> : <KeyRound aria-hidden className="size-4" />}
            {mode === "recovery" ? "Use recovery kit" : waiting ? "Check again" : "Unlock payroll"}
          </button>
          {status.isOwner ? (
            <button
              type="button"
              className={LINK_BUTTON}
              onClick={() => {
                setMode(mode === "recovery" ? "password" : "recovery");
                setError(null);
              }}
            >
              {mode === "recovery" ? "Back to password" : "Use recovery kit"}
            </button>
          ) : null}
        </div>
      </form>
    </section>
  );
}

// Restarts a turn-off the server interrupted: unlocking hands the decrypt
// job a key again (PayrollVaultService.UnlockAsync).
function ResumeForm({ status, onChange }: { status: VaultStatus; onChange: (next: VaultStatus) => void }) {
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await unlockVault(password);
      setPassword("");
      onChange({ ...status, ...(await getVaultStatus()) });
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not start it again.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <form className="mt-5 space-y-4" onSubmit={submit}>
      <div>
        <label htmlFor="vault-resume-password" className={LABEL}>
          Your password
        </label>
        <input
          id="vault-resume-password"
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
        Start again
      </button>
    </form>
  );
}
