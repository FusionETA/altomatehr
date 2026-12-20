using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// Turns a payroll run into the lines of a Xero manual journal.
//
// Pure: no EF, no HTTP, no clock. Everything it needs arrives on
// `PayrollJournalInput`, which is what makes the one invariant that matters
// here testable at all — **the journal must balance**. Debits and credits
// netting to anything but zero is rejected by Xero, and a journal that posts
// while unbalanced would misstate the company's books.
//
// The shape of the journal:
//
//   DEBIT   salary, overtime, allowances, employer EPF/SOCSO/EIS/HRDF,
//           and each reimbursed claim against its own expense account
//   CREDIT  the deduction lines, and one accrual per agency plus the net
//           payable to staff
//
// Why those particular credits balance those particular debits:
//   · employee EPF/SOCSO/EIS/PCB are inside net pay already, so the accrual
//     credits for them are matched by the salary debit, not by a second one
//   · reimbursements are paid THROUGH payroll, so they raise net pay — the
//     matching debit is the claim's own expense line
//   · unpaid leave is netted out of the salary debit rather than credited,
//     which is why it is skipped in the deduction loop
//   · benefits in kind never touch gross or net, so they are skipped entirely
public static class PayrollJournal
{
    // A project dimension has to say something even when there is no project.
    public const string AllProjects = "(All projects)";
    public const string NoProject = "(No project)";

    // Positive debits, negative credits — Xero's own convention.
    public sealed record Line(
        string AccountCode,
        decimal Amount,
        string Description,
        string? TrackingCategoryName = null,
        string? TrackingOption = null,
        // The mapping slot this debit came from (`PayrollXeroAccounts`, plus
        // "overtime"), so the AI split can find the lines it replaces. Also set
        // on deduction credits (`deduction`), which the split may move. Null on
        // the payables and reimbursements, which it never touches.
        string? Source = null,
        // Set only on split lines: up to two tracking tags, which replace the
        // single project tag above.
        IReadOnlyList<TrackingTag>? Tags = null)
    {
        // Every tracking tag the line carries, whichever way it was set.
        public IReadOnlyList<TrackingTag> AllTags =>
            Tags ?? (TrackingCategoryName is not null && TrackingOption is not null
                ? [new TrackingTag(TrackingCategoryName, TrackingOption)]
                : []);
    }

    public sealed record TrackingTag(string Category, string Option);

    // The source key overtime lines carry. Not a mapping slot of its own —
    // overtime posts through the allowance mapping — but split on its own.
    public const string OvertimeSource = PayrollJournalSplitSources.Overtime;

    public sealed record Result(
        bool Ok,
        IReadOnlyList<Line> Lines,
        string Narration,
        DateTime Date,
        // Set when Ok is false. Names what the admin has to fix, never a
        // stack trace — every refusal here is a configuration problem.
        string? Error = null)
    {
        public static Result Refused(string error) =>
            new(false, [], string.Empty, default, error);

        public decimal Balance => Lines.Sum(l => l.Amount);
    }

    public sealed record EmployeeRow
    {
        public required string EmployeeName { get; init; }
        public string ProjectName { get; init; } = NoProject;

        // Who and where, for the AI split's people rules. The standard
        // journal never reads them. Read live, like the run's other
        // identifiers: a split follows who is where NOW.
        public string? EmployeeId { get; init; }
        public string? Department { get; init; }
        // The live projects of the teams this person is in.
        public IReadOnlyList<string> Projects { get; init; } = [];
        // Their main project (EmployeeProfile.MainProjectId), only when it is
        // one of `Projects`. For someone on several projects it is the one
        // their pay posts under, and the only one PROJECT rules see.
        public string? MainProject { get; init; }

        // What a PROJECT rule matches on: the main project when one is set,
        // otherwise every project they are on.
        public IReadOnlyList<string> ProjectsForRules =>
            MainProject is { } main ? [main] : Projects;

