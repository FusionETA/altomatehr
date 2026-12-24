using System.IO.Compression;
using System.Text.Json;
using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Payroll.Pdf;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

public class StatutoryFileService : IStatutoryFileService
{
    private readonly IPayrollRunRepository _runs;
    private readonly IPayslipRepository _payslips;
    private readonly IPayrollCompanyInfoRepository _companyInfo;
    private readonly IDirectoryService _directory;
    private readonly IOrganizationService _organizations;
    private readonly Common.ICurrentUser _currentUser;

    // Only for the bank file: PB's payor account lives on payroll settings,
    // not on Company Info.
    private readonly IPayrollSettingsService _settings;

    // Only for the AB Pay timesheet: offered to ABPay-connected companies
    // alone. Optional so hand-built instances in tests need not supply it;
    // with none, that export is refused (the app always supplies it).
    private readonly IApiKeyService? _apiKeys;

    // Each person's payslip password, for locking their payslips. Optional for
    // the same reason; with none, a company that locks payslips is refused.
    private readonly IPayslipPasswordService? _passwords;

    // Only for the ABPay pay breakdown's Branch and Department (teams and
    // their projects). Optional like the two above; with none they're blank.
    private readonly Teams.ITeamService? _teams;

    public StatutoryFileService(
        IPayrollRunRepository runs,
        IPayslipRepository payslips,
        IPayrollCompanyInfoRepository companyInfo,
        IDirectoryService directory,
        IOrganizationService organizations,
        Common.ICurrentUser currentUser,
        IPayrollSettingsService settings,
        IApiKeyService? apiKeys = null,
        IPayslipPasswordService? passwords = null,
        Teams.ITeamService? teams = null)
    {
        _teams = teams;
        _apiKeys = apiKeys;
        _passwords = passwords;
        _runs = runs;
        _payslips = payslips;
        _companyInfo = companyInfo;
        _directory = directory;
        _organizations = organizations;
        _currentUser = currentUser;
        _settings = settings;
    }

    // The file name carries the day it was generated. UTC, because the previous
    // system dated it off its server clock and that server (Vercel) runs in
    // UTC — so between midnight and 8am Malaysian time it named the file with
    // the previous day, and so does this.
    //
    // Line items ride along only so a payslip generated before its EPF wage was
    // stored can have it rebuilt (PayslipEpfWage).
    public async Task<StatutoryFileResult> RenderEpfCsvAsync(string runId)
    {
        var lineItems = await LineItemsByPayslipAsync(runId);
        return await RenderAsync(runId, payload =>
            EpfContributionCsv.Render(payload, DateOnly.FromDateTime(DateTime.UtcNow), lineItems));
    }

