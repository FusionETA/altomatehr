using AltomateHR.Api.Modules.Organizations;
using System.Text;
using AltomateHR.Api.Common.Tabular;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.Payroll;

// Reading a year of history out of a spreadsheet.
//
// The one thing worth stating up front: an imported month's figures are
// taken EXACTLY as typed. They were paid — what this engine would have
// calculated is beside the point.
public class YtdImportParserTests
{
    private const string Header =
        "Employee Name,Personal ID,Basic Salary,PCB,CP38,Zakat,Employee EPF,Employer EPF,"
        + "Employee SOCSO,Employer SOCSO,Employee EIS,Employer EIS,HRDF,Bonus,Commission,"
        + "Overtime,Other Allowance";

    private static byte[] Csv(params string[] lines) =>
        Encoding.UTF8.GetBytes(string.Join("\n", lines));

    private static YtdImportParser.Result Parse(params string[] lines) =>
        YtdImportParser.Parse(Csv([Header, .. lines]), TabularFormat.Csv);

    private static string Month(
        string name, string basic = "5000", string pcb = "110", string epf = "550",
        string bonus = "0") =>
        $"{name},,{basic},{pcb},0,0,{epf},650,24.75,86.65,9.90,9.90,0,{bonus},0,0,0";

    private const string NameRow = "Aisyah Binti Rahman,,,,,,,,,,,,,,,,";

    // ─── The whole adjustment catalogue ─────────────────────────────────

    // Parses one extra column appended to the standard sheet.
    private static YtdImportParser.YtdMonthAmounts WithColumn(string header, string value) =>
        YtdImportParser.Parse(
            Csv($"{Header},{header}", $"{NameRow},", $"{Month("January")},{value}"),
            TabularFormat.Csv).Employees[0].Months[0];

    private static YtdImportParser.YtdMonthAmounts Baseline() =>
        Parse(NameRow, Month("January")).Employees[0].Months[0];

    // The importer knew eleven column headers, all of them earnings. Every
    // other category — the entire deduction set, every benefit in kind — was
    // reported as unrecognised and dropped on the floor.
    [Theory]
    [InlineData("Living Accommodation")]
    [InlineData("Unpaid Leave deduction")]
    [InlineData("Advance Deduction")]
    [InlineData("Loan Repayment")]
    [InlineData("Non-Annual Bonus")]
    [InlineData("Childcare Allowance")]
    [InlineData("Gratuity")]
    // As these two were labelled before TP1's C3 and C4 were split.
    [InlineData("TP1 · Education Fees (Self)")]
    [InlineData("TP1 · Serious Disease / Fertility / Medical")]
    public void AnyCategoryIsAcceptedUnderItsOwnLabel(string label)
    {
        var result = YtdImportParser.Parse(
            Csv($"{Header},{label}", $"{NameRow},", $"{Month("January")},100"),
            TabularFormat.Csv);

        Assert.Empty(result.UnrecognisedColumns);
        Assert.Contains(result.Employees[0].Months[0].CategoryAmounts, kv => kv.Value == 100m);
    }

    // The HRDF levy goes by several names — PayrollPanda exports "Employer
    // HRDF Levy". Each reaches the payslip's HRDF, not "unrecognised".
    [Theory]
    [InlineData("HRDF")]
    [InlineData("Employer HRDF Levy")]
    [InlineData("HRDF Levy")]
    [InlineData("Employer HRDF")]
    [InlineData("HRD Corp Levy")]
    public void TheHrdfLevyIsReadUnderItsUsualNames(string header)
    {
        var result = YtdImportParser.Parse(
            Csv(Header.Replace(",HRDF,", $",{header},"),
                NameRow,
                "January,,5000,110,0,0,550,650,24.75,86.65,9.90,9.90,42.50,0,0,0,0"),
            TabularFormat.Csv);

        Assert.Empty(result.UnrecognisedColumns);
        Assert.Equal(42.50m, result.Employees[0].Months[0].Hrdf);
    }

    // A mistyped header must still be reported — accepting more labels is not
    // the same as accepting anything.
    [Fact]
    public void AMistypedHeaderIsStillReported()
    {
        var result = YtdImportParser.Parse(
            Csv($"{Header},Livng Accommodation", $"{NameRow},", $"{Month("January")},100"),
            TabularFormat.Csv);

        Assert.Contains("Livng Accommodation", result.UnrecognisedColumns);
    }

    // A formula cell can carry more than two decimals. Each figure is rounded
    // to the sen once, here — stored separately at two decimals, an unrounded
    // 589.875 would leave cost a sen away from its parts.
    [Fact]
    public void AmountsAreRoundedToTheSen()
    {
        var month = Parse(NameRow, Month("January", basic: "4537.505", epf: "589.875")).Employees[0].Months[0];

        Assert.Equal(4537.51m, month.Gross);
        Assert.Equal(589.88m, month.EpfEmployee);
    }

    // ─── The four buckets ───────────────────────────────────────────────

    // A cash allowance is earnings: it makes gross, and net follows.
    [Fact]
    public void ACashAllowanceAddsToGrossAndNet()
    {
        var baseline = Baseline();
        var month = WithColumn("Childcare Allowance", "100");

        Assert.Equal(baseline.Gross + 100m, month.Gross);
        Assert.Equal(baseline.Net + 100m, month.Net);
        Assert.Equal(100m, month.Allowances);
    }

    // A benefit in kind is taxable income but not money. It never reaches
    // gross or net — only the BIK total, and PCB.
    [Fact]
    public void ABenefitInKindStaysOutOfGrossAndNet()
    {
        var baseline = Baseline();
        var month = WithColumn("Living Accommodation", "800");

        Assert.Equal(baseline.Gross, month.Gross);
        Assert.Equal(baseline.Net, month.Net);
        Assert.Equal(800m, month.BenefitsInKind);
        Assert.Equal(0m, month.Allowances);
    }

