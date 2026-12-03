import { useEffect, useState } from "react";
import { Download, LoaderCircle, Lock, ShieldCheck } from "lucide-react";
import {
  BADGE,
  BUTTON,
  BUTTON_DANGER_SM,
  BUTTON_GHOST,
  BUTTON_SM,
  CARD,
  ERROR_PANEL,
  INPUT,
  LABEL,
  NOTE_PANEL,
  WARN_PANEL,
} from "@/features/payroll/lib/ui";
import { CheckBox } from "@/features/payroll/components/PayrollCheckbox";
import {
  getVaultStatus,
  giveVaultAccess,
  lockVault,
  removeVaultAccess,
  turnOffVault,
  turnOnVault,
  type VaultPerson,
  type VaultStatus,
} from "../api";
import { downloadRecoveryKit } from "../lib/recovery-kit";

// Payroll → Settings → Payslip password → Payroll Vault.
//
// Hidden entirely where the server doesn't offer the vault and it isn't on,
// so companies see nothing new until it is ready. Off: what it does, and the
// owner's turn-on. Just turned on: the recovery kit, which must be saved
// before carrying on. On: who holds a copy of the key, for owners to give,
// restore and remove; and Lock now.
export function PayrollVaultSection({ onEnabled }: { onEnabled?: () => void }) {
  const [status, setStatus] = useState<VaultStatus | null>(null);
  const [recoveryCode, setRecoveryCode] = useState<string | null>(null);

  useEffect(() => {
    getVaultStatus().then(setStatus).catch(() => setStatus(null));
  }, []);

  if (!status || (!status.available && !status.enabled)) return null;

  if (recoveryCode) {
    return (
      <RecoveryKit
        code={recoveryCode}
        onDone={() => {
          setRecoveryCode(null);
          onEnabled?.();
        }}
      />
    );
  }

  return (
    <section className={CARD}>
      <div className="flex items-start gap-3">
        <ShieldCheck aria-hidden className="mt-0.5 size-5 shrink-0 text-muted-foreground" />
        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap items-center gap-2">
            <h3 className="text-[15px] font-semibold text-foreground">Payroll Vault</h3>
            {status.enabled ? (
              <span className={`${BADGE} border-primary/30 bg-primary/5 text-primary`}>On</span>
            ) : null}
          </div>
          <p className="mt-1 text-sm text-muted-foreground">
            Keep this company's payroll encrypted with a key only its admins and owners hold. Each admin
            unlocks payroll with their own password; nobody else can read it — not other systems, and not
            AltomateHR support.
          </p>
        </div>
      </div>

      {status.enabled ? (
        <VaultOn status={status} onChange={setStatus} />
      ) : (
        <TurnOn
          status={status}
          onTurnedOn={(code, next) => {
            setStatus(next);
            setRecoveryCode(code);
          }}
        />
      )}
    </section>
  );
}

function TurnOn({
  status,
  onTurnedOn,
}: {
  status: VaultStatus;
  onTurnedOn: (recoveryCode: string, next: VaultStatus) => void;
}) {
  const [password, setPassword] = useState("");
  const [understood, setUnderstood] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const canSubmit = understood && password !== "" && !busy;

  async function submit() {
    if (!canSubmit) return;
    setBusy(true);
    setError(null);
    try {
      const result = await turnOnVault(password);
      setPassword("");
      onTurnedOn(result.recoveryCode, result.status);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not turn on the Payroll Vault.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="mt-5 space-y-5">
      <ul className="list-disc space-y-1 pl-5 text-sm text-muted-foreground">
        <li>Every admin and owner unlocks payroll with their own password, once per sign-in.</li>
        <li>A new admin can open payroll after an owner gives them access.</li>
        <li>
          Someone who resets a forgotten password needs an owner to restore their access. An owner who
          can't get in uses the recovery kit you'll download next.
        </li>
        <li>Payslip passwords are turned on with it, and stay on.</li>
        <li>Integrations (such as ABPay) and AltomateHR support can no longer read payroll.</li>
      </ul>

      <div className={WARN_PANEL}>
        If every owner loses access and the recovery kit is lost, this company's payroll can't be
        recovered — by anyone, including AltomateHR.
      </div>

      {status.turnOnBlockedReason ? (
        <p className={NOTE_PANEL}>{status.turnOnBlockedReason}</p>
      ) : (
        // Not a <form>: this sits inside the payroll settings form, and a
        // nested form would submit that one instead.
        <div className="space-y-4">
          <div className="max-w-sm">
            <label htmlFor="vault-turn-on-password" className={LABEL}>
              Your password
            </label>
            <input
              id="vault-turn-on-password"
              type="password"
              className={INPUT}
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === "Enter") {
                  e.preventDefault();
                  void submit();
                }
              }}
              autoComplete="current-password"
            />
          </div>
          <label htmlFor="vault-understood" className="flex cursor-pointer items-start gap-3 text-sm text-foreground">
            <CheckBox id="vault-understood" checked={understood} onChange={setUnderstood} />
            <span>I understand that a lost recovery kit can mean payroll that can't be recovered.</span>
          </label>
          {error ? <p className={ERROR_PANEL}>{error}</p> : null}
          <button type="button" className={BUTTON} disabled={!canSubmit} onClick={() => void submit()}>
            {busy ? <LoaderCircle aria-hidden className="size-4 animate-spin" /> : <ShieldCheck aria-hidden className="size-4" />}
            Turn on Payroll Vault
          </button>
        </div>
      )}
    </div>
  );
}

