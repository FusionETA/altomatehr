import { apiDelete, apiGetFresh, apiPost, refreshVaultKeys } from "@/shared/lib/api-client";
import { clear as clearApiCache } from "@/shared/lib/api-cache";

// The Payroll Vault: a company's payroll figures kept encrypted with a key
// only its admins and owners hold, unlocked per sign-in with their password.
// See PLAN.md "Payroll Vault".

// NONE: never opened the vault. WAITING: has a key pair, waiting for an owner
// to give (or, after a password reset, restore) access. GRANTED: can unlock.
export type VaultAccess = "NONE" | "WAITING" | "GRANTED";

export type VaultPerson = {
  userId: string;
  name: string;
  email: string;
  role: string;
  access: VaultAccess;
  accessGrantedAt: string | null;
  isYou: boolean;
};

export type VaultStatus = {
  available: boolean;
  enabled: boolean;
  isOwner: boolean;
  // Support mode: payroll can't be unlocked at all — no password box.
  support: boolean;
  turnOnBlockedReason: string | null;
  myAccess: VaultAccess;
  unlocked: boolean;
  // Being turned off: payroll is locked for everyone until the figures are
  // decrypted. rowsLeft / jobRunning: the encrypt (on) or decrypt (turning
  // off) job's progress; rowsLeft is only counted while there is a job.
  turningOff: boolean;
  rowsLeft: number;
  jobRunning: boolean;
  people: VaultPerson[];
};

// Never cached: "unlocked" is about this moment, and a stale yes would show a
// page full of locked errors.
//
// Locked → first one silent refresh (refreshVaultKeys): after a deploy that
// brings this session's keys back with no password.
export async function getVaultStatus(): Promise<VaultStatus> {
  const status = await apiGetFresh<VaultStatus>("/payroll/vault");
  const locked = status.enabled && !status.unlocked && !status.turningOff && !status.support;
  return locked && (await refreshVaultKeys()) ? apiGetFresh<VaultStatus>("/payroll/vault") : status;
}

export const turnOnVault = (password: string) =>
  apiPost<{ recoveryCode: string; status: VaultStatus }>("/payroll/vault/turn-on", { password });

export const turnOffVault = (password: string) =>
  apiPost<VaultStatus>("/payroll/vault/turn-off", { password });

export const unlockVault = (password: string) =>
  apiPost<VaultStatus>("/payroll/vault/unlock", { password });

// Locking also drops every cached payroll answer, so nothing read while
// unlocked stays on screen.
export async function lockVault() {
  await apiPost<void>("/payroll/vault/lock");
  clearApiCache();
}

export const giveVaultAccess = (userId: string) =>
  apiPost<VaultStatus>(`/payroll/vault/access/${encodeURIComponent(userId)}`);

export const removeVaultAccess = (userId: string) =>
  apiDelete<VaultStatus>(`/payroll/vault/access/${encodeURIComponent(userId)}`);

export const recoverVault = (recoveryCode: string, password: string) =>
  apiPost<VaultStatus>("/payroll/vault/recover", { recoveryCode, password });

// ─── An employee's own payslips ──────────────────────────────────────────

// Locked: the company has the vault and the caller's own key isn't open this
// session (after a restart, a long idle, or an SSO sign-in).
// Locked → one silent refresh first, as for the admin's status above.
export async function getOwnPayslipsVault(): Promise<{ locked: boolean }> {
  const status = await apiGetFresh<{ locked: boolean }>("/payslips/vault");
  return status.locked && (await refreshVaultKeys()) ? apiGetFresh<{ locked: boolean }>("/payslips/vault") : status;
}

export async function unlockOwnPayslips(password: string) {
  const result = await apiPost<{ locked: boolean }>("/payslips/vault/unlock", { password });
  clearApiCache();   // payslips read while locked must be read again
  return result;
}