    // THE bug this rewrite is about. Gross used to add every category that was
    // not a benefit in kind — so a deduction column PAID the employee the money
    // that had been withheld from them, twice over once net followed gross.
    [Fact]
    public void AnUnpaidLeaveDeductionComesOffGrossRatherThanBeingAddedToIt()
    {
        var baseline = Baseline();
        var month = WithColumn("Unpaid Leave deduction", "250");

        Assert.Equal(baseline.Gross - 250m, month.Gross);
        Assert.Equal(baseline.Net - 250m, month.Net);
        Assert.Equal(250m, month.GrossReducingDeductions);
        // Absent from the deductions total on purpose: it already came off
        // gross, and counting it twice docks one absence twice.
        Assert.Equal(0m, month.NetOnlyDeductions);
    }

    // Withheld from the payout, but the earnings were still made.
    [Fact]
    public void AMiscellaneousDeductionComesOffNetOnly()
    {
        var baseline = Baseline();
        var month = WithColumn("Miscellaneous / Other Deduction", "300");

        Assert.Equal(baseline.Gross, month.Gross);
        Assert.Equal(baseline.Net - 300m, month.Net);
        Assert.Equal(300m, month.NetOnlyDeductions);
    }

    // An advance repaid through payroll comes off GROSS, as in v1 — the same
    // as a salary adjustment — so it is not in the net-only total.
    [Fact]
    public void AnAdvanceComesOffGross()
    {
        var baseline = Baseline();
        var month = WithColumn("Advance Deduction", "300");

        Assert.Equal(baseline.Gross - 300m, month.Gross);
        Assert.Equal(baseline.Net - 300m, month.Net);
        Assert.Equal(300m, month.GrossReducingDeductions);
        Assert.Equal(0m, month.NetOnlyDeductions);
    }

    // Cash-neutral rows lower PCB but take nothing from the payslip — the
    // employee already paid the third party directly.
    [Fact]
    public void ACashNeutralReliefTakesNothingFromThePayslip()
    {
        var baseline = Baseline();
        var month = WithColumn("TP1 · Life Insurance", "200");

        Assert.Equal(baseline.Gross, month.Gross);
        Assert.Equal(baseline.Net, month.Net);
        Assert.Equal(0m, month.NetOnlyDeductions);
    }

    // A code nothing recognises is written as a cash allowance by the import
    // service, so the arithmetic here has to agree with it.
    [Fact]
    public void AnUnknownCategoryIsCountedAsACashAllowance()
    {
        var month = new YtdImportParser.YtdMonthAmounts
        {
            Month = 1,
            BasicSalary = 5000m,
            CategoryAmounts = new Dictionary<string, decimal> { ["NOT_A_REAL_CODE"] = 120m },
        };

        Assert.Equal(5120m, month.Gross);
        Assert.Equal(120m, month.Allowances);
    }

    // ─── SKBBK (Skim LINDUNG 24 Jam) ────────────────────────────────────

    // The scheme started 1 Jun 2026. A history load covering only earlier
    // months has no such column, and it must import exactly as before.
    [Fact]
    public void SkbbkIsZeroWhenTheSheetHasNoColumnForIt()
    {
        var result = Parse(NameRow, Month("January"));

        var month = Assert.Single(Assert.Single(result.Employees).Months);
        Assert.Equal(0m, month.SkbbkEmployee);
    }

    [Theory]
    [InlineData("Employee SKBBK")]
    [InlineData("SKBBK")]
    [InlineData("SKBBK Employee")]
    [InlineData("employee  skbbk")]
    public void SkbbkIsReadUnderAnyOfItsSpellings(string header)
    {
        var result = YtdImportParser.Parse(
            Csv($"{Header},{header}", $"{NameRow},", $"{Month("June")},7.50"),
            TabularFormat.Csv);

        Assert.Empty(result.Errors);
        var month = Assert.Single(Assert.Single(result.Employees).Months);
        Assert.Equal(7.50m, month.SkbbkEmployee);
    }

    // THE point of the change. SKBBK was absent from the net formula, so an
    // imported June 2026 payslip overstated take-home by the whole
    // contribution — and the only way to land the figure was folding it into a
    // generic deduction, which files a statutory contribution as something
    // else and keeps it out of the RM 350 PERKESO relief.
    [Fact]
    public void SkbbkComesOffNetPay()
    {
        var withOut = Parse(NameRow, Month("June")).Employees[0].Months[0];
        var with = YtdImportParser.Parse(
            Csv($"{Header},Employee SKBBK", $"{NameRow},", $"{Month("June")},7.50"),
            TabularFormat.Csv).Employees[0].Months[0];

        Assert.Equal(withOut.Gross, with.Gross);          // never touches gross
        Assert.Equal(withOut.Net - 7.50m, with.Net);
    }

    // It is a statutory contribution, not an adjustment: it has to reach the
    // payslip's own field, which is what the PERKESO relief and the run total
    // are read from.
    [Fact]
    public void SkbbkIsNotTreatedAsAnAdjustmentCategory()
    {
        var result = YtdImportParser.Parse(
            Csv($"{Header},Employee SKBBK", $"{NameRow},", $"{Month("June")},7.50"),
            TabularFormat.Csv);

        var month = Assert.Single(Assert.Single(result.Employees).Months);
        // Not routed through a category — the fixture's own bonus/commission
        // columns are here at zero, but nothing carries the contribution.
        Assert.DoesNotContain(month.CategoryAmounts, kv => kv.Value != 0m);
        // And not reported as a column nobody knew: that warning is how a
        // mistyped header surfaces, so a recognised one must not trip it.
        Assert.Empty(result.UnrecognisedColumns);
    }

    [Fact]
    public void TheTemplateOffersTheSkbbkColumn()
    {
        Assert.Contains("Employee SKBBK", YtdImportParser.TemplateHeaders());
    }

