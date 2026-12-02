import { LockKeyhole } from "lucide-react";

// For a company with the Payroll Vault on, while this admin hasn't unlocked
// payroll: the profile's salary, allowances, bank account and
// previous-employer figures can't be read, so they are shown as locked —
// never as empty fields that look like "not set". Saving the profile leaves
// them as they are on file.
export function PayrollLockedNote() {
  return (
    <p className="flex items-start gap-2 rounded-2xl border border-border bg-muted/40 px-4 py-3 text-sm text-muted-foreground">
      <LockKeyhole aria-hidden className="mt-0.5 size-4 shrink-0" />
      <span>
        Payroll is locked. Salary, allowances, bank account number and previous-employer figures are
        hidden — unlock payroll on the Payroll page to see or change them.
      </span>
    </p>
  );
}

// In place of one protected field's input.
export function PayrollLockedValue() {
  return (
    <span className="inline-flex h-11 items-center gap-2 text-sm text-muted-foreground">
      <LockKeyhole aria-hidden className="size-4" />
      Locked
    </span>
  );
}