        // On teams in two or more projects with no main project chosen: their
        // pay posts under "(No project)" and the journal flags them.
        public bool NeedsMainProject => Projects.Count > 1 && MainProject is null;
        public string? JobTitle { get; init; }
        // `EmploymentStatus` as written (PERMANENT, CONTRACT…).
        public string? EmploymentType { get; init; }
        public string? Role { get; init; }
        public string? Policy { get; init; }

        // Prorated, NOT basic. The engine builds gross on the prorated figure,
        // so debiting basic would leave the journal off by the proration for
        // every mid-month joiner and everyone on unpaid leave.
        public decimal ProratedPay { get; init; }
        public decimal OtPay { get; init; }
        public decimal NetPay { get; init; }

        public decimal EpfEmployee { get; init; }
        public decimal EpfEmployer { get; init; }
        public decimal SocsoEmployee { get; init; }
        public decimal SocsoEmployer { get; init; }
        public decimal EisEmployee { get; init; }
        public decimal EisEmployer { get; init; }
        public decimal SkbbkEmployee { get; init; }
        public decimal Pcb { get; init; }
        // The part of Pcb the company paid instead of deducting it: an expense
        // of its own, since net pay no longer carries it.
        public decimal PcbBorneByEmployer { get; init; }
        public decimal Cp38 { get; init; }
        // Additional PCB the employee asked for: withheld from pay and
        // remitted with PCB, but held apart from `Pcb` (see Payslip.VoluntaryPcb).
        public decimal VoluntaryPcb { get; init; }
        // Every zakat row, INCLUDING zakat the employee paid themselves and
        // declared on TP1 — which offsets PCB but was never withheld.
        public decimal Zakat { get; init; }
        public decimal Hrdf { get; init; }

        public IReadOnlyList<JournalLineItem> Allowances { get; init; } = [];
        public IReadOnlyList<JournalLineItem> Deductions { get; init; } = [];
        public IReadOnlyList<JournalReimbursement> Reimbursements { get; init; } = [];
    }

    public sealed record JournalLineItem(string? Category, decimal Amount, string Label);

    // A claim reimbursed through payroll. `AccountCode` is the claim's own
    // expense account — null when it has none, which is a refusal.
    public sealed record JournalReimbursement(
        string ClaimId, decimal Amount, string Label, string? AccountCode, string? ProjectName);

    public sealed record Input
    {
        public required int PeriodYear { get; init; }
        public required int PeriodMonth { get; init; }
        // The run's name when the month is split into several runs — each is
        // posted as its own journal, and the narration says which.
        public string? RunName { get; init; }
        public required PayrollXeroMapping Mapping { get; init; }

        // Account id → the CODE a journal line carries. Journals address
        // accounts by code; the mapping stores ids (the local chart-of-account
        // id, with the Xero AccountID also accepted).
        public IReadOnlyDictionary<string, string> AccountCodeById { get; init; }
            = new Dictionary<string, string>();

        // Accounts that are archived — inactive in Xero, or retired because
        // the connected Xero org no longer has them — keyed like
        // AccountCodeById, valued with "code · name" for the refusal. Xero
        // rejects a journal line coded to one, so a slot mapped to it is
        // treated as unmapped, and the message says why.
        public IReadOnlyDictionary<string, string> ArchivedAccounts { get; init; }
            = new Dictionary<string, string>();

        // The tracking category's name, and the options that exist on it. A
        // project with no matching option gets no tracking rather than an
        // invented one — Xero rejects an unknown option outright.
        public string? TrackingCategoryName { get; init; }
        public IReadOnlySet<string> TrackingOptions { get; init; } = new HashSet<string>();

        public IReadOnlyList<EmployeeRow> Rows { get; init; } = [];
    }

