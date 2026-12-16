import { type FormEvent, useState } from "react";
import { createPortal } from "react-dom";
import { LoaderCircle, X } from "lucide-react";
import {
  createPolicy,
  updatePolicy,
  type OvertimeType,
  type Policy,
  type PolicyOvertimeRate,
  type SavePolicy,
} from "@/features/policies/api";
import type { LeaveType } from "@/features/leave/api";
import { BaseDaysWarning, LeaveYearTabs } from "@/features/leave/components/LeaveYearTabs";
import {
  baseSpanYear,
  currentLeaveYear,
  daysForYear,
  setInForce,
} from "@/features/leave/lib/leave-days-changes";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";

const INPUT =
  "h-12 w-full rounded-2xl border border-border bg-white/80 px-4 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary";
const SECTION = "text-xs font-bold uppercase tracking-[0.14em] text-muted-foreground";

const empty: SavePolicy = {
  name: "",
  description: "",
  canAccessAttendance: true,
  canAccessClaims: true,
  canAccessLeave: true,
  requireGeofence: true,
  requireSelfie: false,
  requireClockOutSelfie: false,
  requireIpWhitelist: false,
  geolocationEnabled: true,
  captureLocationOnClockIn: true,
  captureLocationOnClockOut: true,
  captureLocationOnBreakStart: true,
  captureLocationOnBreakEnd: true,
  autoClockOutEnabled: false,
  autoClockOutAfterMinutes: null,
  salaryType: "MONTHLY",
  otEnabled: true,
  otDailyThresholdMinutes: 480,
  otMethod: "CASH",
  // Blank: the company's rates (System Settings → Work Schedule → Overtime types).
  otRateNormalDay: null,
  otRatePublicHoliday: null,
  otRateRestDay: null,
  overtimeRates: [],
  otSalaryThreshold: null,
  temporary: false,
  leaveEntitlements: [],
};

function Check({
  label,
  checked,
  onChange,
  hint,
}: {
  label: string;
  checked: boolean;
  onChange: (v: boolean) => void;
  hint?: string;
}) {
  return (
    <label className="flex items-start gap-2 text-sm font-medium text-foreground">
      <input
        type="checkbox"
        className="mt-0.5 h-4 w-4 rounded border-border accent-primary"
        checked={checked}
        onChange={(e) => onChange(e.target.checked)}
      />
      <span>
        {label}
        {hint ? <span className="block text-xs font-normal text-muted-foreground">{hint}</span> : null}
      </span>
    </label>
  );
}

// A labelled OT multiplier input (× the hourly rate). Blank = the company's
// rate, shown as the placeholder.
function Rate({
  label,
  value,
  companyRate,
  onChange,
  disabled = false,
}: {
  label: string;
  value: number | null;
  companyRate: number | undefined;
  onChange: (v: number | null) => void;
  disabled?: boolean;
}) {
  return (
    <label className="flex items-center justify-between gap-3 rounded-2xl border border-border/60 bg-white/40 px-4 py-2">
      <span className="text-sm font-medium text-foreground">{label}</span>
      <input
        type="number"
        min="0"
        max="99.99"
        step="0.05"
        disabled={disabled}
        placeholder={companyRate === undefined ? "" : String(companyRate)}
        value={value ?? ""}
        onChange={(e) => onChange(e.target.value === "" ? null : Number(e.target.value))}
        className="h-10 w-24 rounded-2xl border border-border bg-white/80 px-3 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary disabled:opacity-50"
      />
    </label>
  );
}

