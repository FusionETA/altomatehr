using System.IO.Compression;
using System.Text.Json;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Pdf;

namespace AltomateHR.Api.Modules.Payroll;

public class PayrollAnnualReportService : IPayrollAnnualReportService
{
    private readonly IPayrollRunRepository _runs;
    private readonly IPayslipRepository _payslips;
    private readonly IPayrollCompanyInfoRepository _companyInfo;
    private readonly IDirectoryService _directory;
    private readonly IOrganizationService _organizations;
    private readonly ICurrentUser _currentUser;
    private readonly IPayrollSettingsRepository? _settings;

    public PayrollAnnualReportService(
        IPayrollRunRepository runs,
        IPayslipRepository payslips,
        IPayrollCompanyInfoRepository companyInfo,
        IDirectoryService directory,
        IOrganizationService organizations,
        ICurrentUser currentUser,
        IPayrollSettingsRepository? settings = null)
    {
        _settings = settings;
        _runs = runs;
        _payslips = payslips;
        _companyInfo = companyInfo;
        _directory = directory;
        _organizations = organizations;
        _currentUser = currentUser;
    }

    public IReadOnlyList<PayrollAnnualReports.Meta> GetAvailable() =>
        [.. PayrollAnnualReports.All.Values];

    public async Task<StatutoryFileResult> RenderAsync(PayrollAnnualReportKind kind, int year)
    {
        var payload = await LoadAsync(year);

        // The year gate, enforced here and not only on the page, so no direct
        // URL or API caller gets a partial-year return either. PCB 2(II) is a
        // statement of deductions so far, and is exempt.
        var meta = PayrollAnnualReports.All.GetValueOrDefault(kind);
        if (meta is null) return StatutoryFileResult.Refused("Unknown annual report.");

        if (meta.RequiresFullYear && !payload.CanGenerate && payload.RequiredMonths == 0)
            return StatutoryFileResult.Refused(EaYear.NoPayrollReason(year));

        if (meta.RequiresFullYear && !payload.CanGenerate)
        {
            var missing = string.Join(", ", payload.MissingMonths.Select(m =>
                System.Globalization.CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(m)));

            return StatutoryFileResult.Refused(
                $"{payload.RequiredMonths - payload.MissingMonths.Count}/{payload.RequiredMonths} monthly runs "
                + $"approved for {year}. The annual forms cover every month this company ran payroll "
                + $"through December, so approve those first (missing: {missing}).");
        }

        return kind switch
        {
            PayrollAnnualReportKind.CP8D_EMPLOYER_TXT => Cp8dTxt.RenderEmployer(payload),
            PayrollAnnualReportKind.CP8D_EMPLOYEE_TXT => Cp8dTxt.RenderEmployees(payload),
            PayrollAnnualReportKind.FORM_EA_BULK_PDF => Pdf(
                kind, payload, FormEaPdf.Render(payload), FormEaPdf.ContentType),
            PayrollAnnualReportKind.PCB2II_BULK_PDF => Pdf(
                kind, payload,
                LhdnForms.Pdf.Pcb2IiPdf.Render([.. payload.Employees
                    .Select(e => LhdnForms.Pdf.Pcb2IiStatement.From(payload, e, DateTime.UtcNow))]),
                LhdnForms.Pdf.Pcb2IiPdf.ContentType),
            PayrollAnnualReportKind.FORM_E_CP8D_PDF => Pdf(
                kind, payload,
                FormECp8dPdf.Render(payload, await PartAAsync(year)),
                FormECp8dPdf.ContentType),
            _ => StatutoryFileResult.Refused("Unknown annual report."),
        };
    }

    private static StatutoryFileResult Pdf(
        PayrollAnnualReportKind kind, PayrollAnnualPayload payload, byte[] bytes, string mime) =>
        new(true,
            PayrollAnnualReports.FileName(kind, payload.Year, payload.EmployerNo),
            bytes, mime, null);

    // ─── One employee's Form EA ─────────────────────────────────────────

