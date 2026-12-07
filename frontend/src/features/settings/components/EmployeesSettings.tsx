import { useEffect, useMemo, useState } from "react";
import { Archive, ArrowLeft, ArrowRightLeft, ChevronRight, CircleAlert, CircleCheck, Download, Plus, ShieldCheck, TrendingUp, Upload, Users } from "lucide-react";
import { getEmployees, getOpenTransfers, type Employee, type EmployeeTransfer } from "@/features/employees/api";
import { getPolicies } from "@/features/policies/api";
import { getPayrollEmployees } from "@/features/payroll/api";
import { getVaultStatus } from "@/features/payroll-vault/api";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { SkeletonRows } from "@/shared/components/Skeleton";
import { personName } from "@/features/employee-portal/lib/employee-formatters";
import { SearchInput } from "@/shared/components/SearchInput";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";
import { useEnabledModules, useMyAccess } from "../lib/module-access";
import { DefaultPolicyTag } from "@/features/policies/components/DefaultPolicyTag";
import {
  CLAIMS_PAGE_SIZE,
  PaginationControls,
} from "@/features/claims/components/PaginationControls";
import { AddEmployeeModal } from "./AddEmployeeModal";
import { ImportEmployeesDialog } from "./ImportEmployeesDialog";
import { ExportEmployeesDialog } from "@/features/employees/components/ExportEmployeesDialog";
import { ImportSalaryAdjustmentsDialog } from "@/features/payroll/components/ImportSalaryAdjustmentsDialog";
import { EmployeeDetail } from "@/features/employees/components/EmployeeDetail";
import { clearEmployeeLink, readEmployeeLink } from "@/features/employees/lib/profile-link";
import { staffRole, userKind, USER_KIND_LABEL, type UserKind } from "@/features/employees/lib/user-kind";
import { AdminAccessPanel } from "./AdminAccessPanel";

const CARD =
  "rounded-[28px] border border-border/70 bg-card/90 p-5 shadow-ambient backdrop-blur-sm sm:p-6";

// A card whose table runs edge to edge: the padding belongs to the header and
// the pagination bar, not to the rows between them. Border and background are
// left off deliberately — the two boxes set their own, and a colour declared
// here would fight theirs (Tailwind resolves a conflict by stylesheet order,
// not by which class was written last).
const BOX = "overflow-hidden rounded-[28px] shadow-ambient backdrop-blur-sm";
const BOX_HEADER = "px-5 pb-3 pt-5 sm:px-6";
const BOX_FOOT =
  "flex flex-col items-start justify-between gap-2 border-t border-border/60 px-5 py-3 sm:flex-row sm:items-center sm:px-6";
// The rows run edge to edge so a hover covers the whole box, but their
// CONTENT has to line up with the box's header and pagination bar — at a flat
// px-3 the names sat 8px to the left of the heading above them. So the outer
// two columns carry the box's own padding and the inner ones stay dense.
//
// Written as pl-/pr- beside a matching pr-/pl- rather than as `px-3 pl-6`: a
// px and a pl on one element is a conflict Tailwind settles by stylesheet
// order, and this file already has a note about losing that bet.
const TH_BASE =
  "h-11 text-left text-xs font-bold uppercase tracking-[0.14em] text-muted-foreground";
const TH = `${TH_BASE} px-3`;
const TH_FIRST = `${TH_BASE} pl-5 pr-3 sm:pl-6`;
const TH_LAST = `${TH_BASE} pl-3 pr-5 sm:pr-6`;

const TD = "px-3 py-3";
const TD_FIRST = "py-3 pl-5 pr-3 sm:pl-6";
const TD_LAST = "py-3 pl-3 pr-5 text-right sm:pr-6";

const ALL = "ALL";
const ROLE_FILTERS = ["Employee", "Supervisor"] as const;
type RoleFilter = (typeof ROLE_FILTERS)[number] | typeof ALL;
// The Owner's extra filter: what each person is here.
type TypeFilter = UserKind | typeof ALL;
const TYPE_FILTERS: UserKind[] = ["employee", "both", "admin"];

// Active by default: someone who has left is a record to keep, not a person to
// manage, and listing them among the staff put leavers in "ready for payroll".
type StatusFilter = "ACTIVE" | "ARCHIVED" | typeof ALL;

// Supervisors read differently at a glance than staff, and that difference is
// what an admin scans this list for.
const ROLE_PILL: Record<string, string> = {
  Supervisor: "bg-warning text-warning-foreground",
};