export function PolicyEditorModal({
  policy,
  leaveTypes,
  overtimeTypes,
  onClose,
  onSaved,
}: {
  policy: Policy | null;
  leaveTypes: LeaveType[];
  overtimeTypes: OvertimeType[];
  onClose: () => void;
  onSaved: (p: Policy) => void;
}) {
  const [form, setForm] = useState<SavePolicy>(() =>
    policy ? { ...policy, description: policy.description ?? "" } : { ...empty },
  );
  // The policy's leave days as whole sets, one per year: "base" (up to the
  // first later set) and "2027", … Each is leaveTypeId -> input ("" = the
  // leave type's own days for that year).
  const [sets, setSets] = useState<Record<string, Record<string, string>>>(() => {
    const byYear: Record<string, Record<string, string>> = {
      base: Object.fromEntries((policy?.leaveEntitlements ?? []).map((e) => [e.leaveTypeId, String(e.defaultDays)])),
    };
    for (const c of policy?.leaveEntitlementChanges ?? [])
      (byYear[String(c.fromYear)] ??= {})[c.leaveTypeId] = String(c.defaultDays);
    return byYear;
  });
  const years = Object.keys(sets).filter((k) => k !== "base").map(Number).sort((a, b) => a - b);
  // Open on the set in force this year, so the figures staff get now come first.
  const [tab, setTab] = useState<number | null>(() => setInForce(years));
  // What the base set held when the dialog opened — editing it shows a warning.
  const [initialBase] = useState(() => JSON.stringify(sets.base));
  const tabKey = tab === null ? "base" : String(tab);
  const current = sets[tabKey] ?? {};
  // The year a tab's blanks stand for, to show the leave type's own days then.
  const tabYear = tab ?? baseSpanYear(years);
  const baseEdited =
    policy !== null &&
    JSON.stringify(Object.fromEntries(Object.entries(sets.base).filter(([, v]) => v.trim() !== ""))) !==
      JSON.stringify(Object.fromEntries(Object.entries(JSON.parse(initialBase) as Record<string, string>)));

  const setDays = (typeId: string, value: string) =>
    setSets((m) => ({ ...m, [tabKey]: { ...(m[tabKey] ?? {}), [typeId]: value } }));

  // A new year starts as a copy of the set in force that year.
  function addYear(year: number) {
    const from = setInForce(years, year);
    setSets((m) => ({ ...m, [String(year)]: { ...(m[from === null ? "base" : String(from)] ?? {}) } }));
    setTab(year);
  }

  function removeYear(year: number) {
    setSets((m) => {
      const next = { ...m };
      delete next[String(year)];
      return next;
    });
    setTab(setInForce(years.filter((y) => y !== year)));
  }
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const set = <K extends keyof SavePolicy>(key: K, value: SavePolicy[K]) =>
    setForm((f) => ({ ...f, [key]: value }));

  const companyRate = (kind: OvertimeType["kind"]) => overtimeTypes.find((t) => t.kind === kind)?.multiplier;
  const builtInName = (kind: OvertimeType["kind"], fallback: string) =>
    overtimeTypes.find((t) => t.kind === kind)?.name ?? fallback;
  const ownTypes = overtimeTypes.filter((t) => t.kind === "CUSTOM" && !t.isArchived);
  // This policy's row for one of the company's own types; none = on, at the company's rate.
  const ownRate = (typeId: string): PolicyOvertimeRate =>
    form.overtimeRates.find((r) => r.overtimeTypeId === typeId) ?? { overtimeTypeId: typeId, multiplier: null, enabled: true };
  const setOwnRate = (next: PolicyOvertimeRate) =>
    set("overtimeRates", [...form.overtimeRates.filter((r) => r.overtimeTypeId !== next.overtimeTypeId), next]);

  async function handleSubmit(e: FormEvent) {
    e.preventDefault();
    if (!form.name.trim()) return;
    setSaving(true);
    setError(null);

    const filled = (set: Record<string, string> | undefined) =>
      Object.entries(set ?? {}).filter(([, v]) => v.trim() !== "");
    const leaveEntitlements = filled(sets.base).map(([leaveTypeId, v]) => ({ leaveTypeId, defaultDays: Number(v) }));

    // A later year's set needs at least one figure — an empty one can't be stored.
    const empty = years.find((y) => filled(sets[String(y)]).length === 0);
    if (empty !== undefined) {
      setError(`Fill in at least one leave type for ${empty}, or remove ${empty}.`);
      setTab(empty);
      setSaving(false);
      return;
    }
    const leaveEntitlementChanges = years.flatMap((y) =>
      filled(sets[String(y)]).map(([leaveTypeId, v]) => ({ leaveTypeId, fromYear: y, defaultDays: Number(v) })),
    );

    const body: SavePolicy = { ...form, name: form.name.trim(), leaveEntitlements, leaveEntitlementChanges };
    try {
      const saved = policy ? await updatePolicy(policy.id, body) : await createPolicy(body);
      onSaved(saved);
      onClose();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not save the policy.");
    } finally {
      setSaving(false);
    }
  }

  // Portaled: PoliciesSettings renders this inside its card, and that card sets
  // backdrop-filter — any ancestor with a filter becomes the containing block for
  // position:fixed, so inset-0/90vh would resolve against the card and hang the
  // dialog off both edges of the screen instead of centring it.
  return createPortal(
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-background/80 p-4 backdrop-blur-sm">
      <div className="flex max-h-[90vh] w-full max-w-[620px] flex-col overflow-hidden rounded-[32px] border border-white/40 bg-card/95 shadow-panel backdrop-blur-xl">
        <form onSubmit={handleSubmit} className="flex min-h-0 flex-1 flex-col">
          <div className="flex shrink-0 items-start justify-between gap-4 border-b border-border/60 px-6 py-5 sm:px-8">
            <h2 className="text-2xl font-black text-foreground">{policy ? "Edit policy" : "New policy"}</h2>
            <button
              type="button"
              aria-label="Close"
              onClick={onClose}
              className="flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-muted-foreground transition hover:bg-muted hover:text-foreground"
            >
              <X className="h-4 w-4" />
            </button>
          </div>

          <div className="nice-scrollbar min-h-0 flex-1 space-y-5 overflow-y-auto px-6 py-6 sm:px-8">
            <div className="grid gap-4 sm:grid-cols-2">
              <label className="block space-y-2">
                <span className="text-sm font-semibold text-foreground">Name</span>
                <input
                  required
                  className={INPUT}
                  value={form.name}
                  onChange={(e) => set("name", e.target.value)}
                  placeholder="Full-time"
                />
              </label>
              <label className="block space-y-2">
                <span className="text-sm font-semibold text-foreground">
                  Description <span className="font-normal text-muted-foreground">(optional)</span>
                </span>
                <input
                  className={INPUT}
                  value={form.description ?? ""}
                  onChange={(e) => set("description", e.target.value)}
                />
              </label>
            </div>

            <div className="space-y-2">
              <p className={SECTION}>Module access</p>
              <div className="grid gap-2 sm:grid-cols-3">
                <Check label="Attendance" checked={form.canAccessAttendance} onChange={(v) => set("canAccessAttendance", v)} />
                <Check label="Claims" checked={form.canAccessClaims} onChange={(v) => set("canAccessClaims", v)} />
                <Check label="Leave" checked={form.canAccessLeave} onChange={(v) => set("canAccessLeave", v)} />
              </div>
            </div>

            <div className="space-y-2">
              <p className={SECTION}>Attendance</p>
              <div className="grid gap-2.5 sm:grid-cols-2">
                <Check
                  label="Require geofence"
                  hint="Must be inside the project geofence to clock in"
                  checked={form.requireGeofence}
                  onChange={(v) => set("requireGeofence", v)}
                />
                <Check
                  label="Require IP allowlist"
                  hint="Must clock in from an IP in the project's allowlist"
                  checked={form.requireIpWhitelist}
                  onChange={(v) => set("requireIpWhitelist", v)}
                />
                <Check label="Require selfie (clock-in)" checked={form.requireSelfie} onChange={(v) => set("requireSelfie", v)} />
                <Check
                  label="Require selfie (clock-out)"
                  checked={form.requireClockOutSelfie}
                  onChange={(v) => set("requireClockOutSelfie", v)}
                />
              </div>

              <div className="space-y-2.5 rounded-2xl border border-border/60 bg-white/40 p-3">
                <Check
                  label="Capture GPS location"
                  hint="Master switch — off means coordinates are never recorded, and geofence can't apply"
                  checked={form.geolocationEnabled}
                  onChange={(v) => set("geolocationEnabled", v)}
                />
                {form.geolocationEnabled ? (
                  <div className="grid gap-2.5 pl-6 sm:grid-cols-2">
                    <Check label="On clock-in" checked={form.captureLocationOnClockIn} onChange={(v) => set("captureLocationOnClockIn", v)} />
                    <Check label="On clock-out" checked={form.captureLocationOnClockOut} onChange={(v) => set("captureLocationOnClockOut", v)} />
                    <Check label="On break start" checked={form.captureLocationOnBreakStart} onChange={(v) => set("captureLocationOnBreakStart", v)} />
                    <Check label="On break end" checked={form.captureLocationOnBreakEnd} onChange={(v) => set("captureLocationOnBreakEnd", v)} />
                  </div>
                ) : null}
              </div>

              <div className="space-y-2.5 rounded-2xl border border-border/60 bg-white/40 p-3">
                <Check
                  label="Auto clock-out"
                  hint="A background sweep closes sessions left open after the set minutes"
                  checked={form.autoClockOutEnabled}
                  onChange={(v) => set("autoClockOutEnabled", v)}
                />
                {form.autoClockOutEnabled ? (
                  <label className="block space-y-1.5 pl-6">
                    <span className="text-sm font-medium text-foreground">After (net working minutes)</span>
                    <input
                      type="number"
                      min="1"
                      className={`${INPUT} max-w-[12rem]`}
                      value={form.autoClockOutAfterMinutes ?? ""}
                      onChange={(e) =>
                        set("autoClockOutAfterMinutes", e.target.value === "" ? null : Number(e.target.value))
                      }
                    />
                  </label>
                ) : null}
              </div>
            </div>

            <div className="space-y-2">
              <p className={SECTION}>Pay &amp; overtime</p>
              <div className="grid gap-4 sm:grid-cols-2">
                <div className="space-y-2">
                  <span className="text-sm font-semibold text-foreground">Salary type</span>
                  <Select value={form.salaryType} onValueChange={(v) => set("salaryType", v as SavePolicy["salaryType"])}>
                    <SelectTrigger>
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value="MONTHLY">Monthly</SelectItem>
                      <SelectItem value="HOURLY">Hourly</SelectItem>
                    </SelectContent>
                  </Select>
                </div>
                <div className="space-y-2">
                  <span className="text-sm font-semibold text-foreground">Overtime method</span>
                  <Select value={form.otMethod} onValueChange={(v) => set("otMethod", v as SavePolicy["otMethod"])}>
                    <SelectTrigger>
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value="CASH">Cash (paid out)</SelectItem>
                      <SelectItem value="TIME_BANK">Time bank (banked 1:1)</SelectItem>
                    </SelectContent>
                  </Select>
                </div>
              </div>

              <div className="grid gap-2.5 pt-1 sm:grid-cols-2">
                <Check label="Overtime enabled" checked={form.otEnabled} onChange={(v) => set("otEnabled", v)} />
                <Check label="Temporary (probation / fixed-term)" checked={form.temporary} onChange={(v) => set("temporary", v)} />
              </div>

              {form.otEnabled ? (
                <div className="grid gap-4 pt-1 sm:grid-cols-2">
                  <label className="block space-y-2">
                    <span className="text-sm font-semibold text-foreground">OT threshold (min/day)</span>
                    <input
                      type="number"
                      min="0"
                      max="1440"
                      className={INPUT}
                      value={form.otDailyThresholdMinutes}
                      onChange={(e) => set("otDailyThresholdMinutes", Number(e.target.value))}
                    />
                  </label>
                  <label className="block space-y-2">
                    <span className="text-sm font-semibold text-foreground">
                      OT salary cap <span className="font-normal text-muted-foreground">(optional)</span>
                    </span>
                    <input
                      type="number"
                      min="0"
                      step="0.01"
                      placeholder="No cap"
                      className={INPUT}
                      value={form.otSalaryThreshold ?? ""}
                      onChange={(e) =>
                        set("otSalaryThreshold", e.target.value === "" ? null : Number(e.target.value))
                      }
                    />
                  </label>
                </div>
              ) : null}

              {/* Multipliers only apply to CASH OT — TIME_BANK banks 1:1. */}
              {form.otEnabled && form.otMethod === "CASH" ? (
                <div className="space-y-2 pt-1">
                  <p className="text-xs text-muted-foreground">
                    OT rate multipliers (× the hourly rate), applied when overtime is paid as cash.
                    Leave a box blank to use the company&apos;s rate (System Settings → Work Schedule
                    → Overtime types).
                  </p>
                  <div className="grid gap-3 sm:grid-cols-2">
                    <Rate
                      label={builtInName("NORMAL_DAY", "Normal day")}
                      value={form.otRateNormalDay}
                      companyRate={companyRate("NORMAL_DAY")}
                      onChange={(v) => set("otRateNormalDay", v)}
                    />
                    <Rate
                      label={builtInName("REST_DAY", "Rest day")}
                      value={form.otRateRestDay}
                      companyRate={companyRate("REST_DAY")}
                      onChange={(v) => set("otRateRestDay", v)}
                    />
                    <Rate
                      label={builtInName("PUBLIC_HOLIDAY", "Public holiday")}
                      value={form.otRatePublicHoliday}
                      companyRate={companyRate("PUBLIC_HOLIDAY")}
                      onChange={(v) => set("otRatePublicHoliday", v)}
                    />
                  </div>
                  {ownTypes.length > 0 ? (
                    <div className="space-y-2 pt-2">
                      <p className="text-xs text-muted-foreground">
                        Your own overtime types. Switch one off to stop this policy&apos;s staff picking it.
                      </p>
                      {ownTypes.map((t) => {
                        const r = ownRate(t.id);
                        return (
                          <div key={t.id} className="flex items-center gap-3">
                            <input
                              type="checkbox"
                              aria-label={`Offer ${t.name}`}
                              className="h-4 w-4 shrink-0 rounded border-border accent-primary"
                              checked={r.enabled}
                              onChange={(e) => setOwnRate({ ...r, enabled: e.target.checked })}
                            />
                            <div className="min-w-0 flex-1">
                              <Rate
                                label={t.name}
                                value={r.multiplier}
                                companyRate={t.multiplier}
                                disabled={!r.enabled}
                                onChange={(v) => setOwnRate({ ...r, multiplier: v })}
                              />
                            </div>
                          </div>
                        );
                      })}
                    </div>
                  ) : null}
                </div>
              ) : null}
            </div>

            <div className="space-y-2">
              <p className={SECTION}>Leave entitlements</p>
              <p className="text-xs text-muted-foreground">
                Days per year for this policy, as a whole set for all leave types. Leave one blank to use
                the leave type's own days. To change the days from next year without touching this year,
                add "From a year": it starts as a copy of the days in force.
              </p>
              <p className="text-xs text-muted-foreground">
                Staff automatically get at least the Employment Act minimum for their years of service:
                annual 8 / 12 / 16 and sick 14 / 18 / 22 days (under 2, 2 to 5, and 5+ years).
              </p>
              <LeaveYearTabs years={years} selected={tab} onSelect={setTab} onAdd={addYear} onRemove={removeYear} />
              {tab === null && baseEdited ? <BaseDaysWarning years={years} /> : null}
              <div className="space-y-2">
                {leaveTypes.map((t) => {
                  const own = daysForYear(t.defaultDays, t.defaultDaysChanges ?? [], tabYear);
                  return (
                    <div
                      key={t.id}
                      className="flex items-center justify-between gap-3 rounded-2xl border border-border/60 bg-white/40 px-4 py-2"
                    >
                      <span className="text-sm font-medium text-foreground">
                        {t.name}{" "}
                        <span className="text-xs text-muted-foreground">
                          (type's own {own}
                          {tab === null && tabYear !== currentLeaveYear() ? ` in ${tabYear}` : ""})
                        </span>
                      </span>
                      <input
                        type="number"
                        min="0"
                        step="0.5"
                        aria-label={`${t.name} days`}
                        placeholder={String(own)}
                        value={current[t.id] ?? ""}
                        onChange={(e) => setDays(t.id, e.target.value)}
                        className="h-10 w-24 shrink-0 rounded-2xl border border-border bg-white/80 px-3 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary"
                      />
                    </div>
                  );
                })}
                {leaveTypes.length === 0 ? (
                  <p className="text-sm text-muted-foreground">No leave types yet — add them under the Leave tab.</p>
                ) : null}
              </div>
            </div>
          </div>

          {error ? (
            <p className="mx-6 mt-4 shrink-0 rounded-2xl border border-destructive/20 bg-destructive/5 px-4 py-3 text-sm text-destructive sm:mx-8">
              {error}
            </p>
          ) : null}

          <div className="flex shrink-0 justify-end gap-3 border-t border-border/60 px-6 py-4 sm:px-8">
            <button
              type="button"
              onClick={onClose}
              className="rounded-2xl bg-muted px-4 py-3 text-sm font-semibold text-muted-foreground transition hover:text-foreground"
            >
              Cancel
            </button>
            <button
              type="submit"
              disabled={saving || !form.name.trim()}
              className="inline-flex items-center justify-center gap-2 rounded-2xl bg-primary px-5 py-3 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:bg-primary/90 disabled:pointer-events-none disabled:opacity-50"
            >
              {saving ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
              {policy ? "Save changes" : "Create policy"}
            </button>
          </div>
        </form>
      </div>
    </div>,
    document.body,
  );
}