// Shown once, straight after turning on. The server keeps no copy of the
// code, so carrying on without saving it is not offered.
function RecoveryKit({ code, onDone }: { code: string; onDone: () => void }) {
  const [downloaded, setDownloaded] = useState(false);
  const [stored, setStored] = useState(false);

  return (
    <section className={CARD}>
      <div className="flex items-start gap-3">
        <ShieldCheck aria-hidden className="mt-0.5 size-5 shrink-0 text-primary" />
        <div className="min-w-0">
          <h3 className="text-[15px] font-semibold text-foreground">Payroll Vault is on. Save your recovery kit.</h3>
          <p className="mt-1 text-sm text-muted-foreground">
            This code opens payroll if every owner loses access. It's shown only now — AltomateHR doesn't
            keep a copy.
          </p>
        </div>
      </div>

      <div className="mt-5 space-y-5">
        <p className="select-all rounded-2xl border border-border bg-muted/40 px-4 py-3 text-center font-mono text-base tracking-wider text-foreground">
          {code}
        </p>
        <button
          type="button"
          className={BUTTON_GHOST}
          onClick={() => {
            downloadRecoveryKit(code);
            setDownloaded(true);
          }}
        >
          <Download aria-hidden className="size-4" />
          Download recovery kit
        </button>
        <label htmlFor="vault-kit-stored" className="flex cursor-pointer items-start gap-3 text-sm text-foreground">
          <CheckBox id="vault-kit-stored" checked={stored} onChange={setStored} />
          <span>I've stored the recovery kit somewhere safe, offline.</span>
        </label>
        <button type="button" className={BUTTON} disabled={!stored || !downloaded} onClick={onDone}>
          Done
        </button>
      </div>
    </section>
  );
}

