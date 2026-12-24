using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.Payroll;

// An employee's own payslips.
//
// Everything here is about the BOUNDARY: the caller sees their own payslips
// for submitted runs and nothing else. The figures themselves are covered
// where they are computed.
public class EmployeePayrollServiceTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly StubCurrentUser _currentUser = new() { UserId = "usr-1" };
    private readonly EmployeePayrollService _service;

    public EmployeePayrollServiceTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"employee-payroll-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, _currentUser);

        var profiles = new EmployeeProfileRepository(_db);
        var directory = TestDirectory.Over(
            new OrganizationMembershipRepository(_db),
            new AltomateHR.Api.Modules.Auth.UserRepository(_db),
            profiles);

        _service = new EmployeePayrollService(
            new PayslipRepository(_db),
            profiles,
            new PayrollAnnualReportService(
                new PayrollRunRepository(_db),
                new PayslipRepository(_db),
                new PayrollCompanyInfoRepository(_db),
                directory,
                new StubPayrollOrganizations(),
                _currentUser,
                new PayrollSettingsRepository(_db)),
            new StatutoryFileService(
                new PayrollRunRepository(_db),
                new PayslipRepository(_db),
                new PayrollCompanyInfoRepository(_db),
                directory,
                new StubPayrollOrganizations(),
                _currentUser,
                new PayrollSettingsService(new PayrollSettingsRepository(_db), new FakeAuditService())),
            _currentUser,
            new PayrollRunRepository(_db),
            loans: new EmployeeLoanService(
                new EmployeeLoanRepository(_db), new PayrollRunRepository(_db), directory,
                new FakeAuditService(), payslips: new PayslipRepository(_db)));

        Seed();
    }

    public void Dispose() => _db.Dispose();

    private void Seed()
    {
        _db.Users.Add(new AltomateHR.Api.Modules.Auth.Entities.User
        {
            Id = "usr-1", Email = "aisyah@x.com", Name = "Aisyah Binti Rahman",
        });
        _db.Users.Add(new AltomateHR.Api.Modules.Auth.Entities.User
        {
            Id = "usr-2", Email = "bala@x.com", Name = "Bala",
        });
        _db.EmployeeProfiles.Add(new EmployeeProfile
        {
            Id = "emp-1", OrganizationId = "org-1", UserId = "usr-1",
        });
        _db.EmployeeProfiles.Add(new EmployeeProfile
        {
            Id = "emp-2", OrganizationId = "org-1", UserId = "usr-2",
        });
        _db.SaveChanges();
    }

    private string SeedPayslip(
        int year, int month,
        PayrollRunStatus status = PayrollRunStatus.SUBMITTED,
        string employeeProfileId = "emp-1",
        decimal net = 4300m,
        bool released = true)
    {
        var runId = $"run-{year}-{month}";

        if (!_db.PayrollRuns.Any(r => r.Id == runId))
        {
            _db.PayrollRuns.Add(new PayrollRun
            {
                Id = runId,
                OrganizationId = "org-1",
                PeriodYear = year,
                PeriodMonth = month,
                Status = status,
                SubmittedAt = status == PayrollRunStatus.SUBMITTED
                    ? new DateTime(year, month, 28)
                    : null,
                PayslipsReleasedAt = status == PayrollRunStatus.SUBMITTED && released
                    ? new DateTime(year, month, 28)
                    : null,
            });
        }

        var payslipId = $"slip-{employeeProfileId}-{year}-{month}";
        _db.Payslips.Add(new Payslip
        {
            Id = payslipId,
            OrganizationId = "org-1",
            PayrollRunId = runId,
            EmployeeProfileId = employeeProfileId,
            UserId = employeeProfileId == "emp-1" ? "usr-1" : "usr-2",
            SnapshotName = "Aisyah Binti Rahman",
            SnapshotEmployeeNumber = "E-001",
            GrossPay = 5000m,
            NetPay = net,
            EpfEmployee = 550m,
            Pcb = 110m,
        });
        _db.SaveChanges();

        return payslipId;
    }

    // ─── Loans ──────────────────────────────────────────────────────────

    private void SeedLoan(string employeeProfileId) => _db.EmployeeLoans.Add(new EmployeeLoan
    {
        OrganizationId = "org-1", EmployeeProfileId = employeeProfileId, PrincipalAmount = 300m,
        InstallmentAmount = 100m, InstallmentCount = 3, StartYear = 2026, StartMonth = 1,
        Notes = "Asked twice already",
    });

    [Fact]
    public async Task MyLoans_AreOnlyMine_AndCountOnlyReleasedMonths()
    {
        SeedLoan("emp-1");
        SeedLoan("emp-2");
        SeedPayslip(2026, 1);
        SeedPayslip(2026, 2, released: false);

        var mine = Assert.Single(await _service.GetMyLoansAsync());

        Assert.Equal((100m, 200m, 2), (mine.PaidAmount, mine.RemainingAmount, mine.PaymentsLeft));
        // What an admin wrote for themselves never reaches the borrower.
        Assert.DoesNotContain("Asked twice", System.Text.Json.JsonSerializer.Serialize(mine));
    }

    [Fact]
    public async Task TheLoanStatement_CanBeLeftOutOfMyPdf()
    {
        var id = SeedPayslip(2026, 1);
        var plain = SeedPayslip(2026, 2);
        var slip = _db.Payslips.Single(p => p.Id == id);
        (slip.PeriodYear, slip.PeriodMonth) = (2026, 1);
        slip.LoanStatementJson = LoanStatements.Serialise(
            [new LoanStatementLine(EmployeeLoanType.LOAN, null, 300m, 100m, 0m, 200m, 2, 0m, false)]);
        await _db.SaveChangesAsync();

        Assert.Equal(2, Pages(await _service.RenderMyPayslipPdfAsync(id)));
        Assert.Equal(1, Pages(await _service.RenderMyPayslipPdfAsync(id, loanStatement: false)));
        Assert.Equal(1, Pages(await _service.RenderMyPayslipPdfAsync(plain)));

        var list = await _service.GetMyPayslipsAsync();
        Assert.True(list.Single(p => p.Id == id).HasLoanStatement);
        Assert.False(list.Single(p => p.Id == plain).HasLoanStatement);
    }

    // The page objects in the file ("/Type /Page", not "/Pages").
    private static int Pages(StatutoryFileResult pdf) =>
        System.Text.RegularExpressions.Regex.Count(
            System.Text.Encoding.Latin1.GetString(pdf.Content!), @"/Type\s*/Page\b");

    // ─── The list ───────────────────────────────────────────────────────

    [Fact]
    public async Task MyPayslips_AreNewestFirst()
    {
        SeedPayslip(2026, 1);
        SeedPayslip(2026, 3);
        SeedPayslip(2026, 2);

        var payslips = await _service.GetMyPayslipsAsync();

        Assert.Equal([3, 2, 1], payslips.Select(p => p.PeriodMonth));
        Assert.Equal("March 2026", payslips[0].PeriodLabel);
        Assert.Equal(new DateTime(2026, 3, 28), payslips[0].SubmittedAt);
    }

    // A draft is still being edited. An employee seeing a figure that may
    // still move is worse than seeing nothing yet.
    [Theory]
    [InlineData(PayrollRunStatus.DRAFT)]
    [InlineData(PayrollRunStatus.PENDING_APPROVAL)]
    public async Task AnUnsubmittedRun_IsInvisible(PayrollRunStatus status)
    {
        SeedPayslip(2026, 1, status);

        Assert.Empty(await _service.GetMyPayslipsAsync());
    }

    // Approved but not released: the admin is still checking the payslips,
    // so the employee sees nothing yet — not the list, the payslip or its PDF.
    [Fact]
    public async Task AnApprovedRun_StaysHidden_UntilReleased()
    {
        var id = SeedPayslip(2026, 1, released: false);

        Assert.Empty(await _service.GetMyPayslipsAsync());
        Assert.Null(await _service.GetMyPayslipAsync(id));
        Assert.False((await _service.RenderMyPayslipPdfAsync(id)).Ok);
    }

    // A month imported from the previous system needs no release.
    [Fact]
    public async Task AnImportedMonth_IsVisibleWithoutARelease()
    {
        SeedPayslip(2026, 1, released: false);
        _db.PayrollRuns.Single().Source = PayrollRunSource.IMPORTED;
        _db.SaveChanges();

        Assert.Single(await _service.GetMyPayslipsAsync());
    }

    // Once they have a payslip password, every row says since when it's been
    // their current one — an older download needs the one they had then.
    [Fact]
    public async Task MyPayslips_SaySinceWhenMyPasswordIsCurrent()
    {
        SeedPayslip(2026, 1);
        SeedPayslip(2026, 2);
        Assert.All(await _service.GetMyPayslipsAsync(), p => Assert.Null(p.PdfPasswordChangedAt));

        var profile = _db.EmployeeProfiles.Single(p => p.Id == "emp-1");
        profile.PayslipPasswordEncrypted = "sealed";
        profile.PayslipPasswordChangedAt = new DateTime(2026, 11, 30, 2, 15, 0);
        _db.SaveChanges();

        var rows = await _service.GetMyPayslipsAsync();
        Assert.All(rows, p =>
        {
            Assert.Equal(new DateTime(2026, 11, 30, 2, 15, 0), p.PdfPasswordChangedAt);
            Assert.Equal(DateTimeKind.Utc, p.PdfPasswordChangedAt!.Value.Kind);
        });
    }

    [Fact]
    public async Task OnlyMyOwnPayslipsAreListed()
    {
        SeedPayslip(2026, 1, employeeProfileId: "emp-1");
        SeedPayslip(2026, 1, employeeProfileId: "emp-2");

        var payslips = await _service.GetMyPayslipsAsync();

        Assert.Single(payslips);
        Assert.Equal("slip-emp-1-2026-1", payslips[0].Id);
    }

    [Fact]
    public async Task SomeoneWithNoProfile_SeesNothing()
    {
        SeedPayslip(2026, 1);
        _currentUser.UserId = "usr-nobody";

        Assert.Empty(await _service.GetMyPayslipsAsync());
    }

    // ─── The detail ─────────────────────────────────────────────────────

    [Fact]
    public async Task MyOwnPayslip_Opens()
    {
        var id = SeedPayslip(2026, 1);

        var payslip = await _service.GetMyPayslipAsync(id);

        Assert.NotNull(payslip);
        Assert.Equal(4300m, payslip.NetPay);
    }

    // Someone else's payslip is a 404, not a 403 — confirming it exists is
    // already more than a prober should learn.
    [Fact]
    public async Task SomeoneElsesPayslip_IsNotFound()
    {
        var theirs = SeedPayslip(2026, 1, employeeProfileId: "emp-2");

        Assert.Null(await _service.GetMyPayslipAsync(theirs));
    }

    [Fact]
    public async Task AnUnsubmittedPayslipOfMine_IsNotFound()
    {
        var id = SeedPayslip(2026, 1, PayrollRunStatus.DRAFT);

        Assert.Null(await _service.GetMyPayslipAsync(id));
    }

    [Fact]
    public async Task AnInventedId_IsNotFound()
    {
        Assert.Null(await _service.GetMyPayslipAsync("slip-does-not-exist"));
    }

    // ─── The PDF ────────────────────────────────────────────────────────

    // The PDF must hold exactly the same boundary as the JSON read, or the
    // gate is decorative.
    [Fact]
    public async Task ThePdfHoldsTheSameBoundary()
    {
        var mine = SeedPayslip(2026, 1, employeeProfileId: "emp-1");
        var theirs = SeedPayslip(2026, 1, employeeProfileId: "emp-2");
        var draft = SeedPayslip(2026, 2, PayrollRunStatus.DRAFT);

        Assert.True((await _service.RenderMyPayslipPdfAsync(mine)).Ok);
        Assert.False((await _service.RenderMyPayslipPdfAsync(theirs)).Ok);
        Assert.False((await _service.RenderMyPayslipPdfAsync(draft)).Ok);
        Assert.False((await _service.RenderMyPayslipPdfAsync("nope")).Ok);
    }

    // ─── Form EA ────────────────────────────────────────────────────────

    // The EA adds up the year, so an approved-but-unreleased month would show
    // through it. It waits until every approved month is released.
    [Fact]
    public async Task EaForm_WaitsForEveryApprovedMonthToBeReleased()
    {
        for (var month = 1; month <= 11; month++) SeedPayslip(2025, month);
        SeedPayslip(2025, 12, released: false);

        var row = Assert.Single(await _service.GetMyEaFormsAsync());
        Assert.False(row.Available);
        Assert.Contains("released", row.NotReadyReason);

        var refused = await _service.RenderMyEaFormAsync(2025);
        Assert.False(refused.Ok);
        Assert.Contains("released", refused.Error);
    }

    [Fact]
    public async Task EaForms_DontListAYearWithNothingReleased()
    {
        SeedPayslip(2025, 1, released: false);

        Assert.Empty(await _service.GetMyEaFormsAsync());
    }

    private void SeedFullYear(int year, string employeeProfileId = "emp-1")
    {
        for (var month = 1; month <= 12; month++) SeedPayslip(year, month, employeeProfileId: employeeProfileId);
    }

    [Fact]
    public async Task EaForms_ListTheYearsIWasPaid_NewestFirst_WithReadiness()
    {
        SeedFullYear(2025);
        SeedPayslip(2026, 1);
        SeedPayslip(2026, 2);

        var forms = await _service.GetMyEaFormsAsync();

        Assert.Equal([2026, 2025], forms.Select(f => f.Year));
        Assert.False(forms[0].Available);
        Assert.Equal(2, forms[0].ApprovedMonths);
        Assert.True(forms[1].Available);
    }

    // Readiness is the company's: a month I was not paid in still counts once
    // its run is approved.
    [Fact]
    public async Task EaForm_IsReady_WhenEveryMonthIsApproved_EvenIfIJoinedMidYear()
    {
        SeedFullYear(2025, employeeProfileId: "emp-2");
        SeedPayslip(2025, 11);
        SeedPayslip(2025, 12);

        var form = Assert.Single(await _service.GetMyEaFormsAsync());
        Assert.True(form.Available);

        var pdf = await _service.RenderMyEaFormAsync(2025);
        Assert.True(pdf.Ok);
        Assert.Equal("Form_EA_2025.pdf", pdf.FileName);
    }

    [Fact]
    public async Task EaForm_IsRefused_UntilTheYearIsFullyApproved()
    {
        SeedPayslip(2026, 1);
        SeedPayslip(2026, 2, PayrollRunStatus.DRAFT);

        var pdf = await _service.RenderMyEaFormAsync(2026);

        Assert.False(pdf.Ok);
        Assert.NotNull(pdf.Error);
    }

    // A year I was not paid in is a 404, even when it is ready for others.
    [Fact]
    public async Task EaForm_ForAYearIWasNotPaid_IsNotFound()
    {
        SeedFullYear(2025, employeeProfileId: "emp-2");

        var pdf = await _service.RenderMyEaFormAsync(2025);

        Assert.False(pdf.Ok);
        Assert.Null(pdf.Error);
        Assert.Empty(await _service.GetMyEaFormsAsync());
    }

    [Fact]
    public async Task EaForm_HoldsOnlyMyPage()
    {
        SeedFullYear(2025);
        SeedFullYear(2025, employeeProfileId: "emp-2");

        var mine = await _service.RenderMyEaFormAsync(2025);

        Assert.True(mine.Ok);
        Assert.Equal(1, PageCount(mine.Content!));
    }

    // ─── Form EA for leavers ────────────────────────────────────────────

    // A leaver waits for the full year like everyone else: they can come back
    // the same year, and a form issued when they left would then under-declare.
    [Fact]
    public async Task ALeaver_StillWaitsForTheFullYear()
    {
        SeedPayslip(2026, 1);
        SeedPayslip(2026, 2);
        SeedPayslip(2026, 3);
        _db.EmployeeProfiles.Single(p => p.Id == "emp-1").LeaveDate = new DateTime(2026, 3, 15);
        _db.SaveChanges();

        var form = Assert.Single(await _service.GetMyEaFormsAsync());
        Assert.False(form.Available);
        Assert.Equal(3, form.ApprovedMonths);
        Assert.Equal(
            "The 2026 EA form will be ready once this company's 2026 payroll is approved through December.",
            form.NotReadyReason);

        var pdf = await _service.RenderMyEaFormAsync(2026);
        Assert.False(pdf.Ok);
        Assert.Equal(form.NotReadyReason, pdf.Error);
    }

    // Runs alone can't tell a company that started in July from one that paid
    // January–June in another system and never imported it, so July–December
    // is not enough by default — the forms would under-declare.
    [Fact]
    public async Task Runs_from_July_alone_still_wait_for_January()
    {
        for (var month = 7; month <= 12; month++) SeedPayslip(2026, month);

        var form = Assert.Single(await _service.GetMyEaFormsAsync());
        Assert.False(form.Available);
        Assert.Equal(12, form.RequiredMonths);
        Assert.False((await _service.RenderMyEaFormAsync(2026)).Ok);
    }

    // Once the admin says payroll here started in July (a new company, or
    // one staff were transferred into), July–December is the whole year.
    [Fact]
    public async Task A_company_set_as_starting_in_July_issues_the_EA_after_December()
    {
        _db.PayrollSettings.Add(new PayrollSettings
        {
            OrganizationId = "org-1", PayrollStartYear = 2026, PayrollStartMonth = 7,
        });
        _db.SaveChanges();
        for (var month = 7; month <= 11; month++) SeedPayslip(2026, month);

        var waiting = Assert.Single(await _service.GetMyEaFormsAsync());
        Assert.False(waiting.Available);
        Assert.Equal(5, waiting.ApprovedMonths);
        Assert.Equal(6, waiting.RequiredMonths);

        SeedPayslip(2026, 12);

        var ready = Assert.Single(await _service.GetMyEaFormsAsync());
        Assert.True(ready.Available);
        Assert.True((await _service.RenderMyEaFormAsync(2026)).Ok);
    }

    // Once the year closes, the leaver's form is there like anyone's.
    [Fact]
    public async Task ALeaver_GetsTheirEa_OnceTheYearIsApproved()
    {
        SeedPayslip(2026, 1);
        SeedPayslip(2026, 2);
        for (var month = 3; month <= 12; month++) SeedPayslip(2026, month, employeeProfileId: "emp-2");
        _db.EmployeeProfiles.Single(p => p.Id == "emp-1").LeaveDate = new DateTime(2026, 2, 20);
        _db.SaveChanges();

        var form = Assert.Single(await _service.GetMyEaFormsAsync());
        Assert.True(form.Available);
        Assert.Null(form.NotReadyReason);
        Assert.True((await _service.RenderMyEaFormAsync(2026)).Ok);
    }

    // QuestPDF writes one "/Type /Page" object per page.
    private static int PageCount(byte[] pdf) =>
        System.Text.RegularExpressions.Regex.Matches(
            System.Text.Encoding.Latin1.GetString(pdf), @"/Type\s*/Page\b").Count;

    // ─── Tenant isolation ───────────────────────────────────────────────

    [Fact]
    public async Task AnotherOrgSeesNothingOfOurs()
    {
        SeedPayslip(2026, 1);

        _currentUser.OrganizationId = "org-2";

        Assert.Empty(await _service.GetMyPayslipsAsync());
        Assert.Null(await _service.GetMyPayslipAsync("slip-emp-1-2026-1"));
    }
}