    public static Result Build(Input input)
    {
        if (input.Rows.Count == 0)
        {
            return Result.Refused("This run has no payslips to post. Generate it first.");
        }

        var lines = new List<Line>();
        var unmappedAllowances = new SortedSet<string>(StringComparer.Ordinal);
        var unmappedDeductions = new SortedSet<string>(StringComparer.Ordinal);
        var unmappedClaims = new List<string>();

        var salaryCode = CodeFor(input, PayrollXeroAccounts.Salary);
        if (salaryCode is null)
        {
            return Result.Refused(ArchivedFor(input, PayrollXeroAccounts.Salary) is { } archived
                ? $"Salary is mapped to {archived}, which is archived or no longer in Xero. "
                  + "Pick a current account under Payroll Settings → Xero before posting."
                : "No Xero account is mapped for Salary. Set it under Payroll Settings → Xero before posting.");
        }

        if (input.Mapping.AggregationMode == XeroAggregationMode.PER_EMPLOYEE)
        {
            PerEmployeeDebits(input, lines, salaryCode, unmappedAllowances, unmappedDeductions);
        }
        else
        {
            ByProjectDebits(input, lines, salaryCode, unmappedAllowances, unmappedDeductions);
        }

        // Slots the run needs but cannot resolve. Collected across the
        // employer contributions and the accruals so one message names them all.
        var missingSlots = new List<string>();

        EmployerContributions(input, lines, missingSlots);
        Reimbursements(input, lines, unmappedClaims);

        // Every unmapped account is the same class of problem, so they are
        // reported together — an admin fixing one at a time through four
        // failed posts is four round trips that one message avoids.
        var refusal = Unmapped(input, unmappedAllowances, unmappedDeductions, unmappedClaims);
        if (refusal is not null) return Result.Refused(refusal);

        Accruals(input, lines, missingSlots);
        if (missingSlots.Count > 0) return Result.Refused(MissingSlots(input, missingSlots));

        // The journal must net to zero. A sen of slack is allowed for the
        // rounding each line already carries; anything larger is a real
        // disagreement between the payslips and this arithmetic, and posting
        // it would put a wrong number in the company's ledger.
        var balance = lines.Sum(l => l.Amount);
        if (Math.Abs(balance) > 0.01m)
        {
            return Result.Refused(
                $"The payroll journal does not balance (out by {balance:0.00}). Refusing to post — "
                + "regenerate the run and try again.");
        }

        return new Result(
            true,
            lines,
            $"{input.PeriodYear} - SALARY FOR {MonthName(input.PeriodMonth)} {input.PeriodYear}"
            + (string.IsNullOrWhiteSpace(input.RunName) ? "" : $" - {input.RunName.Trim().ToUpperInvariant()}"),
            LastDayOfPeriod(input.PeriodYear, input.PeriodMonth));
    }

    // ─── Debits: one line per employee ──────────────────────────────────

    private static void PerEmployeeDebits(
        Input input, List<Line> lines, string salaryCode,
        SortedSet<string> unmappedAllowances, SortedSet<string> unmappedDeductions)
    {
        foreach (var row in input.Rows)
        {
            // Unpaid leave is netted out of the salary debit rather than
            // credited separately — see the deduction loop below. When it is
            // more than the salary (a basic of 0, paid commission only), the
            // rest is credited to the same account, or the journal wouldn't
            // balance.
            var salary = Money.Round2(row.ProratedPay - UnpaidLeave(row));
            if (salary > 0m)
            {
                lines.Add(Line_(input, salaryCode, salary,
                    $"SALARY - {row.EmployeeName}", row.ProjectName, PayrollXeroAccounts.Salary));
            }
            else if (salary < 0m)
            {
                lines.Add(Line_(input, salaryCode, salary,
                    $"UNPAID LEAVE - {row.EmployeeName}", row.ProjectName, PayrollXeroAccounts.Salary));
            }

            // The engine writes overtime as its own column, not as a line
            // item, so it is resolved through the `wages_overtime` category —
            // which falls back to the unified allowance account.
            if (row.OtPay > 0m)
            {
                var code = AllowanceCode(input, "wages_overtime", unmappedAllowances);
                if (code is not null)
                {
                    lines.Add(Line_(input, code, Money.Round2(row.OtPay),
                        $"OVERTIME - {row.EmployeeName}", row.ProjectName, OvertimeSource));
                }
            }

            foreach (var item in row.Allowances)
            {
                if (IsNonCash(item)) continue;

                var code = AllowanceCode(input, item.Category, unmappedAllowances);
                if (code is null) continue;

                lines.Add(Line_(input, code, Money.Round2(item.Amount),
                    Describe(item, row.EmployeeName, "ALLOWANCE"), row.ProjectName, PayrollXeroAccounts.Allowance));
            }

            foreach (var item in row.Deductions)
            {
                if (!PostsAsDeduction(item)) continue;

                var code = DeductionCode(input, item.Category, unmappedDeductions);
                if (code is null) continue;

                lines.Add(Line_(input, code, -Money.Round2(item.Amount),
                    Describe(item, row.EmployeeName, "DEDUCTION"), row.ProjectName, PayrollXeroAccounts.Deduction));
            }
        }
    }

