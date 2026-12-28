using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Policies;
using AltomateHR.Api.Modules.Policies.Entities;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AltomateHR.Api.Tests.Payroll;

// DRAFT → PENDING_APPROVAL → SUBMITTED, and the two ways back.
//
// SUBMITTED is the state every later run's year-to-date reads from, and a
// submitted payslip is immutable. So nearly all of the value here is in what
// the transitions REFUSE, and in the cascade that stops a revert leaving
// later months filed against a year-to-date that no longer exists.
public class PayrollRunStateMachineTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly StubCurrentUser _currentUser = new();
    private readonly FakeAuditService _audit = new();
    private readonly StubPayrollXeroSync _xeroSync = new();
    private EmployeeLoanService _loanService = null!;
    private readonly StubPayrollHours _hours = new();
    private readonly StubApprovedOvertime _approvedOt = new();
    private readonly StubPayrollLeave _leave = new();
    private readonly PayrollRunService _service;
    private readonly StatutoryFileService _statutory;
    private readonly PayrollAnnualReportService _annual;
    private readonly PayrollRunAdjustmentRepository _adjustments;
    private readonly PayrollRunClaimRepository _runClaims;
    private readonly PayslipRepository _payslips;
    private readonly PayrollRunRepository _runs;
    private readonly PayslipPasswordService _passwords;
    private readonly DbContextOptions<AppDbContext> _options;
    // Real AES-GCM, for each person's payslip password.
    private readonly AltomateHR.Api.Common.ISecretBox _secrets = new AltomateHR.Api.Common.SecretBox(
        new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Secrets:PortalCredentialsKey"] = "a-test-key" })
            .Build(),
        new TestHostEnvironment());

    private sealed class TestHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    public PayrollRunStateMachineTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"payroll-state-{Guid.NewGuid()}")
            .Options;
        _options = options;
        _db = new AppDbContext(options, _currentUser);
        _payslips = new PayslipRepository(_db);
        _adjustments = new PayrollRunAdjustmentRepository(_db);
        _runClaims = new PayrollRunClaimRepository(_db);
        _runs = new PayrollRunRepository(_db);

        _passwords = new PayslipPasswordService(
            new EmployeeProfileRepository(_db),
            new PayslipRepository(_db),
            new UserRepository(_db),
            new PayrollSettingsService(new PayrollSettingsRepository(_db), _audit),
            _secrets,
            _audit,
            _currentUser,
            new PayslipPasswordHistoryRepository(_db));

        var directory = TestDirectory.Over(
            new OrganizationMembershipRepository(_db),
            new UserRepository(_db),
            new EmployeeProfileRepository(_db));

        // The real loan service over the same context, so a loan's
        // repayment reaches generation for real rather than through a stub
        // that always says nothing is owed.
        _loanService = new EmployeeLoanService(
            new EmployeeLoanRepository(_db),
            new PayrollRunRepository(_db),
            directory,
            _audit);

        _service = new PayrollRunService(
            _runs,
            _payslips,
            new PayrollSettingsService(new PayrollSettingsRepository(_db), _audit),
            directory,
            _adjustments,
            _runClaims,
            new PayrollRunMemberRepository(_db),
            new PolicyService(
                new EmployeePolicyRepository(_db),
                new PolicyLeaveEntitlementRepository(_db),
                directory),
            // The real statutory service over the same context, so the
            // readiness guard on submit is exercised rather than stubbed away.
            _statutory = new StatutoryFileService(
                new PayrollRunRepository(_db),
                new PayslipRepository(_db),
                new PayrollCompanyInfoRepository(_db),
                directory,
                new StubPayrollOrganizations(),
                _currentUser,
                new PayrollSettingsService(new PayrollSettingsRepository(_db), _audit),
                passwords: _passwords),
            _hours,
            _leave,
            _currentUser,
            _audit,
            _xeroSync,
            _loanService,
            _approvedOt);

        _annual = new PayrollAnnualReportService(
            new PayrollRunRepository(_db),
            new PayslipRepository(_db),
            new PayrollCompanyInfoRepository(_db),
            directory,
            new StubPayrollOrganizations(),
            _currentUser);
    }

    public void Dispose() => _db.Dispose();

    // ─── Fixtures ───────────────────────────────────────────────────────

    // These tests are about the TRANSITIONS, so the fixtures are statutory-
    // ready by default — a run refused for a missing SSM number would not be
    // testing what the test name claims. The readiness guard has its own
    // tests below, which take the fields away deliberately.
    private void SeedCompanyInfo()
    {
        if (_db.PayrollCompanyInfos.Any()) return;

        _db.PayrollCompanyInfos.Add(new PayrollCompanyInfo
        {
            OrganizationId = "org-1",
            EmployerName = "Globe Engineering Sdn Bhd",
            EmployerTin = "E1234567890",
            RegistrationNo = "202001012345",
            PerkesoEmployerCode = "A1234567890",
        });
        _db.SaveChanges();
    }

    private EmployeeProfile AddEmployee(string userId, string name, decimal? monthlySalary = 5000m)
    {
        SeedCompanyInfo();
        _db.Users.Add(new User { Id = userId, Email = $"{userId}@x.com", Name = name, PasswordHash = "x" });
        _db.OrganizationMemberships.Add(new OrganizationMembership
        {
            OrganizationId = "org-1",
            UserId = userId,
            Role = "Employee",
            EmployeeNumber = "E-001",
        });

        var profile = new EmployeeProfile
        {
            OrganizationId = "org-1",
            UserId = userId,
            Nationality = "Malaysian",
            DateOfBirth = new DateTime(1990, 6, 15),
            SalaryType = SalaryType.MONTHLY,
            MonthlySalary = monthlySalary,
            EpfEmployeeRate = 11m,
            SocsoScheme = SocsoScheme.EMPLOYMENT_INJURY_INVALIDITY,
            ContributeToEis = true,
            IdNumber = "900101-14-5567",
            IncomeTaxNumber = "SG12345678900",
        };
        _db.EmployeeProfiles.Add(profile);
        _db.SaveChanges();
        return profile;
    }

    // A run that has been generated and is ready to submit.
    private async Task<PayrollRunDto> GeneratedRunAsync(int year = 2026, int month = 1)
    {
        var created = await _service.CreateAsync(
            new CreatePayrollRunDto { PeriodYear = year, PeriodMonth = month });
        Assert.True(created.Ok);

        var generated = await _service.GenerateAsync(created.Run!.Id);
        Assert.True(generated.Ok);

        return created.Run;
    }

    // Straight to SUBMITTED, for tests about what happens afterwards.
    private async Task<PayrollRunDto> SubmittedRunAsync(int year = 2026, int month = 1)
    {
        var run = await GeneratedRunAsync(year, month);
        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);
        Assert.True((await _service.ApproveAsync(run.Id)).Ok);
        return run;
    }


    // ─── Releasing payslips to employees ────────────────────────────────

    // Approval doesn't show the payslips to anyone; release does, once, and
    // only on an approved run. A revert takes it back.
    [Fact]
    public async Task Release_OnlyAfterApproval_AndARevertTakesItBack()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        var early = await _service.ReleasePayslipsAsync(run.Id);
        Assert.False(early.Ok);
        Assert.Contains("Approve", early.Error);

        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);
        var approved = await _service.ApproveAsync(run.Id);
        Assert.False(approved.Run!.PayslipsReleased);
        Assert.Null(approved.Run.PayslipsReleasedAt);

        var released = await _service.ReleasePayslipsAsync(run.Id);
        Assert.True(released.Ok);
        Assert.True(released.Run!.PayslipsReleased);
        var firstAt = released.Run.PayslipsReleasedAt;
        Assert.NotNull(firstAt);

        // Again: nothing changes, the first date stands.
        var again = await _service.ReleasePayslipsAsync(run.Id);
        Assert.Equal(firstAt, again.Run!.PayslipsReleasedAt);

        Assert.True((await _service.RevertToDraftAsync(run.Id)).Ok);
        var stored = await _runs.GetByIdAsync(run.Id);
        Assert.Null(stored!.PayslipsReleasedAt);
        Assert.Null(stored.PayslipsReleasedById);
    }

    // ─── Files come only from an approved run ───────────────────────────

    // Every one of these is filed with a regulator or used to move money,
    // and a DRAFT's figures can still change — regenerating rebuilds every
    // payslip. A file cut from one is a submission the org cannot stand
    // behind, so the SERVICE refuses rather than trusting the UI to hide a
    // button.
    [Fact]
    public async Task StatutoryFiles_AreRefusedBeforeApproval()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        foreach (var result in new[]
        {
            await _statutory.RenderEpfCsvAsync(run.Id),
            await _statutory.RenderPerkesoTxtAsync(run.Id),
            await _statutory.RenderPcbTxtAsync(run.Id),
        })
        {
            Assert.False(result.Ok);
            Assert.Contains("approved", result.Error!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Documents_AreRefusedBeforeApproval()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        foreach (var result in new[]
        {
            await _statutory.RenderPaymentSchedulePdfAsync(run.Id),
            await _statutory.RenderAllPayslipsZipAsync(run.Id),
            await _statutory.RenderBankFileAsync(run.Id, null),
        })
        {
            Assert.False(result.Ok);
            Assert.Contains("approved", result.Error!, StringComparison.OrdinalIgnoreCase);
        }
    }

    // The summary is the one run report an unapproved run produces — so it
    // can go to whoever signs off — marked as such in its name (and on the
    // page). The bundle, which carries files that are filed or paid, still
    // waits for approval.
    [Fact]
    public async Task Summary_IsProducedBeforeApproval_MarkedAsNotApproved()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync(2026, 1);

        var draftPdf = await _statutory.RenderSummaryPdfAsync(run.Id);
        Assert.True(draftPdf.Ok, draftPdf.Error);
        Assert.Equal("Payroll_Summary_January_2026_DRAFT.pdf", draftPdf.FileName);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(draftPdf.Content!, 0, 4));
        Assert.Equal("Payroll_Summary_January_2026_DRAFT.xlsx",
            (await _statutory.RenderSummaryXlsxAsync(run.Id)).FileName);

        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);
        var pending = await _statutory.RenderSummaryPdfAsync(run.Id);
        Assert.True(pending.Ok, pending.Error);
        Assert.Equal("Payroll_Summary_January_2026_FOR_APPROVAL.pdf", pending.FileName);

        Assert.False((await _statutory.RenderRunBundleAsync(run.Id, null)).Ok);
    }

    // Nothing to summarise until payroll has run.
    [Fact]
    public async Task Summary_NeedsPayrollToHaveRun()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await _service.CreateAsync(new CreatePayrollRunDto { PeriodYear = 2026, PeriodMonth = 1 });

        var result = await _statutory.RenderSummaryPdfAsync(run.Run!.Id);
        Assert.False(result.Ok);
        Assert.Contains("Run payroll", result.Error!);
    }

    // A run sitting with the approver is still not final.
    [Fact]
    public async Task Files_AreRefusedWhileAwaitingApproval()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);

        Assert.False((await _statutory.RenderEpfCsvAsync(run.Id)).Ok);
    }

    [Fact]
    public async Task Files_AreProducedOnceApproved()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync();

        Assert.True((await _statutory.RenderSummaryPdfAsync(run.Id)).Ok);
    }

    // The four statutory uploads in one zip, named for the month.
    [Fact]
    public async Task TheStatutoryZip_HoldsTheFourUploads()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync(2026, 1);
        _db.PayrollCompanyInfos.Single().EmployerTin = "E2481379160";   // the CP39 header refuses a placeholder
        await _db.SaveChangesAsync();

        var zip = await _statutory.RenderStatutoryBundleAsync(run.Id);

        Assert.True(zip.Ok, zip.Error);
        Assert.Equal("Statutory_January_2026.zip", zip.FileName);
        Assert.Equal(["epf", "socso-eis", "socso-eis-skbbk", "pcb"], zip.Included);
        Assert.Empty(zip.Skipped);
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip.Content!));
        Assert.Equal(4, archive.Entries.Count);
        var pcbName = (await _statutory.RenderPcbTxtAsync(run.Id)).FileName;
        Assert.Contains(archive.Entries, e => e.FullName == pcbName);
    }

    // A file missing a field is left out with the same reason downloading it
    // alone gives; the rest still come.
    [Fact]
    public async Task TheStatutoryZip_LeavesOutAFileThatCantBeProduced_AndSaysWhy()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync(2026, 1);   // the fixture's placeholder TIN: no CP39

        var zip = await _statutory.RenderStatutoryBundleAsync(run.Id);
        var pcbAlone = await _statutory.RenderPcbTxtAsync(run.Id);

        Assert.True(zip.Ok, zip.Error);
        Assert.False(pcbAlone.Ok);
        Assert.DoesNotContain("pcb", zip.Included);
        Assert.Equal(pcbAlone.Error, zip.Skipped["pcb"]);
        Assert.Contains("epf", zip.Included);
    }

    // Allowance and Deduction reports go together. The fixture's run has
    // neither, so it is refused with both reasons rolled into one.
    [Fact]
    public async Task TheAllowanceDeductionZip_NeedsAtLeastOneOfTheTwo()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync(2026, 1);

        var zip = await _statutory.RenderLineReportsZipAsync(run.Id);

        Assert.False(zip.Ok);
        Assert.Contains("No allowances", zip.Error);
        Assert.Equal(["allowances", "deductions"], zip.Skipped.Keys.Order());
    }

    // A run with an allowance but no deductions zips the allowance report
    // alone and names the deduction report as left out.
    [Fact]
    public async Task TheAllowanceDeductionZip_HoldsTheReportThereIs()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        aisyah.FixedAllowancesJson = """[{"category":"allowance_standard","name":"Site","amount":300}]""";
        await _db.SaveChangesAsync();
        var run = await SubmittedRunAsync(2026, 1);

        var zip = await _statutory.RenderLineReportsZipAsync(run.Id);

        Assert.True(zip.Ok, zip.Error);
        Assert.Equal("Allowance_Deduction_Reports_January_2026.zip", zip.FileName);
        Assert.Equal(["allowances"], zip.Included);
        Assert.Contains("No deductions", zip.Skipped["deductions"]);
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip.Content!));
        Assert.Equal("Allowance_Report_January_2026.xlsx", Assert.Single(archive.Entries).FullName);
    }

    [Fact]
    public async Task TheStatutoryZip_IsRefusedBeforeApproval_AndForAnImportedMonth()
    {
        AddEmployee("usr-1", "Aisyah");
        var draft = await GeneratedRunAsync(2026, 1);

        var refused = await _statutory.RenderStatutoryBundleAsync(draft.Id);
        Assert.False(refused.Ok);
        Assert.Contains("approved", refused.Error!, StringComparison.OrdinalIgnoreCase);

        await SubmitAsync(draft.Id);
        (await _runs.GetByIdAsync(draft.Id))!.Source = PayrollRunSource.IMPORTED;
        await _db.SaveChangesAsync();

        var imported = await _statutory.RenderStatutoryBundleAsync(draft.Id);
        Assert.False(imported.Ok);
        Assert.Contains("imported", imported.Error!);
        Assert.Null((await _statutory.RenderStatutoryBundleAsync("no-such-run")).Error);
    }

    // The Excel summary is the PDF's twin: same gate, and it rides in the
    // run's zip next to the PDF.
    [Fact]
    public async Task SummaryXlsx_IsProducedOnceApproved_AndBundledWithThePdf()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync(2026, 1);

        var xlsx = await _statutory.RenderSummaryXlsxAsync(run.Id);
        Assert.True(xlsx.Ok, xlsx.Error);
        Assert.Equal(PayrollSummaryXlsx.ContentType, xlsx.ContentType);
        Assert.Equal("PK", System.Text.Encoding.ASCII.GetString(xlsx.Content!, 0, 2));

        var bundle = await _statutory.RenderRunBundleAsync(run.Id, null);
        Assert.True(bundle.Ok, bundle.Error);
        Assert.Contains("summary", bundle.Included);
        Assert.Contains("summary-xlsx", bundle.Included);

        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(bundle.Content!));
        Assert.Contains(archive.Entries, e => e.FullName == "Payroll_Summary_January_2026.pdf");
        Assert.Contains(archive.Entries, e => e.FullName == "Payroll_Summary_January_2026.xlsx");
    }

    // A draft's single payslip may be PREVIEWED — watermarked and named as a
    // draft — so the layout and figures can be checked before approval.
    // Everything filed, paid or sent in bulk still waits for approval.
    [Fact]
    public async Task ADraftsPayslip_CanBePreviewed_ButNothingElseIsProduced()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await GeneratedRunAsync(2026, 1);
        var profileId = (await _db.Payslips.SingleAsync()).EmployeeProfileId;

        var preview = await _statutory.RenderPayslipPdfAsync(run.Id, profileId);

        Assert.True(preview.Ok, preview.Error);
        Assert.Equal("E-001_Aisyah_Binti_Rahman_01-2026_DRAFT.pdf", preview.FileName);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(preview.Content!, 0, 4));

        Assert.False((await _statutory.RenderAllPayslipsZipAsync(run.Id)).Ok);
        Assert.False((await _statutory.RenderPaymentSchedulePdfAsync(run.Id)).Ok);
        Assert.False((await _statutory.RenderPcbTxtAsync(run.Id)).Ok);
    }

    // ─── Payslip passwords ──────────────────────────────────────────────

    private Task<PayslipPasswordSaveResult> LockPayslipsAsync(bool on = true) =>
        Settings().SavePayslipPasswordAsync(new SavePayslipPasswordDto { LockPayslips = on });

    private PayrollSettingsService Settings() => new(new PayrollSettingsRepository(_db), _audit);

    private static byte[] FirstPdfIn(byte[] zip)
    {
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
        using var entry = archive.Entries[0].Open();
        using var copy = new MemoryStream();
        entry.CopyTo(copy);
        return copy.ToArray();
    }

    private static bool IsEncrypted(byte[] pdf) =>
        System.Text.Encoding.Latin1.GetString(pdf).Contains("/Encrypt");

    // Signed in as that employee, for their own Payslips page.
    private void SignInAs(string userId) => _currentUser.UserId = userId;

    private async Task<byte[]> PayslipAsync(string runId, string profileId)
    {
        var file = await _statutory.RenderPayslipPdfAsync(runId, profileId);
        Assert.True(file.Ok, file.Error);
        return file.Content!;
    }

    [Fact]
    public async Task PayslipsAreOpen_UntilTheCompanyLocksThem()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        var profileId = (await _db.Payslips.SingleAsync()).EmployeeProfileId;

        var single = await _statutory.RenderPayslipPdfAsync(run.Id, profileId);
        Assert.False(IsEncrypted(single.Content!));
        Assert.Null(single.PasswordHint);
    }

    // Every copy: the single download (which the email and the employee
    // portal also use), each PDF inside the ZIP, and the draft preview.
    [Fact]
    public async Task OnceLocked_EveryPayslipCopyIsEncrypted()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        var profileId = (await _db.Payslips.SingleAsync()).EmployeeProfileId;
        await LockPayslipsAsync();

        var single = await _statutory.RenderPayslipPdfAsync(run.Id, profileId);
        Assert.True(single.Ok, single.Error);
        Assert.True(IsEncrypted(single.Content!));
        Assert.Equal(PayslipLock.Hint, single.PasswordHint);

        var zip = await _statutory.RenderAllPayslipsZipAsync(run.Id);
        Assert.True(zip.Ok, zip.Error);
        Assert.True(IsEncrypted(FirstPdfIn(zip.Content!)));

        // Only payslips: the summary in the same run stays open.
        Assert.False(IsEncrypted((await _statutory.RenderSummaryPdfAsync(run.Id)).Content!));
    }

    [Fact]
    public async Task ADraftPreview_IsLockedToo()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await GeneratedRunAsync(2026, 1);
        var profileId = (await _db.Payslips.SingleAsync()).EmployeeProfileId;
        await LockPayslipsAsync();

        Assert.True(IsEncrypted(await PayslipAsync(run.Id, profileId)));
    }

    // ─── One password per person ────────────────────────────────────────

    // Random to begin with, made the first time it's needed, then the same in
    // every copy of every month: the single download, the ZIP, and what the
    // employee and the admin are shown. It needs no employee data at all.
    [Fact]
    public async Task EachPerson_HasOnePassword_ForEveryCopyOfEveryPayslip()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var january = await SubmittedRunAsync(2026, 1);
        var february = await SubmittedRunAsync(2026, 2);
        profile.IdNumber = null;
        profile.DateOfBirth = null;
        await _db.SaveChangesAsync();
        await LockPayslipsAsync();

        var jan = await PayslipAsync(january.Id, profile.Id);
        var shown = await _passwords.RevealAsync(january.Id, profile.Id);
        Assert.True(shown.Ok);
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", shown.Password);

        Assert.False(PayslipLockTests.Opens(jan, null));
        Assert.True(PayslipLockTests.Opens(jan, shown.Password));
        Assert.True(PayslipLockTests.Opens(await PayslipAsync(february.Id, profile.Id), shown.Password));
        Assert.True(PayslipLockTests.Opens(FirstPdfIn((await _statutory.RenderAllPayslipsZipAsync(february.Id)).Content!), shown.Password));

        SignInAs("usr-1");
        Assert.Equal(shown.Password, (await _passwords.GetMineAsync()).Password);
        Assert.Equal(shown.Password, (await _passwords.RevealAsync(february.Id, profile.Id)).Password);

        // Stored encrypted on the profile, never as typed.
        var stored = (await _db.EmployeeProfiles.SingleAsync()).PayslipPasswordEncrypted;
        Assert.NotNull(stored);
        Assert.DoesNotContain(shown.Password!, stored);
    }

    [Fact]
    public async Task TwoPeople_HaveDifferentPasswords()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var ben = AddEmployee("usr-2", "Ben Tan");
        (await _db.OrganizationMemberships.SingleAsync(m => m.UserId == "usr-2")).EmployeeNumber = "E-002";
        await _db.SaveChangesAsync();
        var run = await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();

        Assert.NotEqual(
            (await _passwords.RevealAsync(run.Id, aisyah.Id)).Password,
            (await _passwords.RevealAsync(run.Id, ben.Id)).Password);
    }

    // A re-run rebuilds the payslips; the password is the person's, so it's
    // untouched and a copy handed out before still opens.
    [Fact]
    public async Task AReRun_KeepsThePersonsPassword()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await GeneratedRunAsync(2026, 1);
        await LockPayslipsAsync();
        var before = (await _passwords.RevealAsync(run.Id, profile.Id)).Password;
        var copy = await PayslipAsync(run.Id, profile.Id);

        Assert.True((await _service.GenerateAsync(run.Id)).Ok);

        Assert.Equal(before, (await _passwords.RevealAsync(run.Id, profile.Id)).Password);
        Assert.True(PayslipLockTests.Opens(copy, before));
    }

    // ─── The employee changes theirs ────────────────────────────────────

    // Every copy from then on — any month — opens with the new one. A copy
    // they already had keeps the password it was made with.
    [Fact]
    public async Task TheEmployee_ChangesTheirPassword_AndEveryNewCopyOpensWithIt()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var january = await SubmittedRunAsync(2026, 1);
        var february = await SubmittedRunAsync(2026, 2);
        await LockPayslipsAsync();
        SignInAs("usr-1");
        var random = (await _passwords.GetMineAsync()).Password;
        var oldCopy = await PayslipAsync(january.Id, profile.Id);

        var changed = await _passwords.ChangeMineAsync("my-own-payslips");
        Assert.True(changed.Ok, changed.Error);

        Assert.Equal("my-own-payslips", (await _passwords.GetMineAsync()).Password);
        Assert.True(PayslipLockTests.Opens(await PayslipAsync(january.Id, profile.Id), "my-own-payslips"));
        Assert.True(PayslipLockTests.Opens(await PayslipAsync(february.Id, profile.Id), "my-own-payslips"));
        Assert.True(PayslipLockTests.Opens(oldCopy, random));

        // Recorded, never with the password.
        var entry = Assert.Single(_audit.Written, e => e.Action == AuditActions.PayslipPasswordChange);
        Assert.DoesNotContain("my-own-payslips", entry.Summary);
    }

    [Fact]
    public async Task ATooShortPassword_IsRefused_AndNothingChanges()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();
        SignInAs("usr-1");
        var before = (await _passwords.GetMineAsync()).Password;

        var refused = await _passwords.ChangeMineAsync("short");

        Assert.False(refused.Ok);
        Assert.Contains("at least 8", refused.Error);
        Assert.Equal(before, (await _passwords.GetMineAsync()).Password);
    }

    // The payslip password goes with every file they forward; their sign-in
    // password must never be the one that does.
    [Fact]
    public async Task TheirSignInPassword_IsRefused()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        await SubmittedRunAsync(2026, 1);
        (await _db.Users.SingleAsync(u => u.Id == "usr-1")).PasswordHash = PasswordHasher.HashBcrypt("sign-in-pass-1");
        await _db.SaveChangesAsync();
        SignInAs("usr-1");

        var refused = await _passwords.ChangeMineAsync("sign-in-pass-1");

        Assert.False(refused.Ok);
        Assert.Contains("sign in with", refused.Error);
    }

    // With locking off and no password yet there's nothing to open, so
    // nothing to show. Once they have one, it's shown even with locking since
    // switched off — copies they already have still need it.
    [Fact]
    public async Task APassword_IsShownOnlyOnceThereIsSomethingItOpens()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        SignInAs("usr-1");

        Assert.False((await _passwords.GetMineAsync()).Ok);
        Assert.False((await _passwords.RevealAsync(run.Id, profile.Id)).Ok);

        await LockPayslipsAsync();
        var password = (await _passwords.GetMineAsync()).Password;
        Assert.NotNull(password);

        await LockPayslipsAsync(on: false);
        Assert.Equal(password, (await _passwords.GetMineAsync()).Password);
        Assert.True(PayslipLockTests.Opens(await PayslipAsync(run.Id, profile.Id), null));
    }

    // ─── A payroll admin ────────────────────────────────────────────────

    // An admin's look is audited; the employee's own isn't.
    [Fact]
    public async Task AnAdminLookingAtAPassword_IsAudited()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();

        SignInAs("usr-1");
        await _passwords.GetMineAsync();
        Assert.DoesNotContain(_audit.Written, e => e.Action == AuditActions.PayrollPayslipPasswordReveal);

        SignInAs("usr-admin");
        await _passwords.RevealAsync(run.Id, profile.Id);
        var entry = Assert.Single(_audit.Written, e => e.Action == AuditActions.PayrollPayslipPasswordReveal);
        Assert.Contains("Aisyah Binti Rahman", entry.Summary);
    }

    // For someone who forgot theirs: a new random one, shown to the admin to
    // pass on, and every new copy opens with it. Audited.
    [Fact]
    public async Task AnAdminReset_GivesANewRandomPassword()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();
        SignInAs("usr-1");
        Assert.True((await _passwords.ChangeMineAsync("forgotten-one")).Ok);

        SignInAs("usr-admin");
        var reset = await _passwords.ResetAsync(run.Id, profile.Id);

        Assert.True(reset.Ok, reset.Error);
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", reset.Password);
        Assert.True(PayslipLockTests.Opens(await PayslipAsync(run.Id, profile.Id), reset.Password));
        Assert.Contains(_audit.Written, e => e.Action == AuditActions.PayrollPayslipPasswordReset);
    }

    // With locking switched off, the run's table still has to find whoever
    // has a password — copies sent while it was on need it — and only them.
    [Fact]
    public async Task WhoHasAPassword_IsKnown_EvenWithLockingSwitchedOff()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah Binti Rahman");
        AddEmployee("usr-2", "Ben Tan");
        (await _db.OrganizationMemberships.SingleAsync(m => m.UserId == "usr-2")).EmployeeNumber = "E-002";
        await _db.SaveChangesAsync();
        var run = await SubmittedRunAsync(2026, 1);

        Assert.Empty(await _passwords.HoldersOnRunAsync(run.Id));

        await LockPayslipsAsync();
        await PayslipAsync(run.Id, aisyah.Id);   // Aisyah's is made; Ben's not yet
        await LockPayslipsAsync(on: false);

        Assert.Equal([aisyah.Id], await _passwords.HoldersOnRunAsync(run.Id));
        Assert.True((await _passwords.RevealAsync(run.Id, aisyah.Id)).Ok);
    }

    // A file can't be re-locked once it has left, so the page says since when
    // the current password has been in use. Made, changed and reset each
    // stamp it.
    [Fact]
    public async Task EveryNewPassword_RecordsWhenItWasSet()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();
        DateTime? ChangedAt() =>
            _db.EmployeeProfiles.AsNoTracking().Single(p => p.Id == profile.Id).PayslipPasswordChangedAt;

        Assert.Null(ChangedAt());

        var before = DateTime.UtcNow;
        await PayslipAsync(run.Id, profile.Id);           // made random
        var made = ChangedAt();
        Assert.NotNull(made);
        Assert.InRange(made!.Value, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));

        SignInAs("usr-1");
        Assert.True((await _passwords.ChangeMineAsync("my-own-payslips")).Ok);
        var changed = ChangedAt();
        Assert.True(changed >= made);

        // Reading or showing it isn't a change.
        await _passwords.GetMineAsync();
        await PayslipAsync(run.Id, profile.Id);
        Assert.Equal(changed, ChangedAt());

        SignInAs("usr-admin");
        Assert.True((await _passwords.ResetAsync(run.Id, profile.Id)).Ok);
        Assert.True(ChangedAt() >= changed);
    }

    // ─── Previous passwords ─────────────────────────────────────────────

    // A change or a reset keeps the password it replaces — newest first,
    // with when it was in use — and each opens on request: a PDF downloaded
    // back then still needs it. The first, random password replaces nothing.
    [Fact]
    public async Task ChangesAndResets_KeepThePasswordTheyReplace()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();
        SignInAs("usr-1");
        var random = (await _passwords.GetMineAsync()).Password!;
        Assert.Empty((await _passwords.GetMyHistoryAsync())!);
        var lockedThen = await PayslipAsync(run.Id, profile.Id);

        Assert.True((await _passwords.ChangeMineAsync("my-own-payslips")).Ok);
        SignInAs("usr-admin");
        Assert.True((await _passwords.ResetAsync(run.Id, profile.Id)).Ok);

        SignInAs("usr-1");
        var history = (await _passwords.GetMyHistoryAsync())!;
        Assert.Equal(2, history.Count);
        Assert.Equal("my-own-payslips", (await _passwords.GetMyPreviousAsync(history[0].Id)).Password);
        Assert.Equal(random, (await _passwords.GetMyPreviousAsync(history[1].Id)).Password);
        Assert.True(history[1].UsedUntil <= history[0].UsedUntil);
        Assert.NotNull(history[1].UsedFrom);
        Assert.Equal(DateTimeKind.Utc, history[0].UsedUntil.Kind);

        // The copy downloaded back then opens with the one the list gives.
        Assert.True(PayslipLockTests.Opens(lockedThen, (await _passwords.GetMyPreviousAsync(history[1].Id)).Password));

        // Stored encrypted, never as typed.
        Assert.All(_db.PayslipPasswordHistories, h => Assert.DoesNotContain("my-own-payslips", h.PasswordEncrypted));
    }

    // The race the history must survive: the employee's change has already
    // read their profile (no password yet) when another request — an admin
    // emailing their payslip — makes the first random one and locks a PDF
    // with it. The change must record THAT one as replaced, or the emailed
    // PDF opens with a password nobody can find.
    [Fact]
    public async Task AChange_RecordsThePasswordItActuallyReplaced_EvenIfItMovedAfterItWasRead()
    {
        var profile = AddEmployee("usr-1", "Aisyah Binti Rahman");
        await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();
        SignInAs("usr-1");
        Assert.Null((await _db.EmployeeProfiles.SingleAsync(p => p.Id == profile.Id)).PayslipPasswordEncrypted);

        await using (var other = new AppDbContext(_options, _currentUser))
        {
            var sameProfile = await other.EmployeeProfiles.SingleAsync(p => p.Id == profile.Id);
            sameProfile.PayslipPasswordEncrypted = _secrets.Encrypt("RAND-0001");
            sameProfile.PayslipPasswordChangedAt = DateTime.UtcNow;
            await other.SaveChangesAsync();
        }

        Assert.True((await _passwords.ChangeMineAsync("my-own-payslips")).Ok);

        var previous = Assert.Single((await _passwords.GetMyHistoryAsync())!);
        Assert.Equal("RAND-0001", (await _passwords.GetMyPreviousAsync(previous.Id)).Password);
        Assert.Equal("my-own-payslips", (await _passwords.GetMineAsync()).Password);
    }

    [Fact]
    public async Task OnlyTheLastFivePasswords_AreKept()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();
        SignInAs("usr-1");
        await _passwords.GetMineAsync();

        for (var i = 1; i <= 7; i++)
            Assert.True((await _passwords.ChangeMineAsync($"password-number-{i}")).Ok);

        var history = (await _passwords.GetMyHistoryAsync())!;
        Assert.Equal(PayslipPasswordService.HistoryKept, history.Count);
        Assert.Equal("password-number-6", (await _passwords.GetMyPreviousAsync(history[0].Id)).Password);
        Assert.Equal("password-number-2", (await _passwords.GetMyPreviousAsync(history[4].Id)).Password);
        Assert.Equal(5, _db.PayslipPasswordHistories.Count());
    }

    // Each person sees only their own; an admin only for someone on the run,
    // and a look at a previous one is audited.
    [Fact]
    public async Task PreviousPasswords_AreTheirOwn_AndAnAdminsLookIsAudited()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah Binti Rahman");
        AddEmployee("usr-2", "Ben Tan");
        (await _db.OrganizationMemberships.SingleAsync(m => m.UserId == "usr-2")).EmployeeNumber = "E-002";
        await _db.SaveChangesAsync();
        var run = await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();
        SignInAs("usr-1");
        await _passwords.GetMineAsync();
        Assert.True((await _passwords.ChangeMineAsync("aisyahs-new-one")).Ok);
        var aisyahsEntry = Assert.Single((await _passwords.GetMyHistoryAsync())!).Id;

        SignInAs("usr-2");
        Assert.False((await _passwords.GetMyPreviousAsync(aisyahsEntry)).Ok);

        SignInAs("usr-admin");
        Assert.Null(await _passwords.HistoryOnRunAsync(run.Id, "someone-else"));
        Assert.Single((await _passwords.HistoryOnRunAsync(run.Id, aisyah.Id))!);
        Assert.True((await _passwords.RevealPreviousAsync(run.Id, aisyah.Id, aisyahsEntry)).Ok);
        var entry = Assert.Single(_audit.Written, e => e.Action == AuditActions.PayrollPayslipPasswordHistoryReveal);
        Assert.Contains("Aisyah Binti Rahman", entry.Summary);
    }

    // From a run's page, only someone on that run.
    [Fact]
    public async Task SomeoneNotOnTheRun_IsNotFound()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);
        await LockPayslipsAsync();

        Assert.False((await _passwords.RevealAsync(run.Id, "someone-else")).Ok);
        Assert.False((await _passwords.ResetAsync(run.Id, "someone-else")).Ok);
        Assert.DoesNotContain(_audit.Written, e => e.Action == AuditActions.PayrollPayslipPasswordReset);
    }

    // Saving the password setting is not a payroll input: drafts stay fresh.
    [Fact]
    public async Task LockingPayslips_DoesNotMakeADraftStale()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await GeneratedRunAsync(2026, 1);

        await LockPayslipsAsync();

        Assert.Null((await _db.PayrollRuns.SingleAsync(r => r.Id == run.Id)).LastMutatedAt);
    }

    // Every document carries the previous system's file name, so an admin's
    // folders and the payslips already emailed to staff line up with it.
    [Fact]
    public async Task Documents_AreNamedAsThePreviousSystemNamedThem()
    {
        AddEmployee("usr-1", "Aisyah Binti Rahman");
        var run = await SubmittedRunAsync(2026, 1);

        Assert.Equal("Payroll_Summary_January_2026.pdf",
            (await _statutory.RenderSummaryPdfAsync(run.Id)).FileName);
        Assert.Equal("Payroll_Summary_January_2026.xlsx",
            (await _statutory.RenderSummaryXlsxAsync(run.Id)).FileName);
        Assert.Equal("Payment_Schedule_January_2026.pdf",
            (await _statutory.RenderPaymentSchedulePdfAsync(run.Id)).FileName);
        Assert.Equal("PCB_Calculation_Details_January_2026.pdf",
            (await _statutory.RenderPcbDetailsPdfAsync(run.Id)).FileName);

        var zip = await _statutory.RenderAllPayslipsZipAsync(run.Id);
        Assert.Equal("Payslips_2026_01_All.zip", zip.FileName);

        // {employeeId}_{name, whitespace → _}_{MM-YYYY}.pdf
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip.Content!));
        Assert.Equal("E-001_Aisyah_Binti_Rahman_01-2026.pdf", Assert.Single(archive.Entries).FullName);

        var profileId = (await _db.Payslips.SingleAsync()).EmployeeProfileId;
        Assert.Equal("E-001_Aisyah_Binti_Rahman_01-2026.pdf",
            (await _statutory.RenderPayslipPdfAsync(run.Id, profileId)).FileName);
    }

    // The annual forms declare the whole January–December year. As in the
    // previous system, none is produced until all twelve months are approved
    // — a return built on part of the year would under-declare.
    [Fact]
    public async Task AnnualForms_AreRefusedUntilEveryMonthIsApproved()
    {
        AddEmployee("usr-1", "Aisyah");
        for (var month = 1; month <= 3; month++) await SubmittedRunAsync(2026, month);

        var payload = await _annual.LoadAsync(2026);
        Assert.False(payload.CanGenerate);
        Assert.Equal([1, 2, 3], payload.SubmittedMonths);
        Assert.Equal(9, payload.MissingMonths.Count);

        // Every return that declares the whole year. PCB 2(II) is a statement
        // of deductions so far and is issued mid-year (Pcb2Bulk_IsProducedMidYear).
        foreach (var kind in Enum.GetValues<PayrollAnnualReportKind>()
                     .Where(k => PayrollAnnualReports.All[k].RequiresFullYear))
        {
            var result = await _annual.RenderAsync(kind, 2026);
            Assert.False(result.Ok);
            Assert.Contains("3/12", result.Error!);
            Assert.Contains("Apr", result.Error!);
        }
    }

    // PCB 2(II) and the mid-year LHDN forms read the year so far, month by
    // month — only the months actually approved, and each month's own PCB.
    [Fact]
    public async Task TheYearSoFar_IsBrokenDownByApprovedMonth()
    {
        AddEmployee("usr-1", "Aisyah");
        for (var month = 1; month <= 3; month++) await SubmittedRunAsync(2026, month);

        var row = Assert.Single((await _annual.LoadAsync(2026)).Employees);

        Assert.Equal([1, 2, 3], row.Months.Select(m => m.Month));
        Assert.Equal(row.TotalPcb, row.Months.Sum(m => m.Pcb));
    }

    // Form EA A2 is the job at the END of the year, whichever order the runs load
    // in. An imported month records no title, so it never blanks one.
    [Fact]
    public async Task TheJobTitle_IsTheLatestOneRecorded()
    {
        AddEmployee("usr-1", "Aisyah");
        for (var month = 1; month <= 3; month++) await SubmittedRunAsync(2026, month);

        async Task<string?> TitleAsync(params string?[] byMonth)
        {
            for (var month = 1; month <= 3; month++)
            {
                var run = await _db.PayrollRuns.SingleAsync(r => r.PeriodMonth == month);
                (await _db.Payslips.SingleAsync(p => p.PayrollRunId == run.Id)).SnapshotPosition = byMonth[month - 1];
            }
            await _db.SaveChangesAsync();
            return Assert.Single((await _annual.LoadAsync(2026)).Employees).JobTitle;
        }

        Assert.Equal("Manager", await TitleAsync("Executive", "Executive", "Manager"));
        Assert.Equal("Manager", await TitleAsync(null, "Manager", null));

        // A whole year imported: the employee's present title.
        (await _db.OrganizationMemberships.SingleAsync()).JobTitle = "Director";
        Assert.Equal("Director", await TitleAsync(null, null, null));
    }

    // CP8D fields 5 and 6 read the employee's recorded terms: a contract
    // employee files as status 3 with their contract end; someone with
    // nothing recorded files as permanent, retiring at 60.
    [Fact]
    public async Task Cp8d_ReadsTheProfilesEmploymentStatusAndContractEnd()
    {
        var contract = AddEmployee("usr-1", "Aisyah");
        contract.EmploymentStatus = EmploymentStatus.CONTRACT;
        contract.ContractEndDate = new DateTime(2027, 6, 30);
        AddEmployee("usr-2", "Tan");
        await _db.SaveChangesAsync();
        for (var month = 1; month <= 12; month++) await SubmittedRunAsync(2026, month);

        var file = await _annual.RenderAsync(PayrollAnnualReportKind.CP8D_EMPLOYEE_TXT, 2026);
        Assert.True(file.Ok, file.Error);
        var rows = System.Text.Encoding.UTF8.GetString(file.Content!)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(r => r.Split('|'))
            .ToDictionary(c => c[0]);

        Assert.Equal("3", rows["AISYAH"][4]);
        Assert.Equal("30-06-2027", rows["AISYAH"][5]);
        Assert.Equal("2", rows["TAN"][4]);
        Assert.Equal("15-06-2050", rows["TAN"][5]);   // born 15 Jun 1990, retires at 60
    }

    // PCB 2(II) is a statement of what has been deducted SO FAR, issued on
    // request mid-year — it must not wait for December like the returns do.
    [Fact]
    public async Task Pcb2Bulk_IsProducedMidYear()
    {
        AddEmployee("usr-1", "Aisyah");
        for (var month = 1; month <= 3; month++) await SubmittedRunAsync(2026, month);

        Assert.False((await _annual.RenderAsync(PayrollAnnualReportKind.FORM_EA_BULK_PDF, 2026)).Ok);
        Assert.True((await _annual.RenderAsync(PayrollAnnualReportKind.PCB2II_BULK_PDF, 2026)).Ok);
    }

    // ─── Several runs in one month, one per group ───────────────────────
    //
    // A month can be paid in more than one run — one per staff group — but a
    // person is paid in only one of them. Everything that used to ask "is
    // this month done?" now asks it about the person's own run.

    // A run for just these people, beside whatever else the month holds.
    // Built directly: opening a second run in a month isn't offered yet.
    private Task<PayrollRun> GroupRunAsync(int year, int month, params EmployeeProfile[] people) =>
        NamedRunAsync(year, month, null, people);

    private async Task<PayrollRun> NamedRunAsync(int year, int month, string? name, params EmployeeProfile[] people)
    {
        var number = _db.PayrollRuns.Count(r => r.PeriodYear == year && r.PeriodMonth == month) + 1;
        var run = await _runs.AddAsync(new PayrollRun
        {
            PeriodYear = year, PeriodMonth = month, Name = name, RunNumber = number,
        });
        await new PayrollRunMemberRepository(_db).ReplaceForRunAsync(run, people.Select(p => p.Id));
        Assert.True((await _service.GenerateAsync(run.Id)).Ok);
        return run;
    }

    private async Task SubmitAsync(string runId)
    {
        var sent = await _service.SubmitForApprovalAsync(runId);
        Assert.True(sent.Ok, sent.Error);
        Assert.True((await _service.ApproveAsync(runId)).Ok);
    }

    // Each payslip and roster row carries its month, which is what lets the
    // database refuse a second one for the same person.
    [Fact]
    public async Task PayslipsAndRosters_CarryTheirMonth_AndAreUniquePerPersonPerMonth()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var run = await GroupRunAsync(2026, 3, aisyah);

        var payslip = Assert.Single(await _payslips.GetForRunAsync(run.Id));
        Assert.Equal((2026, 3), (payslip.PeriodYear, payslip.PeriodMonth));
        var member = Assert.Single(_db.PayrollRunMembers);
        Assert.Equal((2026, 3), (member.PeriodYear, member.PeriodMonth));

        string[] key = ["OrganizationId", "PeriodYear", "PeriodMonth", "EmployeeProfileId"];
        foreach (var type in new[] { typeof(Payslip), typeof(PayrollRunMember) })
        {
            Assert.Contains(_db.Model.FindEntityType(type)!.GetIndexes(),
                i => i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual(key));
        }
    }

    // Left behind, a deleted run's roster would still say "this person is
    // on a run this month".
    [Fact]
    public async Task DeletingADraft_ClearsItsRoster()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var run = await GroupRunAsync(2026, 3, aisyah);

        Assert.True((await _service.DeleteDraftAsync(run.Id)).Ok);

        Assert.Empty(_db.PayrollRunMembers);
        Assert.Empty(_db.Payslips);
    }

    // Months are still submitted in order — but per person. One group's
    // January sitting in approval must not hold up another group's February.
    [Fact]
    public async Task SubmitForApprovalAsync_OnlyWaitsForTheMonthBeforeOfItsOwnPeople()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var janAisyah = await GroupRunAsync(2026, 1, aisyah);
        await GroupRunAsync(2026, 1, tan);   // Tan's January stays a draft
        await SubmitAsync(janAisyah.Id);

        var febAisyah = await GroupRunAsync(2026, 2, aisyah);
        var febTan = await GroupRunAsync(2026, 2, tan);

        Assert.True((await _service.SubmitForApprovalAsync(febAisyah.Id)).Ok);
        var refused = await _service.SubmitForApprovalAsync(febTan.Id);
        Assert.False(refused.Ok);
        Assert.Contains("January 2026", refused.Error);
    }

    // The year's forms wait until a month is final for EVERYONE: one group
    // approved and another still a draft is not a finished month.
    [Fact]
    public async Task TheYear_CountsAMonthOnlyOnceEveryRunInItIsApproved()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var forAisyah = await GroupRunAsync(2026, 1, aisyah);
        var forTan = await GroupRunAsync(2026, 1, tan);
        await SubmitAsync(forAisyah.Id);

        var partly = await _annual.LoadAsync(2026);
        Assert.Empty(partly.SubmittedMonths);
        Assert.Equal([1], partly.RunMonths);
        Assert.Equal(0, Assert.Single(await _annual.GetEmployeeEaYearsAsync(aisyah.Id)).ApprovedMonths);

        await SubmitAsync(forTan.Id);

        Assert.Equal([1], (await _annual.LoadAsync(2026)).SubmittedMonths);
        Assert.Equal(1, Assert.Single(await _annual.GetEmployeeEaYearsAsync(aisyah.Id)).ApprovedMonths);
    }

    // Each run is paid to LHDN on its own, with its own receipt. A person's
    // PCB 2(II) quotes the receipt of the run they were actually paid in.
    [Fact]
    public async Task LhdnReceipts_FollowTheRunEachPersonWasPaidIn()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var forAisyah = await GroupRunAsync(2026, 1, aisyah);
        var forTan = await GroupRunAsync(2026, 1, tan);
        await SubmitAsync(forAisyah.Id);
        await SubmitAsync(forTan.Id);
        await _service.SetLhdnReceiptsAsync(forAisyah.Id, new SetLhdnReceiptsDto { PcbReceiptNo = "RCPT-A" });
        await _service.SetLhdnReceiptsAsync(forTan.Id, new SetLhdnReceiptsDto { PcbReceiptNo = "RCPT-T" });

        var rows = (await _annual.LoadAsync(2026)).Employees.ToDictionary(e => e.EmployeeProfileId);

        Assert.Equal("RCPT-A", Assert.Single(rows[aisyah.Id].Months).Receipt!.PcbReceiptNo);
        Assert.Equal("RCPT-T", Assert.Single(rows[tan.Id].Months).Receipt!.PcbReceiptNo);
    }

    // Reverting a month takes back the later months that read its
    // year-to-date — per person, so only the later runs sharing its people.
    [Fact]
    public async Task Revert_CascadesOnlyToLaterRunsSharingItsPeople()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var janA = await NamedRunAsync(2026, 1, null, aisyah);
        var janT = await NamedRunAsync(2026, 1, "Workers", tan);
        await SubmitAsync(janA.Id);
        await SubmitAsync(janT.Id);
        var febA = await NamedRunAsync(2026, 2, null, aisyah);
        var febT = await NamedRunAsync(2026, 2, "Workers", tan);
        await SubmitAsync(febA.Id);
        await SubmitAsync(febT.Id);

        Assert.Equal(["February 2026"], await _service.GetRevertImpactAsync(janA.Id));
        var result = await _service.RevertToDraftAsync(janA.Id);

        Assert.True(result.Ok);
        Assert.Equal(PayrollRunStatus.DRAFT, (await _runs.GetByIdAsync(febA.Id))!.Status);
        Assert.Equal(PayrollRunStatus.SUBMITTED, (await _runs.GetByIdAsync(febT.Id))!.Status);
        Assert.Equal(PayrollRunStatus.SUBMITTED, (await _runs.GetByIdAsync(janT.Id))!.Status);
    }

    // Two runs in a month never hand out the same file name. The month's
    // unnamed first run keeps the names it always had.
    [Fact]
    public async Task ANamedRunsFiles_CarryItsName()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var first = await NamedRunAsync(2026, 1, null, aisyah);
        var workers = await NamedRunAsync(2026, 1, "Site Workers", tan);
        await SubmitAsync(first.Id);
        await SubmitAsync(workers.Id);
        _db.PayrollCompanyInfos.Single().EmployerTin = "E2481379160";   // the CP39 header refuses a placeholder
        await _db.SaveChangesAsync();

        Assert.Equal("Payroll_Summary_January_2026.pdf", (await _statutory.RenderSummaryPdfAsync(first.Id)).FileName);
        Assert.Equal("Payroll_Summary_January_2026_SiteWorkers.pdf",
            (await _statutory.RenderSummaryPdfAsync(workers.Id)).FileName);

        var pcbFirstFile = await _statutory.RenderPcbTxtAsync(first.Id);
        Assert.True(pcbFirstFile.Ok, pcbFirstFile.Error);
        var pcbFirst = pcbFirstFile.FileName!;
        var pcbWorkers = (await _statutory.RenderPcbTxtAsync(workers.Id)).FileName!;
        Assert.Equal(pcbFirst.Replace(".txt", "SiteWorkers.txt"), pcbWorkers);
        Assert.Matches("^[A-Za-z0-9]+\\.txt$", pcbWorkers);   // e-PCB takes letters and digits only

        var epf = (await _statutory.RenderEpfCsvAsync(workers.Id)).FileName!;
        Assert.EndsWith("_SiteWorkers.csv", epf);
        Assert.NotEqual((await _statutory.RenderEpfCsvAsync(first.Id)).FileName, epf);
    }

    // The exception: a bank upload. Its name is read by the bank's portal, and
    // Public Bank refused "…PR17112601Workers.xlsx". The second run takes PB's
    // own day sequence instead, so the two files still differ.
    [Fact]
    public async Task ANamedRunsBankFile_KeepsTheBanksOwnName()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        foreach (var person in new[] { aisyah, tan })
        {
            person.BankName = "Public Bank";
            person.BankAccountNumber = "4123456789";
            person.BankAccountHolderName = "Holder";
        }
        var settings = _db.PayrollSettings.SingleOrDefault();
        if (settings is null)
        {
            settings = new PayrollSettings { OrganizationId = "org-1" };
            _db.PayrollSettings.Add(settings);
        }
        settings.PayrollBankName = "Public Bank Berhad";
        settings.EcpPayorAccountNo = "3161234567";
        await _db.SaveChangesAsync();

        var first = await NamedRunAsync(2026, 1, null, aisyah);
        var workers = await NamedRunAsync(2026, 1, "Site Workers", tan);
        await SubmitAsync(first.Id);
        await SubmitAsync(workers.Id);

        var payDay = new DateTime(2026, 1, 30);
        var firstFile = await _statutory.RenderBankFileAsync(first.Id, payDay);
        var workersFile = await _statutory.RenderBankFileAsync(workers.Id, payDay);

        Assert.True(firstFile.Ok, firstFile.Error);
        Assert.True(workersFile.Ok, workersFile.Error);
        Assert.Equal("3161234567PR30012601.xlsx", firstFile.FileName);
        Assert.Equal("3161234567PR30012602.xlsx", workersFile.FileName);
    }

    // Some of a month's runs filed as one: three runs, two of them to KWSP /
    // PERKESO / LHDN in one upload. Each person once, the third run left out,
    // and a name that can't be taken for either run's own file.
    [Fact]
    public async Task ChosenRuns_FileAsOneSubmission_WithEachPersonOnce()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var lim = AddEmployee("usr-3", "Lim");
        // On the EPF file only with an EPF number.
        aisyah.EpfNumber = "11111111";
        tan.EpfNumber = "22222222";
        lim.EpfNumber = "33333333";
        await _db.SaveChangesAsync();
        var first = await NamedRunAsync(2026, 1, null, aisyah);
        var workers = await NamedRunAsync(2026, 1, "Site Workers", tan);
        var office = await NamedRunAsync(2026, 1, "Office", lim);
        foreach (var run in new[] { first, workers, office }) await SubmitAsync(run.Id);
        _db.PayrollCompanyInfos.Single().EmployerTin = "E2481379160";   // the CP39 header refuses a placeholder
        await _db.SaveChangesAsync();

        string[] chosen = [first.Id, workers.Id];
        var epf = await _statutory.RenderCombinedFileAsync(2026, 1, chosen, "epf");
        Assert.True(epf.Ok, epf.Error);
        Assert.EndsWith("_Run1_SiteWorkers.csv", epf.FileName);
        var csv = System.Text.Encoding.UTF8.GetString(epf.Content!);
        Assert.Contains("AISYAH", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TAN", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LIM", csv, StringComparison.OrdinalIgnoreCase);

        // The same rows as the two runs' own files, together.
        var alone = System.Text.Encoding.UTF8.GetString((await _statutory.RenderEpfCsvAsync(workers.Id)).Content!);
        var tanRow = alone.Split('\n').Single(l => l.Contains("TAN", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tanRow, csv);

        var pcb = await _statutory.RenderCombinedFileAsync(2026, 1, chosen, "pcb");
        Assert.True(pcb.Ok, pcb.Error);
        Assert.Matches("^[A-Za-z0-9]+Run1SiteWorkers\\.txt$", pcb.FileName!);   // e-PCB: letters and digits only

        var zip = await _statutory.RenderCombinedStatutoryZipAsync(2026, 1, chosen);
        Assert.True(zip.Ok, zip.Error);
        Assert.Equal("Statutory_January_2026_Run1_SiteWorkers.zip", zip.FileName);
        Assert.Contains("epf", zip.Included);
        Assert.Contains("pcb", zip.Included);
    }

    // The summary of the runs filed together: only their people, named after
    // them, and watermarked while one is still a draft.
    [Fact]
    public async Task ChosenRuns_HaveTheirOwnCombinedSummary()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var lim = AddEmployee("usr-3", "Lim");
        var first = await NamedRunAsync(2026, 1, null, aisyah);
        var workers = await NamedRunAsync(2026, 1, "Site Workers", tan);
        var office = await NamedRunAsync(2026, 1, "Office", lim);
        await SubmitAsync(first.Id);

        string[] chosen = [first.Id, workers.Id];
        var draft = await _statutory.RenderCombinedSummaryAsync(2026, 1, chosen, xlsx: false);
        Assert.True(draft.Ok, draft.Error);
        Assert.Equal("Payroll_Summary_January_2026_Run1_SiteWorkers_DRAFT.pdf", draft.FileName);

        await SubmitAsync(workers.Id);
        var xlsx = await _statutory.RenderCombinedSummaryAsync(2026, 1, chosen, xlsx: true);
        Assert.True(xlsx.Ok, xlsx.Error);
        Assert.Equal("Payroll_Summary_January_2026_Run1_SiteWorkers.xlsx", xlsx.FileName);
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(xlsx.Content!));
        var text = string.Join("|", book.Worksheets.SelectMany(w => w.CellsUsed()).Select(c => c.GetString()));
        Assert.Contains("AISYAH", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TAN", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LIM", text, StringComparison.OrdinalIgnoreCase);

        Assert.False((await _statutory.RenderCombinedSummaryAsync(2026, 1, [first.Id], xlsx: false)).Ok);

        // A chosen run with nothing in it yet is refused by name, never
        // quietly left out of a file named after it.
        var empty = await _runs.AddAsync(new PayrollRun { PeriodYear = 2026, PeriodMonth = 1, Name = "Casual", RunNumber = 4 });
        var refused = await _statutory.RenderCombinedSummaryAsync(2026, 1, [first.Id, empty.Id], xlsx: false);
        Assert.False(refused.Ok);
        Assert.Contains("Casual", refused.Error);
        // The whole month's summary is unchanged.
        Assert.Equal("Payroll_Summary_January_2026_All_Runs_DRAFT.pdf",
            (await _statutory.RenderMonthSummaryAsync(2026, 1, xlsx: false)).FileName);
        _ = office;
    }

    [Fact]
    public async Task CombiningRefuses_ADraft_AnotherMonth_OrFewerThanTwo()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var lim = AddEmployee("usr-3", "Lim");
        var first = await NamedRunAsync(2026, 1, null, aisyah);
        var draft = await NamedRunAsync(2026, 1, "Workers", tan);
        await SubmitAsync(first.Id);
        var february = await NamedRunAsync(2026, 2, null, lim);
        await SubmitAsync(february.Id);

        var withDraft = await _statutory.RenderCombinedFileAsync(2026, 1, [first.Id, draft.Id], "epf");
        Assert.False(withDraft.Ok);
        Assert.Contains("Workers", withDraft.Error);
        Assert.Contains("not been approved", withDraft.Error);

        var otherMonth = await _statutory.RenderCombinedFileAsync(2026, 1, [first.Id, february.Id], "epf");
        Assert.False(otherMonth.Ok);
        Assert.Contains("same month", otherMonth.Error);

        var one = await _statutory.RenderCombinedFileAsync(2026, 1, [first.Id, first.Id], "epf");
        Assert.False(one.Ok);
        Assert.Contains("at least two", one.Error);

        Assert.False((await _statutory.RenderCombinedFileAsync(2026, 1, [first.Id, draft.Id], "bank-file")).Ok);
    }

    // The month as a whole, for checking a split month: one summary across
    // its runs, watermarked while any of them is still a draft.
    [Fact]
    public async Task TheMonthSummary_CoversEveryRun_AndWaitsForAllToBeApproved()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var tan = AddEmployee("usr-2", "Tan");
        var first = await NamedRunAsync(2026, 1, null, aisyah);
        var workers = await NamedRunAsync(2026, 1, "Workers", tan);
        await SubmitAsync(first.Id);

        var partly = await _statutory.RenderMonthSummaryAsync(2026, 1, xlsx: false);
        Assert.True(partly.Ok, partly.Error);
        Assert.Equal("Payroll_Summary_January_2026_All_Runs_DRAFT.pdf", partly.FileName);

        await SubmitAsync(workers.Id);
        var whole = await _statutory.RenderMonthSummaryAsync(2026, 1, xlsx: true);
        Assert.True(whole.Ok, whole.Error);
        Assert.Equal("Payroll_Summary_January_2026_All_Runs.xlsx", whole.FileName);

        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(whole.Content!));
        var text = string.Join("|", book.Worksheets.SelectMany(w => w.CellsUsed()).Select(c => c.GetString()));
        Assert.Contains("AISYAH", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TAN", text, StringComparison.OrdinalIgnoreCase);
    }

    // An imported month is the previous system's history. Reverting it would
    // leave the year-to-date with a hole and cascade through later months; it
    // is corrected by importing it again instead.
    [Fact]
    public async Task AnImportedMonth_CannotBeRevertedToDraft()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync(2026, 1);
        var stored = await _runs.GetByIdAsync(run.Id);
        stored!.Source = PayrollRunSource.IMPORTED;
        await _db.SaveChangesAsync();

        Assert.Empty(await _service.GetRevertImpactAsync(run.Id));
        var result = await _service.RevertToDraftAsync(run.Id);

        Assert.False(result.Ok);
        Assert.Contains("Import earlier payroll", result.Error);
        Assert.Equal(PayrollRunStatus.SUBMITTED, (await _runs.GetByIdAsync(run.Id))!.Status);
    }

    // An imported month later than a computed one (a company that ran January
    // here, then imported February from its old system) is not pulled back by
    // reverting January — its figures were typed in, not computed off it — and
    // payroll can never be run on an imported month.
    [Fact]
    public async Task RevertingAnEarlierMonth_LeavesALaterImportedMonthApproved()
    {
        AddEmployee("usr-1", "Aisyah");
        var january = await SubmittedRunAsync(2026, 1);
        var february = await SubmittedRunAsync(2026, 2);
        var march = await SubmittedRunAsync(2026, 3);
        (await _runs.GetByIdAsync(february.Id))!.Source = PayrollRunSource.IMPORTED;
        await _db.SaveChangesAsync();

        Assert.Equal(["March 2026"], await _service.GetRevertImpactAsync(january.Id));
        Assert.True((await _service.RevertToDraftAsync(january.Id)).Ok);

        Assert.Equal(PayrollRunStatus.SUBMITTED, (await _runs.GetByIdAsync(february.Id))!.Status);
        Assert.Equal(PayrollRunStatus.DRAFT, (await _runs.GetByIdAsync(march.Id))!.Status);

        // Even a draft imported month (however it got there) can't be re-run.
        var imported = (await _runs.GetByIdAsync(february.Id))!;
        imported.Status = PayrollRunStatus.DRAFT;
        await _db.SaveChangesAsync();
        Assert.False((await _service.GenerateAsync(february.Id)).Ok);
    }

    // ─── LHDN receipts ──────────────────────────────────────────────────

    [Fact]
    public async Task LhdnReceipts_AreRecordedOnAnApprovedMonth_AndReachTheYear()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync(2026, 1);

        var result = await _service.SetLhdnReceiptsAsync(run.Id, new SetLhdnReceiptsDto
        {
            PcbReceiptNo = "  CP39-202601-88812 ",
            PcbReceiptDate = new DateTime(2026, 2, 12, 15, 30, 0),
            Cp38ReceiptNo = "",
        });

        Assert.True(result.Ok);
        Assert.Equal("CP39-202601-88812", result.Run!.PcbReceiptNo);
        Assert.Equal(new DateTime(2026, 2, 12), result.Run.PcbReceiptDate);
        Assert.Null(result.Run.Cp38ReceiptNo);   // blank clears it
        Assert.True(_audit.Recorded(AuditActions.PayrollRunLhdnReceipts));

        var receipts = (await _annual.LoadAsync(2026)).Receipts[1];
        Assert.Equal("CP39-202601-88812", receipts.PcbReceiptNo);
    }

    // A receipt is for money already paid, so a month that is not filed yet
    // cannot have one — and recording it must not make the run stale.
    [Fact]
    public async Task LhdnReceipts_AreRefusedBeforeApproval_AndNeverMakeARunStale()
    {
        AddEmployee("usr-1", "Aisyah");
        var filed = await SubmittedRunAsync(2026, 1);
        var draft = await GeneratedRunAsync(2026, 2);

        var refused = await _service.SetLhdnReceiptsAsync(draft.Id, new SetLhdnReceiptsDto { PcbReceiptNo = "X" });
        Assert.False(refused.Ok);
        Assert.NotNull(refused.Error);

        var saved = await _service.SetLhdnReceiptsAsync(filed.Id, new SetLhdnReceiptsDto { PcbReceiptNo = "X" });
        Assert.False(saved.Run!.IsStale);
        Assert.Null((await _runs.GetByIdAsync(filed.Id))!.LastMutatedAt);
    }

    [Fact]
    public async Task AnnualForms_AreProducedOnceTheWholeYearIsApproved()
    {
        AddEmployee("usr-1", "Aisyah");
        for (var month = 1; month <= 12; month++) await SubmittedRunAsync(2026, month);

        Assert.True((await _annual.LoadAsync(2026)).CanGenerate);
        Assert.True((await _annual.RenderAsync(PayrollAnnualReportKind.FORM_EA_BULK_PDF, 2026)).Ok);
    }

    // Reverting takes the month back to draft, so the files it could produce
    // go away with it — otherwise a reverted run keeps handing out figures
    // that are no longer filed.
    [Fact]
    public async Task Files_StopAgainAfterARevert()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync();
        Assert.True((await _service.RevertToDraftAsync(run.Id)).Ok);

        Assert.False((await _statutory.RenderPaymentSchedulePdfAsync(run.Id)).Ok);
        Assert.False((await _statutory.RenderEpfCsvAsync(run.Id)).Ok);
        // The summary stays available, but as a draft again.
        Assert.EndsWith("_DRAFT.pdf", (await _statutory.RenderSummaryPdfAsync(run.Id)).FileName);
    }

    // ─── Submitting for approval ────────────────────────────────────────

    [Fact]
    public async Task SubmitForApprovalAsync_MovesADraftToPendingAndRecordsWho()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        _currentUser.UserId = "usr-proposer";

        var result = await _service.SubmitForApprovalAsync(run.Id);

        Assert.True(result.Ok);
        Assert.Equal(PayrollRunStatus.PENDING_APPROVAL, result.Run!.Status);
        Assert.Equal("usr-proposer", result.Run.SubmittedForApprovalById);
        Assert.NotNull(result.Run.SubmittedForApprovalAt);
        // Not live yet — that is the approver's step.
        Assert.Null(result.Run.SubmittedAt);
        Assert.True(_audit.Recorded(AuditActions.PayrollRunSubmitForApproval));
    }

    // Usually means Generate was never pressed. Filing an empty month is not a
    // thing anyone means to do.
    [Fact]
    public async Task SubmitForApprovalAsync_RefusesARunWithNoPayslips()
    {
        var created = await _service.CreateAsync(
            new CreatePayrollRunDto { PeriodYear = 2026, PeriodMonth = 1 });

        var result = await _service.SubmitForApprovalAsync(created.Run!.Id);

        Assert.False(result.Ok);
        Assert.Contains("Run payroll", result.Error);
    }

    // The inputs moved after the payslips were built, so the figures about to
    // be filed are not the ones the inputs now imply.
    [Fact]
    public async Task SubmitForApprovalAsync_RefusesAStaleDraft()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        // Exactly what an adjustment save does.
        await _runs.MarkMutatedAsync(run.Id);

        var result = await _service.SubmitForApprovalAsync(run.Id);

        Assert.False(result.Ok);
        Assert.Contains("Re-run payroll", result.Error);
        Assert.Equal(profile.Id, Assert.Single(await _payslips.GetForRunAsync(run.Id)).EmployeeProfileId);
    }

    // ---- A dated input changes while the run is locked ----
    //
    // Unpaid leave cancelled (or OT approved) for a month whose run is awaiting
    // approval or already approved. Nothing changes for that run as it stands —
    // approval goes ahead, a filed run is left alone — but the moment it is
    // back in draft it must say "re-run", because its payslips predate it.

    private Task UnpaidLeaveCancelledIn(int year, int month) =>
        new PayrollDraftStaleness(
                _runs, _currentUser,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PayrollDraftStaleness>.Instance)
            .MarkDraftsCoveringAsync(new DateTime(year, month, 10), new DateTime(year, month, 11));

    private async Task<bool> IsStale(string runId) => (await _service.GetAsync(runId))!.Run.IsStale;

    [Fact]
    public async Task LeaveCancelledWhilePending_NotStaleUntilSentBack_ThenNeedsARerun()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);

        await UnpaidLeaveCancelledIn(2026, 1);
        Assert.False(await IsStale(run.Id));   // awaiting approval: nothing shown

        Assert.True((await _service.RejectAsync(run.Id, "Check the leave")).Ok);

        Assert.True(await IsStale(run.Id));
        var resubmit = await _service.SubmitForApprovalAsync(run.Id);
        Assert.False(resubmit.Ok);
        Assert.Contains("Re-run payroll", resubmit.Error);
    }

    [Fact]
    public async Task LeaveCancelledWhilePending_ApprovalStillGoesAhead_AndTheFiledRunIsLeftAlone()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);

        await UnpaidLeaveCancelledIn(2026, 1);

        Assert.True((await _service.ApproveAsync(run.Id)).Ok);
        Assert.False(await IsStale(run.Id));
    }

    [Fact]
    public async Task LeaveCancelledAfterApproval_FlagsTheRunOnceRevertedToDraft()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync();

        await UnpaidLeaveCancelledIn(2026, 1);
        Assert.False(await IsStale(run.Id));   // filed: left as it is

        Assert.True((await _service.RevertToDraftAsync(run.Id)).Ok);

        Assert.True(await IsStale(run.Id));
    }

    [Fact]
    public async Task LeaveCancelledInAnotherMonth_DoesNotFlagThisRunOnRevert()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync();

        await UnpaidLeaveCancelledIn(2026, 3);
        Assert.True((await _service.RevertToDraftAsync(run.Id)).Ok);

        Assert.False(await IsStale(run.Id));
    }

    [Fact]
    public async Task SubmitForApprovalAsync_AcceptsARunRegeneratedAfterTheChange()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        await _runs.MarkMutatedAsync(run.Id);

        // Generation is what reconciles the payslips with their inputs.
        await _service.GenerateAsync(run.Id);

        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);
    }

    // Deductions larger than someone's pay is a data-entry mistake far more
    // often than a real month — and once submitted the payslip is immutable.
    [Fact]
    public async Task SubmitForApprovalAsync_RefusesWhenAnyoneTakesHomeLessThanNothing()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 2000m);
        AddEmployee("usr-2", "Bala");
        var run = await GeneratedRunAsync();

        // A deduction that swallows the whole salary.
        _db.PayrollRunAdjustments.Add(new PayrollRunAdjustment
        {
            OrganizationId = "org-1",
            PayrollRunId = run.Id,
            EmployeeProfileId = profile.Id,
            ManualLineItemsJson =
                """[{"category":"deduct_advance","label":"Advance","amount":9000}]""",
        });
        await _db.SaveChangesAsync();
        await _service.GenerateAsync(run.Id);

        var result = await _service.SubmitForApprovalAsync(run.Id);

        Assert.False(result.Ok);
        // Names the person, so the admin knows whose row to fix.
        Assert.Contains("Aisyah", result.Error);
    }

    // A RM 0 base salary is a real month (a director paid nothing), and the
    // previous system submitted it — only a NEGATIVE net pay is refused.
    [Fact]
    public async Task SubmitForApprovalAsync_AllowsSomeoneOnARm0Salary()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 0m);
        AddEmployee("usr-2", "Bala");
        var run = await GeneratedRunAsync();

        var result = await _service.SubmitForApprovalAsync(run.Id);

        Assert.True(result.Ok, result.Error);
    }

    // ---- Chronology ----
    //
    // YTD is read off SUBMITTED runs only, and a payslip snapshot cannot be
    // edited after the fact. Submitting out of order freezes the later month
    // against a year-to-date that was never true.

    [Fact]
    public async Task SubmitForApprovalAsync_RefusesWhileTheMonthBeforeIsStillADraft()
    {
        AddEmployee("usr-1", "Aisyah");
        await GeneratedRunAsync(2026, 1);
        var february = await GeneratedRunAsync(2026, 2);

        var result = await _service.SubmitForApprovalAsync(february.Id);

        Assert.False(result.Ok);
        Assert.Contains("January 2026", result.Error);
    }

    // Someone in no run last month (another group's October) can still have
    // an earlier run waiting — November is refused until it's submitted.
    [Fact]
    public async Task SubmitForApprovalAsync_RefusesWhileAnEarlierRunOfItsPeopleIsADraft_EvenSkippingAMonth()
    {
        var ali = AddEmployee("usr-1", "Ali");
        var ben = AddEmployee("usr-2", "Ben");
        await GroupRunAsync(2026, 9, ali);          // Ali's September: still a draft
        var october = await GroupRunAsync(2026, 10, ben);
        await SubmitAsync(october.Id);              // Ben's October, filed
        var november = await GroupRunAsync(2026, 11, ali);

        var result = await _service.SubmitForApprovalAsync(november.Id);

        Assert.False(result.Ok);
        Assert.Contains("September 2026", result.Error);
    }

    // Same when last month has no run at all: January's draft still comes first.
    [Fact]
    public async Task SubmitForApprovalAsync_RefusesWhileAnEarlierRunIsADraft_WithNoRunLastMonth()
    {
        var ali = AddEmployee("usr-1", "Ali");
        await GroupRunAsync(2026, 1, ali);
        var march = await GroupRunAsync(2026, 3, ali);

        var result = await _service.SubmitForApprovalAsync(march.Id);

        Assert.False(result.Ok);
        Assert.Contains("January 2026", result.Error);
    }

    // The gap case: no January run at all, but the org has submitted earlier
    // months. Skipping January would freeze February against a zero YTD.
    [Fact]
    public async Task SubmitForApprovalAsync_RefusesAGapEvenWithNoRunForTheMonthBefore()
    {
        AddEmployee("usr-1", "Aisyah");
        await SubmittedRunAsync(2025, 12);
        var february = await GeneratedRunAsync(2026, 2);

        var result = await _service.SubmitForApprovalAsync(february.Id);

        Assert.False(result.Ok);
        Assert.Contains("January 2026", result.Error);
    }

    // An org onboarding mid-year has no earlier runs and nothing to skip.
    [Fact]
    public async Task SubmitForApprovalAsync_AllowsAnOrgsVeryFirstRunInAnyMonth()
    {
        AddEmployee("usr-1", "Aisyah");
        var june = await GeneratedRunAsync(2026, 6);

        Assert.True((await _service.SubmitForApprovalAsync(june.Id)).Ok);
    }

    // December → January crosses a year. Comparing months alone would call
    // December "later" than the January that follows it.
    [Fact]
    public async Task SubmitForApprovalAsync_TreatsTheDecemberBeforeAsThePriorMonth()
    {
        AddEmployee("usr-1", "Aisyah");
        await GeneratedRunAsync(2025, 12);
        var january = await GeneratedRunAsync(2026, 1);

        var result = await _service.SubmitForApprovalAsync(january.Id);

        Assert.False(result.Ok);
        Assert.Contains("December 2025", result.Error);
    }

    [Fact]
    public async Task SubmitForApprovalAsync_RefusesARunThatIsNotADraft()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        await _service.SubmitForApprovalAsync(run.Id);

        var again = await _service.SubmitForApprovalAsync(run.Id);

        Assert.False(again.Ok);
        Assert.Contains("already awaiting approval", again.Error);
    }

    // ─── Approving ──────────────────────────────────────────────────────

    // The approver is recorded separately from the proposer: "who put this
    // month's pay live" is a different question from "who prepared it", and an
    // audit asks the first one.
    [Fact]
    public async Task ApproveAsync_RecordsTheApproverApartFromTheProposer()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        _currentUser.UserId = "usr-proposer";
        await _service.SubmitForApprovalAsync(run.Id);

        _currentUser.UserId = "usr-approver";
        var result = await _service.ApproveAsync(run.Id);

        Assert.True(result.Ok);
        Assert.Equal(PayrollRunStatus.SUBMITTED, result.Run!.Status);
        Assert.Equal("usr-approver", result.Run.SubmittedById);
        Assert.Equal("usr-proposer", result.Run.SubmittedForApprovalById);
        Assert.NotNull(result.Run.SubmittedAt);
        Assert.True(_audit.Recorded(AuditActions.PayrollRunApprove));
    }

    [Theory]
    [InlineData(PayrollRunStatus.DRAFT)]
    [InlineData(PayrollRunStatus.SUBMITTED)]
    public async Task ApproveAsync_RefusesAnythingNotAwaitingApproval(PayrollRunStatus status)
    {
        AddEmployee("usr-1", "Aisyah");
        var run = status == PayrollRunStatus.SUBMITTED
            ? await SubmittedRunAsync()
            : await GeneratedRunAsync();

        var result = await _service.ApproveAsync(run.Id);

        Assert.False(result.Ok);
        Assert.Contains("awaiting approval", result.Error);
    }

    // Only SUBMITTED runs feed YTD, so an approval is what makes a month
    // visible to the next one.
    [Fact]
    public async Task ApproveAsync_IsWhatMakesTheMonthCountTowardsYtd()
    {
        AddEmployee("usr-1", "Aisyah");
        var january = await GeneratedRunAsync(2026, 1);

        var beforeApproval = await _payslips.GetYtdByEmployeeAsync(2026, null);
        Assert.Empty(beforeApproval);

        await _service.SubmitForApprovalAsync(january.Id);
        await _service.ApproveAsync(january.Id);

        Assert.NotEmpty(await _payslips.GetYtdByEmployeeAsync(2026, null));
    }

    // ─── Rejecting ──────────────────────────────────────────────────────

    [Fact]
    public async Task RejectAsync_SendsThePendingRunBackWithItsReason()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        await _service.SubmitForApprovalAsync(run.Id);

        var result = await _service.RejectAsync(run.Id, "  Bala's OT looks wrong  ");

        Assert.True(result.Ok);
        Assert.Equal(PayrollRunStatus.DRAFT, result.Run!.Status);
        Assert.Equal("Bala's OT looks wrong", result.Run.ApprovalRejectionReason);
        // The proposal is withdrawn, so who made it is no longer current.
        Assert.Null(result.Run.SubmittedForApprovalById);
        Assert.True(_audit.Recorded(AuditActions.PayrollRunRejectApproval));
    }

    // The reason describes the version that was sent back, not the next one.
    [Fact]
    public async Task SubmitForApprovalAsync_ClearsAPreviousRejectionReason()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        await _service.SubmitForApprovalAsync(run.Id);
        await _service.RejectAsync(run.Id, "wrong");

        var again = await _service.SubmitForApprovalAsync(run.Id);

        Assert.True(again.Ok);
        Assert.Null(again.Run!.ApprovalRejectionReason);
    }

    [Fact]
    public async Task RejectAsync_RefusesARunThatIsNotPending()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        var result = await _service.RejectAsync(run.Id, "nope");

        Assert.False(result.Ok);
    }

    // ─── Reverting ──────────────────────────────────────────────────────

    [Fact]
    public async Task RevertToDraftAsync_PutsASubmittedRunBackAndClearsItsTrail()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync();

        var result = await _service.RevertToDraftAsync(run.Id);

        Assert.True(result.Ok);
        Assert.Equal(PayrollRunStatus.DRAFT, result.Run!.Status);
        Assert.Null(result.Run.SubmittedAt);
        Assert.Null(result.Run.SubmittedById);
        Assert.True(_audit.Recorded(AuditActions.PayrollRunRevertToDraft));
    }

    // THE cascade. February and March carry YTD-cumulative figures computed off
    // January. Reverting January alone would leave them filed against a
    // year-to-date that no longer exists.
    [Fact]
    public async Task RevertToDraftAsync_CascadesToEveryLaterSubmittedMonthThatYear()
    {
        AddEmployee("usr-1", "Aisyah");
        var january = await SubmittedRunAsync(2026, 1);
        await SubmittedRunAsync(2026, 2);
        await SubmittedRunAsync(2026, 3);

        var result = await _service.RevertToDraftAsync(january.Id);

        Assert.True(result.Ok);
        Assert.Equal(["February 2026", "March 2026"], result.AlsoReverted);

        var all = await _service.GetAllAsync();
        Assert.All(all, r => Assert.Equal(PayrollRunStatus.DRAFT, r.Status));
    }

    // A different year's runs do not depend on this one's year-to-date.
    [Fact]
    public async Task RevertToDraftAsync_LeavesTheFollowingYearAlone()
    {
        AddEmployee("usr-1", "Aisyah");
        var december = await SubmittedRunAsync(2025, 12);
        var january = await SubmittedRunAsync(2026, 1);

        var result = await _service.RevertToDraftAsync(december.Id);

        Assert.True(result.Ok);
        Assert.Empty(result.AlsoReverted);

        var stillSubmitted = (await _service.GetAllAsync()).Single(r => r.Id == january.Id);
        Assert.Equal(PayrollRunStatus.SUBMITTED, stillSubmitted.Status);
    }

    // The admin has to be told before confirming, not after.
    [Fact]
    public async Task GetRevertImpactAsync_NamesTheMonthsARevertWouldDragBack()
    {
        AddEmployee("usr-1", "Aisyah");
        var january = await SubmittedRunAsync(2026, 1);
        await SubmittedRunAsync(2026, 2);

        Assert.Equal(["February 2026"], await _service.GetRevertImpactAsync(january.Id));
    }

    [Fact]
    public async Task GetRevertImpactAsync_IsEmptyForADraft()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        Assert.Empty(await _service.GetRevertImpactAsync(run.Id));
    }

    // Reverting exists to let an admin FIX a filed month, so it must stay
    // reachable — including for the payslips and attachments it keeps.
    [Fact]
    public async Task RevertToDraftAsync_KeepsThePayslipsSoTheDraftCanBeEdited()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await SubmittedRunAsync();

        await _service.RevertToDraftAsync(run.Id);

        Assert.Single(await _payslips.GetForRunAsync(run.Id));
    }

    // A status change does not make payslips any more or less current than
    // they were, so it must not touch the staleness flag either way.
    [Fact]
    public async Task StatusChanges_DoNotTouchTheStalenessFlag()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        await _service.SubmitForApprovalAsync(run.Id);
        await _service.ApproveAsync(run.Id);
        await _service.RevertToDraftAsync(run.Id);

        Assert.Null((await _runs.GetByIdAsync(run.Id))!.LastMutatedAt);
    }

    [Fact]
    public async Task RevertToDraftAsync_RefusesARunThatIsNotSubmitted()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        var result = await _service.RevertToDraftAsync(run.Id);

        Assert.False(result.Ok);
        Assert.Contains("Only a submitted run", result.Error);
    }

    // ─── Deleting a draft ───────────────────────────────────────────────

    [Fact]
    public async Task DeleteDraftAsync_RemovesTheRunAndEverythingHangingOffIt()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();

        _db.PayrollRunAdjustments.Add(new PayrollRunAdjustment
        {
            OrganizationId = "org-1",
            PayrollRunId = run.Id,
            EmployeeProfileId = profile.Id,
            OtNormalHours = 4m,
        });
        _db.PayrollRunClaims.Add(new PayrollRunClaim
        {
            OrganizationId = "org-1",
            PayrollRunId = run.Id,
            ClaimId = "clm-1",
            EmployeeProfileId = profile.Id,
            Label = "Taxi",
            Amount = 50m,
        });
        await _db.SaveChangesAsync();

        var result = await _service.DeleteDraftAsync(run.Id);

        Assert.True(result.Ok);
        Assert.Empty(await _service.GetAllAsync());
        Assert.Empty(await _payslips.GetForRunAsync(run.Id));
        Assert.Empty(await _payslips.GetLineItemsForRunAsync(run.Id));
        Assert.Empty(await _adjustments.GetForRunAsync(run.Id));
        Assert.Empty(await _runClaims.GetForRunAsync(run.Id));
        Assert.True(_audit.Recorded(AuditActions.PayrollRunDelete));
    }

    // Deleting the run frees its claims rather than consuming them — the claim
    // itself was never the payroll's to destroy.
    [Fact]
    public async Task DeleteDraftAsync_LeavesTheClaimFreeToAttachElsewhere()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        _db.PayrollRunClaims.Add(new PayrollRunClaim
        {
            OrganizationId = "org-1",
            PayrollRunId = run.Id,
            ClaimId = "clm-1",
            EmployeeProfileId = profile.Id,
            Label = "Taxi",
            Amount = 50m,
        });
        await _db.SaveChangesAsync();

        await _service.DeleteDraftAsync(run.Id);

        Assert.Null(await _runClaims.GetByClaimIdAsync("clm-1"));
    }

    [Theory]
    [InlineData(PayrollRunStatus.PENDING_APPROVAL)]
    [InlineData(PayrollRunStatus.SUBMITTED)]
    public async Task DeleteDraftAsync_RefusesAnythingButADraft(PayrollRunStatus status)
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await GeneratedRunAsync();
        await _service.SubmitForApprovalAsync(run.Id);
        if (status == PayrollRunStatus.SUBMITTED) await _service.ApproveAsync(run.Id);

        var result = await _service.DeleteDraftAsync(run.Id);

        Assert.False(result.Ok);
        Assert.Single(await _service.GetAllAsync());
    }

    [Fact]
    public async Task DeleteDraftAsync_ReportsAMissingRunAsNotFound()
    {
        var result = await _service.DeleteDraftAsync("nope");

        Assert.False(result.Ok);
        Assert.Null(result.Error);
    }

    // ─── Phase 6b: the statutory readiness guard ────────────────────────
    //
    // What the submission files need is defined by the generators, so the
    // guard asks them. Failing here — while the run is still a freely
    // editable draft — is far cheaper than failing weeks later at generation
    // time, when fixing it means a revert that cascades through the year.

    [Fact]
    public async Task SubmitForApprovalAsync_RefusesWhenCompanyInfoIsIncomplete()
    {
        AddEmployee("usr-1", "Aisyah");
        var info = await _db.PayrollCompanyInfos.FirstAsync();
        info.PerkesoEmployerCode = null;
        await _db.SaveChangesAsync();

        var run = await GeneratedRunAsync();
        var result = await _service.SubmitForApprovalAsync(run.Id);

        Assert.False(result.Ok);
        Assert.Contains("PERKESO employer code", result.Error);
        Assert.Equal(PayrollRunStatus.DRAFT,
            (await _runs.GetByIdAsync(run.Id))!.Status);
    }

    [Fact]
    public async Task SubmitForApprovalAsync_RefusesAndNamesAnEmployeeMissingAnIc()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        profile.IdNumber = null;
        await _db.SaveChangesAsync();

        var run = await GeneratedRunAsync();
        var result = await _service.SubmitForApprovalAsync(run.Id);

        Assert.False(result.Ok);
        Assert.Contains("Aisyah", result.Error);
    }

    // PCB computes without a TIN, and a new joiner waiting on one must not
    // hold up everyone else's pay. The CP39 file checks it separately, and
    // only for employees who actually had tax withheld.
    [Fact]
    public async Task SubmitForApprovalAsync_AllowsAMissingIncomeTaxNumber()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        profile.IncomeTaxNumber = null;
        await _db.SaveChangesAsync();

        var run = await GeneratedRunAsync();

        Assert.True((await _service.SubmitForApprovalAsync(run.Id)).Ok);
    }
}
