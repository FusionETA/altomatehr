import { useState } from "react";
import { OverflowTabList } from "@/shared/components/OverflowTabList";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { getPayrollRuns } from "../api";
import { PayrollOverview } from "./PayrollOverview";
import { PayrollRunsList } from "./PayrollRunsList";
import { PayrollRunDetailView } from "./PayrollRunDetail";
import { PayrollLoansTab } from "./PayrollLoansTab";
import { PayrollAnnualTab } from "./PayrollAnnualTab";
import { PayrollSettingsForm } from "./PayrollSettingsForm";
import { PayrollVaultGate } from "@/features/payroll-vault/components/PayrollVaultGate";

// The payroll admin surface.
//
// Overview first — it is the way in, and it is where the engine explains how
// every statutory line is worked out. Then the tabs in the order they are
// needed: the monthly job, the loans it deducts, the year the runs add up to,
// and the settings that are configured once and rarely touched.
//
// EMPLOYEES is deliberately not a tab. Managing people already lives under
// Company/Employee in the sidebar, so a second entry point here read as a
// duplicate of it; what is payroll-specific — the statutory-gap roster and
// the bulk sheet — is reached from the Overview card instead. This is also
// how the reference app arranges it: a page, but not a nav item.
//
// Opening a run replaces the list rather than pushing a route — the admin
// shell is a single view switch, so the drill-down is local state and the
// back button is explicit.
// No "employees" here any more: the statutory roster and its bulk-fill panel
// moved under Company/Employee → Manage Employee → Payroll details, so an admin
// has one place for employees instead of a roster in each module.
type PayrollTab = "overview" | "runs" | "loans" | "annual" | "settings";

function AdminPayrollContent({
  // Handed down from the admin shell so the overview can send an admin to
  // Manage Employee, which already owns people, instead of duplicating it.
  onOpen,
}: {
  onOpen?: (parentId: string, childId: string) => void;
}) {
  const [tab, setTab] = useState<PayrollTab>("overview");
  const [openRunId, setOpenRunId] = useState<string | null>(null);

  // Cached read: coming back to the runs list shows last time's rows at once
  // and refreshes behind them, instead of a spinner over data we just had. A
  // create/submit/delete invalidates "/payroll/runs" in the api client, and
  // refresh() forces the re-read where we know something changed.
  const { data: runs = [], loading, error, refresh } = useCachedQuery(
    "/payroll/runs",
    getPayrollRuns,
  );

  // A draft awaiting nothing is not news; a run sitting in PENDING_APPROVAL
  // is someone waiting on this admin, so the tab carries that count.
  const awaitingApproval = runs.filter((run) => run.status === "PENDING_APPROVAL").length;

  return (
    <div className="space-y-6">
      <OverflowTabList<PayrollTab>
        items={[
          { id: "overview", label: "Overview" },
          { id: "runs", label: "Payroll runs", badge: awaitingApproval },
          { id: "loans", label: "Loans & advances" },
          { id: "annual", label: "Annual forms" },
          { id: "settings", label: "Settings" },
        ]}
        value={tab}
        onChange={(next) => {
          setTab(next);
          // Leaving the tab abandons the drill-down, so coming back lands on
          // the list rather than a run the admin has stopped thinking about.
          setOpenRunId(null);
        }}
        className="sm:max-w-3xl sm:flex-1"
        ariaLabel="Payroll views"
      />

      {tab === "overview" ? (
        <PayrollOverview
          onGo={(key) => setTab(key as PayrollTab)}
          onOpen={onOpen}
        />
      ) : tab === "loans" ? (
        <PayrollLoansTab />
      ) : tab === "annual" ? (
        <PayrollAnnualTab />
      ) : tab === "settings" ? (
        <PayrollSettingsForm />
      ) : openRunId ? (
        <PayrollRunDetailView
          runId={openRunId}
          onBack={() => {
            setOpenRunId(null);
            // The run's status or totals may have moved while it was open.
            refresh();
          }}
        />
      ) : (
        <PayrollRunsList
          runs={runs}
          loading={loading}
          error={error}
          onOpen={setOpenRunId}
          onCreated={refresh}
        />
      )}
    </div>
  );
}

// Behind the Payroll Vault gate: a company that hasn't turned the vault on
// sees exactly the page above; one that has sees the unlock card first. The
// gate wraps the whole page, runs query included, so nothing is fetched
// while payroll is locked.
export function AdminPayroll(props: {
  onOpen?: (parentId: string, childId: string) => void;
}) {
  return (
    <PayrollVaultGate>
      <AdminPayrollContent {...props} />
    </PayrollVaultGate>
  );
}