    // ─── Debits: collapsed onto the project dimension ───────────────────

    private static void ByProjectDebits(
        Input input, List<Line> lines, string salaryCode,
        SortedSet<string> unmappedAllowances, SortedSet<string> unmappedDeductions)
    {
        var salary = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var overtime = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var allowances = new Dictionary<(string Project, string? Category), decimal>();
        var deductions = new Dictionary<(string Project, string? Category), decimal>();

        foreach (var row in input.Rows)
        {
            // Unclamped: unpaid leave beyond someone's salary (a basic of 0)
            // still has to come off, or the journal wouldn't balance.
            Add(salary, row.ProjectName, row.ProratedPay - UnpaidLeave(row));
            Add(overtime, row.ProjectName, row.OtPay);

            foreach (var item in row.Allowances)
            {
                if (IsNonCash(item)) continue;

                allowances.TryGetValue((row.ProjectName, item.Category), out var running);
                allowances[(row.ProjectName, item.Category)] = running + item.Amount;
            }

            foreach (var item in row.Deductions)
            {
                if (!PostsAsDeduction(item)) continue;

                deductions.TryGetValue((row.ProjectName, item.Category), out var running);
                deductions[(row.ProjectName, item.Category)] = running + item.Amount;
            }
        }

        foreach (var (project, amount) in salary.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (Money.Round2(amount) == 0m) continue;
            lines.Add(Line_(input, salaryCode, Money.Round2(amount),
                amount > 0m ? $"SALARY - {project}" : $"UNPAID LEAVE - {project}", project,
                PayrollXeroAccounts.Salary));
        }

        foreach (var (project, amount) in overtime.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (amount <= 0m) continue;

            var code = AllowanceCode(input, "wages_overtime", unmappedAllowances);
            if (code is null) continue;

            lines.Add(Line_(input, code, Money.Round2(amount), $"OVERTIME - {project}", project, OvertimeSource));
        }

        foreach (var ((project, category), amount) in Ordered(allowances))
        {
            if (amount <= 0m) continue;

            var code = AllowanceCode(input, category, unmappedAllowances);
            if (code is null) continue;

            lines.Add(Line_(input, code, Money.Round2(amount),
                $"{CategoryLabel(category, "ALLOWANCE")} - {project}", project, PayrollXeroAccounts.Allowance));
        }

        foreach (var ((project, category), amount) in Ordered(deductions))
        {
            if (amount <= 0m) continue;

            var code = DeductionCode(input, category, unmappedDeductions);
            if (code is null) continue;

            lines.Add(Line_(input, code, -Money.Round2(amount),
                $"{CategoryLabel(category, "DEDUCTION")} - {project}", project, PayrollXeroAccounts.Deduction));
        }
    }

    // ─── Employer contributions ─────────────────────────────────────────

