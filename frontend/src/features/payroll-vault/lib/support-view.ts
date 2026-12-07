import { createContext, useContext } from "react";

// Support mode in a Payroll Vault company. Support can never unlock it, so
// payroll opens read-only: the runs, who is in them and the settings show as
// normal, every money figure shows as hidden, and nothing can be changed or
// downloaded (the server refuses those for support anyway — "payroll_support_
// view_only"). What the server sends in place of figures are the 0s a locked
// row holds, so they must never be shown as amounts.
//
// Two switches, set together by PayrollVaultGate:
//   · the context, for components that hide their buttons;
//   · a module flag for rm(), the one money formatter, which is a plain
//     function called from everywhere and can't read a context.
export const PayrollSupportViewContext = createContext(false);

export const usePayrollSupportView = () => useContext(PayrollSupportViewContext);

let figuresHidden = false;

export function setPayrollFiguresHidden(hidden: boolean) {
  figuresHidden = hidden;
}

export const payrollFiguresHidden = () => figuresHidden;

// What a hidden amount reads as.
export const HIDDEN_FIGURE = "••••••";