function VaultOn({ status, onChange }: { status: VaultStatus; onChange: (next: VaultStatus) => void }) {
  const [busyId, setBusyId] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  // While the encrypt job runs, check every few seconds: the count goes down
  // as it works, and the line goes away when it's done — rather than showing
  // what it was when the page loaded.
  const jobRunning = status.jobRunning;
  useEffect(() => {
    if (!jobRunning) return;
    const timer = window.setInterval(() => {
      getVaultStatus()
        .then(onChange)
        .catch(() => {
          /* keep the last status; the next tick tries again */
        });
    }, 3000);
    return () => window.clearInterval(timer);
  }, [jobRunning, onChange]);

  async function act(id: string, run: () => Promise<VaultStatus>) {
    setBusyId(id);
    setError(null);
    try {
      onChange(await run());
    } catch (err) {
      setError(err instanceof Error ? err.message : "That didn't work.");
    } finally {
      setBusyId(null);
    }
  }

  async function lockNow() {
    setBusyId("lock");
    try {
      await lockVault();
      // The page goes back behind the unlock card.
      window.location.reload();
    } finally {
      setBusyId(null);
    }
  }

  return (
    <div className="mt-5 space-y-5">
      {status.jobRunning ? (
        <p className={`${NOTE_PANEL} flex items-center gap-2`}>
          <LoaderCircle aria-hidden className="size-4 animate-spin" />
          Encrypting this company's existing payroll
          {status.rowsLeft > 0
            ? ` — ${status.rowsLeft.toLocaleString()} ${status.rowsLeft === 1 ? "record" : "records"} left`
            : ""}
          . Payroll works as normal meanwhile.
        </p>
      ) : null}

      {status.isOwner ? (
        <div className="overflow-x-auto">
          <table className="w-full text-sm">
            <thead>
              <tr className="border-b border-border text-left text-xs text-muted-foreground">
                <th className="py-2 pr-3 font-medium">Admin</th>
                <th className="py-2 pr-3 font-medium">Access</th>
                <th className="py-2 font-medium">
                  <span className="sr-only">Actions</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {status.people.map((person) => (
                <PersonRow
                  key={person.userId}
                  person={person}
                  busy={busyId === person.userId}
                  onGive={() => act(person.userId, () => giveVaultAccess(person.userId))}
                  onRemove={() => act(person.userId, () => removeVaultAccess(person.userId))}
                />
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="text-sm text-muted-foreground">
          Owners give and restore access. Ask one if a colleague can't open payroll.
        </p>
      )}

      {error ? <p className={ERROR_PANEL}>{error}</p> : null}

      <button type="button" className={BUTTON_GHOST} disabled={busyId === "lock"} onClick={lockNow}>
        <Lock aria-hidden className="size-4" />
        Lock payroll now
      </button>

      {status.isOwner ? <TurnOff onTurningOff={() => window.location.reload()} /> : null}
    </div>
  );
}

// Owner only. Decrypts every figure (a background job; payroll is locked for
// everyone until it finishes), then deletes the keys and the recovery kit.
// Not a <form>: this sits inside the payroll settings form.
function TurnOff({ onTurningOff }: { onTurningOff: () => void }) {
  const [open, setOpen] = useState(false);
  const [password, setPassword] = useState("");
  const [understood, setUnderstood] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const canSubmit = understood && password !== "" && !busy;

  async function submit() {
    if (!canSubmit) return;
    setBusy(true);
    setError(null);
    try {
      await turnOffVault(password);
      onTurningOff();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not turn off the Payroll Vault.");
      setBusy(false);
    }
  }

  if (!open) {
    return (
      <div className="border-t border-border/60 pt-5">
        <button type="button" className={BUTTON_DANGER_SM} onClick={() => setOpen(true)}>
          Turn off Payroll Vault…
        </button>
      </div>
    );
  }

  return (
    <div className="space-y-4 border-t border-border/60 pt-5">
      <h4 className="text-sm font-semibold text-foreground">Turn off Payroll Vault</h4>
      <ul className="list-disc space-y-1 pl-5 text-sm text-muted-foreground">
        <li>Every payroll figure is decrypted and stored normally again.</li>
        <li>Payroll is locked for everyone until that finishes — usually a few minutes.</li>
        <li>The keys and the recovery kit are then deleted; the old recovery code stops working.</li>
        <li>Database backups taken while it was on stay encrypted with the deleted key.</li>
        <li>Payslip passwords stay on; you can turn them off afterwards.</li>
      </ul>
      <div className="max-w-sm">
        <label htmlFor="vault-turn-off-password" className={LABEL}>
          Your password
        </label>
        <input
          id="vault-turn-off-password"
          type="password"
          className={INPUT}
          value={password}
          onChange={(e) => setPassword(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === "Enter") {
              e.preventDefault();
              void submit();
            }
          }}
          autoComplete="current-password"
        />
      </div>
      <label htmlFor="vault-turn-off-understood" className="flex cursor-pointer items-start gap-3 text-sm text-foreground">
        <CheckBox id="vault-turn-off-understood" checked={understood} onChange={setUnderstood} />
        <span>Turn off encryption for this company's payroll.</span>
      </label>
      {error ? <p className={ERROR_PANEL}>{error}</p> : null}
      <div className="flex flex-wrap gap-3">
        <button type="button" className={BUTTON_DANGER_SM} disabled={!canSubmit} onClick={() => void submit()}>
          {busy ? <LoaderCircle aria-hidden className="size-3.5 animate-spin" /> : null}
          Turn off
        </button>
        <button type="button" className={BUTTON_GHOST} onClick={() => setOpen(false)} disabled={busy}>
          Cancel
        </button>
      </div>
    </div>
  );
}

const ACCESS_LABEL: Record<VaultPerson["access"], string> = {
  GRANTED: "Has access",
  WAITING: "Waiting for access",
  NONE: "Hasn't opened payroll yet",
};

function PersonRow({
  person,
  busy,
  onGive,
  onRemove,
}: {
  person: VaultPerson;
  busy: boolean;
  onGive: () => void;
  onRemove: () => void;
}) {
  return (
    <tr className="border-b border-border/60 last:border-0">
      <td className="py-3 pr-3">
        <div className="font-medium text-foreground">{person.name || person.email}</div>
        <div className="text-xs text-muted-foreground">
          {person.role} · {person.email}
        </div>
      </td>
      <td className="py-3 pr-3 text-muted-foreground">{ACCESS_LABEL[person.access]}</td>
      <td className="py-3 text-right">
        {person.access === "WAITING" ? (
          <button type="button" className={BUTTON_SM} disabled={busy} onClick={onGive}>
            {busy ? <LoaderCircle aria-hidden className="size-3.5 animate-spin" /> : null}
            Give access
          </button>
        ) : person.access === "GRANTED" && !person.isYou ? (
          <button type="button" className={BUTTON_DANGER_SM} disabled={busy} onClick={onRemove}>
            Remove
          </button>
        ) : null}
      </td>
    </tr>
  );
}