    // These are expenses, so they split by project like the salary lines do.
    // Only the accrual credits stay summed.
    private static void EmployerContributions(Input input, List<Line> lines, List<string> missing)
    {
        var buckets = new Dictionary<string, (decimal Epf, decimal Socso, decimal Eis, decimal Hrdf, decimal Pcb)>(
            StringComparer.Ordinal);

        foreach (var row in input.Rows)
        {
            buckets.TryGetValue(row.ProjectName, out var b);
            buckets[row.ProjectName] = (
                b.Epf + row.EpfEmployer,
                b.Socso + row.SocsoEmployer,
                b.Eis + row.EisEmployer,
                b.Hrdf + row.Hrdf,
                b.Pcb + row.PcbBorneByEmployer);
        }

        foreach (var (project, b) in buckets.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Contribution(input, lines, missing, PayrollXeroAccounts.EpfEmployer, b.Epf,
                $"EPF CONTRIBUTION - EMPLOYER - {project}", project, PayrollXeroAccounts.EpfEmployer);
            Contribution(input, lines, missing, PayrollXeroAccounts.SocsoEmployer, b.Socso,
                $"SOCSO CONTRIBUTION - EMPLOYER - {project}", project, PayrollXeroAccounts.SocsoEmployer);
            Contribution(input, lines, missing, PayrollXeroAccounts.EisEmployer, b.Eis,
                $"EIS CONTRIBUTION - EMPLOYER - {project}", project, PayrollXeroAccounts.EisEmployer);
            Contribution(input, lines, missing, PayrollXeroAccounts.HrdfEmployer, b.Hrdf,
                $"HRDF - EMPLOYER - {project}", project, PayrollXeroAccounts.HrdfEmployer);

            // PCB the company pays for staff: its own account if one is set,
            // otherwise salary — it's part of what they're paid.
            if (b.Pcb > 0m)
            {
                var slot = CodeFor(input, PayrollXeroAccounts.TaxBorneByEmployer) is not null
                    ? PayrollXeroAccounts.TaxBorneByEmployer
                    : PayrollXeroAccounts.Salary;
                Contribution(input, lines, missing, slot, b.Pcb,
                    $"PCB BORNE BY EMPLOYER - {project}", project, PayrollXeroAccounts.TaxBorneByEmployer);
            }
        }
    }

    // An unmapped slot is a refusal, not a skipped line: its accrual credit
    // still carries the employer share, so dropping the debit left the
    // journal "out by" exactly that amount — a message that named nothing
    // the admin could fix.
    private static void Contribution(
        Input input, List<Line> lines, List<string> missing,
        string slot, decimal amount, string description, string project, string source)
    {
        if (amount <= 0m) return;

        var code = CodeFor(input, slot);
        if (code is null)
        {
            if (!missing.Contains(slot)) missing.Add(slot);
            return;
        }

        lines.Add(Line_(input, code, Money.Round2(amount), description, project, source));
    }

    // ─── Reimbursements ─────────────────────────────────────────────────

    // Each reimbursed claim debits its OWN expense account; the matching
    // credit rides on the net-payable accrual, which already includes it.
    // Bucketed by (account, project) so the journal stays readable.
    private static void Reimbursements(Input input, List<Line> lines, List<string> unmapped)
    {
        var buckets = new Dictionary<(string Code, string Project), decimal>();

        foreach (var row in input.Rows)
        {
            foreach (var claim in row.Reimbursements)
            {
                if (string.IsNullOrWhiteSpace(claim.AccountCode))
                {
                    // Skipping it would leave the net-payable credit without
                    // its debit and unbalance the whole journal, so this is a
                    // refusal rather than a dropped line.
                    unmapped.Add(string.IsNullOrWhiteSpace(claim.Label) ? claim.ClaimId : claim.Label);
                    continue;
                }

                var project = string.IsNullOrWhiteSpace(claim.ProjectName)
                    ? row.ProjectName
                    : claim.ProjectName!;

                buckets.TryGetValue((claim.AccountCode!, project), out var running);
                buckets[(claim.AccountCode!, project)] = running + claim.Amount;
            }
        }

        foreach (var ((code, project), amount) in buckets
            .OrderBy(b => b.Key.Code, StringComparer.Ordinal)
            .ThenBy(b => b.Key.Project, StringComparer.Ordinal))
        {
            if (amount <= 0m) continue;
            lines.Add(Line_(input, code, Money.Round2(amount), $"REIMBURSEMENT - {project}", project));
        }
    }

    // ─── Accruals ───────────────────────────────────────────────────────

