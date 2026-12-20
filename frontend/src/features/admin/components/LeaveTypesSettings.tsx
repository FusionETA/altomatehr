import { Fragment, useEffect, useMemo, useState } from "react";
import { Info, LoaderCircle, Plus } from "lucide-react";
import {
  archiveLeaveType,
  createLeaveType,
  getLeaveTypes,
  restoreLeaveType,
  updateLeaveType,
  type LeaveAccrualMethod,
  type LeaveEligibleGender,
  type LeaveType,
} from "@/features/leave/api";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { SkeletonPanel } from "@/shared/components/Skeleton";
import { BaseDaysWarning, LeaveYearTabs } from "@/features/leave/components/LeaveYearTabs";
import { daysForYear, setInForce, type LeaveDaysChange } from "@/features/leave/lib/leave-days-changes";
import { isEarnedType } from "@/features/leave/lib/earned-leave";
import { EarnedLeaveTypesCard } from "./EarnedLeaveTypesCard";

const CARD =
  "rounded-[28px] border border-border/70 bg-card/90 p-5 shadow-ambient backdrop-blur-sm sm:p-6";
const INPUT =
  "h-12 w-full rounded-2xl border border-border bg-card px-4 text-sm text-foreground shadow-sm placeholder:text-muted-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary focus-visible:ring-offset-2 disabled:opacity-50";
const LABEL = "block text-xs font-semibold uppercase tracking-[0.14em] text-muted-foreground";
const TH = "h-11 px-3 text-left text-xs font-bold uppercase tracking-[0.14em] text-muted-foreground";

// "ALL" stands in for null: the select can't hold an empty value.
type ForWhom = LeaveEligibleGender | "ALL";
const FOR_LABEL: Record<ForWhom, string> = { ALL: "Everyone", FEMALE: "Female only", MALE: "Male only" };
const toForWhom = (g: LeaveEligibleGender | null): ForWhom => g ?? "ALL";
const fromForWhom = (f: ForWhom): LeaveEligibleGender | null => (f === "ALL" ? null : f);

