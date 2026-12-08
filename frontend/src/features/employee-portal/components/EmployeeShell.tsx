import { useEffect, useMemo, useRef, useState } from "react";
import { PortalSwitchMenuItem } from "@/features/auth/components/PortalSwitchMenuItem";
import { useUrlNav } from "@/shared/lib/use-url-nav";
import { usePageTracking } from "@/features/activity/lib/use-page-tracking";
import { ExternalLink, LifeBuoy, KeyRound, LoaderCircle, LogOut, MoreVertical } from "lucide-react";
import { leaveOrg } from "@/features/auth/api";
import { useConfirm } from "@/shared/components/ConfirmDialog";
import { AttendanceView } from "@/features/attendance/components/AttendanceView";
import { launchAppraisifyInNewTab } from "@/features/appraisify/api";
import { ClaimsPage } from "@/features/claims/components/ClaimsPage";
import { LeavePage } from "@/features/leave/components/LeavePage";
import { getAccounts, getMyProjects, getOrganization } from "@/features/settings/api";
import { getLeaveTypes } from "@/features/leave/api";
import { NotificationBell } from "@/features/notifications/components/NotificationBell";
import { OrgSwitcher, OrgSwitcherMenuList } from "@/features/admin/components/OrgSwitcher";
import { PushToggleMenuItem } from "@/features/notifications/components/PushToggleMenuItem";
import { GuideMenuItem } from "@/shared/components/GuideMenuItem";
import { useWhatsNew, WhatsNewMenuItem } from "@/features/whats-new/components/WhatsNew";
import { OverflowTabList } from "@/shared/components/OverflowTabList";
import type { SignedInUser } from "@/shared/types/session";
import { buildInitials, personName } from "../lib/employee-formatters";
import { useApprovalCounts } from "../lib/use-approval-counts";
import {
  defaultSubOf,
  employeeNav,
  findNavItem,
  NAV_FALLBACK,
  normaliseEmployeeNav,
} from "../lib/nav";
import type { EmployeeNavItem, EmployeeView } from "../lib/types";
import { DashboardView } from "./DashboardView";
import { PayslipsView } from "@/features/payslips/components/PayslipsView";
import { ChangePasswordModal } from "@/features/auth/components/ChangePasswordModal";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { getMyModuleAccess } from "@/features/policies/api";

function CountBadge({ count, className = "" }: { count: number; className?: string }) {
  if (count <= 0) return null;
  return (
    <span
      className={`flex h-5 min-w-[1.25rem] shrink-0 items-center justify-center rounded-full bg-destructive px-1 text-[10px] font-bold text-destructive-foreground ${className}`}
    >
      {count > 99 ? "99+" : count}
    </span>
  );
}