    // One credit per agency plus the net owed to staff, always summed and
    // always against "(All projects)" — a liability to KWSP is one liability,
    // not one per project.
    private static void Accruals(Input input, List<Line> lines, List<string> missing)
    {
        // Zakat withheld from pay is remitted to the zakat centre, not LHDN.
        // With a Zakat payable account set it gets its own credit, so PCB
        // payable equals what goes to LHDN. Unset, it stays inside PCB
        // payable, as it always did. An ARCHIVED zakat account is not
        // "unset": falling back silently would hide the problem, so it is
        // refused like any other archived slot.
        var zakatOwnAccount = input.Mapping.Accounts.TryGetValue(PayrollXeroAccounts.AccrualZakat, out var zakatId)
            && !string.IsNullOrWhiteSpace(zakatId);
        var withheldZakat = input.Rows.Sum(WithheldZakat);

        var totals = new (string Slot, decimal Amount, string Description)[]
        {
            (PayrollXeroAccounts.AccrualEpf,
                input.Rows.Sum(r => r.EpfEmployee + r.EpfEmployer),
                "ACCRUAL - EPF CONTRIBUTION (Total Employer & Employee)"),
            (PayrollXeroAccounts.AccrualSocso,
                // SKBBK is a PERKESO scheme collected alongside SOCSO, so it
                // settles into the same payable.
                input.Rows.Sum(r => r.SocsoEmployee + r.SocsoEmployer + r.SkbbkEmployee),
                "ACCRUAL - SOCSO CONTRIBUTION"),
            (PayrollXeroAccounts.AccrualEis,
                input.Rows.Sum(r => r.EisEmployee + r.EisEmployer),
                "ACCRUAL - EIS CONTRIBUTION"),
            (PayrollXeroAccounts.AccrualPcb,
                // CP38 and Additional PCB are taken from the employee
                // alongside PCB and remitted with it, so they belong in the
                // same payable — without them the net-pay credit has no
                // matching liability and the journal is out by exactly their
                // total. Their deduction rows are therefore NOT credited again
                // (`PostsAsDeduction`). Withheld zakat joins them unless it has
                // its own account (above). Zakat the employee paid themselves
                // was never withheld, so it is left out.
                input.Rows.Sum(r => r.Pcb + r.Cp38 + r.VoluntaryPcb)
                    + (zakatOwnAccount ? 0m : withheldZakat),
                "ACCRUAL - PCB DEDUCTION (Employee only)"),
            (PayrollXeroAccounts.AccrualZakat,
                zakatOwnAccount ? withheldZakat : 0m,
                "ACCRUAL - ZAKAT (via salary)"),
            (PayrollXeroAccounts.AccrualHrdf,
                input.Rows.Sum(r => r.Hrdf),
                "ACCRUAL - HRDF (HRD Corp levy payable)"),
            (PayrollXeroAccounts.AccrualSalary,
                // Includes reimbursements: they are paid through payroll, so
                // the company owes them to staff alongside salary.
                input.Rows.Sum(r => r.NetPay),
                "ACCRUAL - SALARY"),
        };

        foreach (var (slot, amount, description) in totals)
        {
            if (amount <= 0m) continue;

            var code = CodeFor(input, slot);
            if (code is null)
            {
                missing.Add(slot);
                continue;
            }

            lines.Add(Line_(input, code, -Money.Round2(amount), description, AllProjects));
        }
    }

    // Named the way the settings page names them, and an archived account
    // is called out as such — "not mapped" beside a dropdown that shows one
    // reads as a bug.
    private static string MissingSlots(Input input, List<string> slots)
    {
        var unmapped = slots.Where(s => ArchivedFor(input, s) is null)
            .Select(PayrollXeroAccounts.Label).ToList();
        var archived = slots.Where(s => ArchivedFor(input, s) is not null)
            .Select(s => $"{PayrollXeroAccounts.Label(s)} ({ArchivedFor(input, s)})").ToList();

        var problems = new List<string>();
        if (unmapped.Count > 0)
        {
            problems.Add("these Xero accounts are needed by this run but are not mapped: "
                + string.Join(", ", unmapped));
        }

        if (archived.Count > 0)
        {
            problems.Add("these are mapped to accounts that are archived or no longer in Xero: "
                + string.Join(", ", archived));
        }

        var sentence = string.Join("; ", problems);
        return char.ToUpperInvariant(sentence[0]) + sentence[1..]
            + ". Set them under Payroll Settings → Xero before posting.";
    }

