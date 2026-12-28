import { createContext, useContext, type ReactNode } from "react";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";
import { Switch } from "@/shared/components/ui/switch";

export const NONE = "__none__";

const INPUT =
  "h-11 w-full rounded-2xl border border-border bg-card px-4 text-sm text-foreground shadow-sm outline-none transition focus-visible:ring-2 focus-visible:ring-primary";

// The parts every profile section is built from.
//
// Shared so five sections of a 67-field form can't drift into five slightly
// different label sizes and input heights — the thing that makes a long form
// feel unfinished even when every field works.

// A titled block within a section. Sub-grouping is what makes 13 statutory
// fields readable: EPF, SOCSO and income tax are separate concerns that happen
// to live on one record.
export function Group({
  title,
  hint,
  children,
  columns = 2,
}: {
  title: string;
  hint?: string;
  children: ReactNode;
  columns?: 1 | 2 | 3;
}) {
  const cols =
    columns === 3 ? "sm:grid-cols-3" : columns === 1 ? "grid-cols-1" : "sm:grid-cols-2";
  return (
    <section className="rounded-2xl border border-border/60 bg-surface-low/40 p-4 sm:p-5">
      <h3 className="text-sm font-black text-foreground">{title}</h3>
      {hint ? <p className="mt-0.5 text-xs text-muted-foreground">{hint}</p> : null}
      <div className={`mt-4 grid gap-4 ${cols}`}>{children}</div>
    </section>
  );
}

// Which fields in the current section are required, and which of those are
// still empty — keyed by label. Provided once around a section rather than
// threaded into each Field, so the marks come from the SAME rules as the tab
// badges and the "Still needed here" banner, and a field can't be flagged in
// one place and not the other.
type RequiredFields = { required: ReadonlySet<string>; missing: ReadonlySet<string> };
const RequiredFieldsContext = createContext<RequiredFields | null>(null);

export function RequiredFieldsProvider({
  required,
  missing,
  children,
}: {
  required: readonly string[];
  missing: readonly string[];
  children: ReactNode;
}) {
  return (
    <RequiredFieldsContext.Provider
      value={{ required: new Set(required), missing: new Set(missing) }}
    >
      {children}
    </RequiredFieldsContext.Provider>
  );
}

// An empty required field's control, outlined red whatever kind it is: a text
// or number input, a picker (Radix renders a combobox button), or a tri-state.
const MISSING_CONTROL =
  "[&_input]:border-destructive [&_button[role=combobox]]:border-destructive [&_[data-tri]]:ring-2 [&_[data-tri]]:ring-destructive/60";

export function Field({
  label,
  hint,
  span,
  locked,
  error,
  children,
}: {
  label: string;
  hint?: string;
  /** Full-width inside its grid. */
  span?: boolean;
  /** Shows a "Locked" pill next to the label — for computed, read-only values. */
  locked?: boolean;
  /** Outlines the control red and says what's wrong (blocks saving upstream). */
  error?: string | null;
  children: ReactNode;
}) {
  const marks = useContext(RequiredFieldsContext);
  const required = marks?.required.has(label) ?? false;
  const missing = marks?.missing.has(label) ?? false;

  return (
    <label
      // Lets a link from elsewhere (a payroll run's missing fields) land on
      // this field — see features/employees/lib/profile-link.ts.
      data-field={label}
      className={`grid gap-1.5 ${span ? "sm:col-span-full" : ""} ${missing || error ? MISSING_CONTROL : ""}`}
    >
      <span className="text-xs font-bold uppercase tracking-[0.14em] text-muted-foreground">
        {label}
        {required ? (
          <span className="ml-0.5 text-destructive" aria-hidden>
            *
          </span>
        ) : null}
        {locked ? (
          <span className="ml-1.5 rounded border border-border/70 bg-muted px-1.5 py-px align-middle text-[9px] font-semibold normal-case tracking-wide text-muted-foreground">
            Locked
          </span>
        ) : null}
      </span>
      {children}
      {/* Inside the <label>, so a screen reader announces it with the field. */}
      {error ? (
        <span className="text-xs font-medium text-destructive">{error}</span>
      ) : missing ? (
        <span className="text-xs font-medium text-destructive">Required</span>
      ) : null}
      {hint ? <span className="text-xs text-muted-foreground">{hint}</span> : null}
    </label>
  );
}

