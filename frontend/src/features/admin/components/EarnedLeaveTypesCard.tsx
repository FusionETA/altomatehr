import { useState } from "react";
import { LoaderCircle, Plus } from "lucide-react";
import {
  createLeaveType,
  updateLeaveType,
  type LeaveEligibleGender,
  type LeaveGrantLimit,
  type LeaveType,
  type SaveLeaveType,
} from "@/features/leave/api";
import { grantSummary } from "@/features/leave/lib/earned-leave";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";

const CARD =
  "rounded-[28px] border border-border/70 bg-card/90 p-5 shadow-ambient backdrop-blur-sm sm:p-6";
const INPUT =
  "h-12 w-full rounded-2xl border border-border bg-card px-4 text-sm text-foreground shadow-sm placeholder:text-muted-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary focus-visible:ring-offset-2 disabled:opacity-50";
const LABEL = "block text-xs font-semibold uppercase tracking-[0.14em] text-muted-foreground";
const CHECK = "flex items-start gap-2 text-sm text-foreground";

type ForWhom = LeaveEligibleGender | "ALL";

// The form's working copy. Numbers stay strings while typed.
type Draft = {
  code: string;
  name: string;
  forWhom: ForWhom;
  fixedDays: boolean;
  grantDays: string;
  expires: boolean;
  grantExpiryDays: string;
  grantLimit: LeaveGrantLimit;
  maxGrantsPerYear: string;
  grantNeedsAttachment: boolean;
  grantAdminOnly: boolean;
  replacement: boolean;
};

const blank: Draft = {
  code: "",
  name: "",
  forWhom: "ALL",
  fixedDays: true,
  grantDays: "1",
  expires: false,
  grantExpiryDays: "90",
  grantLimit: "NONE",
  maxGrantsPerYear: "1",
  grantNeedsAttachment: false,
  grantAdminOnly: false,
  replacement: false,
};

// Replacement leave (cuti ganti): staff name the rest day or public holiday
// they worked, and choose a full or half day; use it within 90 days.
const replacementPreset: Draft = {
  ...blank,
  code: "REPLACEMENT",
  name: "Replacement Leave",
  fixedDays: false,
  expires: true,
  grantExpiryDays: "90",
  replacement: true,
};

function fromType(t: LeaveType): Draft {
  return {
    code: t.code,
    name: t.name,
    forWhom: t.eligibleGender ?? "ALL",
    fixedDays: t.grantDays !== null,
    grantDays: String(t.grantDays ?? 1),
    expires: t.grantExpiryDays !== null,
    grantExpiryDays: String(t.grantExpiryDays ?? 90),
    grantLimit: t.grantLimit,
    maxGrantsPerYear: String(t.maxGrantsPerYear ?? 1),
    grantNeedsAttachment: t.grantNeedsAttachment,
    grantAdminOnly: t.grantAdminOnly,
    replacement: t.grantRule === "WORKED_OFF_DAY",
  };
}

function toBody(d: Draft): SaveLeaveType {
  return {
    code: d.code.trim(),
    name: d.name.trim(),
    paid: true,
    defaultDays: 0,
    accrualMethod: "LUMP_SUM",
    carryForward: false,
    carryExpiryMonth: null,
    maxCarryForwardDays: null,
    prorateFirstYear: false,
    eligibleGender: d.forWhom === "ALL" ? null : d.forWhom,
    daysSource: "EARNED",
    grantDays: d.fixedDays ? Number(d.grantDays) : null,
    grantExpiryDays: d.expires ? Number(d.grantExpiryDays) : null,
    grantLimit: d.grantLimit,
    maxGrantsPerYear: d.grantLimit === "PER_YEAR" ? Number(d.maxGrantsPerYear) : null,
    grantNeedsAttachment: d.grantNeedsAttachment,
    grantAdminOnly: d.grantAdminOnly,
    grantRule: d.replacement ? "WORKED_OFF_DAY" : "NONE",
  };
}