    // Line items for the same reason: a payslip from before its SOCSO wage was
    // stored has it rebuilt (PayslipSocsoWage).
    public async Task<StatutoryFileResult> RenderPerkesoTxtAsync(string runId)
    {
        var lineItems = await LineItemsByPayslipAsync(runId);
        return await RenderAsync(runId, payload =>
            PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis, lineItems));
    }

    public async Task<StatutoryFileResult> RenderPerkesoSkbbkTxtAsync(string runId)
    {
        var lineItems = await LineItemsByPayslipAsync(runId);
        return await RenderAsync(runId, payload =>
            PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEisSkbbk, lineItems));
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<Entities.PayslipLineItem>>>
        LineItemsByPayslipAsync(string runId) =>
        (await _payslips.GetLineItemsForRunAsync(runId))
            .GroupBy(li => li.PayslipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Entities.PayslipLineItem>)g.ToList(),
                StringComparer.Ordinal);

    public async Task<StatutoryFileResult> RenderPcbTxtAsync(string runId) =>
        await RenderAsync(runId, PcbCp39Txt.Render);

    public async Task<StatutoryFileResult> RenderPcbCimbTxtAsync(string runId) =>
        await RenderAsync(runId, PcbCp39Txt.RenderCimb);

    public async Task<PayrollRunReadiness.Result?> GetReadinessAsync(string runId)
    {
        var payload = await LoadAsync(runId);
        return payload is null ? null : PayrollRunReadiness.Check(payload);
    }

    // Every file this service produces is either filed with a regulator or
    // used to move money. A DRAFT's figures can still change — regenerating
    // rebuilds every payslip from scratch — so a file cut from one is a
    // submission the org cannot stand behind. Approval is the point the
    // figures become final, and it is the gate.
    //
    // Readiness deliberately does NOT go through this: its whole job is to
    // be asked BEFORE a run is approved.
    // An IMPORTED run's figures are the uploaded sheet as typed — they never
    // went through the calculator. A payslip is a faithful render of what was
    // stored, so it stays downloadable. Everything else would assert
    // engine-derived numbers to a third party — LHDN, KWSP, PERKESO or the
    // bank — off figures this system never computed, and whose statutory
    // filings and payments the PREVIOUS system already made. Producing them
    // here invites a double submission and a second payment run.
    //
    // Refused at the service, not hidden in the UI: this is the one chokepoint
    // every download route passes through, so no direct URL gets around it.
    private static StatutoryFileResult? RefuseIfImported(Entities.PayrollRun run) =>
        run.Source == Entities.PayrollRunSource.IMPORTED
            ? StatutoryFileResult.Refused(
                "This month was imported from your previous payroll system, so its figures "
                + "were never calculated here. Payslips are available; statutory files, the "
                + "bank file and the run reports are not — the system that produced these "
                + "figures is the one that files and pays them.")
            : null;

    private static StatutoryFileResult? RefuseUnlessApproved(Entities.PayrollRun run) =>
        run.Status == Entities.PayrollRunStatus.SUBMITTED
            ? null
            : StatutoryFileResult.Refused(
                "This run has not been approved yet, so its figures can still change. "
                + "Submit and approve it before producing files.");

    // Null Content with a null Error is "no such run" — the controller's 404.
    private async Task<StatutoryFileResult> RenderAsync(
        string runId, Func<StatutoryRunPayload, StatutoryFileResult> render)
    {
        var payload = await LoadAsync(runId);
        if (payload is null) return new StatutoryFileResult(false, null, null, null, null);

        return RefuseUnlessApproved(payload.Run)
               ?? RefuseIfImported(payload.Run)
               ?? Tagged(render(payload), payload.Run);
    }

    // ─── Several runs as one submission ─────────────────────────────────
    //
    // A month split into runs (one per staff group) is still one employer's
    // month to KWSP, PERKESO and LHDN, and a company may want some of its
    // runs filed together — three runs, two of them in one upload. The rows
    // are the runs' own rows, merged: each figure is still the approved
    // payslip's, and a person is in at most one run a month, so nobody is
    // filed twice.

    // The files that can be combined, by their zip keys.
    public static readonly string[] CombinableFiles = ["epf", "socso-eis", "socso-eis-skbbk", "pcb"];

    // What can be downloaded combined on its own: the above, plus the CIMB
    // copy of the PCB file. That one stays out of the zips — it is the same
    // filing as "pcb", for a different portal, and only some companies use it.
    public static readonly string[] CombinableSingleFiles = [.. CombinableFiles, "pcb-cimb"];

    private sealed record CombinedPayload(
        StatutoryRunPayload Payload,
        IReadOnlyDictionary<string, IReadOnlyList<Entities.PayslipLineItem>> LineItems,
        IReadOnlyList<Entities.PayrollRun> Runs);

    public async Task<StatutoryFileResult> RenderCombinedFileAsync(
        int year, int month, IReadOnlyList<string> runIds, string file)
    {
        if (!CombinableSingleFiles.Contains(file, StringComparer.Ordinal)) return NotFound();
        var (combined, refused) = await LoadCombinedAsync(year, month, runIds);
        return refused ?? RenderCombined(file, combined!);
    }

    public async Task<PayrollBundleResult> RenderCombinedStatutoryZipAsync(
        int year, int month, IReadOnlyList<string> runIds)
    {
        var (combined, refused) = await LoadCombinedAsync(year, month, runIds);
        if (refused is not null)
            return new PayrollBundleResult(false, null, null, [], new Dictionary<string, string>(), refused.Error);

        var (content, included, skipped) =
            await ZipAsync(CombinableFiles, file => Task.FromResult(RenderCombined(file, combined!)));
        if (included.Count == 0)
        {
            return new PayrollBundleResult(false, null, null, included, skipped,
                "None of the statutory files could be produced for these runs. Each file's reason is listed with it.");
        }
        var name = $"Statutory_{MonthYear(combined!.Payload.Run)}_{CombinedTag(combined.Runs, "_")}.zip";
        return new PayrollBundleResult(true, name, content, included, skipped, null);
    }

    private static StatutoryFileResult RenderCombined(string file, CombinedPayload combined)
    {
        var result = file switch
        {
            "epf" => EpfContributionCsv.Render(combined.Payload, DateOnly.FromDateTime(DateTime.UtcNow), combined.LineItems),
            "socso-eis" => PerkesoContributionTxt.Render(combined.Payload, PerkesoLayout.SocsoEis, combined.LineItems),
            "socso-eis-skbbk" => PerkesoContributionTxt.Render(combined.Payload, PerkesoLayout.SocsoEisSkbbk, combined.LineItems),
            "pcb" => PcbCp39Txt.Render(combined.Payload),
            "pcb-cimb" => PcbCp39Txt.RenderCimb(combined.Payload),
            _ => NotFound(),
        };
        return CombinedTagged(result, combined.Runs);
    }

    // The runs, checked and merged — or why not.
    private async Task<(CombinedPayload? Combined, StatutoryFileResult? Refused)> LoadCombinedAsync(
        int year, int month, IReadOnlyList<string> runIds)
    {
        var ids = runIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count < 2)
            return (null, StatutoryFileResult.Refused("Choose at least two of the month's runs to combine."));

        var payloads = new List<StatutoryRunPayload>();
        var lineItems = new Dictionary<string, IReadOnlyList<Entities.PayslipLineItem>>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var payload = await LoadAsync(id);
            if (payload is null) return (null, NotFound());
            var run = payload.Run;
            if (run.PeriodYear != year || run.PeriodMonth != month)
            {
                return (null, StatutoryFileResult.Refused(
                    $"{PayrollPeriodLabel.ForRun(run)} isn't a run of {PayrollPeriodLabel.For(year, month)} — "
                    + "only runs of the same month can be filed together."));
            }
            if ((RefuseUnlessApproved(run) ?? RefuseIfImported(run)) is { Error: { } why })
                return (null, StatutoryFileResult.Refused($"{PayrollPeriodLabel.ForRun(run)}: {why}"));

            payloads.Add(payload);
            foreach (var (payslipId, items) in await LineItemsByPayslipAsync(id)) lineItems[payslipId] = items;
        }

        var runs = payloads.Select(p => p.Run).OrderBy(r => r.RunNumber).ToList();
        // The month, as the files print it — every run here is approved.
        var month1 = new Entities.PayrollRun
        {
            Id = string.Empty,
            OrganizationId = runs[0].OrganizationId,
            PeriodYear = year,
            PeriodMonth = month,
            Status = Entities.PayrollRunStatus.SUBMITTED,
            SubmittedAt = runs.Max(r => r.SubmittedAt),
        };
        var merged = new StatutoryRunPayload
        {
            Run = month1,
            CompanyInfo = payloads[0].CompanyInfo,
            Rows = InFilingOrder(payloads.SelectMany(p => p.Rows)),
        };
        return (new CombinedPayload(merged, lineItems, runs), null);
    }

    // Stable order so regenerating a file produces the same bytes.
    // Culture-aware like the previous system's localeCompare, so the rows come
    // out in the order it filed them ("emp2" beside "EMP1"). Ties fall back to
    // the snapshot employee number — the order the previous system loaded
    // payslips in before its stable sort.
    private static List<StatutoryEmployeeRow> InFilingOrder(IEnumerable<StatutoryEmployeeRow> rows) =>
        rows.OrderBy(r => r.EmployeeCode, StringComparer.InvariantCulture)
            .ThenBy(r => r.Payslip.SnapshotEmployeeNumber, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.EmployeeName, StringComparer.Ordinal)
            .ToList();

    // Every combined run's name, so the file can't be mistaken for one run's
    // ("…_Run1_Workers.csv"); an unnamed first run is "Run1".
    private static string CombinedTag(IEnumerable<Entities.PayrollRun> runs, string separator) =>
        string.Join(separator, runs.Select(r =>
            PayrollPeriodLabel.FileTag(r) is { Length: > 0 } tag ? tag : $"Run{r.RunNumber}"));

    // As Tagged, with the combined runs' names. A letters-and-digits name
    // (CP39 — LHDN's e-PCB refuses anything else) gets them run together.
    private static StatutoryFileResult CombinedTagged(StatutoryFileResult result, IReadOnlyList<Entities.PayrollRun> runs)
    {
        if (!result.Ok || result.FileName is not { } name) return result;
        var dot = name.LastIndexOf('.');
        var (stem, ext) = dot < 0 ? (name, "") : (name[..dot], name[dot..]);
        var alnum = stem.All(char.IsAsciiLetterOrDigit);
        return result with { FileName = $"{stem}{(alnum ? "" : "_")}{CombinedTag(runs, alnum ? "" : "_")}{ext}" };
    }

    // ─── Documents ──────────────────────────────────────────────────────

    public async Task<StatutoryFileResult> RenderPayslipPdfAsync(
        string runId, string employeeProfileId, bool loanStatement = true)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();

        // The one document a draft may produce: a single payslip, as a
        // watermarked PREVIEW so an admin can check the layout and figures
        // before approving. Everything that is filed, paid or sent — the zip,
        // the bank file, the statutory files, emails — still waits for approval.
        var row = model.Rows.FirstOrDefault(r =>
            string.Equals(r.Payslip.EmployeeProfileId, employeeProfileId, StringComparison.Ordinal));

        if (row is null)
        {
            return StatutoryFileResult.Refused("That employee has no payslip on this run.");
        }

        var payslip = await BuildPayslipAsync(model, row);
        var pdf = PayslipPdf.Render(payslip with
        {
            DraftLabel = IsPreview(model.Run) ? model.StatusLabel : null,
            Loans = loanStatement ? payslip.Loans : [],
        });

        // Every copy is locked when the company asks for it — the admin's
        // download and the draft preview included — so a payslip never leaves
        // the app open (PayslipLock).
        var settings = await _settings.GetEffectiveAsync();
        if (settings.LockPayslips)
        {
            var password = await PasswordForAsync(row);
            if (password is null) return StatutoryFileResult.Refused(PayslipPasswordService.Unreadable);
            pdf = PayslipLock.Lock(pdf, password);
        }

        return new StatutoryFileResult(
            true, PayslipFileName(model, row, preview: IsPreview(model.Run)),
            pdf, PayslipPdf.ContentType, null)
        {
            PasswordHint = settings.LockPayslips ? PayslipLock.Hint : null,
        };
    }

    // The person's own payslip password (PayslipPasswordService): the same
    // for every copy of every payslip of theirs, made random the first time.
    private Task<string?> PasswordForAsync(StatutoryEmployeeRow row) =>
        _passwords?.ForLockingAsync(row.Payslip.EmployeeProfileId) ?? Task.FromResult<string?>(null);

    public async Task<StatutoryFileResult> RenderAllPayslipsZipAsync(string runId)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();
        if (RefuseUnlessApproved(model.Run) is { } refusal) return refusal;

        if (model.Rows.Count == 0)
        {
            return StatutoryFileResult.Refused(
                "Run payroll before downloading the payslips.");
        }

        var lineItems = (await _payslips.GetLineItemsForRunAsync(model.Run.Id))
            .GroupBy(li => li.PayslipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Entities.PayslipLineItem>)g.ToList(),
                StringComparer.Ordinal);

        // Each payslip in the ZIP is locked with its own employee's password.
        // One that can't be read refuses the whole ZIP: a ZIP quietly missing
        // a person, or holding them unlocked, reads as complete.
        var settings = await _settings.GetEffectiveAsync();
        var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
        if (settings.LockPayslips)
        {
            foreach (var row in model.Rows)
            {
                var password = await PasswordForAsync(row);
                if (password is null) return StatutoryFileResult.Refused(PayslipPasswordService.Unreadable);
                passwords[row.Payslip.Id] = password;
            }
        }

        // Two employees can sanitise to the same name; the second becomes
        // "…_2.pdf", as the previous system numbered them.
        var used = new HashSet<string>(StringComparer.Ordinal);

        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var row in model.Rows)
            {
                var baseName = PayslipFileName(model, row);
                var name = baseName;
                for (var n = 2; !used.Add(name); n++)
                    name = baseName[..^".pdf".Length] + $"_{n}.pdf";

                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);

                await using var stream = entry.Open();
                var pdf = PayslipPdf.Render(BuildPayslipModel(model, row, lineItems));
                if (passwords.TryGetValue(row.Payslip.Id, out var password))
                    pdf = PayslipLock.Lock(pdf, password);
                await stream.WriteAsync(pdf);
            }
        }

        var fileName = $"Payslips_{model.Run.PeriodYear}_{model.Run.PeriodMonth:D2}{RunTag(model.Run)}_All.zip";
        return new StatutoryFileResult(true, fileName, buffer.ToArray(), "application/zip", null);
    }

    // ─── One employee's year ────────────────────────────────────────────
    //
    // Their payslips across the year's APPROVED runs, whichever run held them
    // each month (a person is in at most one run a month, so a month with
    // several runs still gives one payslip). Drafts and runs awaiting approval
    // are left out, as from the run's own ZIP. Imported months are in: a
    // payslip is a faithful render of what was stored (RefuseIfImported).
    // Release to employees doesn't gate this — it's the admin's copy.

    public async Task<Dtos.EmployeeYearPayslipsDto> GetEmployeeYearPayslipsAsync(
        string employeeProfileId, int? year)
    {
        var approved = await ApprovedPayslipsOfAsync(employeeProfileId);
        var years = approved.Select(x => x.Run.PeriodYear).Distinct().OrderDescending().ToList();
        // With no year asked for: their latest year with payslips, else this
        // year (Malaysian time).
        var chosen = year ?? (years.Count > 0 ? years[0] : DateTime.UtcNow.AddHours(8).Year);

        return new Dtos.EmployeeYearPayslipsDto
        {
            Year = chosen,
            Years = years,
            Months = InYear(approved, chosen)
                .Select(x => new Dtos.EmployeeYearPayslipMonthDto
                {
                    Month = x.Run.PeriodMonth,
                    PeriodLabel = PayrollPeriodLabel.ForRun(x.Run),
                    Imported = x.Run.Source == Entities.PayrollRunSource.IMPORTED,
                })
                .ToList(),
            PasswordProtected = (await _settings.GetEffectiveAsync()).LockPayslips,
        };
    }

    public async Task<StatutoryFileResult> RenderEmployeeYearPayslipsZipAsync(
        string employeeProfileId, int year)
    {
        var payslips = InYear(await ApprovedPayslipsOfAsync(employeeProfileId), year);
        if (payslips.Count == 0)
        {
            // A ZIP with nothing in it would read as a download that worked.
            return StatutoryFileResult.Refused($"There are no approved payslips for this person in {year}.");
        }

        // Read once for the whole year: the person's live identity (as each
        // run's own download reads it), the employer name, the layout setting.
        var profile = (await _directory.GetProfilesForCurrentOrgAsync())
            .FirstOrDefault(p => string.Equals(p.Id, employeeProfileId, StringComparison.Ordinal));
        var users = new Dictionary<string, Auth.Entities.User>(StringComparer.Ordinal);
        var memberships = new Dictionary<string, Employees.Entities.OrganizationMembership>(StringComparer.Ordinal);
        if (profile is not null)
        {
            if (await _directory.GetUserAsync(profile.UserId) is { } user) users[user.Id] = user;
            if (await _directory.GetMembershipForUserAsync(profile.UserId) is { } membership)
                memberships[membership.UserId] = membership;
        }

        var companyInfo = await _companyInfo.GetAsync();
        var org = await _organizations.GetByIdAsync(_currentUser.OrganizationId ?? string.Empty);
        var organizationName = FirstNonBlank(companyInfo?.EmployerName, org?.Name) ?? string.Empty;
        var settings = await _settings.GetEffectiveAsync();

        // Locked exactly as a single payslip download is: the person's own
        // payslip password, the same on every month. Unreadable refuses the
        // whole ZIP rather than handing out unlocked copies.
        string? password = null;
        if (settings.LockPayslips)
        {
            password = await (_passwords?.ForLockingAsync(employeeProfileId) ?? Task.FromResult<string?>(null));
            if (password is null) return StatutoryFileResult.Refused(PayslipPasswordService.Unreadable);
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (payslip, run) in payslips)
            {
                var row = ToRow(payslip, profile, users, memberships);
                var model = new PayrollDocumentModel
                {
                    Run = run,
                    OrganizationName = organizationName,
                    PeriodLabel = PayrollPeriodLabel.ForRun(run),
                    StatusLabel = StatusLabel(run.Status),
                    IssueDate = LastDayOfPeriod(run),
                    Rows = [row],
                    PayslipEarningsByType = settings.PayslipEarningsByType,
                };
                var lineItems = new Dictionary<string, IReadOnlyList<Entities.PayslipLineItem>>(StringComparer.Ordinal)
                {
                    [payslip.Id] = await _payslips.GetLineItemsAsync(payslip.Id),
                };

                var baseName = PayslipFileName(model, row);
                var name = baseName;
                for (var n = 2; !used.Add(name); n++)
                    name = baseName[..^".pdf".Length] + $"_{n}.pdf";

                var pdf = PayslipPdf.Render(BuildPayslipModel(model, row, lineItems));
                if (password is not null) pdf = PayslipLock.Lock(pdf, password);

                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                await using var stream = entry.Open();
                await stream.WriteAsync(pdf);
            }
        }

        // "Payslips_2026_00027_Rubiah_Binti_Katim.zip" — the year, then the
        // person as their latest payslip names them.
        var fileName = $"Payslips_{year}_{PersonStem(payslips[^1].Payslip)}.zip";
        return new StatutoryFileResult(true, fileName, buffer.ToArray(), "application/zip", null)
        {
            PasswordHint = password is not null ? PayslipLock.Hint : null,
        };
    }

    private async Task<List<(Payslip Payslip, Entities.PayrollRun Run)>> ApprovedPayslipsOfAsync(
        string employeeProfileId) =>
        (await _payslips.GetForEmployeeAsync(employeeProfileId))
        .Where(x => x.Run.Status == Entities.PayrollRunStatus.SUBMITTED)
        .ToList();

    // January first; RunNumber only orders the impossible case of two in a month.
    private static List<(Payslip Payslip, Entities.PayrollRun Run)> InYear(
        IEnumerable<(Payslip Payslip, Entities.PayrollRun Run)> payslips, int year) =>
        payslips.Where(x => x.Run.PeriodYear == year)
            .OrderBy(x => x.Run.PeriodMonth)
            .ThenBy(x => x.Run.RunNumber)
            .ToList();

    // What goes in the bundle, in the order an admin works through them: pay
    // the people, then file the returns. The bank file leads because it is the
    // one with a deadline attached.
    private static readonly string[] BundleDocuments =
        ["bank-file", "manual-payments", "summary", "summary-xlsx", "allowances", "deductions", "payslips", "epf", "socso-eis", "socso-eis-skbbk", "pcb"];

    public async Task<PayrollBundleResult> RenderRunBundleAsync(string runId, DateTime? paymentDate)
    {
        // Checked once, up front. Every renderer below would refuse an
        // unapproved run individually, and a bundle of six identical refusals
        // is a worse answer than one.
        var model = await LoadDocumentAsync(runId);
        if (model is null)
            return new PayrollBundleResult(false, null, null, [], new Dictionary<string, string>(), null);

        if (RefuseUnlessApproved(model.Run) is { Error: { } refusal })
            return new PayrollBundleResult(false, null, null, [], new Dictionary<string, string>(), refusal);

        var (content, included, skipped) =
            await ZipAsync(BundleDocuments, document => RenderBundleDocumentAsync(document, runId, paymentDate));

        var fileName = $"payroll-{model.Run.PeriodYear}-{model.Run.PeriodMonth:D2}{RunTag(model.Run)}.zip";
        return new PayrollBundleResult(true, fileName, content, included, skipped, null);
    }

    // The uploads KWSP, PERKESO and LHDN take, in the order of the download
    // window's Statutory section.
    private static readonly string[] StatutoryDocuments = ["epf", "socso-eis", "socso-eis-skbbk", "pcb"];

    public Task<PayrollBundleResult> RenderStatutoryBundleAsync(string runId) =>
        RenderZipOfAsync(runId, StatutoryDocuments, "Statutory",
            "None of the statutory files could be produced for this run. Each file's reason is listed with it.");

    // The two line-item reports travel together: whoever reads one wants the
    // other. A run with no allowances (or no deductions) zips the one it has.
    private static readonly string[] LineReportDocuments = ["allowances", "deductions"];

    public Task<PayrollBundleResult> RenderLineReportsZipAsync(string runId) =>
        RenderZipOfAsync(runId, LineReportDocuments, "Allowance_Deduction_Reports",
            "No allowances on this run, and no deductions other than EPF, SOCSO, EIS and PCB.");

    // A zip of some of the run's documents, gated once up front like the
    // bundle: four copies of "not approved" (or "imported") say nothing the
    // first one didn't. `emptyError` is the answer when none could be made —
    // a zip with nothing in it would read as a download that worked.
    private async Task<PayrollBundleResult> RenderZipOfAsync(
        string runId, IEnumerable<string> documents, string fileStem, string emptyError)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null)
            return new PayrollBundleResult(false, null, null, [], new Dictionary<string, string>(), null);

        if ((RefuseUnlessApproved(model.Run) ?? RefuseIfImported(model.Run)) is { Error: { } refusal })
            return new PayrollBundleResult(false, null, null, [], new Dictionary<string, string>(), refusal);

        var (content, included, skipped) =
            await ZipAsync(documents, document => RenderBundleDocumentAsync(document, runId, null));

        if (included.Count == 0)
            return new PayrollBundleResult(false, null, null, included, skipped, emptyError);

        return new PayrollBundleResult(true, $"{fileStem}_{MonthYear(model.Run)}.zip", content, included, skipped, null);
    }

    // Each document into the zip under its own file name. One document failing
    // must not cost the others — an org with no payor account still needs its
    // statutory files — so a failure is recorded against it and skipped.
    private static async Task<(byte[] Content, List<string> Included, Dictionary<string, string> Skipped)> ZipAsync(
        IEnumerable<string> documents, Func<string, Task<StatutoryFileResult>> render)
    {
        var included = new List<string>();
        var skipped = new Dictionary<string, string>(StringComparer.Ordinal);

        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var document in documents)
            {
                StatutoryFileResult result;
                try
                {
                    result = await render(document);
                }
                catch (Exception ex)
                {
                    skipped[document] = ex.Message;
                    continue;
                }

                if (!result.Ok || result.Content is null)
                {
                    skipped[document] = result.Error ?? "Could not be produced for this run.";
                    continue;
                }

                var entry = archive.CreateEntry(result.FileName!, CompressionLevel.Optimal);
                await using var stream = entry.Open();
                await stream.WriteAsync(result.Content);
                included.Add(document);
            }
        }

        return (buffer.ToArray(), included, skipped);
    }

    private Task<StatutoryFileResult> RenderBundleDocumentAsync(
        string document, string runId, DateTime? paymentDate) => document switch
        {
            "bank-file" => RenderBankFileAsync(runId, paymentDate),
            "manual-payments" => RenderManualPaymentsXlsxAsync(runId),
            "summary" => RenderSummaryPdfAsync(runId),
            "summary-xlsx" => RenderSummaryXlsxAsync(runId),
            "allowances" => RenderAllowanceReportXlsxAsync(runId),
            "deductions" => RenderDeductionReportXlsxAsync(runId),
            "payslips" => RenderAllPayslipsZipAsync(runId),
            "epf" => RenderEpfCsvAsync(runId),
            "socso-eis" => RenderPerkesoTxtAsync(runId),
            "socso-eis-skbbk" => RenderPerkesoSkbbkTxtAsync(runId),
            "pcb" => RenderPcbTxtAsync(runId),
            _ => Task.FromResult(NotFound()),
        };

    public async Task<StatutoryFileResult> RenderSummaryPdfAsync(string runId)
    {
        var (summary, refused) = await LoadSummaryAsync(runId);
        if (summary is null) return refused!;

        var fileName = $"Payroll_Summary_{MonthYear(summary.Run)}{UnapprovedSuffix(summary.Run)}.pdf";
        return new StatutoryFileResult(
            true, fileName, PayrollSummaryPdf.Render(summary), PayrollSummaryPdf.ContentType, null);
    }

    // The same summary as a workbook. Loaded and gated exactly as the PDF is,
    // so the two always carry the same figures.
    public async Task<StatutoryFileResult> RenderSummaryXlsxAsync(string runId)
    {
        var (summary, refused) = await LoadSummaryAsync(runId);
        if (summary is null) return refused!;

        var fileName = $"Payroll_Summary_{MonthYear(summary.Run)}{UnapprovedSuffix(summary.Run)}.xlsx";
        return new StatutoryFileResult(
            true, fileName, PayrollSummaryXlsx.Render(summary), PayrollSummaryXlsx.ContentType, null);
    }

    public async Task<StatutoryFileResult> RenderMonthSummaryAsync(int year, int month, bool xlsx)
    {
        // Imported history was never computed here, so it has no summary.
        var runs = (await _runs.GetForPeriodAsync(year, month))
            .Where(r => r.Source != Entities.PayrollRunSource.IMPORTED)
            .ToList();
        if (runs.Count == 0) return NotFound();
        return await RenderSummaryOfRunsAsync(year, month, runs, xlsx,
            $"{PayrollPeriodLabel.For(year, month)} – all runs", "All_Runs",
            "Run payroll on at least one of this month's runs before downloading its summary.");
    }

    // The summary of SOME of a month's runs — the ones filed together (Combine
    // files), so the summary checked matches the EPF / SOCSO / PCB files
    // submitted. Same rules as the whole month's: a run not approved yet
    // watermarks it; an imported run has none.
    public async Task<StatutoryFileResult> RenderCombinedSummaryAsync(
        int year, int month, IReadOnlyList<string> runIds, bool xlsx)
    {
        var ids = runIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count < 2)
            return StatutoryFileResult.Refused("Choose at least two of the month's runs to combine.");

        var runs = new List<Entities.PayrollRun>();
        foreach (var id in ids)
        {
            var run = await _runs.GetByIdAsync(id);
            if (run is null) return NotFound();
            if (run.PeriodYear != year || run.PeriodMonth != month)
            {
                return StatutoryFileResult.Refused(
                    $"{PayrollPeriodLabel.ForRun(run)} isn't a run of {PayrollPeriodLabel.For(year, month)} — "
                    + "only runs of the same month can be combined.");
            }
            if (RefuseIfImported(run) is { Error: { } why })
                return StatutoryFileResult.Refused($"{PayrollPeriodLabel.ForRun(run)}: {why}");
            runs.Add(run);
        }
        runs = [.. runs.OrderBy(r => r.RunNumber)];
        return await RenderSummaryOfRunsAsync(year, month, runs, xlsx,
            $"{PayrollPeriodLabel.For(year, month)} – {string.Join(" + ", runs.Select(RunName))}",
            CombinedTag(runs, "_"),
            "Run payroll on these runs before downloading their summary.",
            // Each was chosen by name, and the file is named after them all:
            // one with nothing in it is refused, never quietly left out.
            strict: true);
    }

    // "Run 1" for the unnamed first run, else its name — for a summary's title.
    private static string RunName(Entities.PayrollRun run) =>
        string.IsNullOrWhiteSpace(run.Name) ? $"Run {run.RunNumber}" : run.Name.Trim();

    // Several runs' summaries as one: rows and line items merged, as approved
    // as the least-approved run, so one with a draft in it is watermarked.
    private async Task<StatutoryFileResult> RenderSummaryOfRunsAsync(
        int year, int month, IReadOnlyList<Entities.PayrollRun> runs, bool xlsx,
        string periodLabel, string fileTag, string nothingRun, bool strict = false)
    {
        var summaries = new List<PayrollDocumentModel>();
        foreach (var run in runs)
        {
            var (summary, refused) = await LoadSummaryAsync(run.Id);
            if (summary is not null) summaries.Add(summary);   // a run not yet run adds nothing…
            else if (strict)                                    // …unless it was asked for by name
                return StatutoryFileResult.Refused(
                    $"{PayrollPeriodLabel.ForRun(run)}: {refused?.Error ?? "has nothing to summarise yet."}");
        }
        if (summaries.Count == 0) return StatutoryFileResult.Refused(nothingRun);

        var status = runs.Any(r => r.Status == Entities.PayrollRunStatus.DRAFT)
            ? Entities.PayrollRunStatus.DRAFT
            : runs.Any(r => r.Status == Entities.PayrollRunStatus.PENDING_APPROVAL)
                ? Entities.PayrollRunStatus.PENDING_APPROVAL
                : Entities.PayrollRunStatus.SUBMITTED;
        var month1 = new Entities.PayrollRun
        {
            Id = string.Empty,
            OrganizationId = runs[0].OrganizationId,
            PeriodYear = year,
            PeriodMonth = month,
            Status = status,
            SubmittedAt = status == Entities.PayrollRunStatus.SUBMITTED ? runs.Max(r => r.SubmittedAt) : null,
        };

        var combined = summaries[0] with
        {
            Run = month1,
            PeriodLabel = periodLabel,
            StatusLabel = StatusLabel(status),
            Rows = [.. summaries.SelectMany(s => s.Rows)
                .OrderBy(r => r.EmployeeCode, StringComparer.InvariantCulture)],
            LineItems = summaries.SelectMany(s => s.LineItems)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
        };

        var fileName = $"Payroll_Summary_{MonthYear(month1)}_{fileTag}{UnapprovedSuffix(month1)}";
        return xlsx
            ? new StatutoryFileResult(true, fileName + ".xlsx", PayrollSummaryXlsx.Render(combined),
                PayrollSummaryXlsx.ContentType, null)
            : new StatutoryFileResult(true, fileName + ".pdf", PayrollSummaryPdf.Render(combined),
                PayrollSummaryPdf.ContentType, null);
    }

    // The summary's model (with every payslip's line items and the generated
    // stamp), or the refusal to return instead.
    //
    // The one run report NOT held back until approval: a draft or a run
    // awaiting approval can produce it, so the admin can send it to whoever
    // signs off (the previous system's "download summary" on a pending run).
    // It is filed nowhere and moves no money; it is marked as not approved on
    // the page and in its file name, so it can't pass for the final summary.
    private async Task<(PayrollDocumentModel? Summary, StatutoryFileResult? Refused)> LoadSummaryAsync(
        string runId)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return (null, NotFound());
        if (RefuseIfImported(model.Run) is { } imported) return (null, imported);

        if (model.Rows.Count == 0)
        {
            return (null, StatutoryFileResult.Refused(
                "Run payroll before downloading the summary — there are no payslips on this run."));
        }

        // The summary itemises every payslip's lines under the employee's name.
        var lineItems = (await _payslips.GetLineItemsForRunAsync(model.Run.Id))
            .GroupBy(li => li.PayslipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Entities.PayslipLineItem>)g.ToList(),
                StringComparer.Ordinal);

        return (model with
        {
            LineItems = lineItems,
            GeneratedAt = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
                DateTime.UtcNow, Attendance.AttendanceTime.DefaultTimeZone),
        }, null);
    }

    public async Task<StatutoryFileResult> RenderPaymentSchedulePdfAsync(string runId)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();
        if (RefuseUnlessApproved(model.Run) is { } refusal) return refusal;
        if (RefuseIfImported(model.Run) is { } imported) return imported;

        var fileName = $"Payment_Schedule_{MonthYear(model.Run)}.pdf";
        return new StatutoryFileResult(
            true, fileName, PaymentSchedulePdf.Render(model), PaymentSchedulePdf.ContentType, null);
    }

    public async Task<StatutoryFileResult> RenderManualPaymentsXlsxAsync(string runId)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();
        if (RefuseUnlessApproved(model.Run) is { } refusal) return refusal;
        if (RefuseIfImported(model.Run) is { } imported) return imported;

        if (PayrollPayments.Manual(model).Count == 0)
        {
            return StatutoryFileResult.Refused(
                "No manual payments this month — everyone owed pay is in the bank file.");
        }

        var fileName = $"Manual_Payments_{MonthYear(model.Run)}.xlsx";
        return new StatutoryFileResult(
            true, fileName, ManualPaymentsXlsx.Render(model), ManualPaymentsXlsx.ContentType, null);
    }

    // The run in Ayu Borneo's monthly timesheet layout, for the ABPay companion
    // app (Sheet1), plus each employee's statutory figures (Statutory).
    //
    // Ayu Borneo companies only: refused unless the company is connected to
    // ABPay (an active API key named "ABPay…"). Company is the organisation's
    // full name — ABPay matches its own short code, so a re-import needs a
    // find-and-replace on that column first (the Notes say so).
    public async Task<StatutoryFileResult> RenderAbPayTimesheetXlsxAsync(string runId)
    {
        if (_apiKeys is null || !await _apiKeys.HasAbPayIntegrationAsync())
        {
            return StatutoryFileResult.Refused(
                "AB Pay export is only available for companies connected to ABPay "
                + "(an active API key named \"ABPay…\").");
        }

        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();
        if (RefuseUnlessApproved(model.Run) is { } refusal) return refusal;
        if (RefuseIfImported(model.Run) is { } imported) return imported;

        if (model.Rows.Count == 0)
        {
            return StatutoryFileResult.Refused(
                "Run payroll before downloading the AB Pay timesheet — there are no payslips on this run.");
        }

        var lineItems = (await _payslips.GetLineItemsForRunAsync(model.Run.Id))
            .GroupBy(li => li.PayslipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Entities.PayslipLineItem>)g.ToList(),
                StringComparer.Ordinal);

        var org = await _organizations.GetByIdAsync(_currentUser.OrganizationId ?? string.Empty);
        var orgName = FirstNonBlank(org?.Name, model.OrganizationName) ?? string.Empty;

        var content = AbPayTimesheetXlsx.Render(model with { LineItems = lineItems }, orgName);
        return new StatutoryFileResult(
            true, AbPayFileName(orgName, model.Run), content, AbPayTimesheetXlsx.ContentType, null);
    }

    // One company's pay breakdown for the run — the sheet that used to be the
    // payroll summary's third — with who each person is (IC, nickname, team,
    // bank, EPF no). ABPay downloads it for every company of a month and zips
    // them. ABPay-connected companies only, like the timesheet. Loaded and
    // gated as the summary is, so a run not yet approved is allowed (its
    // status is in the title and the file name).
    public async Task<StatutoryFileResult> RenderPayBreakdownXlsxAsync(string runId)
    {
        if (_apiKeys is null || !await _apiKeys.HasAbPayIntegrationAsync())
        {
            return StatutoryFileResult.Refused(
                "The pay breakdown is only available for companies connected to ABPay "
                + "(an active API key named \"ABPay…\").");
        }

        var (summary, refused) = await LoadSummaryAsync(runId);
        if (summary is null) return refused!;

        var placements = _teams is null
            ? new Dictionary<string, Teams.TeamPlacement>()
            : await _teams.GetPlacementsAsync();

        var fileName = $"Pay_Breakdown_{MonthYear(summary.Run)}{UnapprovedSuffix(summary.Run)}.xlsx";
        return new StatutoryFileResult(
            true, fileName, PayBreakdownXlsx.Render(summary, placements), PayBreakdownXlsx.ContentType, null);
    }

    // "ABPay Ayu Borneo (Management) 2026-08.xlsx": Windows-illegal and control
    // characters dropped, whitespace collapsed, spaces kept.
    private static string AbPayFileName(string company, Entities.PayrollRun run)
    {
        var kept = new string(company
            .Where(c => !char.IsControl(c)
                        && c is not ('<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'))
            .ToArray());
        var name = System.Text.RegularExpressions.Regex.Replace(kept, @"\s+", " ").Trim().TrimEnd('.');
        if (name.Length > 80) name = name[..80].TrimEnd();
        return $"ABPay {(name.Length == 0 ? "Company" : name)} {run.PeriodYear}-{run.PeriodMonth:D2}"
               + (PayrollPeriodLabel.FileTag(run) is { Length: > 0 } tag ? $" {tag}" : "") + ".xlsx";
    }

    public Task<StatutoryFileResult> RenderAllowanceReportXlsxAsync(string runId) =>
        RenderLineReportAsync(runId, PayrollLineReportXlsx.Report.Allowances);

    public Task<StatutoryFileResult> RenderDeductionReportXlsxAsync(string runId) =>
        RenderLineReportAsync(runId, PayrollLineReportXlsx.Report.Deductions);

    private async Task<StatutoryFileResult> RenderLineReportAsync(
        string runId, PayrollLineReportXlsx.Report report)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();
        if (RefuseUnlessApproved(model.Run) is { } refusal) return refusal;
        if (RefuseIfImported(model.Run) is { } imported) return imported;

        var lineItems = (await _payslips.GetLineItemsForRunAsync(model.Run.Id))
            .GroupBy(li => li.PayslipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Entities.PayslipLineItem>)g.ToList(),
                StringComparer.Ordinal);
        var withLines = model with { LineItems = lineItems };

        var allowances = report == PayrollLineReportXlsx.Report.Allowances;
        if (!PayrollLineReportXlsx.HasAny(withLines, report))
        {
            return StatutoryFileResult.Refused(allowances
                ? "No allowances on this run."
                : "No deductions on this run other than EPF, SOCSO, EIS and PCB.");
        }

        var fileName = $"{(allowances ? "Allowance" : "Deduction")}_Report_{MonthYear(model.Run)}.xlsx";
        return new StatutoryFileResult(
            true, fileName, PayrollLineReportXlsx.Render(withLines, report),
            PayrollLineReportXlsx.ContentType, null);
    }

    // The LHDN MTD §E worksheet, one page per employee.
    //
    // Every figure is DESERIALISED from the payslip's stored breakdown. The
    // engine is deliberately not re-run: the snapshot is the month's law, and
    // recomputing it today would let a filed figure move.
    public async Task<StatutoryFileResult> RenderPcbDetailsPdfAsync(string runId)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();
        if (RefuseUnlessApproved(model.Run) is { } refusal) return refusal;
        if (RefuseIfImported(model.Run) is { } imported) return imported;

        if (model.Rows.Count == 0)
        {
            return StatutoryFileResult.Refused(
                "Run payroll before downloading the PCB calculation details.");
        }

        var details = new PcbDetailsModel
        {
            OrganizationName = model.OrganizationName,
            PeriodLabel = model.PeriodLabel,
            Employees = [.. model.Rows.Select(ToPcbDetailsEmployee)],
        };

        var fileName = $"PCB_Calculation_Details_{MonthYear(model.Run)}.pdf";
        return new StatutoryFileResult(
            true, fileName, PcbCalculationDetailsPdf.Render(details),
            PcbCalculationDetailsPdf.ContentType, null);
    }

    private static PcbDetailsEmployee ToPcbDetailsEmployee(StatutoryEmployeeRow row) => new()
    {
        Name = row.EmployeeName,
        Position = row.Payslip.SnapshotPosition,
        EmployeeCode = row.EmployeeCode,
        Breakdown = DeserialiseBreakdown(row.Payslip.PcbCalculationJson),
        VoluntaryPcb = row.Payslip.VoluntaryPcb,
        CurrentMonthZakat = row.Payslip.Zakat,
    };

    // A snapshot that will not parse is a missing working, not a crash. The
    // page says so; the rest of the run still renders.
    private static PcbBreakdown? DeserialiseBreakdown(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<PcbBreakdown>(json, PayrollSnapshotJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<StatutoryFileResult> RenderBankFileAsync(
        string runId,
        DateTime? paymentDate,
        string? recipientReference = null,
        HlbChannel? channel = null,
        string? tapeId = null,
        bool idCheck = false)
    {
        var model = await LoadDocumentAsync(runId);
        if (model is null) return NotFound();
        if (RefuseUnlessApproved(model.Run) is { } refusal) return refusal;
        if (RefuseIfImported(model.Run) is { } imported) return imported;

        // Default to the last day of the period — the conventional pay date,
        // and never a date in a different month from the run.
        var valueDate = paymentDate?.Date ?? LastDayOfPeriod(model.Run);

        var settings = await _settings.GetAsync();

        // Routed on the company's own bank, because that decides which portal
        // the file goes to and therefore which layout it must be in. Until
        // now this always rendered Public Bank's ECP spreadsheet: a Maybank or
        // CIMB customer got a file their portal rejects, with nothing saying
        // why. Refusing is the smaller failure — it names the setting to fix.
        var format = PayrollDisbursement.FormatFor(settings.PayrollBankName);

        if (format is null)
        {
            var configured = settings.PayrollBankName?.Trim();

            // "Other" is a decision, not an omission: the admin looked at the
            // list and none applied. Say so rather than nagging them to pick.
            if (string.Equals(configured, PayrollDisbursement.OtherBank, StringComparison.OrdinalIgnoreCase))
            {
                return StatutoryFileResult.Refused(
                    "This company's payroll bank is set to \"Other\", so there is no bulk-upload "
                    + "file to generate. Pay the salaries through your bank's own process — the "
                    + "Payment Schedule PDF lists every account and amount.");
            }

            return StatutoryFileResult.Refused(
                string.IsNullOrEmpty(configured)
                    ? "No payroll bank is set. Choose one in Payroll Settings → Company Info — it "
                      + "decides which bank's upload file this generates."
                    : $"No upload file is generated for \"{configured}\". Choose a supported bank "
                      + "in Payroll Settings → Company Info, or pick \"Other\" if yours isn't listed.");
        }

        // NOT Tagged: unlike the documents, a bank upload's name is read by the
        // bank's portal, and Public Bank refuses anything but its own pattern
        // (a "Workers" run came out as …PR17112601Workers.xlsx and was
        // rejected). Each renderer keeps two runs apart in the bank's own way
        // instead — PB's file sequence number, Maybank's batch ID.
        return format switch
        {
            PayrollFileFormat.PbEcpXlsx =>
                PayrollBankFileXlsx.Render(model, valueDate, settings.EcpPayorAccountNo),

            PayrollFileFormat.MbbM2eTxt =>
                PayrollBankFileMbbTxt.Render(
                    model, valueDate, settings.EcpPayorAccountNo, settings.PayorOrganisationCode),

            // BizChannel's "Autopay TXT" — the upload screen takes nothing
            // else (CIMB's Excel template was refused as the wrong extension).
            // NRIC and passport holders alike: Beneficiary ID is left blank.
            PayrollFileFormat.CimbAutopayTxt =>
                PayrollBankFileCimbTxt.Render(model, valueDate, settings.PayorOrganisationCode),

            // The only bank with two portals. Guessing one would hand over a
            // file the other rejects, so an unspecified channel is refused
            // with both names rather than defaulted.
            PayrollFileFormat.HlbConnect => channel switch
            {
                HlbChannel.ConnectFirst =>
                    PayrollBankFileHlb.RenderConnectFirstTxt(model, recipientReference),
                HlbChannel.ConnectBiz =>
                    PayrollBankFileHlb.RenderConnectBizXlsx(model, recipientReference),
                _ => StatutoryFileResult.Refused(
                    "Hong Leong has two upload channels and they take different files. Choose "
                    + "Connect First or ConnectBiz in the download panel — whichever one your "
                    + "company uses to submit bulk payroll."),
            },

            // OCBC Velocity GIRO. Tape ID and the ID check are per file; the
            // reference falls back to "SALARY <MON> <YEAR>" when left blank.
            PayrollFileFormat.OcbcVelocityGiroTxt =>
                PayrollBankFileOcbc.RenderGiroTxt(
                    model, valueDate, settings.EcpPayorAccountNo, tapeId, idCheck, recipientReference),

            _ => StatutoryFileResult.Refused(
                $"The upload file for {settings.PayrollBankName} isn't available yet. Use the "
                + "Payment Schedule PDF for now — it lists every account and amount."),
        };
    }

    public async Task<StatutoryFileResult> RenderOcbcStatutoryAsync(
        string runId, OcbcStatutoryFile file, DateTime? debitDate, string? tapeId, bool testFile)
    {
        var payload = await LoadAsync(runId);
        if (payload is null) return NotFound();
        if ((RefuseUnlessApproved(payload.Run) ?? RefuseIfImported(payload.Run)) is { } refused)
            return refused;

        // The debit account and branch are the company's OCBC payroll account,
        // so these only make sense when that is the company's payroll bank.
        var settings = await _settings.GetAsync();
        if (PayrollDisbursement.FormatFor(settings.PayrollBankName) != PayrollFileFormat.OcbcVelocityGiroTxt)
        {
            return StatutoryFileResult.Refused(
                "OCBC's statutory payment files are paid from the company's OCBC account, so the "
                + "payroll bank must be OCBC. Set it in Payroll Settings → Company Info.");
        }

        // Line items only rebuild an old payslip's EPF wage.
        var lineItems = file == OcbcStatutoryFile.Epf ? await LineItemsByPayslipAsync(runId) : null;

        // NOT Tagged, as the bank file: the Tape ID keeps two runs' files apart.
        return PayrollStatutoryOcbc.Render(
            payload, file, debitDate?.Date ?? StatutoryDueDate(payload.Run),
            settings.EcpPayorAccountNo, tapeId, testFile, lineItems);
    }

    // EPF, SOCSO, EIS and PCB are all due by the 15th of the next month; OCBC
    // takes a weekday only, so a weekend 15th moves back to the Friday.
    public static DateTime StatutoryDueDate(Entities.PayrollRun run)
    {
        var due = new DateTime(run.PeriodYear, run.PeriodMonth, 15).AddMonths(1);
        return due.DayOfWeek switch
        {
            DayOfWeek.Saturday => due.AddDays(-1),
            DayOfWeek.Sunday => due.AddDays(-2),
            _ => due,
        };
    }

    private static DateTime LastDayOfPeriod(Entities.PayrollRun run) =>
        new DateTime(run.PeriodYear, run.PeriodMonth, 1).AddMonths(1).AddDays(-1);

    private static StatutoryFileResult NotFound() => new(false, null, null, null, null);

    // The previous system's names: "Payroll_Summary_January_2026.pdf" — with
    // the run's name after it when the month has several runs
    // ("Payroll_Summary_January_2026_Workers.pdf").
    private static string MonthYear(Entities.PayrollRun run) =>
        $"{System.Globalization.CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(run.PeriodMonth)}_{run.PeriodYear}"
        + RunTag(run);

    // "_Workers" for a named (or later) run; empty for an unnamed first run,
    // so a month with one run keeps exactly the names it always had.
    private static string RunTag(Entities.PayrollRun run) =>
        PayrollPeriodLabel.FileTag(run) is { Length: > 0 } tag ? $"_{tag}" : string.Empty;

    // A renderer's file with the run's name added before the extension, so
    // two runs in a month never hand out the same file name. A name made only
    // of letters and digits (the CP39 file — LHDN's e-PCB refuses anything
    // else) gets the tag with no separator.
    private static StatutoryFileResult Tagged(StatutoryFileResult result, Entities.PayrollRun run)
    {
        var tag = PayrollPeriodLabel.FileTag(run);
        if (!result.Ok || result.FileName is not { } name || tag.Length == 0) return result;

        var dot = name.LastIndexOf('.');
        var (stem, ext) = dot < 0 ? (name, "") : (name[..dot], name[dot..]);
        var separator = stem.All(char.IsAsciiLetterOrDigit) ? "" : "_";
        return result with { FileName = $"{stem}{separator}{tag}{ext}" };
    }

    // {employeeId}_{name}_{MM-YYYY}.pdf, the previous system's pattern, off the
    // payslip's SNAPSHOT identity as it did — so the file an employee was
    // emailed keeps its name after they are renamed.
    private static string PayslipFileName(
        PayrollDocumentModel model, StatutoryEmployeeRow row, bool preview = false)
    {
        var period = $"{model.Run.PeriodMonth:D2}-{model.Run.PeriodYear}";

        // A preview is named as one, so it cannot be mistaken for the filed
        // payslip in someone's downloads folder.
        return $"{PersonStem(row.Payslip)}_{period}" + (preview ? "_DRAFT" : "") + ".pdf";
    }

    // "{employeeId}_{name}", sanitised, off the payslip's snapshot.
    private static string PersonStem(Payslip payslip)
    {
        var id = SanitiseFileName(payslip.SnapshotEmployeeNumber ?? string.Empty);
        var name = SanitiseFileName(payslip.SnapshotName);
        return $"{(id.Length == 0 ? "Employee" : id)}_{(name.Length == 0 ? "Unnamed" : name)}";
    }

    private static bool IsPreview(Entities.PayrollRun run) => run.Status != Entities.PayrollRunStatus.SUBMITTED;

    // "_DRAFT" / "_FOR_APPROVAL" on a file cut before approval, so it can't be
    // mistaken for the final one in someone's downloads folder or inbox.
    private static string UnapprovedSuffix(Entities.PayrollRun run) => run.Status switch
    {
        Entities.PayrollRunStatus.DRAFT => "_DRAFT",
        Entities.PayrollRunStatus.PENDING_APPROVAL => "_FOR_APPROVAL",
        _ => string.Empty,
    };

    // Drop the characters Windows rejects, turn whitespace runs into "_",
    // collapse repeated "_", trim them off the ends, cap at 80 — exactly the
    // previous system's sanitiser.
    private static string SanitiseFileName(string raw)
    {
        var kept = new string(raw.Where(c => c is not ('<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')).ToArray());
        var underscored = System.Text.RegularExpressions.Regex.Replace(kept, @"\s+", "_");
        var collapsed = System.Text.RegularExpressions.Regex.Replace(underscored, "_+", "_").Trim('_');
        return collapsed.Length > 80 ? collapsed[..80] : collapsed;
    }

    private async Task<PayslipPdfModel> BuildPayslipAsync(
        PayrollDocumentModel model, StatutoryEmployeeRow row)
    {
        var lineItems = (await _payslips.GetLineItemsForRunAsync(model.Run.Id))
            .GroupBy(li => li.PayslipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Entities.PayslipLineItem>)g.ToList(),
                StringComparer.Ordinal);

        return BuildPayslipModel(model, row, lineItems);
    }

    private static PayslipPdfModel BuildPayslipModel(
        PayrollDocumentModel model,
        StatutoryEmployeeRow row,
        IReadOnlyDictionary<string, IReadOnlyList<Entities.PayslipLineItem>> lineItems) => new()
        {
            Payslip = row.Payslip,
            OrganizationName = model.OrganizationName,
            PeriodLabel = PayrollPeriodLabel.For(model.Run.PeriodYear, model.Run.PeriodMonth),
            IssueDate = model.IssueDate,
            LineItems = lineItems.GetValueOrDefault(row.Payslip.Id) ?? [],
            Loans = LoanStatements.Parse(row.Payslip.LoanStatementJson),
            Nickname = row.Nickname,
            IdNumber = row.IdNumber,
            EpfNumber = row.EpfNumber,
            SocsoNumber = row.SocsoNumber,
            IncomeTaxNumber = row.IncomeTaxNumber,
            BankName = row.BankName,
            BankAccountNumber = row.BankAccountNumber,
            JoinDate = row.JoinDate,
            EarningsByType = model.PayslipEarningsByType,
        };

    public async Task<PayrollDocumentModel?> LoadDocumentAsync(string runId)
    {
        var payload = await LoadAsync(runId);
        if (payload is null) return null;

        var org = await _organizations.GetByIdAsync(_currentUser.OrganizationId ?? string.Empty);

        return new PayrollDocumentModel
        {
            Run = payload.Run,
            // The employer name on Company Info is the one that belongs on a
            // statutory document; the org's own name is the fallback.
            OrganizationName = FirstNonBlank(
                payload.CompanyInfo?.EmployerName, org?.Name) ?? string.Empty,
            // "October 2026 – Workers" on the run's documents. A payslip is
            // still labelled by month (BuildPayslipModel).
            PeriodLabel = PayrollPeriodLabel.ForRun(payload.Run),
            StatusLabel = StatusLabel(payload.Run.Status),
            IssueDate = LastDayOfPeriod(payload.Run),
            Rows = payload.Rows,
            PayslipEarningsByType = (await _settings.GetEffectiveAsync()).PayslipEarningsByType,
        };
    }

    private static string StatusLabel(Entities.PayrollRunStatus status) => status switch
    {
        Entities.PayrollRunStatus.DRAFT => "Draft — not yet approved",
        Entities.PayrollRunStatus.PENDING_APPROVAL => "Awaiting approval",
        _ => "Submitted",
    };

    private static string? FirstNonBlank(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim();

    // ─── Loading ────────────────────────────────────────────────────────

    public async Task<StatutoryRunPayload?> LoadAsync(string runId)
    {
        var run = await _runs.GetByIdAsync(runId);
        if (run is null) return null;

        var payslips = await _payslips.GetForRunAsync(run.Id);
        var companyInfo = await _companyInfo.GetAsync();

        // Identity is read LIVE rather than off the payslip snapshot. The
        // money is the month's filed figure and must not move; an EPF number
        // is a current fact about a person, and correcting a typo should reach
        // the next file rather than being frozen into a bad submission.
        var profiles = (await _directory.GetProfilesForCurrentOrgAsync())
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        var users = (await _directory.GetUsersAsync())
            .ToDictionary(u => u.Id, StringComparer.Ordinal);
        var memberships = (await _directory.GetMembershipsForCurrentOrgAsync())
            .ToDictionary(m => m.UserId, StringComparer.Ordinal);

        var rows = payslips
            .Select(p => ToRow(p, profiles.GetValueOrDefault(p.EmployeeProfileId), users, memberships))
            .ToList();

        return new StatutoryRunPayload
        {
            Run = run,
            CompanyInfo = companyInfo,
            Rows = InFilingOrder(rows),
        };
    }

    private static StatutoryEmployeeRow ToRow(
        Payslip payslip,
        Employees.Entities.EmployeeProfile? profile,
        IReadOnlyDictionary<string, Auth.Entities.User> users,
        IReadOnlyDictionary<string, Employees.Entities.OrganizationMembership> memberships)
    {
        // A profile archived or deleted since the run was generated leaves the
        // payslip's own snapshot as the only identity there is. Better a file
        // naming them from the snapshot than a row silently dropped.
        var membership = profile is not null
            ? memberships.GetValueOrDefault(profile.UserId)
            : null;

        var name = profile is not null && users.TryGetValue(profile.UserId, out var user)
            ? user.Name
            : payslip.SnapshotName;

        return new StatutoryEmployeeRow
        {
            Payslip = payslip,
            // The live name even when blank, as the previous system took it.
            EmployeeName = name,
            Nickname = membership?.Nickname,
            EmployeeCode = membership?.EmployeeNumber
                           ?? payslip.SnapshotEmployeeNumber
                           ?? string.Empty,
            IdNumber = profile?.IdNumber,
            IdType = profile?.IdType,
            EpfNumber = profile?.EpfNumber,
            SocsoNumber = profile?.SocsoNumber,
            SsfwNumber = profile?.SsfwNumber,
            IncomeTaxNumber = profile?.IncomeTaxNumber,
            Nationality = profile?.Nationality ?? payslip.SnapshotNationality,
            HasPr = profile?.HasPr ?? false,
            Gender = profile?.Gender,
            MaritalStatus = profile?.MaritalStatus,

            PaymentMethod = profile?.PaymentMethod ?? Employees.Entities.PaymentMethod.BANK_TRANSFER,
            BankName = profile?.BankName,
            BankAccountNumber = profile?.BankAccountNumber,
            BankAccountHolderName = profile?.BankAccountHolderName,
            JoinDate = profile?.JoinDate,
            LeaveDate = profile?.LeaveDate,
            Department = profile?.Department,
            Location = profile?.Location,
        };
    }
}