    // ─── The shape ──────────────────────────────────────────────────────

    [Fact]
    public void AnEmployeeBlockIsANameFollowedByMonths()
    {
        var result = Parse(
            "Aisyah Binti Rahman,900101-14-5567,,,,,,,,,,,,,,,",
            Month("January"),
            Month("February"));

        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var employee = Assert.Single(result.Employees);
        Assert.Equal("Aisyah Binti Rahman", employee.EmployeeName);
        Assert.Equal("900101-14-5567", employee.PersonalId);
        Assert.Equal([1, 2], employee.Months.Select(m => m.Month));
    }

    [Fact]
    public void SeveralEmployeesEachGetTheirOwnBlock()
    {
        var result = Parse(
            NameRow,
            Month("January"),
            "Tan Wei Ming,,,,,,,,,,,,,,,,",
            Month("January"),
            Month("February"));

        Assert.Equal(2, result.Employees.Count);
        Assert.Single(result.Employees[0].Months);
        Assert.Equal(2, result.Employees[1].Months.Count);
    }

    // A month before the employee joined is absent, not a zero payslip
    // nobody was given.
    [Fact]
    public void AnEmptyMonthIsSkipped()
    {
        var result = Parse(
            NameRow,
            "January,,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0",
            Month("February"));

        Assert.Equal([2], Assert.Single(result.Employees).Months.Select(m => m.Month));
    }

    [Theory]
    [InlineData("January", 1)]
    [InlineData("Jan", 1)]
    [InlineData("december", 12)]
    [InlineData("Dec", 12)]
    [InlineData("7", 7)]
    public void MonthsAreReadInSeveralSpellings(string label, int expected)
    {
        var result = Parse(NameRow, Month(label));

        Assert.Equal(expected, Assert.Single(Assert.Single(result.Employees).Months).Month);
    }

    // ─── The figures ────────────────────────────────────────────────────

    [Fact]
    public void TheAmountsAreTakenAsTyped()
    {
        var month = Assert.Single(Assert.Single(
            Parse(NameRow, Month("January")).Employees).Months);

        Assert.Equal(5000m, month.BasicSalary);
        Assert.Equal(110m, month.Pcb);
        Assert.Equal(550m, month.EpfEmployee);
        Assert.Equal(650m, month.EpfEmployer);
        Assert.Equal(24.75m, month.SocsoEmployee);
    }

    // Both derived, so an imported month reconciles the way a computed one
    // does.
    [Fact]
    public void GrossAndNetAreDerivedFromTheColumns()
    {
        var month = Assert.Single(Assert.Single(
            Parse(NameRow, Month("January", bonus: "2000")).Employees).Months);

        Assert.Equal(7000m, month.Gross);
        Assert.Equal(7000m - (550m + 24.75m + 9.90m + 110m), month.Net);
    }

    // An optional column routes through its category, so an imported bonus
    // feeds next month's additional-remuneration base like a computed one.
    [Fact]
    public void AnOptionalColumnBecomesItsCategory()
    {
        var month = Assert.Single(Assert.Single(
            Parse(NameRow, Month("January", bonus: "2000")).Employees).Months);

        Assert.Equal(2000m, month.CategoryAmounts[PayrollAdjustmentCategories.WagesBonusAnnual]);
    }

    // The sheet came from another system: "RM 5,000.00" is a number an admin
    // typed in good faith.
    // Quoted, because an unquoted comma is a cell break — the thousands
    // separator only survives if the sheet quotes the field, which every
    // spreadsheet exporter does.
    [Theory]
    [InlineData("\"RM 5,000.00\"", 5000)]
    [InlineData("\"5,000\"", 5000)]
    [InlineData(" 5000 ", 5000)]
    [InlineData("5000.50", 5000.50)]
    public void AmountsAreReadTolerantly(string raw, decimal expected)
    {
        var result = Parse(
            NameRow,
            $"January,,{raw},110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0");

        Assert.Equal(expected, Assert.Single(Assert.Single(result.Employees).Months).BasicSalary);
    }

    // ─── Refusals and warnings ──────────────────────────────────────────

    [Fact]
    public void AMissingMandatoryColumnIsRefused()
    {
        var result = YtdImportParser.Parse(
            Csv("Employee Name,Personal ID,Basic Salary", "Aisyah,,5000"), TabularFormat.Csv);

        Assert.False(result.Ok);
        Assert.Contains("required columns are missing", result.Errors[0]);
        Assert.Contains("pcb", result.Errors[0]);
    }

    [Fact]
    public void AMissingHeaderRowIsRefused()
    {
        var result = YtdImportParser.Parse(Csv("some,other,sheet", "1,2,3"), TabularFormat.Csv);

        Assert.False(result.Ok);
        Assert.Contains("No header row", result.Errors[0]);
    }

    // A mistyped column silently dropping a year of bonuses is exactly the
    // failure this import must not have.
    [Fact]
    public void AnUnrecognisedColumnIsReported()
    {
        var result = YtdImportParser.Parse(
            Csv(Header + ",Bonis", NameRow + ",", Month("January") + ",500"),
            TabularFormat.Csv);

        Assert.True(result.Ok, string.Join("; ", result.Errors));
        Assert.Contains("Bonis", result.UnrecognisedColumns);
    }

    [Fact]
    public void ANonNumericAmountIsReportedWithItsRow()
    {
        var result = Parse(
            NameRow,
            "January,,not-a-number,110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0");

        Assert.False(result.Ok);
        Assert.Contains("not-a-number", result.Errors[0]);
    }

    [Fact]
    public void AMonthRowBeforeAnyNameIsReported()
    {
        var result = Parse(Month("January"));

        Assert.False(result.Ok);
        Assert.Contains("before any employee name", result.Errors[0]);
    }