// Leave types with no yearly days: staff ask for days (or an admin adds
// them), and once granted they apply for the leave as usual. Replacement
// leave is the common one; Haj, study or long-service leave fit too.
export function EarnedLeaveTypesCard({
  types,
  busyId,
  onToggleArchive,
  onSaved,
}: {
  types: LeaveType[];
  busyId: string | null;
  onToggleArchive: (type: LeaveType) => void;
  onSaved: (type: LeaveType) => void;
}) {
  // null = closed; "new" = adding; otherwise the id being edited.
  const [open, setOpen] = useState<string | null>(null);
  const [draft, setDraft] = useState<Draft>(blank);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  function start(id: string | null, d: Draft) {
    setOpen(id);
    setDraft(d);
    setError(null);
  }

  async function save() {
    if (!draft.code.trim() || !draft.name.trim()) return setError("Give it a code and a name.");
    setSaving(true);
    setError(null);
    try {
      const body = toBody(draft);
      const saved = open === "new" ? await createLeaveType(body) : await updateLeaveType(open!, body);
      onSaved(saved);
      setOpen(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not save the leave type.");
    } finally {
      setSaving(false);
    }
  }

  const set = (patch: Partial<Draft>) => setDraft((d) => ({ ...d, ...patch }));

  return (
    <div className={`${CARD} space-y-4`}>
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h2 className="text-lg font-black text-foreground">Earned leave</h2>
          <p className="max-w-2xl text-sm text-muted-foreground">
            Leave with no yearly days. Staff request days first — replacement leave for a rest day
            or public holiday they worked, for example — and once approved, they apply for the leave
            as usual.
          </p>
        </div>
        {open === null ? (
          <div className="flex flex-wrap gap-2">
            {types.some((t) => t.grantRule === "WORKED_OFF_DAY") ? null : (
              <button
                type="button"
                onClick={() => start("new", replacementPreset)}
                className="inline-flex items-center gap-2 rounded-2xl bg-primary px-4 py-2.5 text-sm font-semibold text-primary-foreground transition hover:opacity-90"
              >
                <Plus className="h-4 w-4" />
                Add replacement leave
              </button>
            )}
            <button
              type="button"
              onClick={() => start("new", blank)}
              className="inline-flex items-center gap-2 rounded-2xl border border-border/60 bg-card px-4 py-2.5 text-sm font-semibold text-foreground transition hover:border-primary/50"
            >
              <Plus className="h-4 w-4" />
              Add earned leave type
            </button>
          </div>
        ) : null}
      </div>

      {types.length > 0 ? (
        <ul className="divide-y divide-border/60">
          {types.map((t) => (
            <li key={t.id} className="flex flex-wrap items-center justify-between gap-3 py-3">
              <div className="min-w-0">
                <p className={`text-sm font-bold ${t.isArchived ? "text-muted-foreground line-through" : "text-foreground"}`}>
                  {t.name} <span className="font-mono text-xs font-normal text-muted-foreground">{t.code}</span>
                </p>
                <p className="text-xs text-muted-foreground">
                  {grantSummary(t)}
                  {t.grantRule === "WORKED_OFF_DAY" ? " · for a rest day or public holiday worked" : ""}
                  {t.grantNeedsAttachment ? " · document required" : ""}
                  {t.grantAdminOnly ? " · added by admins only" : ""}
                </p>
              </div>
              <div className="flex gap-2">
                <button
                  type="button"
                  onClick={() => start(t.id, fromType(t))}
                  className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground"
                >
                  Edit
                </button>
                <button
                  type="button"
                  disabled={busyId === t.id}
                  onClick={() => onToggleArchive(t)}
                  className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground disabled:opacity-50"
                >
                  {t.isArchived ? "Restore" : "Archive"}
                </button>
              </div>
            </li>
          ))}
        </ul>
      ) : open === null ? (
        <p className="text-sm text-muted-foreground">No earned leave types yet.</p>
      ) : null}

      {open !== null ? (
        <div className="space-y-4 rounded-2xl border border-border/60 bg-surface-low p-4">
          <p className="text-sm font-bold text-foreground">
            {open === "new" ? "New earned leave type" : `Edit ${draft.name || "leave type"}`}
          </p>
          <div className="grid gap-4 sm:grid-cols-3">
            <div className="space-y-1.5">
              <label className={LABEL}>Code</label>
              <input className={INPUT} value={draft.code} onChange={(e) => set({ code: e.target.value })} />
            </div>
            <div className="space-y-1.5 sm:col-span-2">
              <label className={LABEL}>Name</label>
              <input className={INPUT} value={draft.name} onChange={(e) => set({ name: e.target.value })} />
            </div>

            <div className="space-y-1.5">
              <label className={LABEL}>Days per grant</label>
              <Select
                value={draft.fixedDays ? "fixed" : "asked"}
                onValueChange={(v) => set({ fixedDays: v === "fixed" })}
              >
                <SelectTrigger className={INPUT}>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="fixed">A set number</SelectItem>
                  <SelectItem value="asked">{draft.replacement ? "Full or half day" : "Staff say how many"}</SelectItem>
                </SelectContent>
              </Select>
            </div>
            <div className="space-y-1.5">
              <label className={LABEL}>Days</label>
              <input
                className={INPUT}
                type="number"
                min="0.5"
                max={draft.replacement ? 1 : 365}
                step="0.5"
                disabled={!draft.fixedDays}
                value={draft.fixedDays ? draft.grantDays : ""}
                onChange={(e) => set({ grantDays: e.target.value })}
              />
            </div>
            <div className="space-y-1.5">
              <label className={LABEL}>For</label>
              <Select value={draft.forWhom} onValueChange={(v) => set({ forWhom: v as ForWhom })}>
                <SelectTrigger className={INPUT}>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="ALL">Everyone</SelectItem>
                  <SelectItem value="FEMALE">Female only</SelectItem>
                  <SelectItem value="MALE">Male only</SelectItem>
                </SelectContent>
              </Select>
            </div>

            <div className="space-y-1.5">
              <label className={LABEL}>Days lapse</label>
              <Select value={draft.expires ? "after" : "never"} onValueChange={(v) => set({ expires: v === "after" })}>
                <SelectTrigger className={INPUT}>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="never">Never</SelectItem>
                  <SelectItem value="after">After a number of days</SelectItem>
                </SelectContent>
              </Select>
            </div>
            <div className="space-y-1.5">
              <label className={LABEL}>Use within (days)</label>
              <input
                className={INPUT}
                type="number"
                min="1"
                max="3650"
                disabled={!draft.expires}
                value={draft.expires ? draft.grantExpiryDays : ""}
                onChange={(e) => set({ grantExpiryDays: e.target.value })}
              />
            </div>
            <p className="self-end pb-3 text-xs text-muted-foreground">
              Counted from the date worked (replacement leave) or the approval date.
            </p>

            <div className="space-y-1.5">
              <label className={LABEL}>How often</label>
              <Select value={draft.grantLimit} onValueChange={(v) => set({ grantLimit: v as LeaveGrantLimit })}>
                <SelectTrigger className={INPUT}>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="NONE">No limit</SelectItem>
                  <SelectItem value="PER_YEAR">A number of times a year</SelectItem>
                  <SelectItem value="ONCE">Once in their employment</SelectItem>
                </SelectContent>
              </Select>
            </div>
            <div className="space-y-1.5">
              <label className={LABEL}>Times a year</label>
              <input
                className={INPUT}
                type="number"
                min="1"
                max="366"
                disabled={draft.grantLimit !== "PER_YEAR"}
                value={draft.grantLimit === "PER_YEAR" ? draft.maxGrantsPerYear : ""}
                onChange={(e) => set({ maxGrantsPerYear: e.target.value })}
              />
            </div>
          </div>

          <div className="space-y-2">
            <label className={CHECK}>
              <input
                type="checkbox"
                className="mt-0.5 h-4 w-4 rounded border-border accent-primary"
                checked={draft.replacement}
                onChange={(e) => set({ replacement: e.target.checked })}
              />
              <span>
                Replacement leave — staff name the rest day or public holiday they worked. One day
                worked earns at most one day, and that date can't also be claimed as overtime.
              </span>
            </label>
            <label className={CHECK}>
              <input
                type="checkbox"
                className="mt-0.5 h-4 w-4 rounded border-border accent-primary"
                checked={draft.grantNeedsAttachment}
                onChange={(e) => set({ grantNeedsAttachment: e.target.checked })}
              />
              <span>A supporting document is required to request days</span>
            </label>
            <label className={CHECK}>
              <input
                type="checkbox"
                className="mt-0.5 h-4 w-4 rounded border-border accent-primary"
                checked={draft.grantAdminOnly}
                onChange={(e) => set({ grantAdminOnly: e.target.checked })}
              />
              <span>Only admins add days (staff can't request them)</span>
            </label>
          </div>

          {error ? <p className="text-sm font-medium text-destructive">{error}</p> : null}
          <div className="flex justify-end gap-2">
            <button
              type="button"
              onClick={() => setOpen(null)}
              className="rounded-2xl bg-muted px-4 py-2.5 text-sm font-semibold text-muted-foreground transition hover:text-foreground"
            >
              Cancel
            </button>
            <button
              type="button"
              disabled={saving}
              onClick={() => void save()}
              className="inline-flex items-center gap-2 rounded-2xl bg-primary px-5 py-2.5 text-sm font-semibold text-primary-foreground transition hover:opacity-90 disabled:opacity-50"
            >
              {saving ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
              {open === "new" ? "Add" : "Save"}
            </button>
          </div>
        </div>
      ) : null}
    </div>
  );
}