export function EmployeeShell({
  user,
  onLogout,
  onOpenSupport,
}: {
  user: SignedInUser;
  onLogout: () => void;
  // Superadmins only: opens the Fusioneta support page.
  onOpenSupport?: () => void;
}) {
  // A company they no longer work at (left, or transferred out): kept so they
  // can still read its payslips, and nothing else — the server refuses writes.
  const former = user.formerEmployee === true;
  const isSupervisor = user.role === "Supervisor" && !former;
  // Mirrors the admin shell: the view lives in the URL so Back steps through
  // the portal rather than out of it. See shared/lib/use-url-nav.
  const [nav, go] = useUrlNav(NAV_FALLBACK, normaliseEmployeeNav);

  const moduleQuery = useCachedQuery("/policies/mine/modules", getMyModuleAccess);
  const moduleAccess = moduleQuery.data ?? null;

  // Modules the employee's own policy switches off — a part-time policy with
  // Claims and Leave unticked. Until this landed the checkboxes saved and
  // nothing read them, so those tabs stayed on screen and the endpoints behind
  // them still answered.
  //
  // Defaults to showing everything while the first read is in flight: hiding a
  // tab and then putting it back is worse than a moment of showing it, and the
  // endpoints refuse on their own regardless.
  function policyOff(id: EmployeeView) {
    if (id === "claims") return moduleAccess?.claims === false;
    if (id === "leave") return moduleAccess?.leave === false;
    if (id === "attendance") return moduleAccess?.attendance === false;
    return false;
  }

  // The policy covers a person's OWN use of a module. A supervisor's queues
  // (Claims queue, leave Approvals, Team…) are about their team, and the
  // backend deliberately doesn't gate them by policy — so they stay, and only
  // the person's own pages go.
  const visibleChildren = (item: EmployeeNavItem) =>
    (item.children ?? []).filter((c) => (c.supervisorOnly ? isSupervisor : !policyOff(item.id)));

  // A section with sub-pages shows while any of them is visible; one without
  // (a plain tab) follows its module's switch.
  const sectionShown = (item: EmployeeNavItem) => {
    if (former) return item.id === "payslips";
    if (item.children?.length) return visibleChildren(item).length > 0;
    return !policyOff(item.id);
  };
  const navItems = employeeNav.filter(sectionShown);

  // A link, bookmark or notification can name a section the policy hides
  // altogether (Leave, for an employee with Leave off): show the dashboard
  // rather than a page whose every request is refused.
  const requestedView = nav.parent as EmployeeView;
  const activeView: EmployeeView = former
    ? "payslips"
    : sectionShown(findNavItem(requestedView))
      ? requestedView
      : "dashboard";
  const activeItem = findNavItem(activeView);
  const activeChildren = visibleChildren(activeItem);
  const sub = activeView === requestedView ? nav.child : null;
  // A link or bookmark can still name a page the policy hides (My Leave with
  // Leave off): show the first page this person can see instead.
  const shownSub =
    activeChildren.length > 0 && !activeChildren.some((c) => c.id === sub)
      ? activeChildren[0].id
      : sub;

  const [leaving, setLeaving] = useState(false);
  const [leaveError, setLeaveError] = useState<string | null>(null);
  const [confirm, confirmDialog] = useConfirm();
  usePageTracking(activeView, shownSub);
  const [organizationName, setOrganizationName] = useState<string | null>(null);
  const [accountMenuOpen, setAccountMenuOpen] = useState(false);
  const whatsNew = useWhatsNew(user.email, "everyone");
  const [changePasswordOpen, setChangePasswordOpen] = useState(false);
  const accountMenuRef = useRef<HTMLDivElement | null>(null);

  const initials = useMemo(() => buildInitials(user.email, user.name), [user.email, user.name]);
  const displayName = useMemo(() => personName(user.name, user.email), [user.name, user.email]);

  // The org name never changes during a session, so once is enough — it was
  // being refetched on every mount of the shell.
  const orgQuery = useCachedQuery("/organizations/current", getOrganization);

  // Warm the reference data the forms need, here rather than when a form
  // opens.
  //
  // The claim and overtime modals read these through useCachedQuery too, so on
  // a cold cache they were fetching at the moment they rendered — the account
  // and project rows arrived a round trip after the form did, and the fields
  // grew into a layout that had already settled. Nothing about that is a
  // skeleton problem; the data simply wasn't asked for early enough.
  //
  // Requested once per session, shared by key with every reader, and small:
  // one org, one account list, one project list. The employee's own projects,
  // not the org's, because that is the key the forms use — /projects would
  // warm a different entry and leave them cold.
  useCachedQuery("/accounts", getAccounts);
  useCachedQuery("/projects/mine", getMyProjects);
  useCachedQuery("/leave-types", getLeaveTypes);
  useEffect(() => {
    setOrganizationName(orgQuery.data?.name ?? null);
  }, [orgQuery.data]);

  // Live — see useApprovalCounts. These used to be fetched once on mount and
  // refreshed only after a CLAIM decision, so approving leave, attendance or
  // overtime, or a teammate submitting something new, left them stale until
  // the page was reloaded.
  const approvals = useApprovalCounts(isSupervisor);
  const claimBadge = approvals.claims;
  const leaveBadge = approvals.leave;
  const attendanceBadge = approvals.attendance;
  const refreshBadges = approvals.refresh;

  useEffect(() => {
    if (!accountMenuOpen) return;

    function handlePointerDown(event: PointerEvent) {
      if (!accountMenuRef.current?.contains(event.target as Node)) {
        setAccountMenuOpen(false);
      }
    }

    function handleKeyDown(event: KeyboardEvent) {
      if (event.key === "Escape") setAccountMenuOpen(false);
    }

    document.addEventListener("pointerdown", handlePointerDown);
    document.addEventListener("keydown", handleKeyDown);
    return () => {
      document.removeEventListener("pointerdown", handlePointerDown);
      document.removeEventListener("keydown", handleKeyDown);
    };
  }, [accountMenuOpen]);

  // "Leave company": a former employee removes this company from their own
  // account. The company keeps their records; they just stop seeing it.
  async function handleLeaveCompany() {
    const orgId = orgQuery.data?.id;
    if (!orgId) return;
    const ok = await confirm({
      title: `Leave ${organizationName ?? "this company"}?`,
      message:
        "It disappears from your account, and you won't be able to open your payslips from here any more — download any you need first. The company keeps your records; ask HR if you need something later.",
      confirmLabel: "Leave company",
      destructive: true,
    });
    if (!ok) return;

    setLeaving(true);
    setLeaveError(null);
    try {
      await leaveOrg(orgId);
      // The server moved the session to your current company, or ended it if
      // there is none; a reload boots into whichever it was.
      window.location.reload();
    } catch (e) {
      setLeaveError(e instanceof Error ? e.message : "Could not leave this company.");
      setLeaving(false);
    }
  }

  function badgeFor(view: EmployeeView) {
    return view === "claims" ? claimBadge : view === "leave" ? leaveBadge : view === "attendance" ? attendanceBadge : 0;
  }

  function childBadge(childId: string) {
    return childId === "claims-queue"
      ? claimBadge
      : childId === "leave-approvals"
        ? leaveBadge
        : childId === "att-approvals"
          ? attendanceBadge
          : 0;
  }

  function selectParent(id: EmployeeView) {
    const item = findNavItem(id);
    // The first sub-page this person can see: a supervisor whose policy has
    // Leave off opens Leave on Approvals, not on their own (hidden) leave.
    go({ parent: id, child: visibleChildren(item)[0]?.id ?? defaultSubOf(item) });
  }

  function selectChild(parentId: EmployeeView, childId: string) {
    go({ parent: parentId, child: childId });
  }

  // A notification's url is a bare frontend path (e.g. "/leave") — this app
  // has no router, so map the paths the backend actually sends to nav ids.
  // Anything unmapped just closes the bell without navigating.
  function navigateFromNotification(url: string) {
    const path = url.split("?")[0];
    if (path === "/claims") selectChild("claims", isSupervisor ? "claims-queue" : "claims-mine");
    else if (path === "/leave") selectChild("leave", isSupervisor ? "leave-approvals" : "leave-mine");
    else if (path === "/attendance") selectChild("attendance", isSupervisor ? "att-approvals" : "att-dashboard");
    else if (path === "/overtime") selectChild("attendance", "att-overtime");
  }

  return (
    <div className="min-h-screen bg-background lg:grid lg:grid-cols-[280px_1fr]">
      <aside className="hidden min-h-screen flex-col border-r border-border/60 bg-card/72 p-6 backdrop-blur-xl lg:flex">
        <div className="self-center text-center">
          <img src="/brand-logo.png" alt="AltomateHR logo" className="h-auto w-[148px] object-contain" />
          <p className="mt-2 text-xs font-semibold uppercase tracking-[0.16em] text-muted-foreground">
            Employee Portal
          </p>
        </div>

        <nav className="mt-10 space-y-2">
          {navItems.map((item) => {
            const Icon = item.icon;
            const active = item.id === activeView;
            const kids = visibleChildren(item);

            return (
              <div key={item.id}>
                <button
                  type="button"
                  onClick={() => selectParent(item.id)}
                  className={`flex w-full items-center gap-3 rounded-[22px] border px-4 py-3 text-left text-sm font-semibold transition-all ${
                    active
                      ? "border-primary/40 bg-card text-primary shadow-ambient"
                      : "border-transparent text-muted-foreground hover:bg-surface-low hover:text-foreground"
                  }`}
                >
                  <Icon className="h-4 w-4" />
                  <span>{item.label}</span>
                  <CountBadge count={badgeFor(item.id)} className="ml-auto" />
                </button>

                {active && kids.length > 1 ? (
                  <div className="ml-5 mt-1 space-y-0.5 border-l border-border/60 pl-4">
                    {kids.map((child) => {
                      const childActive = child.id === shownSub;
                      return (
                        <button
                          key={child.id}
                          type="button"
                          onClick={() => selectChild(item.id, child.id)}
                          className={`flex w-full items-center rounded-lg px-3 py-1.5 text-left text-xs font-semibold transition-colors ${
                            childActive
                              ? "bg-primary/10 text-primary"
                              : "text-muted-foreground hover:bg-surface-low hover:text-foreground"
                          }`}
                        >
                          <span>{child.label}</span>
                          <CountBadge count={childBadge(child.id)} className="ml-auto" />
                        </button>
                      );
                    })}
                  </div>
                ) : null}
              </div>
            );
          })}
        </nav>
      </aside>

      <div className="flex min-h-screen min-w-0 flex-col">
        <header className="sticky top-0 z-30 border-b border-border/55 bg-background/82 backdrop-blur-xl">
          <div className="mx-auto flex w-full max-w-6xl items-center justify-between gap-4 px-6 py-4 sm:px-7 lg:px-8">
            <div className="min-w-0">
              <p className="text-xs font-semibold uppercase tracking-[0.18em] text-muted-foreground">
                Employee
              </p>
              <h1 className="truncate text-2xl font-black tracking-tight text-foreground">
                {activeItem.label}
              </h1>
              {organizationName ? (
                <p className="mt-1 truncate text-sm text-muted-foreground">{organizationName}</p>
              ) : null}
            </div>

            <div className="flex shrink-0 items-center gap-3">
              {/* Renders only for someone who belongs to more than one company,
                  and without "New company" — that is an admin action. Without
                  it a multi-company employee is stuck in whichever membership
                  login happened to pick first, with no way to reach the rest. */}
              {/* Desktop only. On a phone the pill crowded the bar — the page
                  title was clipped to a letter — so there the companies are in
                  the account menu instead (OrgSwitcherMenuList below). */}
              <div className="hidden sm:block">
                <OrgSwitcher allowCreate={false} hideWhenSingle />
              </div>

              <NotificationBell onNavigate={navigateFromNotification} />

              <div
                ref={accountMenuRef}
                className="relative flex items-center gap-3 rounded-full border border-border/60 bg-card/90 px-3 py-2 shadow-ambient"
              >
                <div className="flex h-10 w-10 items-center justify-center rounded-full bg-primary text-sm font-bold text-primary-foreground">
                  {initials}
                </div>
                <div className="hidden text-right lg:block">
                  <p className="text-sm font-bold text-foreground">{displayName}</p>
                  <p className="text-xs text-muted-foreground">{user.role}</p>
                </div>
                <button
                  type="button"
                  aria-label="Account menu"
                  aria-expanded={accountMenuOpen}
                  onClick={() => setAccountMenuOpen((open) => !open)}
                  className="relative flex h-9 w-9 items-center justify-center rounded-full text-muted-foreground transition hover:bg-muted hover:text-foreground"
                >
                  <MoreVertical className="h-4 w-4" />
                  {whatsNew.unseen ? (
                    <span className="absolute right-1.5 top-1.5 size-2 rounded-full bg-primary" aria-hidden />
                  ) : null}
                </button>

                {accountMenuOpen ? (
                  <div className="absolute right-0 top-[calc(100%+0.6rem)] z-50 w-64 overflow-hidden rounded-2xl border border-border/70 bg-card/98 p-2 text-left shadow-[0_18px_48px_rgba(76,26,134,0.14)] backdrop-blur-xl">
                    <div className="border-b border-border/60 px-3 py-2.5">
                      <p className="truncate text-sm font-bold text-foreground">{displayName}</p>
                      <p className="truncate text-xs text-muted-foreground">{user.email}</p>
                      {organizationName ? (
                        <p className="mt-1 truncate text-xs font-medium text-primary">{organizationName}</p>
                      ) : null}
                    </div>

                    {user.canSwitchPortal ? <PortalSwitchMenuItem toAdmin={true} /> : null}

                    {/* No password here for an Altomate (SSO) account. */}
                    {user.viaSso ? null : (
                      <button
                        type="button"
                        onClick={() => {
                          setAccountMenuOpen(false);
                          setChangePasswordOpen(true);
                        }}
                        className="mt-2 flex w-full items-start gap-3 rounded-xl px-3 py-2.5 text-left text-sm text-muted-foreground transition hover:bg-muted"
                      >
                        <KeyRound className="mt-0.5 h-4 w-4 shrink-0" />
                        <span>
                          <span className="block font-semibold text-foreground">Change password</span>
                          <span className="block text-xs">Signs out every device</span>
                        </span>
                      </button>
                    )}

                    <PushToggleMenuItem
                      onClose={() => setAccountMenuOpen(false)}
                      className="flex w-full items-start gap-3 rounded-xl px-3 py-2.5 text-left text-sm font-semibold text-foreground transition hover:bg-muted"
                    />

                    <WhatsNewMenuItem
                      unseen={whatsNew.unseen}
                      onSelect={() => {
                        setAccountMenuOpen(false);
                        whatsNew.show();
                      }}
                      className="flex w-full items-start gap-3 rounded-xl px-3 py-2.5 text-left text-sm font-semibold text-foreground transition hover:bg-muted"
                    />

                    <GuideMenuItem
                      audience="employee"
                      onSelect={() => setAccountMenuOpen(false)}
                      className="flex w-full items-start gap-3 rounded-xl px-3 py-2.5 text-left text-sm font-semibold text-foreground transition hover:bg-muted"
                    />

                    {/* Phones only — the header pill covers larger screens.
                        Replaces a permanently disabled placeholder row. */}
                    <OrgSwitcherMenuList className="sm:hidden" />

                    {onOpenSupport ? (
                      <button
                        type="button"
                        onClick={() => {
                          setAccountMenuOpen(false);
                          onOpenSupport();
                        }}
                        className="flex w-full items-start gap-3 rounded-xl px-3 py-2.5 text-left text-sm font-semibold text-foreground transition hover:bg-muted"
                      >
                        <LifeBuoy className="mt-0.5 h-4 w-4 shrink-0" />
                        Support
                      </button>
                    ) : null}

                    <button
                      type="button"
                      onClick={() => {
                        setAccountMenuOpen(false);
                        launchAppraisifyInNewTab().catch(() => {
                          window.alert("Couldn't open Appraisify — please try again.");
                        });
                      }}
                      className="flex w-full items-start gap-3 rounded-xl px-3 py-2.5 text-left text-sm font-semibold text-foreground transition hover:bg-muted"
                    >
                      <ExternalLink className="mt-0.5 h-4 w-4 shrink-0" />
                      Launch Appraisify
                    </button>

                    {/* An Altomate (SSO) session signs out from Altomate, not
                        here — as in the previous system. */}
                    {user.viaSso ? null : (
                      <button
                        type="button"
                        onClick={() => {
                          setAccountMenuOpen(false);
                          onLogout();
                        }}
                        className="mt-1 flex w-full items-center gap-3 rounded-xl px-3 py-2.5 text-left text-sm font-semibold text-destructive transition hover:bg-destructive/10"
                      >
                        <LogOut className="h-4 w-4 shrink-0" />
                        Log out
                      </button>
                    )}
                  </div>
                ) : null}
              </div>
            </div>
          </div>
        </header>

        {/* A successful change revokes every session, this one included, so the
            only coherent next step is the login screen. */}
        {changePasswordOpen ? (
          <ChangePasswordModal
            onClose={() => setChangePasswordOpen(false)}
            onChanged={() => {
              setChangePasswordOpen(false);
              onLogout();
            }}
          />
        ) : null}

        {/* Mobile sub-nav strip for the active tab's sub-pages. */}
        {activeChildren.length > 1 ? (
          <OverflowTabList
            items={activeChildren.map((child) => ({
              id: child.id,
              label: child.label,
              badge: childBadge(child.id),
            }))}
            value={shownSub ?? activeChildren[0]?.id ?? ""}
            onChange={(childId) => selectChild(activeView, childId)}
            className="border-b border-border/50 px-6 sm:px-7 lg:hidden"
            menuClassName="right-6 sm:right-7"
            ariaLabel={`${activeItem.label} sections`}
          />
        ) : null}

        <main className="flex-1 pb-28 lg:pb-10">
          <div className="mx-auto w-full max-w-6xl px-6 py-6 sm:px-7 lg:px-8 lg:py-8">
            {/* Keyed on the active view so it remounts per tab, easing the
                content in instead of popping; min-h reserves the viewport so a
                shorter tab doesn't collapse the page and jump the scroll.

                Fade only — the slide is gone on purpose. slide-in-from-bottom
                animates translate3d, and a transformed element becomes the
                containing block for every position:fixed DESCENDANT. For the
                200ms it ran, the floating "+" resolved bottom-32 right-5
                against this div instead of the viewport, so it appeared over
                the content and snapped to the corner when the animation
                finished. Opacity creates no containing block. */}
            <div
              key={activeView}
              className="min-h-[60vh] animate-in fade-in-0 duration-200 ease-out"
            >
              {former ? (
                <div className="mb-5 flex flex-wrap items-center gap-3 rounded-2xl border border-warning bg-warning/40 px-4 py-3 text-sm font-medium text-warning-foreground">
                  <p className="min-w-0 flex-1">
                    You no longer work at {organizationName ?? "this company"}, so only your payslips
                    from here are available. Switch to your current company from the company menu to
                    clock in, claim or apply for leave.
                  </p>
                  <button
                    type="button"
                    disabled={leaving}
                    onClick={() => void handleLeaveCompany()}
                    className="inline-flex shrink-0 items-center gap-1.5 rounded-full border border-border bg-card px-3.5 py-1.5 text-xs font-bold text-foreground transition hover:bg-muted disabled:opacity-50"
                  >
                    {leaving ? <LoaderCircle className="h-3.5 w-3.5 animate-spin" /> : <LogOut className="h-3.5 w-3.5" />}
                    Leave company
                  </button>
                  {leaveError ? <p className="basis-full text-xs text-destructive">{leaveError}</p> : null}
                </div>
              ) : null}
              {confirmDialog}
              {activeView === "dashboard" ? <DashboardView
                  user={user}
                  onNavigate={(view, child) => (child ? selectChild(view, child) : selectParent(view))}
                /> : null}
              {activeView === "claims" ? (
                <ClaimsPage sub={shownSub ?? "claims-mine"} onDecided={refreshBadges} />
              ) : null}
              {activeView === "attendance" ? (
                <AttendanceView
                  sub={shownSub ?? "att-dashboard"}
                  onViewHistory={() => selectChild("attendance", "att-history")}
                />
              ) : null}
              {activeView === "leave" ? <LeavePage sub={shownSub ?? "leave-mine"} /> : null}
              {activeView === "payslips" ? <PayslipsView /> : null}
            </div>
          </div>
        </main>

        {/* Mobile bottom nav — all five tabs, with pending badges. */}
        <nav className="fixed inset-x-4 bottom-4 z-40 rounded-[32px] border border-border/60 glass-panel px-2 py-2 shadow-panel lg:hidden">
          <div className="grid grid-cols-5 gap-1">
            {navItems.map((item) => {
              const Icon = item.icon;
              const active = item.id === activeView;
              const count = badgeFor(item.id);
              return (
                <button
                  key={item.id}
                  type="button"
                  onClick={() => selectParent(item.id)}
                  className={`relative flex min-h-[62px] flex-col items-center justify-center gap-1 rounded-[24px] px-1 text-center text-[10px] font-semibold leading-tight transition ${
                    active ? "bg-primary text-primary-foreground" : "text-muted-foreground"
                  }`}
                >
                  <Icon className="h-4 w-4 shrink-0" />
                  <span className="line-clamp-2">{item.label}</span>
                  {count > 0 ? (
                    <span className="absolute right-1 top-1 flex h-4 min-w-[1rem] items-center justify-center rounded-full bg-destructive px-1 text-[9px] font-bold text-destructive-foreground">
                      {count > 99 ? "99+" : count}
                    </span>
                  ) : null}
                </button>
              );
            })}
          </div>
        </nav>
      </div>
      {whatsNew.panel}
    </div>
  );
}