    public async Task<IReadOnlyList<EmployeeEaFormDto>> GetEmployeeEaYearsAsync(string employeeProfileId)
    {
        // GetForEmployeeAsync returns submitted runs only, so a year paid
        // only in drafts does not appear.
        var years = (await _payslips.GetForEmployeeAsync(employeeProfileId))
            .Select(row => row.Run.PeriodYear)
            .Distinct()
            .ToList();

        if (years.Count == 0) return [];

        // Approval is the company's, not the employee's: a month counts once
        // EVERY run in it is submitted — with one approved and another still a
        // draft, the month's figures aren't final for everyone.
        var settings = _settings is null ? null : await _settings.GetAsync();
        var allRuns = await _runs.GetAllAsync();
        var submitted = FullySubmittedMonths(allRuns)
            .GroupBy(p => p.Year)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<int>)g.Select(p => p.Month).ToHashSet());
        var anyRun = allRuns
            .GroupBy(r => r.PeriodYear)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<int>)g.Select(r => r.PeriodMonth).ToHashSet());

        return [.. years
            .OrderDescending()
            .Select(year =>
            {
                var ea = EaYear.For(
                    submitted.GetValueOrDefault(year) ?? [], anyRun.GetValueOrDefault(year),
                    settings?.YearEndStartMonth(year) ?? 1);
                return new EmployeeEaFormDto
                {
                    Year = year,
                    Available = ea.Ready,
                    ApprovedMonths = ea.ApprovedMonths,
                    RequiredMonths = ea.RequiredMonths,
                    NotReadyReason = ea.Ready ? null : EaYear.ReasonFor(year, ea.RequiredMonths),
                };
            })];
    }

    public async Task<StatutoryFileResult> RenderEmployeeEaAsync(string employeeProfileId, int year)
    {
        var payload = await LoadAsync(year);

        var row = payload.Employees.FirstOrDefault(e =>
            string.Equals(e.EmployeeProfileId, employeeProfileId, StringComparison.Ordinal));
        if (row is null) return new StatutoryFileResult(false, null, null, null, null);

        // Held here, not only on the lists, so a direct URL cannot fetch a
        // part-year form that under-declares.
        if (!payload.CanGenerate)
            return StatutoryFileResult.Refused(EaYear.ReasonFor(year, payload.RequiredMonths));

        // Only this employee's page: the bulk form is every employee's pay.
        var bytes = FormEaPdf.Render(payload with { Employees = [row] });

        return new StatutoryFileResult(true, $"Form_EA_{year}.pdf", bytes, FormEaPdf.ContentType, null);
    }

    // ─── Loading the year ───────────────────────────────────────────────

    // One row per employee, summed across the year's SUBMITTED runs.
    //
    // As everywhere else in this module, the MONEY comes from the payslip
    // snapshots — those are the filed figures — while the IDENTIFIERS are read
    // live from the profile, so a tax number corrected in March reaches the
    // filing rather than being frozen wrong at generation time.
    public async Task<PayrollAnnualPayload> LoadAsync(int year)
    {
        var info = await _companyInfo.GetAsync();
        var org = await _organizations.GetByIdAsync(_currentUser.OrganizationId ?? string.Empty);
        var settings = _settings is null ? null : await _settings.GetAsync();

        var yearRuns = (await _runs.GetAllAsync()).Where(r => r.PeriodYear == year).ToList();
        var runs = yearRuns.Where(r => r.Status == PayrollRunStatus.SUBMITTED).ToList();

        var payload = new PayrollAnnualPayload
        {
            Year = year,
            OrganizationName = org?.Name ?? string.Empty,
            CompanyInfo = info,
            EmployerNo = PayrollAnnualReports.EmployerNumber(info?.EmployerTin),
            SubmittedMonths = [.. FullySubmittedMonths(yearRuns).Select(p => p.Month).Order()],
            RunMonths = [.. yearRuns.Select(r => r.PeriodMonth).Distinct().Order()],
            StartMonth = settings?.YearEndStartMonth(year) ?? 1,
            PayrollStartYear = settings?.PayrollStartYear,
            PayrollStartMonth = settings?.PayrollStartMonth,
            Receipts = runs
                .GroupBy(r => r.PeriodMonth)
                .ToDictionary(g => g.Key, g => new LhdnMonthReceipts(
                    g.First().PcbReceiptNo, g.First().PcbReceiptDate,
                    g.First().Cp38ReceiptNo, g.First().Cp38ReceiptDate)),
        };

        if (runs.Count == 0) return payload;

        var profiles = (await _directory.GetProfilesForCurrentOrgAsync())
            .ToDictionary(p => p.Id, p => p, StringComparer.Ordinal);
        var users = (await _directory.GetUsersAsync())
            .ToDictionary(u => u.Id, u => u, StringComparer.Ordinal);

        var memberships = (await _directory.GetMembershipsForCurrentOrgAsync())
            .GroupBy(m => m.UserId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var totals = new Dictionary<string, Accumulator>(StringComparer.Ordinal);

        foreach (var run in runs)
        {
            var payslips = await _payslips.GetForRunAsync(run.Id);
            var lineItems = (await _payslips.GetLineItemsForRunAsync(run.Id))
                .GroupBy(li => li.PayslipId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            foreach (var payslip in payslips)
            {
                if (!totals.TryGetValue(payslip.EmployeeProfileId, out var acc))
                {
                    acc = new Accumulator { Snapshot = payslip };
                    totals[payslip.EmployeeProfileId] = acc;
                }

                Accumulate(acc, payslip, lineItems.GetValueOrDefault(payslip.Id) ?? [], run.PeriodMonth,
                    new LhdnMonthReceipts(run.PcbReceiptNo, run.PcbReceiptDate, run.Cp38ReceiptNo, run.Cp38ReceiptDate));
            }
        }

        return payload with
        {
            Employees = [.. totals
                .Select(kv => ToRow(kv.Key, kv.Value, profiles, users, memberships))
                // By employee code so regenerating a file produces the same
                // bytes, and so the CP8D rows line up with the EA pages.
                // Culture-aware, matching the previous system's localeCompare.
                .OrderBy(r => r.EmployeeCode, StringComparer.InvariantCulture)
                .ThenBy(r => r.EmployeeName, StringComparer.Ordinal)],
        };
    }

    private sealed class Accumulator
    {
        // The year's LATEST payslip: the name when the employee's profile has
        // since been deleted, and the staff number.
        public Payslip Snapshot { get; set; } = null!;
        public int SnapshotMonth { get; set; }

        // The latest job title and staff number a payslip recorded. Kept apart
        // from Snapshot because an imported month records no job title.
        public (int Month, string Value)? JobTitle { get; set; }
        public (int Month, string Value)? EmployeeCode { get; set; }

        public decimal Pcb { get; set; }
        public decimal Mtd { get; set; }
        public decimal Cp38 { get; set; }
        public decimal Zakat { get; set; }
        public decimal Epf { get; set; }
        public decimal Socso { get; set; }
        public decimal Eis { get; set; }

        public SortedDictionary<int, (decimal Pcb, decimal Cp38, decimal Zakat, LhdnMonthReceipts? Receipt)> Months { get; } = new();

        // Form EA, line by line (FormEaLines).
        public FormEaFigures Ea { get; } = new();
    }

    // Months whose runs are ALL submitted (a month with no run isn't listed).
    private static IEnumerable<(int Year, int Month)> FullySubmittedMonths(IEnumerable<PayrollRun> runs) =>
        runs.GroupBy(r => (r.PeriodYear, r.PeriodMonth))
            .Where(g => g.All(r => r.Status == PayrollRunStatus.SUBMITTED))
            .Select(g => g.Key);

    private static void Accumulate(
        Accumulator acc, Payslip payslip, IReadOnlyList<PayslipLineItem> lineItems, int month,
        LhdnMonthReceipts? receipt = null)
    {
        // Runs arrive in no order this relies on, so the month decides.
        if (month >= acc.SnapshotMonth) (acc.Snapshot, acc.SnapshotMonth) = (payslip, month);
        acc.JobTitle = Latest(acc.JobTitle, month, payslip.SnapshotPosition);
        acc.EmployeeCode = Latest(acc.EmployeeCode, month, payslip.SnapshotEmployeeNumber);

        var m = acc.Months.GetValueOrDefault(month);
        acc.Months[month] = (m.Pcb + payslip.Pcb + payslip.VoluntaryPcb, m.Cp38 + payslip.Cp38, m.Zakat + payslip.Zakat,
            receipt ?? m.Receipt);

        acc.Pcb += payslip.Pcb;
        acc.Mtd += payslip.Pcb + payslip.VoluntaryPcb;
        acc.Cp38 += payslip.Cp38;
        acc.Zakat += payslip.Zakat;
        acc.Epf += payslip.EpfEmployee;
        // SKBBK is a PERKESO contribution collected with SOCSO, so it belongs
        // in the same reported figure.
        acc.Socso += payslip.SocsoEmployee + payslip.SkbbkEmployee;
        acc.Eis += payslip.EisEmployee;

        // The year's income, by Form EA line. Salary, bonus and BIK for every
        // other form are read off these (ToRow) rather than off GrossPay, which
        // carries reimbursed claims and exempt allowances that are not income.
        acc.Ea.Add(FormEaLines.For(payslip, lineItems));
    }

    private static (int Month, string Value)? Latest((int Month, string Value)? held, int month, string? value) =>
        string.IsNullOrWhiteSpace(value) || held?.Month > month ? held : (month, value.Trim());

    private static AnnualEmployeeRow ToRow(
        string employeeProfileId,
        Accumulator acc,
        IReadOnlyDictionary<string, EmployeeProfile> profiles,
        IReadOnlyDictionary<string, Auth.Entities.User> users,
        IReadOnlyDictionary<string, OrganizationMembership> membershipsByUser)
    {
        profiles.TryGetValue(employeeProfileId, out var profile);

        var name = profile is not null && users.TryGetValue(profile.UserId, out var user)
            ? PersonName.Display(user.Name, user.Email)
            // The profile was archived or deleted since the run. Falling back
            // to the snapshot keeps them on the filing rather than dropping
            // someone the employer genuinely paid that year.
            : acc.Snapshot.SnapshotName;

        // Only a year made entirely of imported months has no title of its own.
        var membership = profile is null ? null : membershipsByUser.GetValueOrDefault(profile.UserId);

        var children = ParseChildren(profile?.ChildReliefJson);
        var ea = acc.Ea.Rounded();

        return new AnnualEmployeeRow
        {
            EmployeeProfileId = employeeProfileId,
            EmployeeName = name,
            EmployeeCode = acc.EmployeeCode?.Value ?? membership?.EmployeeNumber ?? string.Empty,
            JobTitle = acc.JobTitle?.Value ?? membership?.JobTitle,

            IdNumber = profile?.IdNumber,
            IdType = profile?.IdType,
            EpfNumber = profile?.EpfNumber,
            SocsoNumber = profile?.SocsoNumber,
            IncomeTaxNumber = profile?.IncomeTaxNumber,
            Gender = profile?.Gender,
            MaritalStatus = profile?.MaritalStatus,
            SpouseWorking = profile?.SpouseWorking,
            PcbBorneByEmployer = profile?.PcbBorneByEmployer ?? false,

            QualifyingChildren = children.Count(c => c.PcbDeduction != ChildPcbDeductionLevel.NONE),
            AnnualChildRelief = children.Sum(PcbReliefs.ForChild),

            // From the EA lines, so CP8D, CP21, CP22A and TP3 report the same
            // income as Form EA — no claims, no exempt allowances.
            GrossSalary = ea.SalaryAndAllowances,
            BonusAndCommission = ea.FeesCommissionBonus,
            TotalBik = ea.BenefitsInKindTotal,
            TotalPcb = Money.Round2(acc.Pcb),
            TotalCp38 = Money.Round2(acc.Cp38),
            TotalZakat = Money.Round2(acc.Zakat),
            TotalEpfEmployee = Money.Round2(acc.Epf),
            TotalSocsoEmployee = Money.Round2(acc.Socso),
            TotalEisEmployee = Money.Round2(acc.Eis),
            Months = [.. acc.Months.Select(kv => new AnnualMonth(
                kv.Key, Money.Round2(kv.Value.Pcb), Money.Round2(kv.Value.Cp38), Money.Round2(kv.Value.Zakat),
                kv.Value.Receipt))],
            Ea = ea,
            JoinDate = profile?.JoinDate,
            LeaveDate = profile?.LeaveDate,
            TotalMtdRemitted = Money.Round2(acc.Mtd),
            DateOfBirth = profile?.DateOfBirth,
            Cp8dStatusOverride = PayrollAnnualReports.Cp8dStatus(profile?.EmploymentStatus),
            Cp8dRetirementDateOverride = profile?.ContractEndDate,
        };
    }

    // Same lenient read as payroll, so EA / CP8D count the children PCB
    // relieved — including v1's legacy values (see ChildReliefJson).
    private static IReadOnlyList<ChildRelief> ParseChildren(string? json) =>
        ChildReliefJson.Parse(json);

    // The JSON on EmployeeProfile was written by the reference app, so reads
    // are case-insensitive and enums arrive as names.
    private static readonly JsonSerializerOptions ProfileJson = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    // ─── Form E Part A ──────────────────────────────────────────────────

    // Headcounts are about EMPLOYMENT, not about payslips: someone who joined
    // in December and was first paid in January still counts at year end.
    private async Task<FormECp8dPdf.PartA> PartAAsync(int year)
    {
        // "Subject to MTD" is whoever actually had tax withheld in the year —
        // the figure LHDN reconciles against the CP8D rows.
        var payload = await LoadAsync(year);

        return PartAFor(year, await _directory.GetProfilesForCurrentOrgAsync(),
            payload.Employees.Count(e => e.TotalMtdRemitted > 0m));
    }

    public static FormECp8dPdf.PartA PartAFor(
        int year, IReadOnlyCollection<EmployeeProfile> profiles, int subjectToMtd)
    {
        var yearEnd = new DateTime(year, 12, 31);
        var yearStart = new DateTime(year, 1, 1);

        // Someone archived without a leaving date is gone all the same, from
        // the day they were archived.
        static DateTime? Left(EmployeeProfile p) =>
            (p.LeaveDate ?? (p.IsArchived ? p.ArchivedAt : null))?.Date;

        var employedAtYearEnd = profiles.Count(p =>
            (p.JoinDate is null || p.JoinDate <= yearEnd) && !(Left(p) < yearEnd));

        var newThisYear = profiles.Count(p => p.JoinDate >= yearStart && p.JoinDate <= yearEnd);
        var ceasedThisYear = profiles.Count(p => Left(p) >= yearStart && Left(p) <= yearEnd);

        return new FormECp8dPdf.PartA(employedAtYearEnd, subjectToMtd, newThisYear, ceasedThisYear);
    }

    public StatutoryFileResult ConvertCp8d(Cp8dConvertRequestDto request)
    {
        var employerNo = PayrollAnnualReports.EmployerNumber(request.EmployerNo);
        if (string.IsNullOrEmpty(employerNo))
            return StatutoryFileResult.Refused("The employer's LHDN E-number must contain digits.");

        // The gross is field 10, which includes the three amounts declared
        // beside it — so it can never be the smaller figure.
        var tooSmall = request.Employees.FindIndex(r =>
            r.AnnualGross < r.BenefitsInKind + r.LivingAccommodation + r.Esos);
        if (tooSmall >= 0)
        {
            return StatutoryFileResult.Refused(
                $"Row {tooSmall + 1}: the gross must include the benefits in kind, living accommodation and "
                + "share scheme amounts entered beside it.");
        }

        // Built by hand rather than loaded: there is no year of runs behind
        // these rows, which is the entire reason the converter exists.
        var payload = new PayrollAnnualPayload
        {
            Year = request.Year,
            OrganizationName = request.EmployerName.Trim(),
            EmployerNo = employerNo,
            Employees = request.Employees.Select((row, index) => new AnnualEmployeeRow
            {
                // No profile behind a typed row, so the id only has to be
                // unique within this request — nothing reads it back.
                EmployeeProfileId = $"cp8d-manual-{index + 1}",
                EmployeeName = row.Name.Trim(),
                IncomeTaxNumber = row.TaxRef,
                IdNumber = row.NewIc,
                // A number with letters in it is a passport (or police / army
                // number), which CP8D files as written rather than as digits.
                IdType = row.NewIc.Any(char.IsLetter) ? IdType.PASSPORT : IdType.NRIC,
                Cp8dCategoryOverride = row.Category,
                Cp8dStatusOverride = row.Status,
                Cp8dRetirementDateOverride = row.RetirementDate,
                PcbBorneByEmployer = row.TaxBorneByEmployer,
                QualifyingChildren = row.Children,
                AnnualChildRelief = row.ChildRelief,
                // The typed gross is field 10 as it stands: the whole taxable
                // remuneration, fields 11–13 included. The rest of it goes in
                // B1a, so the figures' Total is what was typed.
                GrossSalary = row.AnnualGross,
                Ea = new FormEaFigures
                {
                    B1a = row.AnnualGross - row.BenefitsInKind - row.LivingAccommodation - row.Esos,
                    B3 = row.BenefitsInKind,
                    B4 = row.LivingAccommodation,
                    B1e = row.Esos,
                    F = row.TaxExempt,
                    D5aTp1Relief = row.Tp1Relief,
                    D5bZakatSelfPaid = row.Tp1Zakat,
                    D3ZakatViaSalary = row.Zakat,
                },
                TotalEpfEmployee = row.Epf,
                TotalPcb = row.Pcb,
                TotalMtdRemitted = row.Pcb,
                TotalCp38 = row.Cp38,
                TotalSocsoEmployee = row.Perkeso,
            }).ToList(),
        };

        var employer = Cp8dTxt.RenderEmployer(payload);
        if (!employer.Ok) return employer;

        var employees = Cp8dTxt.RenderEmployees(payload);
        if (!employees.Ok) return employees;

        // Both files in one download: LHDN takes them as a pair, and handing
        // over one at a time is how you end up uploading last year's P beside
        // this year's M.
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(archive, employer.FileName!, employer.Content!);
            Add(archive, employees.FileName!, employees.Content!);
        }

        return new StatutoryFileResult(
            true, $"CP8D_{PayrollAnnualReports.Cp8dEmployerNumber(employerNo)}_{request.Year}.zip", buffer.ToArray(), "application/zip", null);

        static void Add(ZipArchive archive, string name, byte[] content)
        {
            using var stream = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
            stream.Write(content);
        }
    }

}