    // ─── Account resolution ─────────────────────────────────────────────

    private static string? CodeFor(Input input, string slot) =>
        input.Mapping.Accounts.TryGetValue(slot, out var accountId) ? Resolve(input, accountId) : null;

    // The one place an account id becomes a code. An archived account
    // resolves to nothing: Xero rejects a line coded to it.
    private static string? Resolve(Input input, string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        if (input.ArchivedAccounts.ContainsKey(accountId)) return null;

        return input.AccountCodeById.TryGetValue(accountId, out var code) ? code : null;
    }

    // "code · name" when the slot is mapped to an archived account.
    private static string? ArchivedFor(Input input, string slot) =>
        input.Mapping.Accounts.TryGetValue(slot, out var accountId)
        && !string.IsNullOrWhiteSpace(accountId)
        && input.ArchivedAccounts.TryGetValue(accountId, out var label)
            ? label
            : null;

    // A per-category override WINS whatever the mode is, so an admin can stay
    // on UNIFIED and still pin one category — overtime, say — to its own
    // account without converting everything.
    private static string? AllowanceCode(Input input, string? category, SortedSet<string> unmapped) =>
        CategoryCode(input, category, input.Mapping.AllowanceAccounts,
            input.Mapping.AllowanceMode, PayrollXeroAccounts.Allowance, unmapped);

    private static string? DeductionCode(Input input, string? category, SortedSet<string> unmapped) =>
        CategoryCode(input, category, input.Mapping.DeductionAccounts,
            input.Mapping.DeductionMode, PayrollXeroAccounts.Deduction, unmapped);

    private static string? CategoryCode(
        Input input,
        string? category,
        IReadOnlyDictionary<string, string?> overrides,
        XeroLineGroupingMode mode,
        string unifiedSlot,
        SortedSet<string> unmapped)
    {
        if (category is not null
            && overrides.TryGetValue(category, out var overrideId)
            && Resolve(input, overrideId) is { } overrideCode)
        {
            return overrideCode;
        }

        if (mode == XeroLineGroupingMode.PER_CATEGORY)
        {
            unmapped.Add(CategoryLabel(category, "Uncategorised"));
            return null;
        }

        var unified = CodeFor(input, unifiedSlot);
        if (unified is null) unmapped.Add(CategoryLabel(category, "Uncategorised"));

        return unified;
    }

    private static string? Unmapped(
        Input input, SortedSet<string> allowances, SortedSet<string> deductions, List<string> claims)
    {
        var problems = new List<string>();

        if (allowances.Count > 0)
        {
            problems.Add("allowance categories with no Xero account: " + string.Join(", ", allowances)
                + ArchivedNote(input, PayrollXeroAccounts.Allowance, input.Mapping.AllowanceAccounts));
        }

        if (deductions.Count > 0)
        {
            problems.Add("deduction categories with no Xero account: " + string.Join(", ", deductions)
                + ArchivedNote(input, PayrollXeroAccounts.Deduction, input.Mapping.DeductionAccounts));
        }

        if (claims.Count > 0)
        {
            problems.Add("reimbursement claims with no Xero-linked expense account: "
                + string.Join(", ", claims));
        }

        return problems.Count == 0
            ? null
            : "This run cannot post to Xero yet — " + string.Join("; ", problems) + ".";
    }

    // Why a category that looks mapped is not: its account, or the unified
    // one it falls back to, is archived.
    private static string ArchivedNote(
        Input input, string unifiedSlot, IReadOnlyDictionary<string, string?> overrides)
    {
        var archived = overrides.Values
            .Append(input.Mapping.Accounts.GetValueOrDefault(unifiedSlot))
            .Where(id => !string.IsNullOrWhiteSpace(id) && input.ArchivedAccounts.ContainsKey(id))
            .Select(id => input.ArchivedAccounts[id!])
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return archived.Count == 0
            ? string.Empty
            : $" (mapped to {string.Join(", ", archived)}, archived or no longer in Xero)";
    }