/** A read-only value the admin can't edit directly — computed from other
 * fields (age, nationality, EPF branch) rather than entered. Pair with
 * `Field`'s `locked` prop for the badge. */
export function LockedValue({ value }: { value: string }) {
  return (
    <div className="flex h-11 w-full items-center rounded-2xl border border-border bg-muted/40 px-4 text-sm text-foreground shadow-sm">
      {value}
    </div>
  );
}

export function Text({
  value,
  onChange,
  type = "text",
  placeholder,
  maxLength,
}: {
  value: string | null;
  onChange: (value: string | null) => void;
  type?: "text" | "email" | "date" | "tel" | "month";
  placeholder?: string;
  maxLength?: number;
}) {
  return (
    <input
      type={type}
      placeholder={placeholder}
      maxLength={maxLength}
      // Dates arrive as ISO datetimes; <input type="date"> wants yyyy-MM-dd and
      // <input type="month"> yyyy-MM. A month is saved as its first day.
      value={
        type === "date"
          ? (value ?? "").slice(0, 10)
          : type === "month"
            ? (value ?? "").slice(0, 7)
            : (value ?? "")
      }
      onChange={(e) =>
        onChange(type === "month" && e.target.value ? `${e.target.value}-01` : e.target.value || null)
      }
      className={INPUT}
    />
  );
}

// Money, with the unit shown rather than assumed. Everything is ringgit today.
export function Money({
  value,
  onChange,
}: {
  value: number | null;
  onChange: (value: number | null) => void;
}) {
  return (
    <div className="relative">
      <span className="pointer-events-none absolute left-4 top-1/2 -translate-y-1/2 text-sm font-semibold text-muted-foreground">
        RM
      </span>
      <input
        type="number"
        min={0}
        step="0.01"
        value={value ?? ""}
        onChange={(e) => onChange(e.target.value === "" ? null : Number(e.target.value))}
        className={`${INPUT} pl-11 text-right tabular-nums`}
      />
    </div>
  );
}

// A rate in WHOLE percent: 9 means 9%.
//
// That is the unit the API stores and the EPF calculator reads (it divides by
// 100 itself), the unit the employee import writes, and the unit the previous
// system's data arrived in. Converting here to a fraction saved a typed 9% as
// 0.09 — which the calculator then applied as 0.09% of wages — and showed a
// migrated 9% as 900%.
export function Percent({
  value,
  onChange,
}: {
  value: number;
  onChange: (value: number) => void;
}) {
  return (
    <div className="relative">
      <input
        type="number"
        min={0}
        max={100}
        step="0.5"
        value={round2(value)}
        onChange={(e) => onChange(Number(e.target.value || 0))}
        className={`${INPUT} pr-9 text-right tabular-nums`}
      />
      <span className="pointer-events-none absolute right-4 top-1/2 -translate-y-1/2 text-sm font-semibold text-muted-foreground">
        %
      </span>
    </div>
  );
}

function round2(n: number) {
  return Math.round(n * 100) / 100;
}