function ForWhomSelect({ value, onChange }: { value: ForWhom; onChange: (v: ForWhom) => void }) {
  return (
    <Select value={value} onValueChange={(v) => onChange(v as ForWhom)}>
      <SelectTrigger className={INPUT}>
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        {(Object.keys(FOR_LABEL) as ForWhom[]).map((k) => (
          <SelectItem key={k} value={k}>
            {FOR_LABEL[k]}
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  );
}

function message(err: unknown, fallback: string) {
  return err instanceof Error ? err.message : fallback;
}

// Carries the accrual/carry-forward fields through row edits even though this
// form has no controls for them — those live in the dedicated Annual leave
// card below, and saving here does a full replace, so dropping them would
// silently reset the Annual type's carry-forward settings.
type Draft = {
  code: string;
  name: string;
  paid: boolean;
  defaultDays: string;
  accrualMethod: LeaveAccrualMethod;
  carryForward: boolean;
  carryExpiryMonth: number | null;
  maxCarryForwardDays: number | null;
  forWhom: ForWhom;
};
const emptyDraft: Draft = {
  code: "",
  name: "",
  paid: true,
  defaultDays: "0",
  accrualMethod: "LUMP_SUM",
  carryForward: false,
  carryExpiryMonth: null,
  maxCarryForwardDays: null,
  forWhom: "ALL",
};

export function LeaveTypesSettings() {
  const [types, setTypes] = useState<LeaveType[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [form, setForm] = useState<Draft>(emptyDraft);
  const [adding, setAdding] = useState(false);
  const [busyId, setBusyId] = useState<string | null>(null);

  const [editingId, setEditingId] = useState<string | null>(null);
  const [edit, setEdit] = useState<Draft>(emptyDraft);
  const [savingEdit, setSavingEdit] = useState(false);

  const query = useCachedQuery("/leave-types", getLeaveTypes);
  const loading = query.loading;
  // Earned types (replacement leave and the like) have no yearly days, so
  // they're kept out of the yearly table and year sets and get their own card.
  const yearlyTypes = useMemo(() => types.filter((t) => !isEarnedType(t)), [types]);
  const earnedTypes = useMemo(() => types.filter(isEarnedType), [types]);
  useEffect(() => {
    if (query.data) setTypes(query.data);
  }, [query.data]);
  useEffect(() => {
    if (query.error) setError(query.error);
  }, [query.error]);

  async function handleAdd(e: React.FormEvent) {
    e.preventDefault();
    if (!form.code.trim() || !form.name.trim()) return;
    setAdding(true);
    setError(null);
    try {
      const created = await createLeaveType({
        code: form.code.trim(),
        name: form.name.trim(),
        paid: form.paid,
        defaultDays: form.paid ? Number(form.defaultDays) || 0 : 0,
        eligibleGender: fromForWhom(form.forWhom),
      });
      setTypes((cur) => [...cur, created]);
      setForm(emptyDraft);
    } catch (err) {
      setError(message(err, "Could not add the leave type."));
    } finally {
      setAdding(false);
    }
  }

  async function toggleArchive(type: LeaveType) {
    setBusyId(type.id);
    setError(null);
    try {
      const updated = type.isArchived
        ? await restoreLeaveType(type.id)
        : await archiveLeaveType(type.id);
      setTypes((cur) => cur.map((t) => (t.id === updated.id ? updated : t)));
    } catch (err) {
      setError(message(err, "Could not update the leave type."));
    } finally {
      setBusyId(null);
    }
  }

  function openEdit(type: LeaveType) {
    setEditingId(type.id);
    setEdit({
      code: type.code,
      name: type.name,
      paid: type.paid,
      defaultDays: String(type.defaultDays),
      accrualMethod: type.accrualMethod,
      carryForward: type.carryForward,
      carryExpiryMonth: type.carryExpiryMonth,
      maxCarryForwardDays: type.maxCarryForwardDays,
      forWhom: toForWhom(type.eligibleGender),
    });
    setError(null);
  }

  async function saveEdit(id: string) {
    if (!edit.code.trim() || !edit.name.trim()) return;
    setSavingEdit(true);
    setError(null);
    try {
      const updated = await updateLeaveType(id, {
        code: edit.code.trim(),
        name: edit.name.trim(),
        paid: edit.paid,
        defaultDays: edit.paid ? Number(edit.defaultDays) || 0 : 0,
        accrualMethod: edit.accrualMethod,
        carryForward: edit.carryForward,
        carryExpiryMonth: edit.carryExpiryMonth,
        maxCarryForwardDays: edit.maxCarryForwardDays,
        prorateFirstYear: types.find((t) => t.id === id)?.prorateFirstYear ?? false,
        eligibleGender: fromForWhom(edit.forWhom),
        // Later years' days are left as they are (edited on their own tabs);
        // made unpaid, the server drops them.
      });
      setTypes((cur) => cur.map((t) => (t.id === updated.id ? updated : t)));
      setEditingId(null);
    } catch (err) {
      setError(message(err, "Could not save changes."));
    } finally {
      setSavingEdit(false);
    }
  }

  // The company's leave days as whole sets per year: the base set (each
  // type's own days) and every year a later set starts. A year just added
  // and not saved yet is pending until its set is saved.
  const [pendingYears, setPendingYears] = useState<number[]>([]);
  const years = useMemo(
    () =>
      [
        ...new Set([
          // Paid types only: an unpaid type keeps zeroed rows that aren't a set.
          ...types.filter((t) => t.paid && !t.isArchived && !isEarnedType(t)).flatMap((t) => (t.defaultDaysChanges ?? []).map((c) => c.fromYear)),
          ...pendingYears,
        ]),
      ].sort((a, b) => a - b),
    [types, pendingYears],
  );
  const [tab, setTab] = useState<number | null | undefined>(undefined);
  // Open on the set in force this year, once the types have loaded.
  useEffect(() => {
    if (tab === undefined && query.data)
      setTab(
        setInForce(
          query.data.filter((t) => t.paid && !t.isArchived && !isEarnedType(t)).flatMap((t) => (t.defaultDaysChanges ?? []).map((c) => c.fromYear)),
        ),
      );
  }, [tab, query.data]);
  const [removing, setRemoving] = useState(false);

  async function removeYear(year: number) {
    setRemoving(true);
    setError(null);
    try {
      const updated: LeaveType[] = [];
      for (const type of types.filter((t) => (t.defaultDaysChanges ?? []).some((c) => c.fromYear === year)))
        updated.push(
          await updateLeaveType(
            type.id,
            saveBody(type, (type.defaultDaysChanges ?? []).filter((c) => c.fromYear !== year)),
          ),
        );
      setTypes((cur) => cur.map((t) => updated.find((u) => u.id === t.id) ?? t));
      setPendingYears((cur) => cur.filter((y) => y !== year));
      setTab(setInForce(years.filter((y) => y !== year)));
    } catch (err) {
      setError(message(err, `Could not remove ${year}.`));
    } finally {
      setRemoving(false);
    }
  }

  const annualType = useMemo(
    () => types.find((t) => t.code.trim().toUpperCase() === "ANNUAL"),
    [types],
  );

  return (
    <div className="space-y-5">
      <div className="flex items-start gap-3 rounded-2xl bg-surface-low p-4 text-sm text-muted-foreground">
        <Info className="mt-0.5 h-4 w-4 shrink-0 text-primary" />
        <p>
          These days apply org-wide. To give a specific policy more or fewer days for a leave
          type, set an override under{" "}
          <span className="font-semibold text-foreground">System Settings → Policies</span>. To
          adjust one employee's entitlement instead, open them from the{" "}
          <span className="font-semibold text-foreground">Balances</span> tab. To change the days from
          next year without touching this year, add{" "}
          <span className="font-semibold text-foreground">From a year</span> above the table: it is a
          whole set of every leave type's days from that year.
        </p>
      </div>

      <form onSubmit={handleAdd} className={`${CARD} space-y-4`}>
        <div>
          <h2 className="text-lg font-black text-foreground">Leave types</h2>
          <p className="text-sm text-muted-foreground">
            Kinds of leave employees can apply for, with an annual entitlement.
          </p>
        </div>

        <div className="grid gap-4 sm:grid-cols-3">
          <div className="space-y-1.5">
            <label className={LABEL}>Code</label>
            <input
              className={INPUT}
              value={form.code}
              onChange={(e) => setForm({ ...form, code: e.target.value })}
              placeholder="AL"
            />
          </div>
          <div className="space-y-1.5 sm:col-span-2">
            <label className={LABEL}>Name</label>
            <input
              className={INPUT}
              value={form.name}
              onChange={(e) => setForm({ ...form, name: e.target.value })}
              placeholder="Annual Leave"
            />
          </div>
          <div className="space-y-1.5">
            <label className={LABEL}>Annual days</label>
            <input
              className={INPUT}
              type="number"
              min="0"
              step="0.5"
              disabled={!form.paid}
              value={form.paid ? form.defaultDays : "0"}
              onChange={(e) => setForm({ ...form, defaultDays: e.target.value })}
            />
          </div>
          <label className="flex items-center gap-2 self-end pb-3 text-sm font-medium text-foreground sm:col-span-2">
            <input
              type="checkbox"
              className="h-4 w-4 rounded border-border accent-primary"
              checked={form.paid}
              onChange={(e) => setForm({ ...form, paid: e.target.checked })}
            />
            Paid leave
          </label>
          <div className="space-y-1.5">
            <label className={LABEL}>For</label>
            <ForWhomSelect value={form.forWhom} onChange={(v) => setForm({ ...form, forWhom: v })} />
          </div>
          <p className="self-end pb-3 text-xs text-muted-foreground sm:col-span-2">
            Only people of this gender can see and apply for it. Anyone with no gender on their
            profile can still take it.
          </p>
        </div>

        {error ? <p className="text-sm font-medium text-destructive">{error}</p> : null}

        <button
          type="submit"
          disabled={adding || !form.code.trim() || !form.name.trim()}
          className="inline-flex items-center gap-2 rounded-2xl bg-primary px-5 py-2.5 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:opacity-90 disabled:opacity-50"
        >
          {adding ? <LoaderCircle className="h-4 w-4 animate-spin" /> : <Plus className="h-4 w-4" />}
          Add leave type
        </button>
      </form>

      <div className={`${CARD} space-y-4`}>
        {!loading && yearlyTypes.length > 0 ? (
          <LeaveYearTabs
            years={years}
            selected={tab ?? null}
            onSelect={setTab}
            onAdd={(year) => {
              setPendingYears((cur) => [...cur, year]);
              setTab(year);
            }}
            onRemove={removeYear}
            disabled={removing}
          />
        ) : null}
        {loading ? (
          <SkeletonPanel />
        ) : yearlyTypes.length === 0 ? (
          <p className="text-sm text-muted-foreground">No leave types yet.</p>
        ) : tab != null ? (
          <YearSetTable
            key={tab}
            year={tab}
            types={yearlyTypes}
            onSaved={(updated) => {
              setTypes((cur) => cur.map((t) => updated.find((u) => u.id === t.id) ?? t));
              setPendingYears((cur) => cur.filter((y) => y !== tab));
            }}
          />
        ) : (
          <div className="overflow-x-auto">
            <table className="w-full min-w-[680px] text-sm">
              <thead>
                <tr className="border-b border-border/60">
                  <th className={TH}>Code</th>
                  <th className={TH}>Name</th>
                  <th className={TH}>Paid</th>
                  <th className={TH}>Annual days</th>
                  <th className={TH}>For</th>
                  <th className="h-11 px-3" />
                </tr>
              </thead>
              <tbody>
                {yearlyTypes.map((type) =>
                  editingId === type.id ? (
                    <Fragment key={type.id}>
                    <tr className="border-b border-border/60">
                      <td className="px-3 py-2">
                        <input
                          className={INPUT}
                          value={edit.code}
                          onChange={(e) => setEdit({ ...edit, code: e.target.value })}
                        />
                      </td>
                      <td className="px-3 py-2">
                        <input
                          className={INPUT}
                          value={edit.name}
                          onChange={(e) => setEdit({ ...edit, name: e.target.value })}
                        />
                      </td>
                      <td className="px-3 py-2">
                        <input
                          type="checkbox"
                          className="h-4 w-4 rounded border-border accent-primary"
                          checked={edit.paid}
                          onChange={(e) => setEdit({ ...edit, paid: e.target.checked })}
                        />
                      </td>
                      <td className="px-3 py-2">
                        <input
                          className={INPUT}
                          type="number"
                          min="0"
                          step="0.5"
                          disabled={!edit.paid}
                          value={edit.paid ? edit.defaultDays : "0"}
                          onChange={(e) => setEdit({ ...edit, defaultDays: e.target.value })}
                        />
                      </td>
                      <td className="min-w-[160px] px-3 py-2">
                        <ForWhomSelect
                          value={edit.forWhom}
                          onChange={(v) => setEdit({ ...edit, forWhom: v })}
                        />
                      </td>
                      <td className="px-3 py-2 text-right">
                        <div className="flex justify-end gap-2">
                          <button
                            type="button"
                            onClick={() => setEditingId(null)}
                            className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground"
                          >
                            Cancel
                          </button>
                          <button
                            type="button"
                            disabled={savingEdit}
                            onClick={() => saveEdit(type.id)}
                            className="inline-flex items-center gap-1 rounded-full bg-primary px-3 py-1.5 text-xs font-semibold text-primary-foreground hover:opacity-90 disabled:opacity-50"
                          >
                            {savingEdit ? <LoaderCircle className="h-3 w-3 animate-spin" /> : null}
                            Save
                          </button>
                        </div>
                      </td>
                    </tr>
                    {edit.paid && Number(edit.defaultDays) !== type.defaultDays ? (
                      <tr className="border-b border-border/60">
                        <td colSpan={6} className="px-3 pb-4">
                          <div className="max-w-xl">
                            <BaseDaysWarning years={years} />
                          </div>
                        </td>
                      </tr>
                    ) : null}
                    </Fragment>
                  ) : (
                    <tr key={type.id} className="border-b border-border/60">
                      <td className="px-3 py-3 font-mono text-xs">{type.code}</td>
                      <td
                        className={`px-3 py-3 font-semibold ${
                          type.isArchived ? "text-muted-foreground line-through" : "text-foreground"
                        }`}
                      >
                        {type.name}
                      </td>
                      <td className="px-3 py-3 text-xs text-muted-foreground">
                        {type.paid ? "Paid" : "Unpaid"}
                      </td>
                      <td className="px-3 py-3">{type.paid ? type.defaultDays : "—"}</td>
                      <td className="px-3 py-3 text-xs text-muted-foreground">
                        {FOR_LABEL[toForWhom(type.eligibleGender)]}
                      </td>
                      <td className="px-3 py-3 text-right">
                        <div className="flex justify-end gap-2">
                          <button
                            type="button"
                            onClick={() => openEdit(type)}
                            className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground"
                          >
                            Edit
                          </button>
                          <button
                            type="button"
                            disabled={busyId === type.id}
                            onClick={() => toggleArchive(type)}
                            className="rounded-full border border-border/60 bg-card px-3 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground disabled:opacity-50"
                          >
                            {type.isArchived ? "Restore" : "Archive"}
                          </button>
                        </div>
                      </td>
                    </tr>
                  ),
                )}
              </tbody>
            </table>
          </div>
        )}
      </div>

      {!loading ? (
        <EarnedLeaveTypesCard
          types={earnedTypes}
          busyId={busyId}
          onToggleArchive={toggleArchive}
          onSaved={(saved) =>
            setTypes((cur) =>
              cur.some((t) => t.id === saved.id) ? cur.map((t) => (t.id === saved.id ? saved : t)) : [...cur, saved],
            )
          }
        />
      ) : null}

      {annualType ? (
        <AnnualLeaveCard
          type={annualType}
          onSaved={(updated) => setTypes((cur) => cur.map((t) => (t.id === updated.id ? updated : t)))}
        />
      ) : null}
    </div>
  );
}

// Accrual method and carry-forward only ever apply to the ANNUAL type — the
// backend rejects them for anything else — so they get their own card instead
// of cluttering every row's edit form with fields that are almost always
// inapplicable.
function AnnualLeaveCard({
  type,
  onSaved,
}: {
  type: LeaveType;
  onSaved: (updated: LeaveType) => void;
}) {
  const [accrualMethod, setAccrualMethod] = useState<LeaveAccrualMethod>(type.accrualMethod);
  const [carryForward, setCarryForward] = useState(type.carryForward);
  const [carryExpiryMonth, setCarryExpiryMonth] = useState(
    type.carryExpiryMonth != null ? String(type.carryExpiryMonth) : "",
  );
  const [maxCarryForwardDays, setMaxCarryForwardDays] = useState(
    type.maxCarryForwardDays != null ? String(type.maxCarryForwardDays) : "",
  );
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  // Re-sync if a different Annual type loads (e.g. after archiving one and
  // creating another) — not on every keystroke, since `type` is a stable
  // reference between saves.
  useEffect(() => {
    setAccrualMethod(type.accrualMethod);
    setCarryForward(type.carryForward);
    setCarryExpiryMonth(type.carryExpiryMonth != null ? String(type.carryExpiryMonth) : "");
    setMaxCarryForwardDays(type.maxCarryForwardDays != null ? String(type.maxCarryForwardDays) : "");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [type.id]);

  async function handleSave() {
    setError(null);
    if (carryForward) {
      const month = Number(carryExpiryMonth);
      if (!carryExpiryMonth || month < 1 || month > 12) {
        setError("Carry-forward requires an expiry month (1-12).");
        return;
      }
    }
    setSaving(true);
    try {
      const updated = await updateLeaveType(type.id, {
        code: type.code,
        name: type.name,
        paid: type.paid,
        defaultDays: type.defaultDays,
        accrualMethod,
        carryForward,
        carryExpiryMonth: carryForward ? Number(carryExpiryMonth) : null,
        maxCarryForwardDays: maxCarryForwardDays.trim() ? Number(maxCarryForwardDays) : null,
        prorateFirstYear: type.prorateFirstYear,
        eligibleGender: type.eligibleGender,
      });
      onSaved(updated);
    } catch (err) {
      setError(message(err, "Could not save these settings."));
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className={`${CARD} space-y-4`}>
      <div>
        <h2 className="text-lg font-black text-foreground">
          {type.name} — accrual &amp; carry-forward
        </h2>
        <p className="text-sm text-muted-foreground">
          These only apply to {type.name} ({type.code}) — every other leave type is granted in
          full and doesn't roll over.
        </p>
      </div>

      <div className="grid gap-4 sm:grid-cols-3">
        <div className="space-y-1.5">
          <label className={LABEL}>Accrual method</label>
          <Select
            value={accrualMethod}
            onValueChange={(v) => setAccrualMethod(v as LeaveAccrualMethod)}
          >
            <SelectTrigger className={INPUT}>
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="LUMP_SUM">Lump sum (all available at year start)</SelectItem>
              <SelectItem value="PRO_RATED">Pro-rated (entitlement / 12 each month)</SelectItem>
            </SelectContent>
          </Select>
        </div>

        <div className="space-y-1.5">
          <label className={LABEL}>Carry forward</label>
          <Select
            value={carryForward ? "yes" : "no"}
            onValueChange={(v) => setCarryForward(v === "yes")}
          >
            <SelectTrigger className={INPUT}>
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="no">No</SelectItem>
              <SelectItem value="yes">Yes</SelectItem>
            </SelectContent>
          </Select>
        </div>

        <div />

        <div className="space-y-1.5">
          <label className={LABEL}>Expiry month (1–12)</label>
          <input
            className={INPUT}
            type="number"
            min="1"
            max="12"
            disabled={!carryForward}
            value={carryExpiryMonth}
            onChange={(e) => setCarryExpiryMonth(e.target.value)}
            placeholder="e.g. 3"
          />
          <p className="text-xs text-muted-foreground">
            Carried days expire at the start of this month next year.
          </p>
        </div>

        <div className="space-y-1.5">
          <label className={LABEL}>Max carry-forward days</label>
          <input
            className={INPUT}
            type="number"
            min="0"
            step="0.5"
            disabled={!carryForward}
            value={maxCarryForwardDays}
            onChange={(e) => setMaxCarryForwardDays(e.target.value)}
            placeholder="Uncapped"
          />
        </div>
      </div>

      {error ? <p className="text-sm font-medium text-destructive">{error}</p> : null}

      <button
        type="button"
        disabled={saving}
        onClick={handleSave}
        className="inline-flex items-center gap-2 rounded-2xl bg-primary px-5 py-2.5 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:opacity-90 disabled:opacity-50"
      >
        {saving ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
        Save settings
      </button>
    </div>
  );
}

// The full PUT body for a type, with its later years' days replaced.
function saveBody(type: LeaveType, defaultDaysChanges: LeaveDaysChange[]) {
  return {
    code: type.code,
    name: type.name,
    paid: type.paid,
    defaultDays: type.defaultDays,
    accrualMethod: type.accrualMethod,
    carryForward: type.carryForward,
    carryExpiryMonth: type.carryExpiryMonth,
    maxCarryForwardDays: type.maxCarryForwardDays,
    prorateFirstYear: type.prorateFirstYear,
    eligibleGender: type.eligibleGender,
    defaultDaysChanges,
  };
}

// One later year's whole set: every paid leave type's days from `year`. A
// year not saved yet starts as a copy of the days in force that year, so only
// what differs needs typing. Saving writes each type whose figure changed.
function YearSetTable({
  year,
  types,
  onSaved,
}: {
  year: number;
  types: LeaveType[];
  onSaved: (updated: LeaveType[]) => void;
}) {
  const paidTypes = types.filter((t) => t.paid && !t.isArchived);
  const storedFor = (t: LeaveType) => (t.defaultDaysChanges ?? []).find((c) => c.fromYear === year);
  const [values, setValues] = useState<Record<string, string>>(() =>
    Object.fromEntries(
      paidTypes.map((t) => [t.id, String(storedFor(t)?.defaultDays ?? daysForYear(t.defaultDays, t.defaultDaysChanges ?? [], year))]),
    ),
  );
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const saved = paidTypes.some((t) => storedFor(t));

  async function save() {
    const bad = paidTypes.find((t) => {
      const v = values[t.id] ?? "";
      return v.trim() === "" || Number(v) < 0 || Number(v) > 365;
    });
    if (bad) {
      setError(`Give ${bad.name} a number of days from 0 to 365.`);
      return;
    }
    setSaving(true);
    setError(null);
    try {
      const updated: LeaveType[] = [];
      for (const t of paidTypes) {
        const days = Number(values[t.id]);
        const stored = storedFor(t);
        if (stored?.defaultDays === days) continue;
        // No row in this year's set and still the figure it gets anyway: leave
        // it alone (a type added after the set was made).
        if (!stored && saved && daysForYear(t.defaultDays, t.defaultDaysChanges ?? [], year) === days) continue;
        const others = (t.defaultDaysChanges ?? []).filter((c) => c.fromYear !== year);
        updated.push(await updateLeaveType(t.id, saveBody(t, [...others, { fromYear: year, defaultDays: days }])));
      }
      onSaved(updated);
    } catch (err) {
      setError(message(err, `Could not save the days from ${year}.`));
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="space-y-4">
      <div className="overflow-x-auto">
        <table className="w-full min-w-[480px] text-sm">
          <thead>
            <tr className="border-b border-border/60">
              <th className={TH}>Code</th>
              <th className={TH}>Name</th>
              <th className={TH}>Days from {year}</th>
            </tr>
          </thead>
          <tbody>
            {paidTypes.map((t) => (
              <tr key={t.id} className="border-b border-border/60">
                <td className="px-3 py-2 font-mono text-xs">{t.code}</td>
                <td className="px-3 py-2 font-semibold text-foreground">{t.name}</td>
                <td className="px-3 py-2">
                  <input
                    className={`${INPUT} max-w-[140px]`}
                    type="number"
                    min="0"
                    max="365"
                    step="0.5"
                    aria-label={`${t.name} days from ${year}`}
                    value={values[t.id] ?? ""}
                    onChange={(e) => setValues((m) => ({ ...m, [t.id]: e.target.value }))}
                  />
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <p className="text-xs text-muted-foreground">Unpaid leave gives no days, so it isn't listed.</p>
      {error ? <p className="text-sm font-medium text-destructive">{error}</p> : null}
      <button
        type="button"
        disabled={saving}
        onClick={save}
        className="inline-flex items-center gap-2 rounded-2xl bg-primary px-5 py-2.5 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:opacity-90 disabled:opacity-50"
      >
        {saving ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
        {saved ? `Save the days from ${year}` : `Add the days from ${year}`}
      </button>
    </div>
  );
}