    // Column ORDER does not matter — the header text is the contract.
    [Fact]
    public void ColumnsMayBeInAnyOrder()
    {
        var result = YtdImportParser.Parse(
            Csv("PCB,Employee Name,Basic Salary,Personal ID,Employee EPF,Employer EPF,"
                + "Employee SOCSO,Employer SOCSO,Employee EIS,Employer EIS",
                ",Aisyah,,,,,,,,",
                "110,January,5000,,550,650,24.75,86.65,9.90,9.90"),
            TabularFormat.Csv);

        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var month = Assert.Single(Assert.Single(result.Employees).Months);
        Assert.Equal(5000m, month.BasicSalary);
        Assert.Equal(110m, month.Pcb);
    }

    [Theory]
    [InlineData("EMPLOYEE EPF")]
    [InlineData("employee  epf")]
    public void HeadersMatchCaseAndSpacingInsensitively(string variant)
    {
        var result = YtdImportParser.Parse(
            Csv(Header.Replace("Employee EPF", variant), NameRow, Month("January")),
            TabularFormat.Csv);

        Assert.True(result.Ok, string.Join("; ", result.Errors));
        Assert.Equal(550m, Assert.Single(Assert.Single(result.Employees).Months).EpfEmployee);
    }
}

// The import itself: matching names to people, and writing the months as
// SUBMITTED runs that later PCB reads from.
public class YtdImportServiceTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly StubCurrentUser _currentUser = new();
    private readonly FakeAuditService _audit = new();
    private readonly YtdImportService _service;

    public YtdImportServiceTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"ytd-import-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, _currentUser);

        _service = new YtdImportService(
            new PayrollRunRepository(_db),
            new PayslipRepository(_db),
            TestDirectory.Over(
                new OrganizationMembershipRepository(_db),
                new UserRepository(_db),
                new EmployeeProfileRepository(_db)),
            _currentUser,
            _audit,
            new OrganizationRepository(_db));

        _db.Users.Add(new User { Id = "usr-1", Email = "aisyah@x.com", Name = "Aisyah Binti Rahman" });
        _db.EmployeeProfiles.Add(new EmployeeProfile
        {
            Id = "emp-1", OrganizationId = "org-1", UserId = "usr-1",
            IdNumber = "900101-14-5567",
        });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private const string Header =
        "Employee Name,Personal ID,Basic Salary,PCB,CP38,Zakat,Employee EPF,Employer EPF,"
        + "Employee SOCSO,Employer SOCSO,Employee EIS,Employer EIS,HRDF,Bonus,Commission,"
        + "Overtime,Other Allowance";

    private static byte[] Sheet(string name, string? personalId, params int[] months)
    {
        var lines = new List<string> { Header, $"{name},{personalId},,,,,,,,,,,,,,," };

        foreach (var m in months)
        {
            lines.Add($"{m},,5000,110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0");
        }

        return Encoding.UTF8.GetBytes(string.Join("\n", lines));
    }

    // ─── Importing ──────────────────────────────────────────────────────

    [Fact]
    public async Task ImportedMonthsBecomeSubmittedRuns()
    {
        var result = await _service.ImportAsync(
            2026, Sheet("Aisyah Binti Rahman", null, 1, 2, 3), TabularFormat.Csv);

        Assert.True(result.Ok, string.Join("; ", result.Errors));
        Assert.Equal(3, result.MonthsImported);
        Assert.Equal(3, result.PayslipsImported);

        var runs = await _db.PayrollRuns.ToListAsync();
        Assert.Equal(3, runs.Count);
        Assert.All(runs, r =>
        {
            // SUBMITTED is the only status year-to-date reads; IMPORTED marks
            // these as typed rather than computed.
            Assert.Equal(PayrollRunStatus.SUBMITTED, r.Status);
            Assert.Equal(PayrollRunSource.IMPORTED, r.Source);
        });
    }

    // The whole reason the import exists: a mid-year migration has to leave
    // PCB a year-to-date to annualise against.
    [Fact]
    public async Task ImportedMonthsCountTowardsYearToDate()
    {
        await _service.ImportAsync(
            2026, Sheet("Aisyah Binti Rahman", null, 1, 2), TabularFormat.Csv);

        var ytd = await new PayslipRepository(_db).GetYtdByEmployeeAsync(2026, excludeRunId: null);

        Assert.True(ytd.ContainsKey("emp-1"));
        Assert.Equal(220m, ytd["emp-1"].Pcb);
    }

    [Fact]
    public async Task TheFiguresAreStoredAsTyped()
    {
        await _service.ImportAsync(2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);

        var payslip = await _db.Payslips.SingleAsync();

        Assert.Equal(5000m, payslip.GrossPay);
        Assert.Equal(110m, payslip.Pcb);
        Assert.Equal(550m, payslip.EpfEmployee);
        // No worksheet: the PCB was decided elsewhere, and inventing one
        // would claim a derivation this engine never performed.
        Assert.Null(payslip.PcbCalculationJson);
    }

    [Fact]
    public async Task TheRunTotalsAreRolledUp()
    {
        await _service.ImportAsync(2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);

        var run = await _db.PayrollRuns.SingleAsync();

        Assert.Equal(1, run.EmployeeCount);
        Assert.Equal(5000m, run.TotalGross);
        Assert.Equal(110m, run.TotalPcb);
    }

    // ─── Tax-exempt allowances ──────────────────────────────────────────

    // A travel allowance for official duty is PCB-exempt to RM 6,000 a YEAR
    // (LHDN PR 5/2019 §7.2.1), so the ceiling has to be consumed across the
    // imported months rather than reset every one of them.
    private static byte[] TravelSheet(int monthly, params int[] months)
    {
        var lines = new List<string>
        {
            Header + ",Travel/Petrol/Toll (Official Duty)",
            "Aisyah Binti Rahman,,,,,,,,,,,,,,,,,",
        };

        foreach (var m in months)
        {
            lines.Add($"{m},,5000,110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0,{monthly}");
        }

        return Encoding.UTF8.GetBytes(string.Join("\n", lines));
    }

    [Fact]
    public async Task AnExemptAllowanceIsCarriedAgainstTheAnnualCeilingNotAMonthlyOne()
    {
        // 2,500/month against a 6,000 ceiling: two months clear, the third
        // straddles it, the fourth is wholly taxable.
        var result = await _service.ImportAsync(
            2026, TravelSheet(2500, 1, 2, 3, 4), TabularFormat.Csv);
        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var byMonth = await _db.PayslipLineItems
            .Where(li => li.Category == PayrollAdjustmentCategories.AllowanceTravelOfficial)
            .Join(_db.Payslips, li => li.PayslipId, p => p.Id, (li, p) => new { li, p.PayrollRunId })
            .Join(_db.PayrollRuns, x => x.PayrollRunId, r => r.Id, (x, r) => new { r.PeriodMonth, x.li })
            .ToListAsync();

        decimal? Taxable(int month) =>
            byMonth.Single(x => x.PeriodMonth == month).li.PcbTaxableAmount;

        // null means "all of it is taxable" — so the exempt months must say 0,
        // not nothing.
        Assert.Equal(0m, Taxable(1));
        Assert.Equal(0m, Taxable(2));
        Assert.Equal(1500m, Taxable(3));
        Assert.Null(Taxable(4));
    }

    // The bug this guards: with the ceiling inert on imported history, the
    // first COMPUTED month after a migration annualises against an inflated Y
    // and over-deducts for the rest of the year.
    [Fact]
    public async Task TheExemptPortionStaysOutOfYearToDateTaxablePay()
    {
        await _service.ImportAsync(2026, TravelSheet(500, 1, 2, 3), TabularFormat.Csv);

        var ytd = await new PayslipRepository(_db).GetYtdByEmployeeAsync(2026, excludeRunId: null);

        // 3 × 5,000 basic. The 3 × 500 travel is inside the 6,000 ceiling and
        // adds nothing.
        Assert.Equal(15_000m, ytd["emp-1"].Taxable);
    }

    // A fully taxable allowance has no ceiling to consume, so it must not be
    // given one by accident.
    [Fact]
    public async Task AnAllowanceWithNoCeilingIsTaxableInFull()
    {
        var lines = new List<string>
        {
            Header + ",Travel/Petrol Allowance (Private Use/Commuting)",
            "Aisyah Binti Rahman,,,,,,,,,,,,,,,,,",
            "1,,5000,110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0,500",
        };

        await _service.ImportAsync(
            2026, Encoding.UTF8.GetBytes(string.Join("\n", lines)), TabularFormat.Csv);

        var line = await _db.PayslipLineItems.SingleAsync(
            li => li.Category == PayrollAdjustmentCategories.AllowanceTravelPrivate);

        Assert.Null(line.PcbTaxableAmount);

        var ytd = await new PayslipRepository(_db).GetYtdByEmployeeAsync(2026, excludeRunId: null);
        Assert.Equal(5_500m, ytd["emp-1"].Taxable);
    }

    // A year that already has a computed month must not hand the ceiling back
    // to the imported ones — the two together still only get RM 6,000.
    [Fact]
    public async Task AMonthTheImportSkipsStillCountsAgainstTheCeiling()
    {
        var run = new PayrollRun
        {
            Id = "run-jan", OrganizationId = "org-1",
            PeriodYear = 2026, PeriodMonth = 1,
            Status = PayrollRunStatus.SUBMITTED, Source = PayrollRunSource.COMPUTED,
        };
        var payslip = new Payslip
        {
            Id = "ps-jan", OrganizationId = "org-1", PayrollRunId = "run-jan",
            EmployeeProfileId = "emp-1", UserId = "usr-1",
            SnapshotName = "Aisyah Binti Rahman", BasicPay = 5000m, ProratedPay = 5000m,
        };
        _db.PayrollRuns.Add(run);
        _db.Payslips.Add(payslip);
        _db.PayslipLineItems.Add(new PayslipLineItem
        {
            OrganizationId = "org-1", PayslipId = "ps-jan",
            Kind = PayslipLineKind.ALLOWANCE,
            Category = PayrollAdjustmentCategories.AllowanceTravelOfficial,
            Label = "Travel", Amount = 5500m, SubjectToPcb = true,
            PcbTaxableAmount = 0m,
        });
        await _db.SaveChangesAsync();

        // February onwards: only RM 500 of headroom is left.
        var result = await _service.ImportAsync(
            2026, TravelSheet(2000, 2, 3), TabularFormat.Csv);
        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var feb = await _db.PayslipLineItems
            .Join(_db.Payslips, li => li.PayslipId, p => p.Id, (li, p) => new { li, p.PayrollRunId })
            .Join(_db.PayrollRuns, x => x.PayrollRunId, r => r.Id, (x, r) => new { r.PeriodMonth, x.li })
            .Where(x => x.li.Category == PayrollAdjustmentCategories.AllowanceTravelOfficial)
            .ToListAsync();

        Assert.Equal(1500m, feb.Single(x => x.PeriodMonth == 2).li.PcbTaxableAmount);
        Assert.Null(feb.Single(x => x.PeriodMonth == 3).li.PcbTaxableAmount);
    }

    // ─── Matching ───────────────────────────────────────────────────────

    [Fact]
    public async Task AnEmployeeIsMatchedByIcEvenWhenTheNameDiffers()
    {
        var result = await _service.ImportAsync(
            2026, Sheet("AISYAH BT RAHMAN", "900101145567", 1), TabularFormat.Csv);

        Assert.Equal(1, result.PayslipsImported);
        Assert.Empty(result.UnmatchedNames);
    }

    [Fact]
    public async Task AnEmployeeIsMatchedByNameWhenNoIcIsGiven()
    {
        var result = await _service.ImportAsync(
            2026, Sheet("aisyah binti rahman", null, 1), TabularFormat.Csv);

        Assert.Equal(1, result.PayslipsImported);
    }

    [Fact]
    public async Task AnUnmatchedNameIsReported()
    {
        var result = await _service.ImportAsync(
            2026, Sheet("Nobody At All", null, 1), TabularFormat.Csv);

        Assert.False(result.Ok);
        Assert.Contains("matched an employee", result.Errors[0]);
    }

    // An imported month follows the same cost rule as a computed one: the
    // Net Salary Deduction column (kept by the company) is not a cost.
    [Fact]
    public async Task AnImportedNetSalaryDeduction_ComesOffCostToEmployer()
    {
        var header = Header + ",Net Salary Deduction";
        var file = Encoding.UTF8.GetBytes(string.Join("\n",
            header, "Aisyah Binti Rahman,,,,,,,,,,,,,,,,,",
            "1,,5000,110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0,175"));

        var result = await _service.ImportAsync(2026, file, TabularFormat.Csv);

        Assert.True(result.Ok, string.Join("; ", result.Errors));
        var payslip = await _db.Payslips.SingleAsync();
        Assert.Equal(5000m + 650m + 86.65m + 9.90m - 175m, payslip.TotalCostToEmployer);
    }

    // A computed month holds everything that offsets PCB in Payslip.Zakat and
    // Additional PCB in VoluntaryPcb. Imported under their own columns they
    // were line items only, so EA, TP3 and the MTD totals came out short.
    [Fact]
    public async Task ImportedZakatLevyAndAdditionalPcbColumns_ReachThePayslipsOwnTotals()
    {
        var header = Header + ",Departure Levy — Umrah / Religious Travel (TP1),Zakat — self-paid (TP1),Additional PCB";
        var file = Encoding.UTF8.GetBytes(string.Join("\n",
            header, "Aisyah Binti Rahman,,,,,,,,,,,,,,,,,,,",
            "1,,5000,110,0,500,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0,100,30,70"));

        var result = await _service.ImportAsync(2026, file, TabularFormat.Csv);
        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var payslip = await _db.Payslips.SingleAsync();
        Assert.Equal(630m, payslip.Zakat);
        Assert.Equal(110m, payslip.Pcb);
        Assert.Equal(70m, payslip.VoluntaryPcb);
        // Levy and self-paid zakat never came out of pay; the rest once each.
        Assert.Equal(5000m - 550m - 24.75m - 9.90m - 110m - 500m - 70m, payslip.NetPay);

        var ea = FormEaLines.For(payslip, await _db.PayslipLineItems.ToListAsync());
        Assert.Equal(500m, ea.D3ZakatViaSalary);
        var tp3 = AltomateHR.Api.Modules.LhdnForms.Tp3Form.From(new() { Ea = ea, TotalZakat = payslip.Zakat });
        Assert.Equal(530m, tp3.Zakat);
        Assert.Equal(100m, tp3.DepartureLevy);
    }

    // A deduction that cuts the taxable wage (an advance recovered) lowers the
    // year-to-date the next month's PCB starts from — otherwise it is taxed
    // again all year. (Imported from PayrollPanda: Arrears 3,883.87 with a
    // RM 3,500 Advance Deduction.)
    [Fact]
    public async Task AnImportedAdvanceDeduction_ComesOffYearToDateTaxablePay()
    {
        var header = Header + ",Advance Deduction";
        var file = Encoding.UTF8.GetBytes(string.Join("\n",
            header, "Aisyah Binti Rahman,,,,,,,,,,,,,,,,,",
            "1,,5000,110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0,3500"));

        var result = await _service.ImportAsync(2026, file, TabularFormat.Csv);
        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var ytd = (await new PayslipRepository(_db).GetYtdByEmployeeAsync(2026, null))["emp-1"];
        Assert.Equal(5000m - 3500m, ytd.Taxable);
    }

    // The deduction comes off only as far as that month's regular PCB base
    // went: base 2,500 with a 4,000 advance taxed 0 regular pay (the 10,000
    // bonus is additional remuneration, taxed on its own), so Y gains 10,000
    // — not 8,500.
    [Fact]
    public async Task AWageReducingDeduction_ComesOffOnlyAsFarAsTheMonthsRegularBase()
    {
        var header = Header + ",Advance Deduction";
        var file = Encoding.UTF8.GetBytes(string.Join("\n",
            header, "Aisyah Binti Rahman,,,,,,,,,,,,,,,,,",
            "1,,2500,0,0,0,0,0,0,0,0,0,0,10000,0,0,0,4000"));

        var result = await _service.ImportAsync(2026, file, TabularFormat.Csv);
        Assert.True(result.Ok, string.Join("; ", result.Errors));

        var ytd = (await new PayslipRepository(_db).GetYtdByEmployeeAsync(2026, null))["emp-1"];
        Assert.Equal(2500m + 10000m - 2500m, ytd.Taxable);
    }

    // A calculated month with a wage-reducing deduction counts what its own
    // PCB worksheet counted — e.g. a commission marked "treat as recurring"
    // (taxed in the regular base, invisible on the line item) that the
    // deduction also offset: 5,000 + 2,000 − 8,000 floors at 0.
    [Fact]
    public async Task AMonthWithAWorksheet_CountsWhatItsPcbCounted()
    {
        await _service.ImportAsync(2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);
        var payslip = await _db.Payslips.SingleAsync();
        payslip.PcbCalculationJson = "{\"normalTaxable\":0,\"additionalTaxable\":0}";
        _db.PayslipLineItems.AddRange(
            new PayslipLineItem
            {
                PayslipId = payslip.Id, OrganizationId = payslip.OrganizationId,
                Kind = PayslipLineKind.ALLOWANCE, Category = PayrollAdjustmentCategories.WagesCommission,
                Label = "Commission", Amount = 2000m, SubjectToPcb = true,
            },
            new PayslipLineItem
            {
                PayslipId = payslip.Id, OrganizationId = payslip.OrganizationId,
                Kind = PayslipLineKind.DEDUCTION, Category = PayrollAdjustmentCategories.DeductAdvance,
                Label = "Advance", Amount = 8000m, SubjectToPcb = true,
            });
        await _db.SaveChangesAsync();

        var ytd = (await new PayslipRepository(_db).GetYtdByEmployeeAsync(2026, null))["emp-1"];
        Assert.Equal(0m, ytd.Taxable);
    }

    // Months imported in the previous system and migrated carry unpaid leave
    // as an uncategorised "Unpaid leave" deduction; it still comes off Y.
    [Fact]
    public async Task AMigratedUnpaidLeaveLine_ComesOffYearToDateTaxablePay()
    {
        await _service.ImportAsync(2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);
        var payslip = await _db.Payslips.SingleAsync();
        _db.PayslipLineItems.Add(new PayslipLineItem
        {
            PayslipId = payslip.Id, OrganizationId = payslip.OrganizationId,
            Kind = PayslipLineKind.DEDUCTION, Category = null, Label = "Unpaid leave",
            Amount = 500m, SubjectToPcb = false,
        });
        await _db.SaveChangesAsync();

        var ytd = (await new PayslipRepository(_db).GetYtdByEmployeeAsync(2026, null))["emp-1"];
        Assert.Equal(5000m - 500m, ytd.Taxable);
    }

    // ─── Matching: an IC and a name that disagree ────────────────────────

    private void AddBeth()
    {
        _db.Users.Add(new User { Id = "usr-2", Email = "beth@x.com", Name = "Beth Lim" });
        _db.EmployeeProfiles.Add(new EmployeeProfile
        {
            Id = "emp-2", OrganizationId = "org-1", UserId = "usr-2", IdNumber = "880202-14-1234",
        });
        _db.SaveChanges();
    }

    private static byte[] Sheets(params (string Name, string? Ic, int[] Months)[] blocks)
    {
        var lines = new List<string> { Header };
        foreach (var (name, ic, months) in blocks)
        {
            lines.Add($"{name},{ic},,,,,,,,,,,,,,,");
            foreach (var m in months) lines.Add($"{m},,5000,110,0,0,550,650,24.75,86.65,9.90,9.90,0,0,0,0,0");
        }
        return Encoding.UTF8.GetBytes(string.Join("\n", lines));
    }

    // Aisyah's row typed with Beth's IC: importing by IC would give Aisyah's
    // year to Beth. Refused, naming the row and whose IC it is.
    [Fact]
    public async Task AnIcThatIsSomeoneElses_IsRefused()
    {
        AddBeth();
        var file = Sheets(("Aisyah Binti Rahman", "880202141234", [1]));

        var preview = await _service.PreviewAsync(2026, file, TabularFormat.Csv);
        Assert.False(preview.Ok);
        Assert.Contains("belongs to Beth Lim", Assert.Single(preview.Errors));

        var result = await _service.ImportAsync(2026, file, TabularFormat.Csv);
        Assert.False(result.Ok);
        Assert.Empty(_db.Payslips);
    }

    // Two rows landing on one person used to crash the save (two payslips in
    // one month); now it's a clear error and nothing is written.
    [Fact]
    public async Task TwoRowsForOnePerson_AreRefused()
    {
        var file = Sheets(("Aisyah Binti Rahman", "900101145567", [1]), ("AISYAH BT RAHMAN", "900101145567", [1]));

        var result = await _service.ImportAsync(2026, file, TabularFormat.Csv);

        Assert.False(result.Ok);
        Assert.Contains("each person can appear once", Assert.Single(result.Errors));
        Assert.Empty(_db.Payslips);
    }

    // An IC that's on nobody's file, with the right name: imported by name,
    // but the preview says so.
    [Fact]
    public async Task AnIcOnNobodysFile_IsMatchedByName_WithAWarning()
    {
        var file = Sheets(("Aisyah Binti Rahman", "111111111111", [1]));

        var preview = await _service.PreviewAsync(2026, file, TabularFormat.Csv);

        Assert.True(preview.Ok);
        Assert.Contains(preview.Warnings, w => w.Contains("isn't on file") && w.Contains("Aisyah"));
        Assert.Equal(1, (await _service.ImportAsync(2026, file, TabularFormat.Csv)).PayslipsImported);
    }

    // Matched by IC under another spelling: the preview shows who it landed on.
    [Fact]
    public async Task ThePreviewShowsWhoAMisspeltRowMatched()
    {
        var preview = await _service.PreviewAsync(
            2026, Sheets(("Aisya Rahman", "900101145567", [1])), TabularFormat.Csv);

        Assert.Equal("Aisya Rahman → Aisyah Binti Rahman", Assert.Single(preview.Employees).EmployeeName);
    }

    // Re-importing a month rewrites it whole: someone imported before but not
    // matched now would lose those months. The preview names them.
    [Fact]
    public async Task ThePreviewWarnsWhoseImportedHistoryAReimportRemoves()
    {
        AddBeth();
        await _service.ImportAsync(2026,
            Sheets(("Aisyah Binti Rahman", null, [1, 2]), ("Beth Lim", null, [1, 2])), TabularFormat.Csv);

        var preview = await _service.PreviewAsync(
            2026, Sheets(("Aisyah Binti Rahman", null, [1, 2]), ("Bet Lin", null, [1, 2])), TabularFormat.Csv);

        Assert.Contains(preview.Warnings, w => w.Contains("Beth Lim (January 2026, February 2026)"));
    }

    // Matched for some months isn't enough: a month the file replaces but
    // has no row for that person in still loses their payslip.
    [Fact]
    public async Task ThePreviewWarnsAboutAMonthLeftOutForSomeoneStillInTheFile()
    {
        AddBeth();
        await _service.ImportAsync(2026,
            Sheets(("Aisyah Binti Rahman", null, [1, 2]), ("Beth Lim", null, [1, 2])), TabularFormat.Csv);

        var preview = await _service.PreviewAsync(
            2026, Sheets(("Aisyah Binti Rahman", null, [1, 2]), ("Beth Lim", null, [2])), TabularFormat.Csv);

        var warning = Assert.Single(preview.Warnings, w => w.Contains("removes imported months"));
        Assert.Contains("Beth Lim (January 2026)", warning);
        Assert.DoesNotContain("Aisyah", warning);
    }

    // ─── Not overwriting real payroll ───────────────────────────────────

    // Replacing a COMPUTED run with typed figures would destroy the payslips
    // those figures were reconciled against.
    [Fact]
    public async Task AComputedMonthIsNeverOverwritten()
    {
        _db.PayrollRuns.Add(new PayrollRun
        {
            Id = "run-real", OrganizationId = "org-1",
            PeriodYear = 2026, PeriodMonth = 1,
            Status = PayrollRunStatus.SUBMITTED, Source = PayrollRunSource.COMPUTED,
        });
        await _db.SaveChangesAsync();

        var result = await _service.ImportAsync(
            2026, Sheet("Aisyah Binti Rahman", null, 1, 2), TabularFormat.Csv);

        Assert.Equal(1, result.MonthsImported);
        Assert.Contains("January 2026", result.SkippedMonths);

        var january = await _db.PayrollRuns.SingleAsync(r => r.PeriodMonth == 1);
        Assert.Equal(PayrollRunSource.COMPUTED, january.Source);
    }

    // A corrected sheet must not double the history.
    [Fact]
    public async Task ReimportingReplacesRatherThanDuplicates()
    {
        await _service.ImportAsync(2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);
        await _service.ImportAsync(2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);

        Assert.Single(await _db.PayrollRuns.ToListAsync());
        Assert.Single(await _db.Payslips.ToListAsync());
    }

    // ─── Preview writes nothing ─────────────────────────────────────────

    [Fact]
    public async Task PreviewReportsWithoutWriting()
    {
        var preview = await _service.PreviewAsync(
            2026, Sheet("Aisyah Binti Rahman", null, 1, 2), TabularFormat.Csv);

        Assert.True(preview.Ok);
        var row = Assert.Single(preview.Employees);
        Assert.Equal([1, 2], row.Months);
        Assert.Equal(10000m, row.TotalGross);

        Assert.Empty(await _db.PayrollRuns.ToListAsync());
    }

    [Fact]
    public async Task PreviewWarnsAboutMonthsItWillSkip()
    {
        _db.PayrollRuns.Add(new PayrollRun
        {
            Id = "run-real", OrganizationId = "org-1",
            PeriodYear = 2026, PeriodMonth = 1,
            Status = PayrollRunStatus.SUBMITTED, Source = PayrollRunSource.COMPUTED,
        });
        await _db.SaveChangesAsync();

        var preview = await _service.PreviewAsync(
            2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);

        Assert.Contains(preview.Warnings, w => w.Contains("January 2026"));
    }

    // Adding September to a year whose January–August were imported earlier
    // replaces nothing, so the preview must not say it will.
    [Fact]
    public async Task PreviewOnlyWarnsAboutMonthsInTheFile()
    {
        foreach (var month in new[] { 1, 2 })
        {
            _db.PayrollRuns.Add(new PayrollRun
            {
                Id = $"run-imported-{month}", OrganizationId = "org-1",
                PeriodYear = 2026, PeriodMonth = month,
                Status = PayrollRunStatus.SUBMITTED, Source = PayrollRunSource.IMPORTED,
            });
        }
        _db.PayrollRuns.Add(new PayrollRun
        {
            Id = "run-real", OrganizationId = "org-1",
            PeriodYear = 2026, PeriodMonth = 3,
            Status = PayrollRunStatus.SUBMITTED, Source = PayrollRunSource.COMPUTED,
        });
        await _db.SaveChangesAsync();

        var adding = await _service.PreviewAsync(
            2026, Sheet("Aisyah Binti Rahman", null, 4), TabularFormat.Csv);
        Assert.Empty(adding.Warnings);

        var correcting = await _service.PreviewAsync(
            2026, Sheet("Aisyah Binti Rahman", null, 2, 3), TabularFormat.Csv);
        var replaced = Assert.Single(correcting.Warnings, w => w.Contains("will be replaced"));
        Assert.Contains("February 2026", replaced);
        Assert.DoesNotContain("January 2026", replaced);
        var skipped = Assert.Single(correcting.Warnings, w => w.Contains("will be skipped"));
        Assert.Contains("March 2026", skipped);
    }

    // ─── The template round-trips ───────────────────────────────────────

    // The file the system hands out must be a file it can read back. If they
    // drift, the admin's first import fails on a sheet we generated.
    [Fact]
    public async Task TheTemplateParsesBackCleanly()
    {
        var template = await _service.BuildTemplateAsync(2026, TabularFormat.Csv);

        var parsed = YtdImportParser.Parse(template.Content, TabularFormat.Csv);

        Assert.True(parsed.Ok, string.Join("; ", parsed.Errors));
        Assert.Empty(parsed.UnrecognisedColumns);

        // The roster is pre-filled, with no figures yet.
        var employee = Assert.Single(parsed.Employees);
        Assert.Equal("Aisyah Binti Rahman", employee.EmployeeName);
        Assert.Empty(employee.Months);
    }

    [Fact]
    public async Task ImportingIsAudited()
    {
        await _service.ImportAsync(2026, Sheet("Aisyah Binti Rahman", null, 1), TabularFormat.Csv);

        Assert.True(_audit.Recorded("payroll.ytd-import"));
    }
}