export function Picker<T extends string>({
  value,
  onChange,
  options,
  placeholder,
  allowNone = false,
  noneLabel = "Not set",
  disabled = false,
}: {
  value: T | null;
  onChange: (value: T | null) => void;
  // A node, not only text, so an option can carry a tag (the default policy).
  options: { value: T; label: ReactNode; disabled?: boolean }[];
  placeholder?: string;
  allowNone?: boolean;
  noneLabel?: string;
  disabled?: boolean;
}) {
  return (
    <Select
      value={value ?? NONE}
      onValueChange={(v) => onChange(v === NONE ? null : (v as T))}
      disabled={disabled}
    >
      <SelectTrigger className="h-11 bg-card">
        <SelectValue placeholder={placeholder} />
      </SelectTrigger>
      <SelectContent>
        {allowNone ? <SelectItem value={NONE}>{noneLabel}</SelectItem> : null}
        {options.map((o) => (
          <SelectItem key={o.value} value={o.value} disabled={o.disabled}>
            {o.label}
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  );
}

// A switch reads better than a checkbox for "does this apply", and the
// consequence line matters: several of these change what payroll deducts.
export function Toggle({
  label,
  hint,
  checked,
  onChange,
  disabled = false,
}: {
  label: string;
  hint?: string;
  checked: boolean;
  onChange: (value: boolean) => void;
  disabled?: boolean;
}) {
  return (
    <label
      className={`flex items-start justify-between gap-3 rounded-2xl border border-border/60 bg-card px-4 py-3 transition ${
        disabled ? "cursor-not-allowed opacity-70" : "cursor-pointer hover:border-primary/30"
      }`}
    >
      <span className="min-w-0">
        <span className="block text-sm font-bold text-foreground">{label}</span>
        {hint ? <span className="mt-0.5 block text-xs text-muted-foreground">{hint}</span> : null}
      </span>
      <Switch
        checked={checked}
        onCheckedChange={onChange}
        disabled={disabled}
        className="mt-0.5 shrink-0"
      />
    </label>
  );
}

// Tri-state, because "we don't know yet" and "no" are different answers for a
// spouse's employment — and one of them affects the employee's PCB.
export function TriToggle({
  label,
  value,
  onChange,
}: {
  label: string;
  value: boolean | null;
  onChange: (value: boolean | null) => void;
}) {
  const options: { value: string; label: string }[] = [
    { value: NONE, label: "Unknown" },
    { value: "yes", label: "Yes" },
    { value: "no", label: "No" },
  ];
  return (
    <Field label={label}>
      <div data-tri className="flex gap-1 rounded-full bg-muted p-1">
        {options.map((o) => {
          const active =
            (o.value === NONE && value === null) ||
            (o.value === "yes" && value === true) ||
            (o.value === "no" && value === false);
          return (
            <button
              key={o.value}
              type="button"
              onClick={() => onChange(o.value === NONE ? null : o.value === "yes")}
              className={`flex-1 rounded-full px-3 py-2 text-xs font-bold transition ${
                active ? "bg-card text-primary shadow-sm" : "text-muted-foreground hover:text-foreground"
              }`}
            >
              {o.label}
            </button>
          );
        })}
      </div>
    </Field>
  );
}

// A plain whole number (a child's age, a count). Not money, not a percentage.
export function Num({
  value,
  onChange,
  min = 0,
  max,
  placeholder,
}: {
  value: number | null;
  onChange: (value: number | null) => void;
  min?: number;
  max?: number;
  placeholder?: string;
}) {
  return (
    <input
      type="number"
      min={min}
      max={max}
      step="1"
      placeholder={placeholder}
      value={value ?? ""}
      onChange={(e) => onChange(e.target.value === "" ? null : Number(e.target.value))}
      className={`${INPUT} text-right tabular-nums`}
    />
  );
}

/** One row of a repeating list, with its own remove control. */
export function RepeaterRow({
  onRemove,
  removeLabel,
  children,
}: {
  onRemove: () => void;
  removeLabel: string;
  children: ReactNode;
}) {
  return (
    <div className="rounded-2xl border border-border/60 bg-card p-4">
      <div className="grid gap-4 sm:grid-cols-2">{children}</div>
      <button
        type="button"
        onClick={onRemove}
        className="mt-3 text-xs font-bold text-destructive transition hover:underline"
      >
        {removeLabel}
      </button>
    </div>
  );
}

/** A titled block whose children are stacked rows rather than a field grid. */
export function Stack({
  title,
  hint,
  children,
  action,
}: {
  title: string;
  hint?: string;
  children: ReactNode;
  action?: ReactNode;
}) {
  return (
    <section className="rounded-2xl border border-border/60 bg-surface-low/40 p-4 sm:p-5">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 className="text-sm font-black text-foreground">{title}</h3>
          {hint ? <p className="mt-0.5 text-xs text-muted-foreground">{hint}</p> : null}
        </div>
        {action}
      </div>
      <div className="mt-4 space-y-3">{children}</div>
    </section>
  );
}
