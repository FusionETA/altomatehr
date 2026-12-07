namespace AltomateHR.Api.Modules.PayrollVault;

// On a payroll READ that is safe to show support in a Payroll Vault company
// they can't unlock: a list or a screen's data, never a file, a password or a
// download. Support mode can never hold the company's key, so the rows load
// with their protected figures left sealed (0s / empties) and the screen shows
// them hidden. Everything without this mark stays refused for support
// (RequiresUnlockedVaultAttribute) — changes, files, payslip PDFs, passwords,
// portal logins, Xero — because a file built from the empties would be a
// document of wrong figures, and a change can't be made without the figures.
//
// Only for support: an admin who hasn't unlocked still gets the unlock card,
// since they can open the real figures with their password.
[AttributeUsage(AttributeTargets.Method)]
public sealed class SupportCanViewAttribute : Attribute;