// Manage User. Everyone on the staff — including admins who also work here
// (Employee & admin) — for any admin with Employees access. The Owner also
// sees who is admin only, and can filter by what each person is: who
// administers the company is the Owner's to decide, so nobody else sees it.
export function EmployeesSettings({ isOwner = false }: { isOwner?: boolean }) {
  const [searchTerm, setSearchTerm] = useState("");
  const [roleFilter, setRoleFilter] = useState<RoleFilter>(ALL);
  const [typeFilter, setTypeFilter] = useState<TypeFilter>(ALL);
  const [statusFilter, setStatusFilter] = useState<StatusFilter>("ACTIVE");
  const [page, setPage] = useState(1);
  const [readyPage, setReadyPage] = useState(1);
  const [archivedPage, setArchivedPage] = useState(1);
  const [showAdd, setShowAdd] = useState(false);
  const [showImport, setShowImport] = useState(false);
  const [showExport, setShowExport] = useState(false);
  const [showSalaryImport, setShowSalaryImport] = useState(false);
  // A link from elsewhere (a payroll run's missing field) opens one record at
  // one field. Read once, then dropped from the URL so Back stays on the list.
  const [link] = useState(() => readEmployeeLink());
  useEffect(() => {
    if (link) clearEmployeeLink();
  }, [link]);
  // Which employee's full record is open. Null = the list.
  const [selectedId, setSelectedId] = useState<string | null>(link?.userId ?? null);

  // Served from cache on a revisit, so coming back to this screen shows the
  // roster immediately and refreshes it behind the list rather than blanking
  // it. Both paths are the cache keys apiGet uses.
  const employeesQuery = useCachedQuery("/employees", getEmployees);
  const policiesQuery = useCachedQuery("/policies", getPolicies);
  // Queued moves to another company, flagged on the person's row. The list
  // stays mounted under an open employee, where transfers are scheduled and
  // cancelled — so it re-reads on that write rather than on the next visit.
  const transfersQuery = useCachedQuery("/employees/transfers", getOpenTransfers, {
    refetchOnInvalidate: true,
  });
  const pendingTransfer = useMemo(() => {
    const byUser = new Map((transfersQuery.data ?? []).map((t) => [t.userId, t]));
    return (userId: string) => byUser.get(userId);
  }, [transfersQuery.data]);
  const loading = employeesQuery.loading || policiesQuery.loading;
  // Seeded from the cache so the first frame of a revisit is the real thing
  // rather than the empty default; the effect below keeps it in step with a
  // background refresh.
  const [employees, setEmployees] = useState<Employee[]>(() => employeesQuery.data ?? []);
  const policies = policiesQuery.data ?? [];

  const loadError = employeesQuery.error ?? policiesQuery.error;

  useEffect(() => {
    if (employeesQuery.data) setEmployees(employeesQuery.data);
  }, [employeesQuery.data]);

  // The staff: Employees, Supervisors and admins who also work here. An
  // admin who is admin only holds no approval-chain place and no payroll
  // profile, so they never sit among them — the Owner sees them in a box of
  // their own below.
  const staff = useMemo(() => employees.filter((e) => staffRole(e) !== null), [employees]);
  const adminOnly = useMemo(
    () => (isOwner ? employees.filter((e) => userKind(e) === "admin") : []),
    [employees, isOwner],
  );
  // Which profiles are short of what payroll needs to include them. Read from
  // the payroll roster rather than recomputed here: that endpoint already runs
  // the same PayrollProfileReadiness check a run uses, so this badge and the
  // one inside the profile cannot disagree.
  //
  // A failure degrades to no badges rather than an error — an admin managing
  // roles should not be blocked by the payroll roster being unavailable.
  // includeArchived, so that being ABSENT from this roster means exactly one
  // thing: no payroll profile exists yet. Without it an archived profile would
  // look identical to a missing one.
  //
  // Only read for an admin whose grant includes Payroll: for anyone else the
  // roster 403s, and the badges and the bulk-fill panel below are payroll's.
  const enabledModules = useEnabledModules();
  const canPayroll = enabledModules?.has("payroll") ?? false;
  // Bulk imports match against every employee, so they need full scope as
  // well as Manage; adding someone needs Manage on Employees.
  const access = useMyAccess();
  const canEditEmployees = access.canManage("employees");
  const canImport = canEditEmployees && access.allEmployees;
  const payrollQuery = useCachedQuery(
    canPayroll ? "/payroll/employees?all" : null,
    () => getPayrollEmployees(true),
  );
  // With the Payroll Vault locked for this viewer (support), salaries load
  // empty, so "Employment" would read incomplete for everyone. Leave it out.
  const vaultQuery = useCachedQuery(canPayroll ? "/payroll/vault/status" : null, getVaultStatus);
  const salariesHidden = Boolean(vaultQuery.data?.enabled && !vaultQuery.data.unlocked);

  const readiness = useMemo(() => {
    const byUser = new Map<string, { archived: boolean; hasProfile: boolean; sections: string[] }>();
    for (const row of payrollQuery.data ?? []) {
      byUser.set(row.userId, {
        archived: row.isArchived,
        hasProfile: row.hasPayrollProfile,
        sections: salariesHidden
          ? row.profileIncompleteSections.filter((section) => section !== "Employment")
          : row.profileIncompleteSections,
      });
    }
    return byUser;
  }, [payrollQuery.data, salariesHidden]);

  // What to warn about for one person, or null when there is nothing to say.
  //
  // Someone with NO payroll profile is the strongest case, not the absent one:
  // they cannot be paid at all, and before this they showed no icon simply by
  // virtue of missing from the roster — which read as "fine".
  //
  // Archived is deliberately not a warning. They are not being paid, but that
  // is a decision rather than an omission, and the profile shows "Archived"
  // rather than "Needs setup" for exactly the same reason.
  const setupGap = (userId: string): string | null => {
    // Until the roster lands, say nothing rather than flag everyone.
    if (payrollQuery.data === undefined) return null;

    const row = readiness.get(userId);
    // Absent from the payroll roster at all should no longer happen — it lists
    // every member now — but a stale cache could still miss someone.
    if (!row) return "No payroll details yet";
    if (row.archived) return null;
    if (!row.hasProfile) return "No payroll details yet";
    return row.sections.length > 0 ? `${row.sections.join(", ")} incomplete` : null;
  };

  // Archived lives on the payroll profile, so it is read from the same roster.
  // Until that lands everyone counts as active — the default view — rather
  // than the list emptying and refilling.
  const isArchived = (userId: string) => readiness.get(userId)?.archived === true;
  const archivedCount = staff.filter((e) => isArchived(e.id)).length;
  const activeCount = staff.length - archivedCount;

  // Counted over the whole roster, not the filtered page: "3 need setup" must
  // not change because someone typed in the search box.
  const needsSetupCount = staff.filter((e) => setupGap(e.id) !== null).length;

  // No policy saved = the org's default, so it is named as that policy rather
  // than a bare "Default" that says nothing about what they are on.
  const defaultPolicy = policies.find((p) => p.isDefault && !p.isArchived) ?? null;
  const policyOf = (id: string | null) =>
    id ? (policies.find((p) => p.id === id) ?? null) : defaultPolicy;
  const policyName = (id: string | null) => policyOf(id)?.name ?? "—";
  const isDefaultPolicy = (id: string | null) =>
    defaultPolicy !== null && policyOf(id)?.id === defaultPolicy.id;

  const filtered = useMemo(() => {
    const query = searchTerm.trim().toLowerCase();
    if (typeFilter === "admin") return [];
    return staff.filter((emp) => {
      if (typeFilter !== ALL && userKind(emp) !== typeFilter) return false;
      if (roleFilter !== ALL && staffRole(emp) !== roleFilter) return false;
      if (statusFilter === "ACTIVE" && isArchived(emp.id)) return false;
      if (statusFilter === "ARCHIVED" && !isArchived(emp.id)) return false;
      if (!query) return true;
      return [
        emp.name,
        emp.nickname,
        emp.email,
        emp.employeeNumber,
        emp.jobTitle,
        emp.role,
        emp.employeeNumber,
        emp.jobTitle,
        policyName(emp.policyId),
      ]
        .filter(Boolean)
        .join(" ")
        .toLowerCase()
        .includes(query);
    });
    // isArchived closes over the payroll roster.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [staff, policies, searchTerm, roleFilter, typeFilter, statusFilter, readiness]);

  // Admin only: not on payroll, so no setup, ready or archived — just listed.
  const adminOnlyShown = useMemo(() => {
    if (typeFilter !== ALL && typeFilter !== "admin") return [];
    if (roleFilter !== ALL || statusFilter === "ARCHIVED") return [];
    const query = searchTerm.trim().toLowerCase();
    return adminOnly.filter(
      (emp) => !query || [emp.name, emp.email, emp.role].join(" ").toLowerCase().includes(query),
    );
  }, [adminOnly, typeFilter, roleFilter, statusFilter, searchTerm]);

  // Two boxes, not two tabs: the people who cannot be paid yet are the whole
  // reason an admin opens this screen, so they sit at the top of the same page
  // as everyone else rather than behind a tab nobody clicks.
  const needsSetup = useMemo(
    () => filtered.filter((e) => !isArchived(e.id) && setupGap(e.id) !== null),
    // setupGap closes over the payroll roster; `filtered` and that are the
    // only inputs that move.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [filtered, readiness, payrollQuery.data],
  );
  const ready = useMemo(
    () => filtered.filter((e) => !isArchived(e.id) && setupGap(e.id) === null),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [filtered, readiness, payrollQuery.data],
  );
  // Their own box: not "ready for payroll" (a run leaves them out) and not a
  // setup problem either.
  const archived = useMemo(
    () => filtered.filter((e) => isArchived(e.id)),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [filtered, readiness],
  );

  // Paged apart, so clearing the backlog at the top does not shuffle the
  // list of people who are already fine.
  useEffect(() => {
    setPage(1);
    setReadyPage(1);
    setArchivedPage(1);
  }, [searchTerm, roleFilter, typeFilter, statusFilter]);

  const setupPages = Math.max(1, Math.ceil(needsSetup.length / CLAIMS_PAGE_SIZE));
  const setupCurrent = Math.min(page, setupPages);
  const setupSlice = needsSetup.slice(
    (setupCurrent - 1) * CLAIMS_PAGE_SIZE,
    setupCurrent * CLAIMS_PAGE_SIZE,
  );

  const readyPages = Math.max(1, Math.ceil(ready.length / CLAIMS_PAGE_SIZE));
  const readyCurrent = Math.min(readyPage, readyPages);
  const readySlice = ready.slice(
    (readyCurrent - 1) * CLAIMS_PAGE_SIZE,
    readyCurrent * CLAIMS_PAGE_SIZE,
  );

  const archivedPages = Math.max(1, Math.ceil(archived.length / CLAIMS_PAGE_SIZE));
  const archivedCurrent = Math.min(archivedPage, archivedPages);
  const archivedSlice = archived.slice(
    (archivedCurrent - 1) * CLAIMS_PAGE_SIZE,
    archivedCurrent * CLAIMS_PAGE_SIZE,
  );

  // Distinct from "needs setup": these pass every readiness check and would
  // simply be paid nothing, which blocks a submission just as hard.
  // Salaries hidden by the vault can't be judged, so say nothing.
  const noSalary = (salariesHidden ? [] : payrollQuery.data ?? []).filter(
    (row) =>
      row.notPayableReason === null &&
      (row.salaryType === "MONTHLY" ? row.monthlySalary : row.hourlyRate) === null,
  );

  const selected = employees.find((e) => e.id === selectedId) ?? null;
  // Against the chosen status, so the default Active view doesn't read as
  // filtered just because archived people exist.
  const statusTotal =
    statusFilter === "ACTIVE" ? activeCount : statusFilter === "ARCHIVED" ? archivedCount : staff.length;
  const narrowed = filtered.length !== statusTotal;
  // Admin-only people count as active (they're never archived) for the Owner.
  const adminOnlyTotal = statusFilter === "ARCHIVED" ? 0 : adminOnly.length;

  // A row opens the full record, as in the previous system. The list stays a
  // list — every field is edited in one place rather than three of them being
  // editable inline and the rest hidden.
  // Admin only: there's no employee record to show — just their access,
  // and the way to give them an employee record.
  if (selected && userKind(selected) === "admin") {
    return (
      <div className="space-y-4">
        <button
          type="button"
          onClick={() => setSelectedId(null)}
          className="inline-flex items-center gap-1.5 text-sm font-semibold text-muted-foreground transition hover:text-foreground"
        >
          <ArrowLeft className="h-4 w-4" />
          All users
        </button>
        <div className={CARD}>
          <div className="flex flex-wrap items-center gap-2">
            <h2 className="text-lg font-black text-foreground">
              {personName(selected.name, selected.email, undefined, selected.nickname)}
            </h2>
            <span className="rounded-full bg-primary/10 px-2.5 py-1 text-[11px] font-bold text-primary">
              {selected.role}
            </span>
            <span className="rounded-full bg-muted px-2.5 py-1 text-[11px] font-bold text-muted-foreground">
              Not on payroll
            </span>
          </div>
          <p className="mt-1 text-sm text-muted-foreground">{selected.email}</p>
        </div>
        <AdminAccessPanel
          employee={selected}
          onChanged={(updated) => setEmployees((cur) => cur.map((e) => (e.id === updated.id ? updated : e)))}
          onRemoved={() => {
            setEmployees((cur) => cur.filter((e) => e.id !== selected.id));
            setSelectedId(null);
          }}
        />
      </div>
    );
  }

  if (selected) {
    return (
      <EmployeeDetail
        isOwner={isOwner}
        onRemoved={() => {
          setEmployees((cur) => cur.filter((e) => e.id !== selected.id));
          setSelectedId(null);
        }}
        employee={selected}
        policies={policies}
        initialSection={link?.userId === selected.id ? (link.section ?? undefined) : undefined}
        focusField={link?.userId === selected.id ? (link.field ?? undefined) : undefined}
        onBack={() => setSelectedId(null)}
        onSaved={(updated) => {
          setEmployees((cur) => cur.map((e) => (e.id === updated.id ? updated : e)));
          // Archiving is saved on the profile, but read here from the payroll
          // roster — a different cache key — so refresh it, or someone just
          // archived stays under Active until a reload.
          void payrollQuery.refresh();
        }}
      />
    );
  }

  return (
    <div className="space-y-5">
      {/* Who you are looking at: the roster's size, its backlog, and the two
          controls that change it. Everything below is a consequence of this
          card, which is why it carries no rows of its own. */}
      <div className={`${CARD} space-y-5`}>
        {/* Two rows, split by what the controls DO: the title with the two
            actions that change the roster, then the filters that only change
            what you're looking at. One wrapping row of five controls left
            Add employee stranded on a line of its own. */}
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="flex min-w-0 flex-wrap items-center gap-2">
            <h2 className="text-lg font-black text-foreground">Users</h2>
            {/* Hidden until the roster is in. A count of 0 next to a table of
                skeleton rows reads as "this company has no employees", which is
                a different and alarming statement. */}
            {loading ? null : (
              <span className="inline-flex items-center gap-1 whitespace-nowrap rounded-full bg-muted px-2.5 py-1 text-[11px] font-bold text-muted-foreground">
                <Users className="h-3 w-3" />
                {narrowed || adminOnlyShown.length !== adminOnlyTotal
                  ? `${filtered.length + adminOnlyShown.length} of ${statusTotal + adminOnlyTotal}`
                  : statusTotal + adminOnlyTotal}
              </span>
            )}

            {/* The total, so "is anyone unpayable?" is answerable without
                scanning every row — the box below then says who. */}
            {!loading && needsSetupCount > 0 ? (
              <span className="inline-flex items-center gap-1 whitespace-nowrap rounded-full bg-warning px-2.5 py-1 text-[11px] font-bold text-warning-foreground">
                <CircleAlert className="h-3 w-3" />
                {needsSetupCount} need setup
              </span>
            ) : null}
          </div>

          {/* Import beside Add employee, quieter than it: onboarding a batch is
              the rarer act. It is also the one bulk path — adding people and
              updating every field, payroll details included. */}
          <div className="flex flex-wrap items-center gap-2">
            {canImport ? (
              <button
                type="button"
                onClick={() => setShowImport(true)}
                className="inline-flex h-10 items-center gap-1.5 rounded-xl border border-border/70 bg-card px-3.5 text-sm font-semibold text-foreground transition hover:bg-muted"
              >
                <Upload className="h-4 w-4" />
                Import
              </button>
            ) : null}
            <button
              type="button"
              onClick={() => setShowExport(true)}
              className="inline-flex h-10 items-center gap-1.5 rounded-xl border border-border/70 bg-card px-3.5 text-sm font-semibold text-foreground transition hover:bg-muted"
            >
              <Download className="h-4 w-4" />
              Export
            </button>
            {/* An increment round for many people at once — payroll's, so only
                for an admin whose grant includes Payroll. */}
            {canPayroll && access.canManage("payroll") && access.allEmployees ? (
              <button
                type="button"
                onClick={() => setShowSalaryImport(true)}
                className="inline-flex h-10 items-center gap-1.5 rounded-xl border border-border/70 bg-card px-3.5 text-sm font-semibold text-foreground transition hover:bg-muted"
              >
                <TrendingUp className="h-4 w-4" />
                Salary adjustments
              </button>
            ) : null}
            {canEditEmployees ? (
              <button
                type="button"
                onClick={() => setShowAdd(true)}
                className="inline-flex h-10 items-center gap-1.5 rounded-xl bg-primary px-4 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:opacity-90"
              >
                <Plus className="h-4 w-4" />
                Add user
              </button>
            ) : null}
          </div>
        </div>

        {/* The filters: search takes the room, the two dropdowns keep a fixed
            width beside it. Role is a filter, not a tab row — three roles is
            not a navigation decision. */}
        <div className="flex flex-col gap-2 sm:flex-row">
          <SearchInput
            value={searchTerm}
            onChange={setSearchTerm}
            placeholder="Search users"
            className="w-full sm:flex-1"
            inputClassName="h-10 rounded-xl border-border/70 bg-card/90 focus-visible:ring-primary focus-visible:ring-offset-0"
          />
          <div className={`grid gap-2 sm:flex ${isOwner ? "grid-cols-3" : "grid-cols-2"}`}>
            {isOwner ? (
              <Select value={typeFilter} onValueChange={(next) => setTypeFilter(next as TypeFilter)}>
                <SelectTrigger
                  aria-label="Filter by type"
                  className="h-10 w-full rounded-xl border-border/70 bg-card/90 text-sm sm:w-44"
                >
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={ALL}>All types</SelectItem>
                  {TYPE_FILTERS.map((kind) => (
                    <SelectItem key={kind} value={kind}>
                      {USER_KIND_LABEL[kind]}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            ) : null}
            <Select
              value={roleFilter}
              onValueChange={(next) => setRoleFilter(next as RoleFilter)}
            >
              <SelectTrigger
                aria-label="Filter by role"
                className="h-10 w-full rounded-xl border-border/70 bg-card/90 text-sm sm:w-40"
              >
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value={ALL}>All roles</SelectItem>
                {ROLE_FILTERS.map((role) => (
                  <SelectItem key={role} value={role}>
                    {role}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>

            <Select
              value={statusFilter}
              onValueChange={(next) => setStatusFilter(next as StatusFilter)}
            >
              <SelectTrigger
                aria-label="Filter by status"
                className="h-10 w-full rounded-xl border-border/70 bg-card/90 text-sm sm:w-40"
              >
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="ACTIVE">Active ({activeCount})</SelectItem>
                <SelectItem value="ARCHIVED">Archived ({archivedCount})</SelectItem>
                <SelectItem value={ALL}>All statuses</SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>

        {loadError ? <p className="text-sm font-medium text-destructive">{loadError}</p> : null}

        {/* Passes every readiness check and would still be paid nothing — a
            different problem from an incomplete profile, and one that blocks a
            submission just as hard, so it is said separately. */}
        {!loading && noSalary.length > 0 ? (
          <p className="rounded-2xl border border-warning/30 bg-warning/10 p-3 text-xs leading-snug text-foreground">
            <span className="font-bold">
              {noSalary.length} {noSalary.length === 1 ? "person has" : "people have"} no salary on
              file.
            </span>{" "}
            They generate a zero payslip, which blocks the run from being submitted:{" "}
            {noSalary.map((r) => r.name).join(", ")}.
          </p>
        ) : null}

      </div>

      {loading ? (
        <div className={CARD}>
          <div className="overflow-x-auto">
            <table className="w-full min-w-[760px] text-sm">
              <tbody>
                <SkeletonRows rows={5} widths={["w-44", "w-20", "w-24", "w-4"]} />
              </tbody>
            </table>
          </div>
        </div>
      ) : filtered.length === 0 && adminOnlyShown.length === 0 ? (
        <div className={CARD}>
          <p className="py-8 text-center text-sm text-muted-foreground">
            {staff.length === 0 && adminOnly.length === 0
              ? "No users yet. Add the first one to get started."
              : statusFilter === "ARCHIVED" && archivedCount === 0
                ? "No archived users."
                : "No users match these filters."}
          </p>
        </div>
      ) : (
        <>
          {/* Two boxes, not two tabs and not two sections of one card: the
              people who cannot be paid yet are a different list with a
              different job, and giving the backlog its own walls is what
              makes "how much is left?" answerable at a glance. It comes
              first because it is what the admin came to clear. */}
          {/* `--warning` is ALREADY a pale amber (93% lightness), so the /5 and
              /10 this box started at were a tint of a tint and it read as
              white. The strip is the token at full strength — the same pairing
              as the warning chips — and the body a light wash of it. */}
          {needsSetup.length > 0 ? (
            <section
              className={`${BOX} border border-warning-foreground/30 bg-warning/30`}
            >
              <header className={`${BOX_HEADER} bg-warning`}>
                <h3 className="flex items-center gap-2 text-sm font-bold text-warning-foreground">
                  <CircleAlert className="size-4" aria-hidden />
                  {needsSetup.length}{" "}
                  {needsSetup.length === 1 ? "person needs" : "people need"} payroll setup
                </h3>
                <p className="mt-0.5 text-xs text-warning-foreground/80">
                  Missing statutory or compensation details. Open anyone to complete their profile,
                  or update everyone at once with Import above.
                </p>
              </header>
              <EmployeeRows
                rows={setupSlice}
                policyName={policyName}
                isDefaultPolicy={isDefaultPolicy}
                setupGap={setupGap}
                isArchived={isArchived}
                pendingTransfer={pendingTransfer}
                onOpen={setSelectedId}
              />
              <PaginationControls
                className={BOX_FOOT}
                currentPage={setupCurrent}
                totalItems={needsSetup.length}
                itemNoun="people"
                onPageChange={setPage}
              />
            </section>
          ) : null}

          {ready.length > 0 ? (
            <section className={`${BOX} border border-border/70 bg-card/90`}>
              <header className={BOX_HEADER}>
                <h3 className="flex items-center gap-2 text-sm font-bold text-foreground">
                  <CircleCheck className="size-4 text-success" aria-hidden />
                  {ready.length} ready for payroll
                </h3>
                <p className="mt-0.5 text-xs text-muted-foreground">
                  Complete profiles — these are the people a run will include.
                </p>
              </header>
              <EmployeeRows
                rows={readySlice}
                policyName={policyName}
                isDefaultPolicy={isDefaultPolicy}
                setupGap={setupGap}
                isArchived={isArchived}
                pendingTransfer={pendingTransfer}
                onOpen={setSelectedId}
              />
              <PaginationControls
                className={BOX_FOOT}
                currentPage={readyCurrent}
                totalItems={ready.length}
                itemNoun="people"
                onPageChange={setReadyPage}
              />
            </section>
          ) : null}

          {archived.length > 0 ? (
            <section className={`${BOX} border border-border/70 bg-card/90`}>
              <header className={BOX_HEADER}>
                <h3 className="flex items-center gap-2 text-sm font-bold text-foreground">
                  <Archive className="size-4 text-muted-foreground" aria-hidden />
                  {archived.length} archived
                </h3>
                <p className="mt-0.5 text-xs text-muted-foreground">
                  No longer employed. Kept for their payslips and records; a run leaves them out.
                </p>
              </header>
              <EmployeeRows
                rows={archivedSlice}
                policyName={policyName}
                isDefaultPolicy={isDefaultPolicy}
                setupGap={setupGap}
                isArchived={isArchived}
                pendingTransfer={pendingTransfer}
                onOpen={setSelectedId}
              />
              <PaginationControls
                className={BOX_FOOT}
                currentPage={archivedCurrent}
                totalItems={archived.length}
                itemNoun="people"
                onPageChange={setArchivedPage}
              />
            </section>
          ) : null}
          {adminOnlyShown.length > 0 ? (
            <section className={`${BOX} border border-border/70 bg-card/90`}>
              <header className={BOX_HEADER}>
                <h3 className="flex items-center gap-2 text-sm font-bold text-foreground">
                  <ShieldCheck className="size-4 text-primary" aria-hidden />
                  {adminOnlyShown.length} admin only
                </h3>
                <p className="mt-0.5 text-xs text-muted-foreground">
                  They run the admin portal but aren't on the staff — not paid by payroll, no policy, leave or
                  claims. Only you, the owner, see them here.
                </p>
              </header>
              <AdminOnlyRows rows={adminOnlyShown} onOpen={setSelectedId} />
            </section>
          ) : null}
        </>
      )}

      {/* Dialogs sit outside the list branch: their buttons live in the header
          card, so neither can be open while the list is still loading. */}
      {showAdd ? (
        <AddEmployeeModal
          policies={policies}
          isOwner={isOwner}
          onClose={() => setShowAdd(false)}
          onCreated={(created) => {
            setEmployees((cur) => [created, ...cur]);
            setShowAdd(false);
          }}
        />
      ) : null}

      {showExport ? <ExportEmployeesDialog onClose={() => setShowExport(false)} /> : null}

      {showSalaryImport ? (
        <ImportSalaryAdjustmentsDialog
          onClose={() => setShowSalaryImport(false)}
          // New salaries change the payroll roster's figures.
          onImported={() => void payrollQuery.refresh()}
        />
      ) : null}

      {showImport ? (
        <ImportEmployeesDialog
          onClose={() => setShowImport(false)}
          // A bulk import can both create and update, so the list is
          // refetched rather than patched from the response — and the payroll
          // roster too, since the same file carries payroll details.
          onImported={() => {
            void employeesQuery.refresh();
            void payrollQuery.refresh();
          }}
        />
      ) : null}
    </div>
  );
}

// One table body, used by both sections so a row reads identically whichever
// half it is in — only the Status cell differs, and it differs because the
// person does.
function EmployeeRows({
  rows,
  policyName,
  isDefaultPolicy,
  setupGap,
  isArchived,
  pendingTransfer,
  onOpen,
}: {
  rows: Employee[];
  policyName: (id: string | null) => string;
  isDefaultPolicy: (id: string | null) => boolean;
  setupGap: (userId: string) => string | null;
  isArchived: (userId: string) => boolean;
  pendingTransfer: (userId: string) => EmployeeTransfer | undefined;
  onOpen: (id: string) => void;
}) {
  return (
    <div className="overflow-x-auto">
      <table className="w-full min-w-[760px] text-sm">
        <thead>
          <tr className="border-y border-border/60">
            <th className={TH_FIRST}>Person</th>
            <th className={TH}>Role</th>
            <th className={TH}>Policy</th>
            <th className={TH}>Status</th>
            <th className={TH_LAST} />
          </tr>
        </thead>
        <tbody>
          {rows.map((emp) => {
            const gap = setupGap(emp.id);
            const transfer = pendingTransfer(emp.id);
            return (
              <tr
                key={emp.id}
                tabIndex={0}
                onClick={() => onOpen(emp.id)}
                onKeyDown={(event) => {
                  if (event.key === "Enter" || event.key === " ") {
                    event.preventDefault();
                    onOpen(emp.id);
                  }
                }}
                className="group cursor-pointer border-b border-border/60 transition-colors last:border-0 hover:bg-muted/70 focus-visible:bg-muted/70 focus-visible:outline-none"
              >
                <td className={TD_FIRST}>
                  <div className="min-w-0">
                    <p className="truncate font-semibold text-foreground">
                      {personName(emp.name, emp.email, undefined, emp.nickname)}
                    </p>
                    <p className="truncate text-xs text-muted-foreground">
                      {[emp.jobTitle, emp.employeeNumber].filter(Boolean).join(" · ") || emp.email}
                    </p>
                    {transfer ? (
                      <p className="mt-1 inline-flex items-center gap-1 rounded-full border border-warning-foreground/25 bg-warning px-2 py-0.5 text-[11px] font-bold text-warning-foreground">
                        <ArrowRightLeft className="size-3" aria-hidden />
                        {transfer.status === "FAILED" ? "Transfer failed" : "Transfer"} →{" "}
                        {transfer.targetOrganizationName} on {transfer.effectiveDate.slice(0, 10)}
                      </p>
                    ) : null}
                  </div>
                </td>
                <td className={TD}>
                  <span className="inline-flex flex-wrap gap-1">
                    <span
                      className={`rounded-full px-2.5 py-1 text-[11px] font-bold ${
                        ROLE_PILL[staffRole(emp) ?? ""] ?? "bg-muted text-muted-foreground"
                      }`}
                    >
                      {staffRole(emp)}
                    </span>
                    {userKind(emp) === "both" ? (
                      <span className="rounded-full bg-primary/10 px-2.5 py-1 text-[11px] font-bold text-primary">
                        {emp.role}
                      </span>
                    ) : null}
                  </span>
                </td>
                <td className={`${TD} text-muted-foreground`}>
                  {policyName(emp.policyId)}
                  {isDefaultPolicy(emp.policyId) ? <DefaultPolicyTag /> : null}
                </td>
                <td className={TD}>
                  {/* The row's own answer to "can this person be paid?", in
                      words rather than an icon — it is the column an admin is
                      scanning, so it should not need a hover to read. */}
                  {/* The warning chip is bordered like the Ready one beside
                      it: its row sits on an amber wash, so a fill alone no
                      longer separates it from its background. */}
                  {isArchived(emp.id) ? (
                    <span className="inline-flex items-center gap-1.5 rounded-full border border-border/70 bg-muted px-2.5 py-1 text-[11px] font-bold text-muted-foreground">
                      <Archive className="size-3" aria-hidden />
                      Archived
                    </span>
                  ) : gap ? (
                    <span className="inline-flex items-center gap-1.5 rounded-full border border-warning-foreground/25 bg-warning px-2.5 py-1 text-[11px] font-bold text-warning-foreground">
                      <CircleAlert className="size-3" aria-hidden />
                      {gap}
                    </span>
                  ) : (
                    <span className="inline-flex items-center gap-1.5 rounded-full border border-success/30 bg-success/10 px-2.5 py-1 text-[11px] font-bold text-success">
                      <CircleCheck className="size-3" aria-hidden />
                      Ready
                    </span>
                  )}
                </td>
                <td className={TD_LAST}>
                  <ChevronRight className="ml-auto h-4 w-4 text-muted-foreground transition-transform group-hover:translate-x-0.5 group-hover:text-foreground" />
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

// Admin-only people: who they are and their admin seat. Nothing about
// payroll, because they aren't on it.
function AdminOnlyRows({ rows, onOpen }: { rows: Employee[]; onOpen: (id: string) => void }) {
  return (
    <div className="overflow-x-auto">
      <table className="w-full min-w-[760px] text-sm">
        <thead>
          <tr className="border-y border-border/60">
            <th className={TH_FIRST}>Person</th>
            <th className={TH}>Access</th>
            <th className={TH}>Status</th>
            <th className={TH_LAST} />
          </tr>
        </thead>
        <tbody>
          {rows.map((emp) => (
            <tr
              key={emp.id}
              tabIndex={0}
              onClick={() => onOpen(emp.id)}
              onKeyDown={(event) => {
                if (event.key === "Enter" || event.key === " ") {
                  event.preventDefault();
                  onOpen(emp.id);
                }
              }}
              className="group cursor-pointer border-b border-border/60 transition-colors last:border-0 hover:bg-muted/70 focus-visible:bg-muted/70 focus-visible:outline-none"
            >
              <td className={TD_FIRST}>
                <p className="truncate font-semibold text-foreground">
                  {personName(emp.name, emp.email, undefined, emp.nickname)}
                </p>
                <p className="truncate text-xs text-muted-foreground">{emp.email}</p>
              </td>
              <td className={TD}>
                <span className="rounded-full bg-primary/10 px-2.5 py-1 text-[11px] font-bold text-primary">
                  {emp.role}
                </span>
              </td>
              <td className={TD}>
                <span className="inline-flex items-center gap-1.5 rounded-full border border-border/70 bg-muted px-2.5 py-1 text-[11px] font-bold text-muted-foreground">
                  Not on payroll
                </span>
              </td>
              <td className={TD_LAST}>
                <ChevronRight className="ml-auto h-4 w-4 text-muted-foreground transition-transform group-hover:translate-x-0.5 group-hover:text-foreground" />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