    // ─── Small helpers ──────────────────────────────────────────────────

    private static Line Line_(
        Input input, string code, decimal amount, string description, string project,
        string? source = null) =>
        new(code, amount, description,
            Tracks(input, project) ? input.TrackingCategoryName : null,
            Tracks(input, project) ? project : null,
            source);

    // No category configured, or no matching option on it, means no tracking.
    // Xero rejects the whole journal for an option it does not recognise, so
    // inventing one would cost the month.
    private static bool Tracks(Input input, string project) =>
        !string.IsNullOrWhiteSpace(input.TrackingCategoryName) && input.TrackingOptions.Contains(project);

    // Unpaid leave shrinks the salary debit instead of being credited. It was
    // never earned, so crediting it as a deduction would double-count.
    internal static decimal UnpaidLeave(EmployeeRow row) =>
        row.Deductions.Where(IsUnpaidLeave).Sum(d => d.Amount);

    // A benefit in kind is recorded on the payslip as an allowance so it
    // reaches the tax bases, but the employee receives no cash: it never
    // enters gross or net, and its real cost is booked elsewhere (the lease,
    // the rent). Debiting it here would add a debit with no matching credit
    // and unbalance the journal by exactly its value.
    internal static bool IsNonCash(JournalLineItem item) =>
        PayrollAdjustmentCategories.Find(item.Category)?.NonCash == true;

    private static bool IsUnpaidLeave(JournalLineItem item) =>
        string.Equals(item.Category, "deduct_unpaid_leave", StringComparison.Ordinal);

    // Whether a deduction row is credited to a deductions account. Not:
    //   · unpaid leave — netted out of the salary debit instead
    //   · TP1 reliefs, self-paid zakat, the departure levy (CashNeutral) —
    //     they lower PCB, but nothing came off the pay, so there is nothing
    //     to credit; crediting them unbalanced the journal by their total
    //   · zakat via salary, CP38 and Additional PCB — withheld and credited
    //     to a payable already: PCB payable, or Zakat payable when set
    internal static bool PostsAsDeduction(JournalLineItem item)
    {
        if (IsUnpaidLeave(item)) return false;

        var meta = PayrollAdjustmentCategories.Find(item.Category);
        return meta is null
            || !(meta.CashNeutral || meta.OffsetsPcb || meta.AddsToCp38Field || meta.AddsToStandardPcb);
    }

    // `Zakat` less what the employee paid themselves (declared on TP1).
    internal static decimal WithheldZakat(EmployeeRow row) =>
        row.Zakat - row.Deductions
            .Where(d => PayrollAdjustmentCategories.Find(d.Category) is { OffsetsPcb: true, CashNeutral: true })
            .Sum(d => d.Amount);

    private static string Describe(JournalLineItem item, string employeeName, string fallback)
    {
        var label = CategoryLabel(item.Category, fallback);
        var suffix = string.IsNullOrWhiteSpace(item.Label) ? string.Empty : $" ({item.Label})";

        return $"{label} - {employeeName}{suffix}";
    }

    private static string CategoryLabel(string? category, string fallback) =>
        PayrollAdjustmentCategories.Find(category)?.Label.ToUpperInvariant() ?? fallback;

    private static void Add(Dictionary<string, decimal> map, string key, decimal amount)
    {
        map.TryGetValue(key, out var running);
        map[key] = running + amount;
    }

    private static IEnumerable<KeyValuePair<(string Project, string? Category), decimal>> Ordered(
        Dictionary<(string Project, string? Category), decimal> map) =>
        map.OrderBy(e => e.Key.Project, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Category, StringComparer.Ordinal);

    private static DateTime LastDayOfPeriod(int year, int month) =>
        new DateTime(year, month, 1).AddMonths(1).AddDays(-1);

    private static string MonthName(int month) =>
        System.Globalization.CultureInfo.InvariantCulture.DateTimeFormat
            .GetMonthName(Math.Clamp(month, 1, 12)).ToUpperInvariant();
}
