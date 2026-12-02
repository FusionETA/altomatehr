import { saveFile } from "@/shared/lib/api-client";

// The recovery kit: the code that opens a company's Payroll Vault when no
// owner can — a plain text file the owner keeps somewhere safe, offline.
// Built here in the browser from the code the server returned once; the
// server never stores it and can't show it again.
export function recoveryKitText(code: string, issuedAt: Date = new Date()): string {
  const date = issuedAt.toLocaleDateString("en-MY", { day: "numeric", month: "long", year: "numeric" });
  return [
    "AltomateHR — Payroll Vault recovery kit",
    "=======================================",
    "",
    `Issued: ${date}`,
    "",
    "Recovery code:",
    "",
    `    ${code}`,
    "",
    "What this is for",
    "----------------",
    "If every owner loses access to payroll (for example, after a forgotten",
    "password), an owner can open Payroll, choose \"Use recovery kit\", and",
    "enter this code with their current password to get access back.",
    "",
    "Keep it safe",
    "------------",
    "- Store it offline: printed in a safe, or in a password manager only",
    "  owners can open. Don't email it or leave it in Downloads.",
    "- Anyone with this code and an owner's password can read the company's",
    "  payroll.",
    "- AltomateHR does not keep a copy. If it is lost and no owner can unlock,",
    "  the payroll data can't be recovered by anyone, including AltomateHR.",
    "",
  ].join("\n");
}

export function downloadRecoveryKit(code: string) {
  const blob = new Blob([recoveryKitText(code)], { type: "text/plain;charset=utf-8" });
  saveFile({ blob, fileName: "AltomateHR Payroll Vault recovery kit.txt" });
}
