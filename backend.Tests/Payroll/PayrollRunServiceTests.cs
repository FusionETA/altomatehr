using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Leave.Dtos;
using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Overtime;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Policies;
using AltomateHR.Api.Modules.Policies.Entities;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.Payroll;

// The run service against a real EF context, so the tenant filter, the unique
// (org, period) constraint and the destructive regeneration all run for real.
public class PayrollRunServiceTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly StubCurrentUser _currentUser = new();
    // Unlimited unless a test narrows it, as EmployeeScopeMiddleware would.
    private readonly AltomateHR.Api.Common.EmployeeScope _scope = new();
    private readonly FakeAuditService _audit = new();
    private readonly StubPayrollXeroSync _xeroSync = new();
    private EmployeeLoanService _loanService = null!;
    private readonly StubPayrollHours _hours = new();
    private readonly StubApprovedOvertime _approvedOt = new();
    private readonly StubPayrollLeave _leave = new();
    private readonly PayrollRunService _service;
    private readonly PayslipRepository _payslips;
    private readonly PayrollRunAdjustmentRepository _adjustments;
    private readonly PayrollRunClaimRepository _runClaims;
    private readonly OvertimeTypeService _otTypes;

    public PayrollRunServiceTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"payroll-runs-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, _currentUser, _scope);
        _payslips = new PayslipRepository(_db);
        _adjustments = new PayrollRunAdjustmentRepository(_db);
        _runClaims = new PayrollRunClaimRepository(_db);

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

        var policies = new PolicyService(
            new EmployeePolicyRepository(_db),
            new PolicyLeaveEntitlementRepository(_db),
            directory);
        _otTypes = new OvertimeTypeService(
            new OvertimeTypeRepository(_db), new PolicyOvertimeRateRepository(_db), policies);

        _service = new PayrollRunService(
            new PayrollRunRepository(_db),
            _payslips,
            new PayrollSettingsService(new PayrollSettingsRepository(_db), _audit),
            directory,
            _adjustments,
            _runClaims,
            new PayrollRunMemberRepository(_db),
            // The real policy service over the same in-memory context, so the
            // OT gate (OtEnabled / CASH vs TIME_BANK) is exercised for real
            // rather than through a stand-in that always says yes.
            new PolicyService(
                new EmployeePolicyRepository(_db),
                new PolicyLeaveEntitlementRepository(_db),
                directory),
            // The real statutory service over the same context, so the
            // readiness guard on submit is exercised rather than stubbed away.
            new StatutoryFileService(
                new PayrollRunRepository(_db),
                new PayslipRepository(_db),
                new PayrollCompanyInfoRepository(_db),
                directory,
                new StubPayrollOrganizations(),
                _currentUser,
                new PayrollSettingsService(new PayrollSettingsRepository(_db), _audit)),
            _hours,
            _leave,
            _currentUser,
            _audit,
            _xeroSync,
            _loanService,
            _approvedOt,
            scope: _scope,
            settlements: new UnpaidLeaveSettlementRepository(_db),
            drafts: new PayrollDraftStaleness(
                new PayrollRunRepository(_db), _currentUser,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PayrollDraftStaleness>.Instance),
            overtimeTypes: _otTypes,
            teamChat: _teamChat);
    }

    private readonly AltomateHR.Api.Tests.TeamChat.RecordingTeamChat _teamChat = new();

    public void Dispose() => _db.Dispose();

    // ─── Fixtures ───────────────────────────────────────────────────────

    private EmployeeProfile AddEmployee(
        string userId,
        string name,
        decimal? monthlySalary = 5000m,
        DateTime? joinDate = null,
        DateTime? leaveDate = null,
        bool isArchived = false,
        string? employeeNumber = "E-001",
        string? jobTitle = "Technician",
        string? fixedAllowancesJson = null,
        string organizationId = "org-1")
    {
        _db.Users.Add(new User
        {
            Id = userId,
            Email = $"{userId}@altomate.com",
            Name = name,
            PasswordHash = "x",
        });

        _db.OrganizationMemberships.Add(new OrganizationMembership
        {
            OrganizationId = organizationId,
            UserId = userId,
            Role = "Employee",
            EmployeeNumber = employeeNumber,
            JobTitle = jobTitle,
        });

        var profile = new EmployeeProfile
        {
            OrganizationId = organizationId,
            UserId = userId,
            Nationality = "Malaysian",
            DateOfBirth = new DateTime(1990, 6, 15),
            SalaryType = SalaryType.MONTHLY,
            MonthlySalary = monthlySalary,
            EpfEmployeeRate = 11m,
            SocsoScheme = SocsoScheme.EMPLOYMENT_INJURY_INVALIDITY,
            ContributeToEis = true,
            IncomeTaxNumber = "SG1",
            EpfNumber = "EPF1",
            SocsoNumber = "SOC1",
            JoinDate = joinDate,
            LeaveDate = leaveDate,
            IsArchived = isArchived,
            FixedAllowancesJson = fixedAllowancesJson,
        };

        _db.EmployeeProfiles.Add(profile);
        _db.SaveChanges();

        return profile;
    }

    private static CreatePayrollRunDto Period(int year = 2026, int month = 1) =>
        new() { PeriodYear = year, PeriodMonth = month };

    private async Task<PayrollRunDto> CreateRunAsync(int year = 2026, int month = 1)
    {
        var created = await _service.CreateAsync(Period(year, month));
        Assert.True(created.Ok);
        return created.Run!;
    }

    // ─── Creating a run ─────────────────────────────────────────────────

    [Fact]
    public async Task CreateAsync_StartsADraftRunForThePeriod()
    {
        var run = await CreateRunAsync(2026, 3);

        Assert.Equal(PayrollRunStatus.DRAFT, run.Status);
        Assert.Equal(PayrollRunSource.COMPUTED, run.Source);
        Assert.Equal("March 2026", run.PeriodLabel);
        Assert.Null(run.GeneratedAt);
        Assert.Equal(0, run.EmployeeCount);
    }

    // One run per period is what makes "the January run" unambiguous for every
    // statutory filing, so a second attempt is a conflict rather than a new run.
    [Fact]
    public async Task CreateAsync_RefusesASecondRunForTheSamePeriod()
    {
        await CreateRunAsync();

        var again = await _service.CreateAsync(Period());

        Assert.False(again.Ok);
        Assert.NotNull(again.Error);
        Assert.Single(await _service.GetAllAsync());
    }

    [Fact]
    public async Task CreateAsync_IsAudited()
    {
        await CreateRunAsync();

        Assert.True(_audit.Recorded(AuditActions.PayrollRunCreate));
    }

    // ─── Generating payslips ────────────────────────────────────────────

    [Fact]
    public async Task GenerateAsync_ProducesOnePayslipPerEmployee()
    {
        AddEmployee("usr-1", "Aisyah");
        AddEmployee("usr-2", "Bala");
        var run = await CreateRunAsync();

        var result = await _service.GenerateAsync(run.Id);

        Assert.True(result.Ok);
        Assert.Equal(2, result.Result!.PayslipCount);
        Assert.Empty(result.Result.SkippedEmployees);
    }

    // The whole reason a payslip exists: raising someone's salary in March must
    // not rewrite what January paid them.
    [Fact]
    public async Task GenerateAsync_SnapshotsIdentityAndSalary()
    {
        var profile = AddEmployee("usr-1", "Aisyah", employeeNumber: "E-42", jobTitle: "Foreman");
        var run = await CreateRunAsync();

        var result = await _service.GenerateAsync(run.Id);
        var payslip = Assert.Single(result.Result!.Detail.Payslips);

        Assert.Equal(profile.Id, payslip.EmployeeProfileId);
        Assert.Equal("usr-1", payslip.UserId);
        Assert.Equal("Aisyah", payslip.SnapshotName);
        Assert.Equal("E-42", payslip.SnapshotEmployeeNumber);
        Assert.Equal("Foreman", payslip.SnapshotPosition);
        Assert.Equal("Malaysian", payslip.SnapshotNationality);
        Assert.Equal(5000m, payslip.SnapshotMonthlySalary);
        Assert.Equal(SalaryType.MONTHLY, payslip.SnapshotSalaryType);

        // The EPF rates that actually applied, not the profile's declared rate.
        Assert.NotNull(payslip.SnapshotEpfRatesJson);
        Assert.Contains("MALAYSIAN_UNDER_60", payslip.SnapshotEpfRatesJson);
    }

    [Fact]
    public async Task GenerateAsync_RollsThePayslipsUpIntoTheRunTotals()
    {
        AddEmployee("usr-1", "Aisyah");
        AddEmployee("usr-2", "Bala", monthlySalary: 3000m);
        var run = await CreateRunAsync();

        var detail = (await _service.GenerateAsync(run.Id)).Result!.Detail;

        Assert.Equal(2, detail.Run.EmployeeCount);
        Assert.Equal(8000m, detail.Run.TotalGross);
        Assert.Equal(detail.Payslips.Sum(p => p.NetPay), detail.Run.TotalNet);
        Assert.Equal(detail.Payslips.Sum(p => p.EpfEmployer), detail.Run.TotalEmployerEpf);
        Assert.Equal(
            detail.Payslips.Sum(p => p.TotalCostToEmployer),
            detail.Run.TotalCostToEmployer);
        Assert.NotNull(detail.Run.GeneratedAt);
    }

    // Generation is destructive on purpose: it discards the previous payslips
    // rather than merging into them, which is what makes a draft safe to re-run
    // after fixing a profile.
    [Fact]
    public async Task GenerateAsync_RebuildsFromScratchRatherThanAccumulating()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();

        await _service.GenerateAsync(run.Id);
        var firstIds = (await _payslips.GetForRunAsync(run.Id)).Select(p => p.Id).ToList();

        // Fix the salary and re-run.
        profile.MonthlySalary = 6000m;
        await _db.SaveChangesAsync();

        var detail = (await _service.GenerateAsync(run.Id)).Result!.Detail;

        var payslip = Assert.Single(detail.Payslips);
        Assert.Equal(6000m, payslip.SnapshotMonthlySalary);
        Assert.Equal(6000m, payslip.GrossPay);

        // The old row is gone, not shadowed by a second one.
        var stored = await _payslips.GetForRunAsync(run.Id);
        Assert.Single(stored);
        Assert.DoesNotContain(stored[0].Id, firstIds);
    }

    [Fact]
    public async Task GenerateAsync_ReplacesLineItemsToo()
    {
        var profile = AddEmployee(
            "usr-1", "Aisyah",
            fixedAllowancesJson:
            """[{"category":"allowance_standard","name":"Site","amount":300}]""");
        var run = await CreateRunAsync();

        await _service.GenerateAsync(run.Id);
        Assert.Single(await _payslips.GetLineItemsForRunAsync(run.Id));

        profile.FixedAllowancesJson = null;
        await _db.SaveChangesAsync();

        await _service.GenerateAsync(run.Id);
        Assert.Empty(await _payslips.GetLineItemsForRunAsync(run.Id));
    }

    // A submitted run is a figure KWSP, PERKESO and LHDN have already been told.
    [Fact]
    public async Task GenerateAsync_RefusesToRebuildARunThatIsNoLongerADraft()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();
        await _service.GenerateAsync(run.Id);

        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var result = await _service.GenerateAsync(run.Id);

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
    }

    // Null Result with a null Error is the service's "not found".
    [Fact]
    public async Task GenerateAsync_ReportsAnUnknownRunAsNotFound()
    {
        var result = await _service.GenerateAsync("run-that-never-was");

        Assert.False(result.Ok);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task GenerateAsync_IsAudited()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();

        await _service.GenerateAsync(run.Id);

        Assert.True(_audit.Recorded(AuditActions.PayrollRunGenerate));
    }

    // ─── Who lands on the run ───────────────────────────────────────────

    // Not an error — these people legitimately do not belong on this run, and
    // saying so beats a silently short payslip count.
    [Fact]
    public async Task GenerateAsync_SkipsEmployeesWhoDoNotBelongOnThePeriod()
    {
        AddEmployee("usr-1", "Aisyah");
        AddEmployee("usr-2", "Archived", isArchived: true);
        AddEmployee("usr-4", "Future", joinDate: new DateTime(2026, 2, 1));
        AddEmployee("usr-5", "Departed", leaveDate: new DateTime(2025, 12, 31));

        var run = await CreateRunAsync();
        var result = (await _service.GenerateAsync(run.Id)).Result!;

        Assert.Equal(1, result.PayslipCount);
        Assert.Equal(3, result.SkippedEmployees.Count);
        Assert.Contains(result.SkippedEmployees, s => s.Name == "Archived");
    }

    // Archiving records that someone left; it doesn't cancel what they earned
    // first. Archived on the 16th with a last day of the 15th (the past-leaver
    // sweep, or a transfer out) is still owed 1–15 January, and not February.
    [Fact]
    public async Task GenerateAsync_PaysAnArchivedLeaverUpToTheirLastDay()
    {
        AddEmployee("usr-1", "Stayer");
        var leaver = AddEmployee("usr-2", "Leaver", isArchived: true, leaveDate: new DateTime(2026, 1, 15));

        var january = (await _service.GenerateAsync((await CreateRunAsync(2026, 1)).Id)).Result!;
        Assert.Equal(2, january.PayslipCount);
        var paid = _db.Payslips.Single(p => p.EmployeeProfileId == leaver.Id);
        var full = _db.Payslips.Single(p => p.EmployeeProfileId != leaver.Id);
        Assert.True(paid.ProratedPay > 0m && paid.ProratedPay < full.ProratedPay);

        var february = (await _service.GenerateAsync((await CreateRunAsync(2026, 2)).Id)).Result!;
        Assert.Equal(1, february.PayslipCount);
    }

    // Someone who joined mid-period still belongs on the run — prorated.
    [Fact]
    public async Task GenerateAsync_IncludesAMidPeriodJoinerAtTheProratedAmount()
    {
        AddEmployee("usr-1", "Aisyah", joinDate: new DateTime(2026, 1, 16));
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        // This org is on TWENTY_SIX, so both sides of the fraction are Mon-Sat
        // days: 14 of Jan 2026's 27, not 16 of 31.
        Assert.Equal(14, payslip.ProratedDays);       // Mon-Sat, 16–31 Jan
        Assert.Equal(27, payslip.ProrationDaysInPeriod);
        Assert.Equal(5000m, payslip.BasicPay);        // the salary is unchanged
        Assert.Equal(2592.59m, payslip.ProratedPay);  // 5000 × 14/27
    }

    // ─── Final figures (SkipProration) ──────────────────────────────────

    // An ABPay run: the salary it sent is already the joiner's part-month pay,
    // so the run pays it as sent instead of cutting it a second time.
    [Fact]
    public async Task GenerateAsync_PaysAJoinerAsSent_WhenTheRunSkipsProration()
    {
        AddEmployee("usr-1", "Aisyah", joinDate: new DateTime(2026, 1, 16));
        var created = await _service.CreateAsync(new CreatePayrollRunDto
        {
            PeriodYear = 2026,
            PeriodMonth = 1,
            SkipProration = true,
        });
        Assert.True(created.Run!.SkipProration);

        var payslip = Assert.Single((await _service.GenerateAsync(created.Run.Id)).Result!.Detail.Payslips);

        Assert.Equal(5000m, payslip.ProratedPay);
        Assert.Equal(1m, payslip.ProratedFactor);
    }

    // ─── The draft's roster after it was created ───────────────────────

    // A roster only lists people whose payroll profile is complete.
    private EmployeeProfile AddReadyEmployee(string userId, string name, string employeeNumber)
    {
        var p = AddEmployee(userId, name, employeeNumber: employeeNumber, joinDate: new DateTime(2025, 1, 1));
        p.Gender = Gender.MALE;
        p.IdType = IdType.NRIC;
        p.IdNumber = $"900101-01-{employeeNumber[^3..]}1";
        p.MaritalStatus = MaritalStatus.SINGLE;
        _db.SaveChanges();
        return p;
    }

    // The org's one policy, as the picker sends it.
    private string AddDefaultPolicy()
    {
        var policy = new EmployeePolicy { Id = "pol-1", OrganizationId = "org-1", Name = "Monthly Staff", IsDefault = true };
        _db.EmployeePolicies.Add(policy);
        _db.SaveChanges();
        return policy.Id;
    }

    private async Task<string> PickerDraftAsync(string policyId, string excludedProfileId, bool finalFigures = false)
    {
        var created = await _service.CreateAsync(new CreatePayrollRunDto
        {
            PeriodYear = 2026,
            PeriodMonth = 1,
            PolicyIds = [policyId],
            ExcludedEmployeeProfileIds = [excludedProfileId],
            SkipProration = finalFigures,
        });
        Assert.True(created.Ok);
        return created.Run!.Id;
    }

    private async Task<List<string>> NamesAfterRerunAsync(string runId) =>
        (await _service.GenerateAsync(runId)).Result!.Detail.Payslips
            .Select(p => p.SnapshotName).OrderBy(n => n).ToList();

    // Someone transferred in (or hired) after a picker draft was made joins it
    // on "Re-run payroll"; someone the admin unticked stays out — whether or
    // not the draft says its pay figures are final.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateAsync_AddsSomeoneWhoBecamePayableAfterAPickerDraft_ButNotAnUntickedPerson(bool finalFigures)
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var unticked = AddReadyEmployee("usr-2", "Ben", "E-002");
        var runId = await PickerDraftAsync(policy, unticked.Id, finalFigures);

        AddReadyEmployee("usr-3", "Chong", "E-003");   // arrives after the draft

        Assert.Equal(["Aisyah", "Chong"], await NamesAfterRerunAsync(runId));
    }

    // ─── Several runs in a month ────────────────────────────────────────
    //
    // A month split by staff group: each run after the first is named, and
    // a person is in only one of them.

    private Task<PayrollRunSaveResult> RunForAsync(string? name, string? policyId = null, params string[] excluded) =>
        _service.CreateAsync(new CreatePayrollRunDto
        {
            PeriodYear = 2026,
            PeriodMonth = 1,
            Name = name,
            PolicyIds = policyId is null ? null : [policyId],
            ExcludedEmployeeProfileIds = [.. excluded],
        });

    private async Task<Dictionary<string, PayrollPickerMemberDto>> PickerAsync(string? exceptRunId = null) =>
        (await _service.GetPickerAsync(2026, 1, exceptRunId)).Policies
            .SelectMany(p => p.Members).ToDictionary(m => m.Name);

    [Fact]
    public async Task AMonthsSecondRun_NeedsAName_AndTakesOnlyPeopleNotInTheFirst()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var ben = AddReadyEmployee("usr-2", "Ben", "E-002");
        var first = await PickerDraftAsync(policy, ben.Id);   // Aisyah

        var unnamed = await RunForAsync(null);
        Assert.False(unnamed.Ok);
        Assert.Contains("give it a name", unnamed.Error);

        // Everyone is picked; Aisyah is already in the first run.
        var second = await RunForAsync("Workers", policy);
        Assert.True(second.Ok, second.Error);
        Assert.Equal(2, second.Run!.RunNumber);
        Assert.Equal("January 2026 – Workers", second.Run.Label);

        Assert.Equal(["Ben"], await NamesAfterRerunAsync(second.Run.Id));
        Assert.Equal(["Aisyah"], await NamesAfterRerunAsync(first));
    }

    [Fact]
    public async Task ASecondRun_IsRefused_WhenEveryoneIsTaken_OrTheNameIsUsed()
    {
        AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var ben = AddReadyEmployee("usr-2", "Ben", "E-002");
        var first = await CreateRunAsync(2026, 1);   // everyone
        var rosterBefore = _db.PayrollRunMembers.Count();

        var allTaken = await RunForAsync("Workers");
        Assert.False(allTaken.Ok);
        Assert.Contains("already in another January 2026 run", allTaken.Error);
        Assert.Single(_db.PayrollRuns);
        Assert.Equal(rosterBefore, _db.PayrollRunMembers.Count());

        // Narrow the first run to Aisyah (delete + recreate), then split.
        Assert.True((await _service.DeleteDraftAsync(first.Id)).Ok);
        Assert.True((await RunForAsync(null, null, ben.Id)).Ok);
        Assert.True((await RunForAsync("Workers")).Ok);

        var repeated = await RunForAsync("workers");
        Assert.False(repeated.Ok);
        Assert.Contains("already has a run named", repeated.Error);
    }

    // The month's first run claimed "everyone" while it was alone. Once a
    // second run joins, it holds just the people it had — a later joiner can
    // then go to either, but never to both.
    [Fact]
    public async Task ANewcomer_IsPaidInOnlyOneOfTheMonthsRuns()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var ben = AddReadyEmployee("usr-2", "Ben", "E-002");
        var office = await PickerDraftAsync(policy, ben.Id);                 // Aisyah
        var workers = (await RunForAsync("Workers", policy)).Run!.Id;        // Ben

        AddReadyEmployee("usr-3", "Chong", "E-003");   // payable on both runs' policy

        var inWorkers = await NamesAfterRerunAsync(workers);
        var inOffice = await NamesAfterRerunAsync(office);

        Assert.Equal(1, new[] { inWorkers, inOffice }.Count(names => names.Contains("Chong")));
        Assert.Contains("Ben", inWorkers);
        Assert.Contains("Aisyah", inOffice);
    }

    [Fact]
    public async Task ThePicker_MarksPeopleAlreadyInAnotherRunThatMonth()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var ben = AddReadyEmployee("usr-2", "Ben", "E-002");
        var office = await PickerDraftAsync(policy, ben.Id);
        Assert.True((await _service.UpdateAsync(office, new UpdatePayrollRunDto { Name = "Office" })).Ok);

        var picker = await PickerAsync();
        Assert.Equal(office, picker["Aisyah"].TakenByRunId);
        Assert.Equal("January 2026 – Office", picker["Aisyah"].TakenByRunLabel);
        Assert.Null(picker["Ben"].TakenByRunId);

        // Seen from the run itself, its own people are not "taken".
        Assert.Null((await PickerAsync(exceptRunId: office))["Aisyah"].TakenByRunId);
    }

    // Someone on a run's roster who got no payslip (not joined yet) is still
    // that run's — offering them to another run would put them on two
    // rosters for the month, which the database refuses.
    [Fact]
    public async Task SomeoneOnARosterButNotPaidYet_StaysThatRunsPerson()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var dan = AddReadyEmployee("usr-4", "Dan", "E-004");
        dan.JoinDate = new DateTime(2026, 2, 1);
        _db.SaveChanges();
        var office = await PickerDraftAsync(policy, "nobody");

        Assert.Equal(["Aisyah"], await NamesAfterRerunAsync(office));   // Dan hasn't joined
        Assert.Equal(office, (await PickerAsync())["Dan"].TakenByRunId);
        var workers = await RunForAsync("Workers", policy);
        Assert.False(workers.Ok);
        Assert.Single(_db.PayrollRuns);
    }

    // Deleting one run of a split month must not move its people into the
    // other on that run's next re-run — they were "taken" when it was made.
    // The deleted run can then be made again, unnamed, beside the named one.
    [Fact]
    public async Task DeletingOneRunOfASplitMonth_DoesNotMoveItsPeopleIntoTheOther()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var ben = AddReadyEmployee("usr-2", "Ben", "E-002");
        var office = await PickerDraftAsync(policy, ben.Id);
        var workers = (await RunForAsync("Workers", policy)).Run!.Id;

        Assert.True((await _service.DeleteDraftAsync(office)).Ok);

        Assert.Equal(["Ben"], await NamesAfterRerunAsync(workers));
        var again = await RunForAsync(null, policy, ben.Id);
        Assert.True(again.Ok, again.Error);
        Assert.Equal(["Aisyah"], await NamesAfterRerunAsync(again.Run!.Id));
    }

    // A request that renames AND changes pricing on a non-draft run is refused
    // whole — the name isn't saved on its own.
    [Fact]
    public async Task RenamePlusPricingOnASubmittedRun_ChangesNothing()
    {
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var run = await CreateRunAsync(2026, 1);
        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var result = await _service.UpdateAsync(run.Id, new UpdatePayrollRunDto { Name = "Office", SkipProration = true });

        Assert.False(result.Ok);
        Assert.Null((await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id)).Name);
        Assert.True((await _service.UpdateAsync(run.Id, new UpdatePayrollRunDto { Name = "Office" })).Ok);
    }

    // Names that file the same ("Team 1", "Team-1" → Team1) can't share a month.
    [Fact]
    public async Task TwoRunsWhoseFilesWouldShareAName_AreRefused()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var ben = AddReadyEmployee("usr-2", "Ben", "E-002");
        Assert.True((await RunForAsync("Team 1", policy, ben.Id)).Ok);

        var clash = await RunForAsync("Team-1", policy);
        Assert.False(clash.Ok);
        Assert.Contains("same name", clash.Error);
        Assert.True((await RunForAsync("Team 2", policy)).Ok);
    }

    // A rename is a label, so it's allowed on an approved run too — but two
    // runs in a month can't both go unnamed, or share a name.
    [Fact]
    public async Task Rename_KeepsTheMonthsRunsApart()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var ben = AddReadyEmployee("usr-2", "Ben", "E-002");
        var office = await PickerDraftAsync(policy, ben.Id);
        var workers = (await RunForAsync("Workers", policy)).Run!.Id;

        Assert.False((await _service.UpdateAsync(workers, new UpdatePayrollRunDto { Name = "" })).Ok);
        Assert.False((await _service.UpdateAsync(office, new UpdatePayrollRunDto { Name = "WORKERS" })).Ok);

        var renamed = await _service.UpdateAsync(office, new UpdatePayrollRunDto { Name = " Office " });
        Assert.True(renamed.Ok, renamed.Error);
        Assert.Equal("Office", renamed.Run!.Name);
        Assert.True((await _service.UpdateAsync(workers, new UpdatePayrollRunDto { Name = "" })).Ok);
    }

    // ABPay sends an explicit list (exclusions, no policies): its roster is the
    // timesheet and never grows — even if "figures are final" is later unticked.
    [Fact]
    public async Task GenerateAsync_NeverGrowsARunMadeFromAnExplicitList()
    {
        AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var notOnSheet = AddReadyEmployee("usr-2", "Ben", "E-002");
        var created = await _service.CreateAsync(new CreatePayrollRunDto
        {
            PeriodYear = 2026,
            PeriodMonth = 1,
            SkipProration = true,
            ExcludedEmployeeProfileIds = [notOnSheet.Id],
        });
        Assert.Equal(["Aisyah"], await NamesAfterRerunAsync(created.Run!.Id));

        await _service.UpdateAsync(created.Run.Id, new UpdatePayrollRunDto { SkipProration = false });
        AddReadyEmployee("usr-3", "Chong", "E-003");

        Assert.Equal(["Aisyah"], await NamesAfterRerunAsync(created.Run.Id));
    }

    // A month that was approved and is reverted keeps the people it was
    // approved with — a re-run must not add someone who joined its policy later.
    [Fact]
    public async Task GenerateAsync_DoesNotGrowAMonthRevertedAfterApproval()
    {
        var policy = AddDefaultPolicy();
        AddReadyEmployee("usr-1", "Aisyah", "E-001");
        var unticked = AddReadyEmployee("usr-2", "Ben", "E-002");
        var runId = await PickerDraftAsync(policy, unticked.Id);
        await _service.GenerateAsync(runId);

        var run = await _db.PayrollRuns.FirstAsync(r => r.Id == runId);
        run.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();
        Assert.True((await _service.RevertToDraftAsync(runId)).Ok);

        AddReadyEmployee("usr-3", "Chong", "E-003");

        Assert.Equal(["Aisyah"], await NamesAfterRerunAsync(runId));
    }

    [Fact]
    public async Task CreateAsync_ProratesByDefault()
    {
        var run = await CreateRunAsync();

        Assert.False(run.SkipProration);
    }

    // Flipping the setting after payslips exist means they were priced under
    // the other rule, so the run must ask for a re-run before submission.
    [Fact]
    public async Task UpdateAsync_TogglesSkipProration_AndMarksAGeneratedRunStale()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();
        await _service.GenerateAsync(run.Id);

        var updated = await _service.UpdateAsync(run.Id, new UpdatePayrollRunDto { SkipProration = true });

        Assert.True(updated.Ok);
        Assert.True(updated.Run!.SkipProration);
        Assert.True(updated.Run.IsStale);
        Assert.True(_audit.Recorded(AuditActions.PayrollRunUpdate));
    }

    // Nothing changed, so nothing is stale and nothing is logged.
    [Fact]
    public async Task UpdateAsync_IsANoOp_WhenTheValueIsUnchanged()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();
        await _service.GenerateAsync(run.Id);

        var updated = await _service.UpdateAsync(run.Id, new UpdatePayrollRunDto { SkipProration = false });

        Assert.True(updated.Ok);
        Assert.False(updated.Run!.IsStale);
        Assert.False(_audit.Recorded(AuditActions.PayrollRunUpdate));
    }

    [Fact]
    public async Task UpdateAsync_RefusesARunThatIsNoLongerADraft()
    {
        var run = await CreateRunAsync();
        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var result = await _service.UpdateAsync(run.Id, new UpdatePayrollRunDto { SkipProration = true });

        Assert.False(result.Ok);
        Assert.NotNull(result.Error);
        Assert.False((await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id)).SkipProration);
    }

    [Fact]
    public async Task UpdateAsync_ReportsAnUnknownRunAsNotFound()
    {
        var result = await _service.UpdateAsync("run-that-never-was", new UpdatePayrollRunDto { SkipProration = true });

        Assert.False(result.Ok);
        Assert.Null(result.Error);
    }

    // ─── Profile JSON ───────────────────────────────────────────────────

    [Fact]
    public async Task GenerateAsync_TurnsFixedAllowanceJsonIntoLineItems()
    {
        AddEmployee(
            "usr-1", "Aisyah",
            fixedAllowancesJson:
            """
            [{"category":"allowance_parking","name":"Parking","amount":150},
             {"category":"deduct_loan_repayment","name":"Staff loan","amount":200}]
            """);

        var run = await CreateRunAsync();
        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(2, payslip.LineItems.Count);
        Assert.Equal(150m, payslip.TotalAllowances);
        Assert.Equal(200m, payslip.TotalDeductions);
        Assert.Equal(5150m, payslip.GrossPay);
    }

    // These columns are free-form JSON written by another system. One bad row
    // must not take a month's payroll down with it.
    [Fact]
    public async Task GenerateAsync_TreatsMalformedProfileJsonAsEmpty()
    {
        AddEmployee("usr-1", "Aisyah", fixedAllowancesJson: "{not json at all");
        var run = await CreateRunAsync();

        var result = await _service.GenerateAsync(run.Id);

        Assert.True(result.Ok);
        var payslip = Assert.Single(result.Result!.Detail.Payslips);
        Assert.Empty(payslip.LineItems);
        Assert.Equal(5000m, payslip.GrossPay);
    }

    [Fact]
    public async Task GenerateAsync_ReadsChildReliefFromTheProfile()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);
        profile.ChildReliefJson =
            """
            [{"abilityStatus":"NORMAL","currentlyStudying":"UNDER_18","pcbDeduction":"FULL"},
             {"abilityStatus":"NORMAL","currentlyStudying":"DEGREE_ABROAD","pcbDeduction":"FULL"}]
            """;
        await _db.SaveChangesAsync();

        var run = await CreateRunAsync();
        var withChildren = Assert.Single(
            (await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        profile.ChildReliefJson = null;
        await _db.SaveChangesAsync();

        var withoutChildren = Assert.Single(
            (await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        // Child relief lowers chargeable income, hence the withholding.
        Assert.True(withChildren.Pcb < withoutChildren.Pcb);
    }

    // ─── Statutory warnings ─────────────────────────────────────────────

    [Fact]
    public async Task GenerateAsync_SurfacesMissingStatutoryNumbers()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        profile.IncomeTaxNumber = null;
        await _db.SaveChangesAsync();

        var run = await CreateRunAsync();
        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Contains(
            PayslipCalculator.Warnings.MissingIncomeTaxNumber, payslip.StatutoryWarnings);
    }

    // ─── Reading back ───────────────────────────────────────────────────

    [Fact]
    public async Task GetAsync_ReturnsTheRunWithItsPayslipsAndLineItems()
    {
        AddEmployee(
            "usr-1", "Aisyah",
            fixedAllowancesJson:
            """[{"category":"allowance_meal","name":"Meals","amount":120}]""");
        var run = await CreateRunAsync();
        await _service.GenerateAsync(run.Id);

        var detail = await _service.GetAsync(run.Id);

        Assert.NotNull(detail);
        var payslip = Assert.Single(detail.Payslips);
        Assert.Equal("Meals", Assert.Single(payslip.LineItems).Label);
    }

    [Fact]
    public async Task GetAsync_ReturnsNullForAnUnknownRun() =>
        Assert.Null(await _service.GetAsync("nope"));

    // Newest period first — the runs list is read top-down.
    [Fact]
    public async Task GetAllAsync_OrdersNewestPeriodFirst()
    {
        await CreateRunAsync(2025, 12);
        await CreateRunAsync(2026, 2);
        await CreateRunAsync(2026, 1);

        var runs = await _service.GetAllAsync();

        Assert.Equal(["February 2026", "January 2026", "December 2025"],
            runs.Select(r => r.PeriodLabel));
    }

    // ─── Tenancy ────────────────────────────────────────────────────────

    // Payslips carry their own OrganizationId rather than inheriting the run's,
    // so the global filter reaches them. Without that, another tenant's payroll
    // would be readable through a guessed run id.
    [Fact]
    public async Task AnotherOrgsRunAndPayslipsAreInvisible()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();
        await _service.GenerateAsync(run.Id);

        _currentUser.OrganizationId = "org-2";

        Assert.Empty(await _service.GetAllAsync());
        Assert.Null(await _service.GetAsync(run.Id));
        Assert.Empty(await _payslips.GetForRunAsync(run.Id));
        Assert.Empty(await _payslips.GetLineItemsForRunAsync(run.Id));
    }

    // The roster comes through the tenant-filtered profile read, so a second
    // org's employees cannot land on this org's run.
    [Fact]
    public async Task GenerateAsync_OnlyPaysThisOrgsEmployees()
    {
        AddEmployee("usr-1", "Ours");
        AddEmployee("usr-2", "Theirs", organizationId: "org-2");

        var run = await CreateRunAsync();
        var detail = (await _service.GenerateAsync(run.Id)).Result!.Detail;

        Assert.Equal("Ours", Assert.Single(detail.Payslips).SnapshotName);
    }

    // ─── Year to date ───────────────────────────────────────────────────

    // A draft is not tax withheld, and the run being generated must never feed
    // its own baseline — otherwise every regeneration would compound.
    [Fact]
    public async Task YearToDate_CountsOnlySubmittedRuns()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);

        var january = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(january.Id);

        // Still a draft → contributes nothing.
        Assert.Empty(await _payslips.GetYtdByEmployeeAsync(2026, null));

        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == january.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var ytd = await _payslips.GetYtdByEmployeeAsync(2026, null);
        var totals = ytd[profile.Id];

        Assert.Equal(9000m, totals.Taxable);
        Assert.True(totals.Epf > 0m);
        Assert.True(totals.Pcb > 0m);

        // Excluding that run — as the generate path does for the run in hand —
        // takes it back out.
        Assert.Empty(await _payslips.GetYtdByEmployeeAsync(2026, january.Id));
    }

    // Regression: an allowance that sat under its annual exemption ceiling was
    // never taxed, so adding its full amount back into next month's Y inflates
    // the withholding and compounds all year. The taxable PORTION is what
    // carries forward.
    [Fact]
    public async Task YearToDate_CarriesTheTaxablePortionNotTheFullAmount()
    {
        var profile = AddEmployee(
            "usr-1", "Aisyah",
            monthlySalary: 9000m,
            fixedAllowancesJson:
            """[{"category":"allowance_travel_official","name":"Travel","amount":1500}]""");

        var january = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(january.Id);

        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == january.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var totals = (await _payslips.GetYtdByEmployeeAsync(2026, null))[profile.Id];

        // The RM 1,500 was entirely inside the RM 6,000/year ceiling, so Y is
        // the salary alone — not 10,500.
        Assert.Equal(9000m, totals.Taxable);

        // The full amount still counts toward the ceiling for next month.
        Assert.Equal(
            1500m,
            totals.AllowanceByCategory[PayrollAdjustmentCategories.AllowanceTravelOfficial]);
    }

    // ΣLP accumulates the TP1 declarations already relieved this year, so next
    // month's ceiling check starts from the right place.
    [Fact]
    public async Task YearToDate_AccumulatesTp1Declarations()
    {
        var profile = AddEmployee(
            "usr-1", "Aisyah",
            monthlySalary: 9000m,
            fixedAllowancesJson:
            """[{"category":"deduct_tp1_lifestyle","name":"Books","amount":400}]""");

        var january = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(january.Id);

        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == january.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var totals = (await _payslips.GetYtdByEmployeeAsync(2026, null))[profile.Id];

        Assert.Equal(400m, totals.AllowableDeductions);
    }

    // An over-claim is clamped to its limit — RM 1,500 of sports against the
    // RM 1,000 cap — and it is the RM 1,000 that counts in ΣLP and towards the
    // limit afterwards, not the RM 1,500 typed in.
    [Fact]
    public async Task YearToDate_CountsTheReliefGranted_NotTheOverClaim()
    {
        var profile = AddEmployee(
            "usr-1", "Aisyah",
            monthlySalary: 9000m,
            fixedAllowancesJson:
            """[{"category":"deduct_tp1_sports_equipment","name":"Gym","amount":1500}]""");

        var january = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(january.Id);

        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == january.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var totals = (await _payslips.GetYtdByEmployeeAsync(2026, null))[profile.Id];

        Assert.Equal(1000m, totals.AllowableDeductions);
        Assert.Equal(1000m, totals.AllowanceByCategory[PayrollAdjustmentCategories.DeductTp1SportsEquipment]);
    }

    // ─── Borang TP1 and the claims list (MTD Spec 2026 item 16) ─────────

    private Tp1FormService Tp1() => new(
        new PayrollRunRepository(_db),
        _payslips,
        new PayrollCompanyInfoService(new PayrollCompanyInfoRepository(_db), _audit),
        TestDirectory.Over(
            new OrganizationMembershipRepository(_db),
            new UserRepository(_db),
            new EmployeeProfileRepository(_db)),
        new PayrollSettingsRepository(_db));

    private async Task<PayrollRunDto> ApprovedMonthAsync(int month)
    {
        var run = await CreateRunAsync(2026, month);
        await _service.GenerateAsync(run.Id);
        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();
        return run;
    }

    // February, after a January of the same claims: SEMASA is February's
    // granted relief, TERKUMPUL the year's. The RM 1,500 sports claim was
    // clamped to RM 1,000 in January and has no room left in February.
    [Fact]
    public async Task Tp1Form_ShowsThisMonthAndTheYearToDate_AsGranted()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m, fixedAllowancesJson: """
            [{"category":"deduct_tp1_sports_equipment","name":"Gym","amount":1500},
             {"category":"deduct_tp1_life_insurance","name":"Life","amount":200},
             {"category":"deduct_zakat_tp1","name":"Zakat","amount":50}]
            """);
        await ApprovedMonthAsync(1);
        var february = await ApprovedMonthAsync(2);

        var (form, refusal) = await Tp1().BuildFormAsync(february.Id, profile.Id);

        Assert.Null(refusal);
        var c6 = form!.Deductions.Single(r => r.Ref == "C6");
        Assert.Equal((0m, 1000m), (c6.Current, c6.Cumulative));
        var c11 = form.Deductions.Single(r => r.Ref == "C11" && !r.IsPart);
        Assert.Equal((200m, 400m), (c11.Current, c11.Cumulative));
        var d1a = form.Rebates.Single(r => r.Ref == "D1a");
        Assert.Equal((50m, 100m), (d1a.Current, d1a.Cumulative));
        Assert.Equal(2, form.Month);
    }

    // C14 is relieved from the contributions, not claimed: this month's share and
    // the year's, never past RM 350 — and nobody is a claimant because of it.
    [Fact]
    public async Task Tp1Form_ShowsThePerkesoRelief_UpToItsLimit()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);
        PayrollRunDto run = null!;
        var contributed = 0m;

        for (var month = 1; month <= 12; month++)
        {
            run = await ApprovedMonthAsync(month);
            var payslip = await _db.Payslips.SingleAsync(p => p.PayrollRunId == run.Id);
            var share = payslip.SocsoEmployee + payslip.SkbbkEmployee + payslip.EisEmployee;
            Assert.True(share > 0m);

            var (form, _) = await Tp1().BuildFormAsync(run.Id, profile.Id);
            var c14 = form!.Deductions.Single(r => r.Ref == "C14");

            Assert.Equal(Math.Min(350m, contributed + share), c14.Cumulative);
            Assert.Equal(c14.Cumulative - Math.Min(350m, contributed), c14.Current);
            contributed += share;
        }

        Assert.True(contributed > 350m);
        Assert.Empty((await Tp1().BuildClaimsListAsync(run.Id)).Model!.Rows);
    }

    // C14 is what that month's PCB relieved, whatever the setting says today.
    [Theory]
    [InlineData(true, false)]    // recorded in the calculation
    [InlineData(true, true)]     // an older calculation, with only the sums
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Tp1Form_KeepsThePerkesoReliefTheMonthWasPaidWith(bool relieved, bool olderSnapshot)
    {
        var settings = new PayrollSettings { OrganizationId = "org-1", AutoApplySocsoEisRelief = relieved };
        _db.PayrollSettings.Add(settings);
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m, fixedAllowancesJson: """
            [{"category":"deduct_tp1_life_insurance","name":"Life","amount":200}]
            """);
        var run = await ApprovedMonthAsync(3);
        var payslip = await _db.Payslips.SingleAsync();
        if (olderSnapshot)
        {
            payslip.PcbCalculationJson = System.Text.Json.JsonSerializer.Serialize(
                PcbBreakdown.Parse(payslip.PcbCalculationJson)! with { PerkesoSumLp = null, PerkesoLp1 = null },
                PayrollSnapshotJson.Options);
        }

        settings.AutoApplySocsoEisRelief = !relieved;
        await _db.SaveChangesAsync();

        var (form, _) = await Tp1().BuildFormAsync(run.Id, profile.Id);

        var share = payslip.SocsoEmployee + payslip.SkbbkEmployee + payslip.EisEmployee;
        Assert.True(share > 0m);
        Assert.Equal(relieved ? share : 0m, form!.Deductions.Single(r => r.Ref == "C14").Current);
    }

    [Fact]
    public async Task Tp1Form_GivesANonResidentNoPerkesoRelief()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);
        (profile.IsResident, profile.Nationality) = (false, "Singaporean");
        await _db.SaveChangesAsync();
        var run = await ApprovedMonthAsync(1);

        Assert.Equal(PcbFormula.NonResident, PcbBreakdown.Parse((await _db.Payslips.SingleAsync()).PcbCalculationJson)!.Formula);
        var (form, _) = await Tp1().BuildFormAsync(run.Id, profile.Id);

        Assert.Equal(0m, form!.Deductions.Single(r => r.Ref == "C14").Cumulative);
    }

    // A name longer than a payslip line holds used to fail the whole run.
    [Fact]
    public async Task Generate_ShortensALineNameThatIsTooLong()
    {
        AddEmployee("usr-1", "Aisyah", fixedAllowancesJson:
            $$"""[{"category":"bik_living_accommodation","name":"{{new string('A', 300)}}","amount":500}]""");

        await ApprovedMonthAsync(1);

        Assert.Contains(await _db.PayslipLineItems.ToListAsync(), li => li.Label.Length == PayslipLineItem.LabelLength);
    }

    // C3 and C4 as LHDN prints them: a claim sits in its own box, and an amount
    // from before the split counts in the total without claiming a box.
    [Fact]
    public async Task Tp1Form_PutsEachClaimInItsOwnBox()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m, fixedAllowancesJson: """
            [{"category":"deduct_tp1_education_postgrad","name":"Masters","amount":300},
             {"category":"deduct_tp1_education_fees","name":"Fees","amount":100},
             {"category":"deduct_tp1_fertility","name":"Treatment","amount":250}]
            """);
        var run = await ApprovedMonthAsync(1);

        var rows = (await Tp1().BuildFormAsync(run.Id, profile.Id)).Model!.Deductions.ToList();
        (decimal Total, decimal A, decimal B) Item(string reference)
        {
            var at = rows.FindIndex(r => r.Ref == reference);
            Assert.Equal(("a", "b"), (rows[at + 1].Ref, rows[at + 2].Ref));
            return (rows[at].Current, rows[at + 1].Current, rows[at + 2].Current);
        }

        Assert.Equal((400m, 0m, 300m), Item("C3"));
        Assert.Equal((250m, 0m, 250m), Item("C4"));

        var claimed = Assert.Single((await Tp1().BuildClaimsListAsync(run.Id)).Model!.Rows).ItemsClaimed;
        Assert.Equal(["C3", "C3b", "C4b"], claimed);
    }

    // Only claimants are listed; someone with no TP1 and no TP3 is not.
    [Fact]
    public async Task Tp1ClaimsList_ListsOnlyThoseWhoClaimed()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m, employeeNumber: "E-001", fixedAllowancesJson: """
            [{"category":"deduct_tp1_life_insurance","name":"Life","amount":200},
             {"category":"deduct_zakat_tp1","name":"Zakat","amount":50}]
            """);
        AddEmployee("usr-2", "Bala", monthlySalary: 6000m, employeeNumber: "E-002");
        await ApprovedMonthAsync(1);
        var february = await ApprovedMonthAsync(2);

        var (list, _) = await Tp1().BuildClaimsListAsync(february.Id);

        var row = Assert.Single(list!.Rows);
        Assert.Equal("Aisyah", row.EmployeeName);
        Assert.Equal(200m, row.Tp1Current);
        Assert.Equal(400m, row.Tp1Cumulative);
        Assert.Equal(50m, row.RebateCurrent);
        Assert.Equal(["C11b", "D1a"], row.ItemsClaimed);
    }

    // A draft month's figures can still change, like every run document.
    [Fact]
    public async Task Tp1Form_IsRefusedForAMonthNotYetApproved()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(run.Id);

        var result = await Tp1().RenderFormAsync(run.Id, profile.Id);

        Assert.False(result.Ok);
        Assert.Contains("not been approved", result.Error);
    }

    [Fact]
    public async Task Tp1Documents_RenderAsPdf()
    {
        var profile = AddEmployee("usr-1", "Aisyah", fixedAllowancesJson: """
            [{"category":"deduct_tp1_vaccination","name":"Flu","amount":150}]
            """);
        var january = await ApprovedMonthAsync(1);

        var form = await Tp1().RenderFormAsync(january.Id, profile.Id);
        var list = await Tp1().RenderClaimsListAsync(january.Id);

        Assert.True(form.Ok);
        Assert.Equal("TP1_E-001_01-2026.pdf", form.FileName);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(form.Content!, 0, 4));
        Assert.True(list.Ok);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(list.Content!, 0, 4));
    }

    // ─── Who is on payroll ───────────────────────────────────────────────

    private async Task SetRoleAsync(string userId, string role)
    {
        var membership = await _db.OrganizationMemberships.FirstAsync(m => m.UserId == userId);
        membership.Role = role;
        await _db.SaveChangesAsync();
    }

    // Employees and Supervisors, as in the previous system. An Admin or Owner
    // administers the org and is not paid by its runs.
    [Fact]
    public async Task GenerateAsync_PaysEmployeesAndSupervisors_NotAdminsOrOwners()
    {
        AddEmployee("usr-1", "Aisyah", employeeNumber: "E-001");
        AddEmployee("usr-2", "Bala", employeeNumber: "E-002");
        AddReadyEmployee("usr-3", "Chong", "E-003");
        AddEmployee("usr-4", "Devi", employeeNumber: "E-004");
        await SetRoleAsync("usr-2", "Supervisor");
        await SetRoleAsync("usr-3", "Admin");
        await SetRoleAsync("usr-4", "Owner");

        var run = await CreateRunAsync();
        var payslips = (await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips;

        Assert.Equal(["Aisyah", "Bala"], payslips.Select(p => p.SnapshotName).Order());
    }

    // The Payroll → Employees roster: an Admin or Owner is not listed.
    [Fact]
    public async Task TheRoster_ListsEmployeesAndSupervisors_Only()
    {
        AddEmployee("usr-1", "Aisyah", employeeNumber: "E-001");
        AddEmployee("usr-2", "Bala", employeeNumber: "E-002");
        AddReadyEmployee("usr-3", "Chong", "E-003");
        await SetRoleAsync("usr-2", "Supervisor");
        await SetRoleAsync("usr-3", "Owner");

        var roster = await new PayrollEmployeeDirectoryService(TestDirectory.Over(
            new OrganizationMembershipRepository(_db),
            new UserRepository(_db),
            new EmployeeProfileRepository(_db))).GetAllAsync();

        Assert.Equal(["Aisyah", "Bala"], roster.Select(r => r.Name).Order());
    }

    [Fact]
    public async Task ThePicker_LeavesAdminsAndOwnersOut()
    {
        AddEmployee("usr-1", "Aisyah", employeeNumber: "E-001");
        AddEmployee("usr-2", "Chong", employeeNumber: "E-002");
        await SetRoleAsync("usr-2", "Admin");

        var picker = await _service.GetPickerAsync();

        var names = picker.Policies.SelectMany(p => p.Members).Select(m => m.Name).ToList();
        Assert.DoesNotContain("Chong", names);
    }

    // A prior year's runs are a different tax year and must not leak in.
    [Fact]
    public async Task YearToDate_IsScopedToTheCalendarYear()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);

        var lastYear = await CreateRunAsync(2025, 12);
        await _service.GenerateAsync(lastYear.Id);
        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == lastYear.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        Assert.Empty(await _payslips.GetYtdByEmployeeAsync(2026, null));
        Assert.NotEmpty(await _payslips.GetYtdByEmployeeAsync(2025, null));
    }

    // The employee's declared prior-employer figures fold into the YTD so a
    // mid-year joiner is not under-withheld until December.
    [Fact]
    public async Task PriorEmployerCarryover_RaisesThisMonthsWithholding()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);

        var july = await CreateRunAsync(2026, 7);
        var without = Assert.Single((await _service.GenerateAsync(july.Id)).Result!.Detail.Payslips);

        profile.PrevEmploymentYear = 2026;
        profile.PrevRemuneration = 54_000m;
        profile.PrevEpf = 5_940m;
        await _db.SaveChangesAsync();

        var with = Assert.Single((await _service.GenerateAsync(july.Id)).Result!.Detail.Payslips);

        Assert.True(with.Pcb > without.Pcb);
    }

    // A rehire whose declared figures ALREADY include the months worked here
    // must not have this org's own YTD added on top.
    [Fact]
    public async Task RehireCarryover_DoesNotDoubleCountThisOrgsOwnYearToDate()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);

        var january = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(january.Id);
        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == january.Id);
        stored.Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        // Declared total for the year so far is 9,000 — which is exactly the
        // January this org already paid.
        profile.PrevEmploymentYear = 2026;
        profile.PrevRemuneration = 9_000m;
        profile.PrevIncludesPriorThisOrgPeriod = true;
        await _db.SaveChangesAsync();

        var february = await CreateRunAsync(2026, 2);
        var flagged = Assert.Single(
            (await _service.GenerateAsync(february.Id)).Result!.Detail.Payslips);

        // Without the flag the same declaration would be counted twice.
        profile.PrevIncludesPriorThisOrgPeriod = false;
        await _db.SaveChangesAsync();

        var doubleCounted = Assert.Single(
            (await _service.GenerateAsync(february.Id)).Result!.Detail.Payslips);

        Assert.True(flagged.Pcb < doubleCounted.Pcb);
    }

    // A TP3 declares ONE calendar year. Carrying it into the next one would
    // over-withhold every month of a year the employee never earned it in —
    // and, because nothing clears the field, would do so forever.
    [Fact]
    public async Task PriorEmployerCarryover_DoesNotLeakIntoTheFollowingYear()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);
        profile.PrevEmploymentYear = 2026;
        profile.PrevRemuneration = 54_000m;
        profile.PrevEpf = 5_940m;
        await _db.SaveChangesAsync();

        var declaredYear = await CreateRunAsync(2026, 7);
        var carried = Assert.Single(
            (await _service.GenerateAsync(declaredYear.Id)).Result!.Detail.Payslips);

        var nextYear = await CreateRunAsync(2027, 7);
        var notCarried = Assert.Single(
            (await _service.GenerateAsync(nextYear.Id)).Result!.Detail.Payslips);

        Assert.True(carried.Pcb > notCarried.Pcb);
    }

    // An amount with no year is not attributable to any year, so it is ignored
    // rather than silently applied to whichever run asks — matching v1, where
    // the comparison is against a null.
    [Fact]
    public async Task PriorEmployerCarryover_IsIgnoredWhenNoYearIsDeclared()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);

        var july = await CreateRunAsync(2026, 7);
        var baseline = Assert.Single(
            (await _service.GenerateAsync(july.Id)).Result!.Detail.Payslips);

        profile.PrevEmploymentYear = null;
        profile.PrevRemuneration = 54_000m;
        profile.PrevEpf = 5_940m;
        await _db.SaveChangesAsync();

        var untagged = Assert.Single(
            (await _service.GenerateAsync(july.Id)).Result!.Detail.Payslips);

        Assert.Equal(baseline.Pcb, untagged.Pcb);
    }

    // ─── Settings ───────────────────────────────────────────────────────

    // An org that has never configured payroll still has to be payable — the
    // service falls back to the statutory defaults rather than refusing.
    [Fact]
    public async Task GenerateAsync_WorksForAnOrgWithNoSettingsRow()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();

        var result = await _service.GenerateAsync(run.Id);

        Assert.True(result.Ok);
        // The default rule is the 26-day basis.
        Assert.Equal(26, Assert.Single(result.Result!.Detail.Payslips).TotalWorkingDays);
    }

    [Fact]
    public async Task GenerateAsync_HonoursTheOrgsWorkingDaysRule()
    {
        AddEmployee("usr-1", "Aisyah");
        _db.PayrollSettings.Add(new PayrollSettings
        {
            OrganizationId = "org-1",
            WorkingDaysRule = WorkingDaysRule.CALENDAR,
        });
        await _db.SaveChangesAsync();

        var run = await CreateRunAsync();
        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(31, payslip.TotalWorkingDays);
    }

    [Fact]
    public async Task GenerateAsync_AppliesTheOrgsHrdfLevy()
    {
        AddEmployee("usr-1", "Aisyah");
        _db.PayrollSettings.Add(new PayrollSettings
        {
            OrganizationId = "org-1",
            HrdfEnabled = true,
            HrdfRate = 1m,
        });
        await _db.SaveChangesAsync();

        var run = await CreateRunAsync();
        var detail = (await _service.GenerateAsync(run.Id)).Result!.Detail;

        Assert.Equal(50m, Assert.Single(detail.Payslips).Hrdf);
        Assert.Equal(50m, detail.Run.TotalHrdf);
        Assert.Equal(1, detail.Run.EmployeesSubjectToHrdf);
        Assert.Equal(5000m, detail.Run.TotalWagesSubjectToHrdf);
    }

    // ─── Phase 4: adjustments, claims and overtime ──────────────────────
    //
    // The two tables that exist ONLY because generation is destructive.
    // Everything below is really one question: does what an admin typed
    // survive the next press of Generate, and does it reach the right wage
    // base when it does.

    private EmployeePolicy AddPolicy(
        bool otEnabled = true,
        OtMethod otMethod = OtMethod.CASH,
        decimal? normal = 1.5m,
        decimal? rest = 2.0m,
        decimal? publicHoliday = 3.0m,
        string organizationId = "org-1")
    {
        var policy = new EmployeePolicy
        {
            OrganizationId = organizationId,
            Name = "Standard",
            IsDefault = true,
            OtEnabled = otEnabled,
            OtMethod = otMethod,
            OtRateNormalDay = normal,
            OtRateRestDay = rest,
            OtRatePublicHoliday = publicHoliday,
        };
        _db.EmployeePolicies.Add(policy);
        _db.SaveChanges();
        return policy;
    }

    private async Task AddAdjustmentAsync(
        string runId,
        string employeeProfileId,
        decimal otNormal = 0m,
        decimal otRest = 0m,
        decimal otPublic = 0m,
        string? manualJson = null,
        string? overridesJson = null,
        decimal? workedHours = null,
        decimal? basicPayOverride = null,
        decimal? unpaidLeaveDays = null,
        string? otCustomJson = null)
    {
        _db.PayrollRunAdjustments.Add(new PayrollRunAdjustment
        {
            OtCustomHoursJson = otCustomJson ?? "{}",
            OrganizationId = "org-1",
            PayrollRunId = runId,
            EmployeeProfileId = employeeProfileId,
            OtNormalHours = otNormal,
            OtRestHours = otRest,
            OtPublicHours = otPublic,
            ManualLineItemsJson = manualJson ?? "[]",
            FixedAllowanceOverridesJson = overridesJson ?? "{}",
            WorkedHours = workedHours,
            BasicPayOverride = basicPayOverride,
            UnpaidLeaveDays = unpaidLeaveDays,
        });
        await _db.SaveChangesAsync();
    }

    private async Task AttachClaimAsync(
        string runId, string employeeProfileId, string claimId, decimal amount, string label)
    {
        _db.PayrollRunClaims.Add(new PayrollRunClaim
        {
            OrganizationId = "org-1",
            PayrollRunId = runId,
            ClaimId = claimId,
            EmployeeProfileId = employeeProfileId,
            Label = label,
            Amount = amount,
        });
        await _db.SaveChangesAsync();
    }

    // ---- Overtime ----

    [Fact]
    public async Task GenerateAsync_PaysOvertimeFromTheAdjustmentAtThePolicysRates()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy(normal: 1.5m);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 10m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        // 5200 / 26 days / 8 h = RM 25.00/h; 10 h x 1.5 = RM 375.00.
        Assert.Equal(10m, payslip.OtNormalHours);
        Assert.Equal(375m, payslip.OtPay);
    }

    // A TIME_BANK policy credits time off for the same hours. Paying cash here
    // as well would pay them twice — the reference gates on this, and so must
    // this port.
    [Fact]
    public async Task GenerateAsync_PaysNoCashOvertimeUnderATimeBankPolicy()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        AddPolicy(otMethod: OtMethod.TIME_BANK);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 10m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.OtPay);
        Assert.Equal(0m, payslip.OtNormalHours);
    }

    [Fact]
    public async Task GenerateAsync_PaysNoOvertimeWhenThePolicyDisablesIt()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        AddPolicy(otEnabled: false);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 10m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.OtPay);
    }

    [Fact]
    public async Task GenerateAsync_UsesEachDayTypesOwnMultiplier()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy(normal: 1.5m, rest: 2.0m, publicHoliday: 3.0m);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 2m, otRest: 2m, otPublic: 2m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        // RM 25/h x 2 h x (1.5 + 2 + 3) = RM 325.00.
        Assert.Equal(325m, payslip.OtPay);
    }

    // ---- The company's own overtime types ----

    // A type the employee picked is paid at its own multiplier, and the
    // payslip names it.
    [Fact]
    public async Task GenerateAsync_PaysTheCompanysOwnOvertimeTypeAtItsRate()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy();
        var night = (await _otTypes.CreateAsync(new() { Name = "Night OT", Multiplier = 1.25m })).Type!;
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(0, 0, 0, new Dictionary<string, int> { [night.Id] = 120 });
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        // RM 25/h x 2 h x 1.25 = RM 62.50.
        Assert.Equal(62.5m, payslip.OtPay);
        var line = Assert.Single(payslip.OtCustom);
        Assert.Equal(("Night OT", 2m, 1.25m, 62.5m), (line.Name, line.Hours, line.Multiplier, line.Amount));
    }

    // A policy can pay a company type at its own rate.
    [Fact]
    public async Task GenerateAsync_APolicysOwnRateForACompanyType_Wins()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        var policy = AddPolicy();
        var night = (await _otTypes.CreateAsync(new() { Name = "Night OT", Multiplier = 1.25m })).Type!;
        _db.PolicyOvertimeRates.Add(new PolicyOvertimeRate
            { OrganizationId = "org-1", PolicyId = policy.Id, OvertimeTypeId = night.Id, Multiplier = 2m });
        await _db.SaveChangesAsync();
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(0, 0, 0, new Dictionary<string, int> { [night.Id] = 120 });
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(100m, payslip.OtPay);   // RM 25/h x 2 h x 2
    }

    // A policy with no rate of its own for a built-in type pays the
    // company's, which the company can change.
    [Fact]
    public async Task GenerateAsync_APolicyWithoutItsOwnRate_PaysTheCompanys()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy(normal: null);
        var normal = (await _otTypes.GetAllAsync()).Single(t => t.Kind == Modules.Overtime.Entities.OvertimeTypeKind.NORMAL_DAY);
        await _otTypes.UpdateAsync(normal.Id, new() { Name = "Weekday OT", Multiplier = 1.75m });
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(120, 0, 0);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(87.5m, payslip.OtPay);   // RM 25/h x 2 h x 1.75
    }

    // Typed hours for a company type replace all the approved overtime, as
    // the built-in boxes do.
    [Fact]
    public async Task GenerateAsync_TypedHoursForACompanyType_ReplaceTheApprovedOvertime()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy();
        var night = (await _otTypes.CreateAsync(new() { Name = "Night OT", Multiplier = 1.25m })).Type!;
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(600, 0, 0);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otCustomJson: $$"""{"{{night.Id}}":4}""");

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.OtNormalHours);
        Assert.Equal(125m, payslip.OtPay);   // RM 25/h x 4 h x 1.25
    }

    // ---- Overtime from approved requests ----

    // The point of the link: OT an employee submitted and had approved is paid
    // without anyone re-keying it — nothing is on the adjustment row at all.
    [Fact]
    public async Task GenerateAsync_PaysApprovedOvertimeWhenNothingWasTyped()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy(normal: 1.5m, rest: 2.0m, publicHoliday: 3.0m);
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(
            NormalDayMin: 120, RestDayMin: 120, PublicHolidayMin: 120);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(2m, payslip.OtNormalHours);
        Assert.Equal(2m, payslip.OtRestHours);
        Assert.Equal(2m, payslip.OtPublicHours);
        // RM 25/h x 2 h x (1.5 + 2 + 3) = RM 325.00 — each day type at its own rate.
        Assert.Equal(325m, payslip.OtPay);
    }

    // An adjustment row can exist for other reasons (an allowance override, a
    // one-off) with its OT fields left at zero. That is "not typed", so the
    // approved figure still applies.
    [Fact]
    public async Task GenerateAsync_PaysApprovedOvertimeWhenTheAdjustmentLeavesOtAtZero()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy(normal: 1.5m);
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(600, 0, 0);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, workedHours: 160m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(10m, payslip.OtNormalHours);
        Assert.Equal(375m, payslip.OtPay);
    }

    // What the admin typed wins outright — they may be correcting the approved
    // figure. Never both: that would pay the same hours twice.
    [Fact]
    public async Task GenerateAsync_TypedOvertimeReplacesTheApprovedFigureRatherThanAddingToIt()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy(normal: 1.5m);
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(600, 120, 0);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 4m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(4m, payslip.OtNormalHours);
        Assert.Equal(0m, payslip.OtRestHours);
        // RM 25/h x 4 h x 1.5 = RM 150.00.
        Assert.Equal(150m, payslip.OtPay);
    }

    // Approved OT under a TIME_BANK policy was already credited as time off.
    [Fact]
    public async Task GenerateAsync_PaysNoApprovedOvertimeUnderATimeBankPolicy()
    {
        AddEmployee("usr-1", "Aisyah");
        AddPolicy(otMethod: OtMethod.TIME_BANK);
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(600, 0, 0);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.OtPay);
        Assert.Equal(0m, payslip.OtNormalHours);
    }

    [Fact]
    public async Task GenerateAsync_PaysNoApprovedOvertimeWhenThePolicyDisablesIt()
    {
        AddEmployee("usr-1", "Aisyah");
        AddPolicy(otEnabled: false);
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(600, 0, 0);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.OtPay);
    }

    // One employee's approved OT must not land on a colleague's payslip.
    [Fact]
    public async Task GenerateAsync_PaysApprovedOvertimeOnlyToWhoeverWorkedIt()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddEmployee("usr-2", "Ben", monthlySalary: 5200m);
        AddPolicy(normal: 1.5m);
        _approvedOt.ByUser["usr-1"] = new ApprovedOvertimeMinutes(600, 0, 0);
        var run = await CreateRunAsync();

        var payslips = (await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips;

        Assert.Equal(375m, payslips.Single(p => p.SnapshotName == "Aisyah").OtPay);
        Assert.Equal(0m, payslips.Single(p => p.SnapshotName == "Ben").OtPay);
    }

    // EPF Act 1991 s.2 excludes overtime from wages; SOCSO and EIS include it.
    // Getting this backwards is a contribution filing that does not reconcile.
    [Fact]
    public async Task GenerateAsync_KeepsOvertimeOutOfEpfButInsideSocsoAndEis()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy();
        var run = await CreateRunAsync();

        var withoutOt = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 10m);
        var withOt = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(withoutOt.EpfEmployee, withOt.EpfEmployee);
        Assert.Equal(withoutOt.EpfEmployer, withOt.EpfEmployer);
        Assert.True(withOt.SocsoEmployer > withoutOt.SocsoEmployer);
        Assert.True(withOt.EisEmployer > withoutOt.EisEmployer);
    }

    // No policy at all falls back to the EA 1955 s.60A statutory floor rather
    // than to zero — an employee without a policy is still owed overtime.
    [Fact]
    public async Task GenerateAsync_FallsBackToTheStatutoryMultipliersWithNoPolicy()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 10m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(375m, payslip.OtPay);
    }

    // ---- Manual line items ----

    // The reason manual rows are merged into the fixed-allowance list rather
    // than passed as free-form amounts: the category decides the statutory
    // treatment, and a one-off row has to obey it exactly as a recurring one.
    [Fact]
    public async Task GenerateAsync_RoutesAManualRowThroughItsCategorysFlags()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, manualJson: """
            [{"kind":"ALLOWANCE","category":"allowance_travel_official","label":"Site travel","amount":300}]
            """);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);
        var line = Assert.Single(payslip.LineItems);

        Assert.Equal("Site travel", line.Label);
        Assert.Equal(300m, line.Amount);
        // Official-duty travel is not wages for EPF/SOCSO/EIS (PR 5/2019 §7.2.1).
        Assert.False(line.SubjectToEpf);
        Assert.False(line.SubjectToSocso);
        Assert.False(line.SubjectToEis);
    }

    // Someone paid only commission: a monthly basic of 0 (ABPay posts it that
    // way) still makes a payslip, with EPF on the commission.
    [Fact]
    public async Task GenerateAsync_PaysCommissionOnly_OnABasicOfZero()
    {
        var profile = AddEmployee("usr-1", "Amy", monthlySalary: 0m);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, manualJson: """
            [{"kind":"ALLOWANCE","category":"wages_commission","label":"Commission","amount":1800}]
            """);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.BasicPay);
        Assert.Equal(1800m, Assert.Single(payslip.LineItems).Amount);
        Assert.True(payslip.EpfEmployee > 0m);
        Assert.True(payslip.NetPay > 0m && payslip.NetPay < 1800m);
    }

    [Fact]
    public async Task GenerateAsync_TakesAManualDeductionOffNetPay()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();

        var before = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        await AddAdjustmentAsync(run.Id, profile.Id, manualJson: """
            [{"category":"deduct_miscellaneous","label":"Uniform","amount":200}]
            """);
        var after = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(200m, after.TotalDeductions);
        Assert.True(after.NetPay < before.NetPay);
    }

    // An advance repaid through payroll comes off GROSS (as in v1), so gross,
    // statutory and net all show the reduced wage — not a net-only deduction.
    [Fact]
    public async Task GenerateAsync_TakesAnAdvanceOffGross()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();

        var before = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        await AddAdjustmentAsync(run.Id, profile.Id, manualJson: """
            [{"category":"deduct_advance","label":"Salary advance","amount":200}]
            """);
        var after = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(before.GrossPay - 200m, after.GrossPay);
        Assert.Equal(0m, after.TotalDeductions);
        Assert.True(after.NetPay < before.NetPay);
    }

    // ---- Fixed allowance overrides ----

    // The trap, end to end: overriding the amount must move the money without
    // moving the row's statutory treatment.
    [Fact]
    public async Task GenerateAsync_OverridesTheAmountWhileKeepingTheCategorysTreatment()
    {
        var profile = AddEmployee("usr-1", "Aisyah", fixedAllowancesJson:
            """[{"category":"allowance_travel_official","name":"Travel","amount":500}]""");
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, overridesJson: """{"0":{"amount":250}}""");

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);
        var line = Assert.Single(payslip.LineItems);

        Assert.Equal(250m, line.Amount);
        Assert.Equal("allowance_travel_official", line.Category);
        Assert.False(line.SubjectToEpf);
    }

    [Fact]
    public async Task GenerateAsync_SkipsAnOverriddenRowForThisRunOnly()
    {
        var profile = AddEmployee("usr-1", "Aisyah", fixedAllowancesJson:
            """[{"category":"allowance_standard","name":"Phone","amount":100}]""");
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, overridesJson: """{"0":{"skip":true}}""");

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Empty(payslip.LineItems);
        Assert.Equal(0m, payslip.TotalAllowances);
    }

    // ---- Attached claims ----

    [Fact]
    public async Task GenerateAsync_TurnsAnAttachedClaimIntoAReimbursementLine()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();
        await AttachClaimAsync(run.Id, profile.Id, "clm-1", 120m, "Taxi to site");

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);
        var line = Assert.Single(payslip.LineItems);

        Assert.Equal(PayslipLineKind.REIMBURSEMENT, line.Kind);
        Assert.Equal("Taxi to site", line.Label);
        Assert.Equal(120m, line.Amount);
        // The rebuilt line still points back at what it is paying.
        Assert.Equal("clm-1", line.ClaimId);
        Assert.Equal(120m, payslip.TotalReimbursements);
    }

    // The previous system listed an attached claim as the last earnings line,
    // in the order the calculator produced the lines. v2 wrote every line of a
    // run with one timestamp and read the run's lines back with no ORDER BY, so
    // the payslip showed them in whatever order the database chose. Labels are
    // picked so alphabetical order would put the claim FIRST.
    [Fact]
    public async Task ReadingARunBack_KeepsTheCalculatorsLineOrder_ClaimLast()
    {
        var profile = AddEmployee(
            "usr-1", "Aisyah",
            fixedAllowancesJson:
            """
            [{"category":"allowance_parking","name":"Zone parking","amount":150},
             {"category":"allowance_meal","name":"Yearly meals","amount":80}]
            """);
        var run = await CreateRunAsync();
        await AttachClaimAsync(run.Id, profile.Id, "clm-1", 120m, "Airport taxi");
        await _service.GenerateAsync(run.Id);

        var payslip = Assert.Single((await _service.GetAsync(run.Id))!.Payslips);
        var earnings = payslip.LineItems
            .Where(li => li.Kind is PayslipLineKind.ALLOWANCE or PayslipLineKind.REIMBURSEMENT)
            .Select(li => li.Label)
            .ToList();

        Assert.Equal(["Zone parking", "Yearly meals", "Airport taxi"], earnings);
        // The order is stored, not left to the database: MySQL returns rows in
        // no particular order, which is how the claim stopped being last.
        Assert.Equal([1, 2, 3],
            (await _payslips.GetLineItemsForRunAsync(run.Id)).Select(li => li.SortOrder));
    }

    // Paying back what someone already spent is not wages. A reimbursement
    // that reached the contribution bases would over-collect on every agency
    // at once.
    [Fact]
    public async Task GenerateAsync_KeepsAReimbursementOutOfEveryStatutoryBase()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();

        var before = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        await AttachClaimAsync(run.Id, profile.Id, "clm-1", 500m, "Hotel");
        var after = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(before.EpfEmployee, after.EpfEmployee);
        Assert.Equal(before.SocsoEmployee, after.SocsoEmployee);
        Assert.Equal(before.EisEmployee, after.EisEmployee);
        Assert.Equal(before.Pcb, after.Pcb);
        // It still reaches the employee: gross and net both rise by the full amount.
        Assert.Equal(before.NetPay + 500m, after.NetPay);
    }

    [Fact]
    public async Task GenerateAsync_GivesEachEmployeeOnlyTheirOwnClaims()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah");
        var bala = AddEmployee("usr-2", "Bala");
        var run = await CreateRunAsync();
        await AttachClaimAsync(run.Id, aisyah.Id, "clm-1", 120m, "Taxi");
        await AttachClaimAsync(run.Id, bala.Id, "clm-2", 80m, "Parking");

        var payslips = (await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips;

        Assert.Equal(120m, payslips.Single(p => p.EmployeeProfileId == aisyah.Id).TotalReimbursements);
        Assert.Equal(80m, payslips.Single(p => p.EmployeeProfileId == bala.Id).TotalReimbursements);
    }

    // ---- Surviving a regeneration ----

    // THE reason both tables exist. Payslips and their line items are wiped and
    // rebuilt on every Generate press; the adjustment and the attachment are
    // not, so the same figures come back.
    [Fact]
    public async Task GenerateAsync_ReappliesAdjustmentsAndClaimsOnEveryRegeneration()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5200m);
        AddPolicy();
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 10m, manualJson: """
            [{"category":"deduct_advance","label":"Advance","amount":200}]
            """);
        await AttachClaimAsync(run.Id, profile.Id, "clm-1", 120m, "Taxi");

        var first = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);
        var second = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(first.OtPay, second.OtPay);
        Assert.Equal(first.TotalDeductions, second.TotalDeductions);
        Assert.Equal(first.TotalReimbursements, second.TotalReimbursements);
        Assert.Equal(first.NetPay, second.NetPay);
        Assert.Equal(first.LineItems.Count, second.LineItems.Count);
    }

    // Generation is what reconciles the payslips with their inputs, so it is
    // what clears the warning. Before phase 4 nothing ever set it.
    [Fact]
    public async Task GenerateAsync_ClearsTheStalenessFlagItsInputsRaised()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 4m);

        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id);
        stored.LastMutatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        var detail = (await _service.GenerateAsync(run.Id)).Result!.Detail;

        Assert.False(detail.Run.IsStale);
        Assert.Null((await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id)).LastMutatedAt);
    }

    // An adjustment for someone who is not on this run (archived, or left
    // before the period) must not resurrect them into it.
    [Fact]
    public async Task GenerateAsync_IgnoresAnAdjustmentForASkippedEmployee()
    {
        var profile = AddEmployee("usr-1", "Aisyah", isArchived: true);
        AddPolicy();
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, otNormal: 10m);

        var result = await _service.GenerateAsync(run.Id);

        Assert.Equal(0, result.Result!.PayslipCount);
        Assert.Single(result.Result.SkippedEmployees);
    }

    // ─── Phase 5: attendance hours and unpaid leave ─────────────────────

    private EmployeePolicy AddAttendancePolicy(bool canAccessAttendance = true)
    {
        var policy = new EmployeePolicy
        {
            OrganizationId = "org-1",
            Name = "Attendance",
            IsDefault = true,
            CanAccessAttendance = canAccessAttendance,
        };
        _db.EmployeePolicies.Add(policy);
        _db.SaveChanges();
        return policy;
    }

    // ---- Attendance-derived hours ----

    [Fact]
    public async Task GenerateAsync_SnapshotsHoursDerivedFromAttendance()
    {
        AddEmployee("usr-1", "Aisyah");
        AddAttendancePolicy();
        _hours.Set("usr-1", normalMin: 9_000, expectedMin: 10_560);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(150m, payslip.WorkedHours);     // 9,000 / 60
        Assert.Equal(176m, payslip.ExpectedHours);   // 10,560 / 60
    }

    // Minutes past the shift length only become money through an approved
    // overtime submission. Counting them as normal hours as well would pay
    // them twice — once flat, once at the OT multiplier.
    [Fact]
    public async Task GenerateAsync_LeavesBeyondShiftMinutesOutOfWorkedHours()
    {
        AddEmployee("usr-1", "Aisyah");
        AddAttendancePolicy();
        _hours.Set("usr-1", normalMin: 9_000, expectedMin: 10_560, beyondShiftMin: 600);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(150m, payslip.WorkedHours);
    }

    // Without attendance access the honest answer is "unknown", not zero. For
    // an HOURLY employee a confident zero would be a zero payslip.
    [Fact]
    public async Task GenerateAsync_LeavesHoursNullWhenThePolicyDoesNotGrantAttendance()
    {
        AddEmployee("usr-1", "Aisyah");
        AddAttendancePolicy(canAccessAttendance: false);
        _hours.Set("usr-1", normalMin: 9_000, expectedMin: 10_560);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Null(payslip.WorkedHours);
        Assert.Null(payslip.ExpectedHours);
    }

    [Fact]
    public async Task GenerateAsync_PrefersTheAdminsHoursOverrideOverAttendance()
    {
        var profile = AddEmployee("usr-1", "Aisyah");
        AddAttendancePolicy();
        _hours.Set("usr-1", normalMin: 9_000, expectedMin: 10_560);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, workedHours: 120m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(120m, payslip.WorkedHours);
        // Not overridden, so attendance still supplies the comparison.
        Assert.Equal(176m, payslip.ExpectedHours);
    }

    // For HOURLY staff the attendance figure IS the paid quantity, not a
    // display column.
    [Fact]
    public async Task GenerateAsync_PaysHourlyStaffForTheHoursAttendanceRecorded()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: null);
        profile.SalaryType = SalaryType.HOURLY;
        profile.HourlyRate = 20m;
        await _db.SaveChangesAsync();
        AddAttendancePolicy();
        _hours.Set("usr-1", normalMin: 6_000, expectedMin: 10_560);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(100m, payslip.WorkedHours);      // 6,000 / 60
        Assert.Equal(2000m, payslip.BasicPay);        // 100 h × RM 20
        // Expected hours are a monthly comparison; an hourly employee has none.
        Assert.Null(payslip.ExpectedHours);
    }

    // ---- Unpaid leave ----

    // The salary stays whole and the absence is docked as its own line, so the
    // payslip says WHY someone was paid less.
    [Fact]
    public async Task GenerateAsync_DocksApprovedUnpaidLeaveAsItsOwnLine()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3100m);
        _leave.SetUnpaidDays("usr-1", 2);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);
        var line = Assert.Single(payslip.LineItems);

        // January's 31 calendar days: 3100 / 31 = RM 100/day × 2 days.
        Assert.Equal("Unpaid Leave", line.Label);
        Assert.Equal(200m, line.Amount);
        Assert.Equal(3100m, payslip.BasicPay);   // the salary itself is untouched
        Assert.Equal(2m, payslip.UnpaidLeaveDays);
    }

    // The run already carries the month's unpaid leave as its own line (the U/L
    // column of an ABPay timesheet). Approved leave from the Leave module for
    // the same days must not come off again — go-live test EMP-8 docked both.
    [Fact]
    public async Task GenerateAsync_DoesNotDockLeaveTwiceWhenTheRunHasItsOwnUnpaidLeaveLine()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 2600m);
        _leave.SetUnpaidDays("usr-1", 2);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, manualJson: PayrollRunAdjustments.Serialize(new List<ManualLineItem>
        {
            new() { Kind = PayslipLineKind.DEDUCTION, Category = PayrollAdjustmentCategories.DeductUnpaidLeave, Label = "U/L (KK1 / FD)", Amount = 200m },
        }));

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        var unpaid = Assert.Single(payslip.LineItems, l => l.Category == PayrollAdjustmentCategories.DeductUnpaidLeave);
        Assert.Equal("U/L (KK1 / FD)", unpaid.Label);
        Assert.Equal(2400m, payslip.GrossPay);
        Assert.Equal(2m, payslip.UnpaidLeaveDays);   // the approved days are still shown
    }

    // Days an admin TYPED on the run are a deliberate instruction: they are
    // docked even when the run also has its own unpaid-leave line.
    [Fact]
    public async Task GenerateAsync_StillDocksTypedUnpaidDaysAlongsideTheRunsOwnLine()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 2600m);
        _leave.SetUnpaidDays("usr-1", 3);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, unpaidLeaveDays: 1m, manualJson: PayrollRunAdjustments.Serialize(new List<ManualLineItem>
        {
            new() { Kind = PayslipLineKind.DEDUCTION, Category = PayrollAdjustmentCategories.DeductUnpaidLeave, Label = "U/L", Amount = 200m },
        }));

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        // 200 from the run's own line + 1 typed day (2600 / 31 calendar days);
        // the 3 approved Leave-module days are replaced by the typed figure, as before.
        Assert.Equal(2316.13m, payslip.GrossPay);
    }

    // ---- Basic pay for this run only ----

    // An ABPay timesheet already cut a joiner's Basic to the days worked. The
    // run pays that figure as given, while the salary stays the real monthly
    // rate — before, ABPay rewrote the salary to the part-month amount.
    [Fact]
    public async Task GenerateAsync_PaysTheRunsBasicWithoutTouchingTheSalary()
    {
        var profile = AddEmployee("usr-1", "Jason", monthlySalary: 1800m, joinDate: new DateTime(2026, 1, 15));
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, basicPayOverride: 987.10m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(987.10m, payslip.BasicPay);
        Assert.Equal(987.10m, payslip.ProratedPay);   // not cut a second time
        Assert.Equal(987.10m, payslip.GrossPay);
        Assert.Equal(1800m, payslip.SnapshotMonthlySalary);
        Assert.Equal(1800m, (await _db.EmployeeProfiles.FindAsync(profile.Id))!.MonthlySalary);
    }

    // Unpaid leave is still docked at the REAL daily rate, not the part-month one.
    [Fact]
    public async Task GenerateAsync_DocksUnpaidLeaveAtTheSalaryRateEvenWithARunBasic()
    {
        var profile = AddEmployee("usr-1", "Jason", monthlySalary: 2600m);
        _leave.SetUnpaidDays("usr-1", 1);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, basicPayOverride: 1300m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(83.87m, Assert.Single(payslip.LineItems).Amount);   // 2600 / 31 calendar days
        Assert.Equal(1216.13m, payslip.GrossPay);
    }

    // ---- SOCSO scheme ----

    // No scheme saved used to mean no SOCSO, silently, while the profile screen
    // showed a scheme "auto-selected from age". Payroll now uses that scheme.
    [Fact]
    public async Task GenerateAsync_UsesTheAgeBasedSocsoSchemeWhenNoneIsSaved()
    {
        var profile = AddEmployee("usr-1", "Lim", monthlySalary: 4800m);
        profile.SocsoScheme = null;
        await _db.SaveChangesAsync();
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.True(payslip.SocsoEmployee > 0m);
        Assert.True(payslip.SocsoEmployer > 0m);
    }

    // Born 28 Oct 1971 with no scheme saved: 54 when the run is made on the
    // 22nd, 55 on the 31st that generation prices at. No scheme can be
    // suggested, so SOCSO is 0 — and the payslip carries a warning saying so.
    [Fact]
    public async Task GenerateAsync_WarnsWhenNoSocsoSchemeCanBeSuggestedAtPeriodEnd()
    {
        var profile = AddEmployee("usr-1", "Rahman", monthlySalary: 4800m);
        profile.SocsoScheme = null;
        profile.DateOfBirth = new DateTime(1971, 10, 28);
        await _db.SaveChangesAsync();
        var run = await CreateRunAsync(2026, 10);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.SocsoEmployee);
        Assert.Contains(PayslipCalculator.Warnings.MissingSocsoScheme, payslip.StatutoryWarnings);
    }

    [Fact]
    public async Task GenerateAsync_NotCoveredPaysNoSocso()
    {
        var profile = AddEmployee("usr-1", "Director", monthlySalary: 4800m);
        profile.SocsoScheme = SocsoScheme.NOT_COVERED;
        await _db.SaveChangesAsync();
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(0m, payslip.SocsoEmployee);
        Assert.Equal(0m, payslip.SocsoEmployer);
        Assert.DoesNotContain(PayslipCalculator.Warnings.MissingSocsoNumber, payslip.StatutoryWarnings);
    }

    // The wage was never earned, so it comes off the statutory bases too —
    // deducting it from take-home alone would over-contribute on all four.
    [Fact]
    public async Task GenerateAsync_TakesUnpaidLeaveOutOfTheStatutoryBasesToo()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3100m);
        var run = await CreateRunAsync();
        var withoutLeave = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        _leave.SetUnpaidDays("usr-1", 2);
        var withLeave = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.True(withLeave.EpfEmployee < withoutLeave.EpfEmployee);
        Assert.True(withLeave.SocsoEmployee <= withoutLeave.SocsoEmployee);
        Assert.Equal(withoutLeave.GrossPay - 200m, withLeave.GrossPay);
    }

    // Hourly staff are paid for the hours they worked, so an absence is
    // already absent from their pay — docking it again would charge twice.
    [Fact]
    public async Task GenerateAsync_DoesNotDockUnpaidLeaveFromHourlyStaff()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: null);
        profile.SalaryType = SalaryType.HOURLY;
        profile.HourlyRate = 20m;
        await _db.SaveChangesAsync();
        AddAttendancePolicy();
        _hours.Set("usr-1", normalMin: 6_000, expectedMin: 10_560);
        _leave.SetUnpaidDays("usr-1", 3);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Empty(payslip.LineItems);
        Assert.Equal(2000m, payslip.GrossPay);
    }

    // Leave without pay is an EA s.18A incomplete month: the day is worth the
    // salary ÷ that month's CALENDAR days, whatever the org's working-days
    // setting (which only reaches the s.60I overtime rate).
    [Theory]
    [InlineData(WorkingDaysRule.CALENDAR)]
    [InlineData(WorkingDaysRule.TWENTY_SIX)]
    public async Task GenerateAsync_DocksUnpaidLeaveByCalendarDaysWhateverTheSetting(WorkingDaysRule rule)
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        _db.PayrollSettings.Add(new PayrollSettings
        {
            OrganizationId = "org-1",
            WorkingDaysRule = rule,
        });
        await _db.SaveChangesAsync();
        _leave.SetUnpaidDays("usr-1", 2);
        var run = await CreateRunAsync(2026, 10);   // October has 31 days, 27 of them Mon-Sat

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(193.55m, Assert.Single(payslip.LineItems).Amount);   // 3000 / 31 × 2
    }

    // ---- Docking from the Leave module switched off ----
    //
    // Ayu Borneo's unpaid leave comes as the U/L line ABPay puts on the run;
    // leave records (an imported history among them) must not take pay too.
    // October 2026: 11 people docked ~RM 58 each for a 6 Oct record that their
    // timesheet, and SQL, never docked.

    private async Task DockingFromLeaveOffAsync()
    {
        _db.PayrollSettings.Add(new PayrollSettings { OrganizationId = "org-1", DockApprovedUnpaidLeave = false });
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task GenerateAsync_DocksNothingFromTheLeaveModule_WhenTurnedOff()
    {
        AddEmployee("usr-1", "Kwaliya", monthlySalary: 3100m);
        await DockingFromLeaveOffAsync();
        _leave.SetUnpaidDays("usr-1", 2);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Empty(payslip.LineItems);
        Assert.Equal(3100m, payslip.GrossPay);
        Assert.Empty(await _db.UnpaidLeaveSettlements.ToListAsync());   // nothing recorded as settled
    }

    [Fact]
    public async Task GenerateAsync_StillTakesTheRunsOwnUnpaidLeaveLine_WhenLeaveDockingIsOff()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 2600m);
        await DockingFromLeaveOffAsync();
        _leave.SetUnpaidDays("usr-1", 1);
        var run = await CreateRunAsync();
        await AddAdjustmentAsync(run.Id, profile.Id, manualJson: PayrollRunAdjustments.Serialize(new List<ManualLineItem>
        {
            new() { Kind = PayslipLineKind.DEDUCTION, Category = PayrollAdjustmentCategories.DeductUnpaidLeave, Label = "U/L (KK1 / FD)", Amount = 100m },
        }));

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        var unpaid = Assert.Single(payslip.LineItems, l => l.Category == PayrollAdjustmentCategories.DeductUnpaidLeave);
        Assert.Equal("U/L (KK1 / FD)", unpaid.Label);
        Assert.Equal(2500m, payslip.GrossPay);
    }

    [Fact]
    public async Task GenerateAsync_StillDocksDaysTypedOnTheRun_WhenLeaveDockingIsOff()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 3100m);
        await DockingFromLeaveOffAsync();
        var run = await CreateRunAsync();
        await TypeUnpaidDaysAsync(run, profile, 1m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(100m, Assert.Single(payslip.LineItems).Amount);   // 3100 / 31
    }

    // ---- Unpaid days typed on the run (staff not on the Leave module yet) ----

    private async Task TypeUnpaidDaysAsync(PayrollRunDto run, EmployeeProfile profile, decimal? days)
    {
        _db.PayrollRunAdjustments.Add(new PayrollRunAdjustment
        {
            OrganizationId = "org-1", PayrollRunId = run.Id, EmployeeProfileId = profile.Id,
            UnpaidLeaveDays = days, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
    }

    // Priced exactly as approved unpaid leave is: the same line, the same rate.
    [Fact]
    public async Task GenerateAsync_DocksUnpaidDaysTypedOnTheRun()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 3100m);
        var run = await CreateRunAsync();
        await TypeUnpaidDaysAsync(run, profile, 1.5m);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);
        var line = Assert.Single(payslip.LineItems);

        Assert.Equal("Unpaid Leave", line.Label);
        Assert.Equal(150m, line.Amount);   // 3100 / 31 × 1.5
        Assert.Equal(1.5m, payslip.UnpaidLeaveDays);
    }

    // Typed days REPLACE the Leave module's — never both, or a day applied
    // for there and typed here would be docked twice. 0 means "none".
    [Theory]
    [InlineData(3, 300)]
    [InlineData(0, 0)]
    public async Task GenerateAsync_TypedUnpaidDaysReplaceApprovedLeave(int typed, int expectedDock)
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 3100m);
        _leave.SetUnpaidDays("usr-1", 2);
        var run = await CreateRunAsync();
        await TypeUnpaidDaysAsync(run, profile, typed);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(expectedDock, payslip.LineItems.Where(l => l.Label == "Unpaid Leave").Sum(l => l.Amount));
    }

    // Left blank: the Leave module's approved days, as before.
    [Fact]
    public async Task GenerateAsync_BlankTypedDaysUseApprovedLeave()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 3100m);
        _leave.SetUnpaidDays("usr-1", 2);
        var run = await CreateRunAsync();
        await TypeUnpaidDaysAsync(run, profile, null);

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(200m, Assert.Single(payslip.LineItems).Amount);
    }

    // ---- PCB borne by employer ----

    // Last year's employer-paid PCB is this year's income: the person's first
    // run of the year carries it as a taxable, non-cash perquisite — once.
    [Fact]
    public async Task GenerateAsync_AddsLastYearsEmployerPaidPcbAsAPerquisiteOnTheFirstRunOfTheYear()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);
        profile.PcbBorneByEmployer = true;
        await _db.SaveChangesAsync();

        var lastYear = await CreateRunAsync(2025, 1);   // a month PCB is due on its own
        var lastYearSlip = await GenerateOneAsync(lastYear);
        Assert.True(lastYearSlip.Pcb > 0m);
        Assert.Equal(lastYearSlip.Pcb, lastYearSlip.PcbBorneByEmployer);
        Assert.Equal(lastYearSlip.GrossPay - lastYearSlip.EpfEmployee - lastYearSlip.SocsoEmployee
                     - lastYearSlip.EisEmployee - lastYearSlip.SkbbkEmployee, lastYearSlip.NetPay);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == lastYear.Id)).Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var january = await GenerateOneAsync(await CreateRunAsync(2026, 1));

        var line = Assert.Single(january.LineItems, l => l.Category == "bik_tax_borne_by_employer");
        Assert.Equal("Tax Borne by Employer – 2025 (perquisite)", line.Label);
        Assert.Equal(lastYearSlip.PcbBorneByEmployer, line.Amount);
        Assert.Equal(9000m, january.GrossPay);               // never paid out
        Assert.True(january.Pcb > lastYearSlip.Pcb);         // but taxed

        Assert.DoesNotContain((await GenerateOneAsync(await CreateRunAsync(2026, 2))).LineItems,
            l => l.Category == "bik_tax_borne_by_employer");
    }

    // Last year's month approved AFTER this year's first draft was built: the
    // draft left that month's borne PCB out of the perquisite, so it must be
    // re-run before it can go for approval.
    [Fact]
    public async Task ApproveAsync_MarksNextYearsDraftsStale_WhenItsPcbWasBorneByTheEmployer()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);
        profile.PcbBorneByEmployer = true;
        await _db.SaveChangesAsync();

        var lastYear = await CreateRunAsync(2025, 1);   // a month PCB is due on its own
        Assert.True((await GenerateOneAsync(lastYear)).PcbBorneByEmployer > 0m);
        var january = await CreateRunAsync(2026, 1);
        await GenerateOneAsync(january);
        Assert.False((await _service.GetAsync(january.Id))!.Run.IsStale);

        (await _db.PayrollRuns.FirstAsync(r => r.Id == lastYear.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();
        Assert.True((await _service.ApproveAsync(lastYear.Id)).Ok);

        Assert.True((await _service.GetAsync(january.Id))!.Run.IsStale);
    }

    // The year-to-date cascade stops at December, but next year's first run
    // carries this year's borne PCB — so reverting this year waits for it.
    [Fact]
    public async Task RevertToDraftAsync_Refuses_WhileNextYearsRunCarriesTheBornePcb()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 9000m);
        profile.PcbBorneByEmployer = true;
        await _db.SaveChangesAsync();

        var lastYear = await CreateRunAsync(2025, 1);   // a month PCB is due on its own
        Assert.True((await GenerateOneAsync(lastYear)).PcbBorneByEmployer > 0m);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == lastYear.Id)).Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();
        var january = await CreateRunAsync(2026, 1);
        await GenerateOneAsync(january);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == january.Id)).Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        var refused = await _service.RevertToDraftAsync(lastYear.Id);
        Assert.False(refused.Ok);
        Assert.Contains("January 2026", refused.Error);

        Assert.True((await _service.RevertToDraftAsync(january.Id)).Ok);
        Assert.True((await _service.RevertToDraftAsync(lastYear.Id)).Ok);
    }

    // ---- Unpaid leave decided after its month was filed ----

    private static UnpaidLeavePartDto Leave(
        string id, int month, double days, DateTime decidedAt,
        LeaveStatus status = LeaveStatus.APPROVED, bool paid = false) =>
        new(id, "usr-1", "type-unpaid", paid, status,
            new DateTime(2026, month, 14), new DateTime(2026, month, 14).AddDays(days - 1), decidedAt, days);

    private void Replace(UnpaidLeavePartDto part)
    {
        _leave.Parts.RemoveAll(p => p.ApplicationId == part.ApplicationId);
        _leave.Parts.Add(part);
    }

    // ─── Team chat ──────────────────────────────────────────────────────

    [Fact]
    public async Task ApprovingTheFirstRun_IsSaidAsTheCompanysFirstPayroll_AndTheNextIsNot()
    {
        AddEmployee("usr-1", "Aisyah");
        await _db.SaveChangesAsync();

        await FiledThroughApprovalAsync(1);
        await FiledThroughApprovalAsync(2);

        Assert.Equal(
            ["payroll-approved January 2026 first=True", "payroll-approved February 2026 first=False"],
            _teamChat.Said.Where(s => s.StartsWith("payroll-approved")));
    }

    [Fact]
    public async Task ReApprovingAfterARevert_IsNotAnotherFirstPayroll()
    {
        AddEmployee("usr-1", "Aisyah");
        await _db.SaveChangesAsync();

        var january = await FiledThroughApprovalAsync(1);
        Assert.True((await _service.RevertToDraftAsync(january.Id)).Ok);
        Assert.True((await _service.GenerateAsync(january.Id)).Ok);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == january.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();
        Assert.True((await _service.ApproveAsync(january.Id)).Ok);

        Assert.Equal(
            ["payroll-approved January 2026 first=True", "payroll-approved January 2026 first=False"],
            _teamChat.Said.Where(s => s.StartsWith("payroll-approved")));
    }

    [Fact]
    public async Task DeletingADraft_AndRevertingAnApprovedRun_AreSaid()
    {
        AddEmployee("usr-1", "Aisyah");
        await _db.SaveChangesAsync();

        var filed = await FiledThroughApprovalAsync(1);
        Assert.True((await _service.RevertToDraftAsync(filed.Id)).Ok);
        Assert.True((await _service.DeleteDraftAsync(filed.Id)).Ok);

        Assert.Contains("payroll-reverted January 2026 also=0", _teamChat.Said);
        Assert.Contains("payroll-deleted January 2026", _teamChat.Said);
    }

    // Generated and approved through the service, so what it settled is final.
    private async Task<PayrollRunDto> FiledThroughApprovalAsync(int month)
    {
        var run = await CreateRunAsync(2026, month);
        Assert.True((await _service.GenerateAsync(run.Id)).Ok);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == run.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();
        Assert.True((await _service.ApproveAsync(run.Id)).Ok);
        return run;
    }

    private async Task<PayslipDto> GenerateOneAsync(PayrollRunDto run) =>
        Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

    // Approved after September was filed: docked on October at September's
    // rate (3000 ÷ 30 calendar days), and once — not again on November.
    [Fact]
    public async Task GenerateAsync_DocksLateApprovedUnpaidLeaveFromAFiledMonthOnce()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        await FiledThroughApprovalAsync(9);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddMinutes(1)));

        var october = await CreateRunAsync(2026, 10);
        await GenerateOneAsync(october);
        var payslip = await GenerateOneAsync(october);   // re-running changes nothing

        var line = Assert.Single(payslip.LineItems);
        Assert.Equal("Unpaid Leave – Sep 2026 (approved late, 2 days)", line.Label);
        Assert.Equal(200m, line.Amount);
        Assert.Null(payslip.UnpaidLeaveDays);   // October's own: none

        (await _db.PayrollRuns.FirstAsync(r => r.Id == october.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();
        Assert.True((await _service.ApproveAsync(october.Id)).Ok);

        Assert.Empty((await GenerateOneAsync(await CreateRunAsync(2026, 11))).LineItems);
    }

    // September filed with docking from the Leave module OFF (the timesheet
    // carried the leave), then switched back ON: September's leave record is
    // not docked again on October as "approved late".
    [Fact]
    public async Task GenerateAsync_DoesNotReopenAMonthFiledWithLeaveDockingOff()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        var settings = new PayrollSettings { OrganizationId = "org-1", DockApprovedUnpaidLeave = false };
        _db.PayrollSettings.Add(settings);
        await _db.SaveChangesAsync();
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddMinutes(-5)));
        await FiledThroughApprovalAsync(9);

        settings.DockApprovedUnpaidLeave = true;
        await _db.SaveChangesAsync();

        Assert.Empty((await GenerateOneAsync(await CreateRunAsync(2026, 10))).LineItems);
    }

    // Docked in September, cancelled afterwards: paid back on October as
    // arrears of wages.
    [Fact]
    public async Task GenerateAsync_RefundsUnpaidLeaveCancelledAfterItsMonthWasFiled()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-1)));
        await FiledThroughApprovalAsync(9);
        Replace(Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-1), LeaveStatus.CANCELLED));

        var payslip = await GenerateOneAsync(await CreateRunAsync(2026, 10));

        var line = Assert.Single(payslip.LineItems);
        Assert.Equal("Unpaid Leave refund – Sep 2026 (2 days)", line.Label);
        Assert.Equal(200m, line.Amount);
        Assert.Equal(3200m, payslip.GrossPay);
    }

    // Leave settled in its month is never recounted: making its type paid
    // later (or changing the work week or holidays) doesn't re-price it.
    [Fact]
    public async Task GenerateAsync_DoesNotRepriceAFiledMonthWhenTheLeaveTypeChanges()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-1)));
        await FiledThroughApprovalAsync(9);
        Replace(Leave("leave-a", 9, 1, DateTime.UtcNow.AddDays(-1), paid: true) with
        {
            EndDate = new DateTime(2026, 9, 15),   // same dates as settled
        });

        Assert.Empty((await GenerateOneAsync(await CreateRunAsync(2026, 10))).LineItems);
    }

    // Leave approved BEFORE its month was generated was docked by it, even
    // when no settlement was recorded (a month filed before they existed).
    [Fact]
    public async Task GenerateAsync_DoesNotDockAgainLeaveItsOwnMonthAlreadyCounted()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-1)));
        await FiledThroughApprovalAsync(9);
        _db.UnpaidLeaveSettlements.RemoveRange(_db.UnpaidLeaveSettlements);
        foreach (var filed in _db.Payslips) filed.TracksUnpaidLeave = false;   // filed before the records
        await _db.SaveChangesAsync();

        Assert.Empty((await GenerateOneAsync(await CreateRunAsync(2026, 10))).LineItems);
    }

    // Approving a run settles its leave for good; a later draft built before
    // that may have settled the same leave, so it must be re-run.
    [Fact]
    public async Task ApproveAsync_MarksLaterDraftsToReRun()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        await FiledThroughApprovalAsync(9);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddMinutes(1)));
        var october = await CreateRunAsync(2026, 10);
        await GenerateOneAsync(october);
        var november = await CreateRunAsync(2026, 11);
        await GenerateOneAsync(november);

        (await _db.PayrollRuns.FirstAsync(r => r.Id == october.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();
        Assert.True((await _service.ApproveAsync(october.Id)).Ok);

        Assert.True((await _service.GetAsync(november.Id))!.Run.IsStale);
        Assert.Empty((await GenerateOneAsync(november)).LineItems);   // October settled it
    }

    // Reverting makes what a run settled provisional: September re-run docks
    // the leave itself, and October (carried it, reverted with September)
    // drops the carry once re-run.
    [Fact]
    public async Task RevertToDraftAsync_LetsTheEarlierMonthDockItself_WithoutDockingTwice()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        var september = await FiledThroughApprovalAsync(9);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddMinutes(1)));
        var october = await FiledThroughApprovalAsync(10);
        Assert.Single(await _db.UnpaidLeaveSettlements.Where(s => s.Final).ToListAsync());

        Assert.True((await _service.RevertToDraftAsync(september.Id)).Ok);   // October goes with it
        Assert.Empty(await _db.UnpaidLeaveSettlements.Where(s => s.Final).ToListAsync());

        var septemberAgain = await GenerateOneAsync(september);
        Assert.Equal(2m, septemberAgain.UnpaidLeaveDays);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == september.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();
        Assert.True((await _service.ApproveAsync(september.Id)).Ok);

        Assert.True((await _service.GetAsync(october.Id))!.Run.IsStale);
        Assert.Empty((await GenerateOneAsync(october)).LineItems);
    }

    // An admin edit that moves approved unpaid leave INTO a filed month
    // doesn't change when it was approved — but that month's payslip recorded
    // what it docked, and this wasn't among it.
    [Fact]
    public async Task GenerateAsync_DocksLeaveMovedIntoAFiledMonthByAnEdit()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        await FiledThroughApprovalAsync(9);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-30)));   // approved long ago

        var line = Assert.Single((await GenerateOneAsync(await CreateRunAsync(2026, 10))).LineItems);

        Assert.Equal("Unpaid Leave – Sep 2026 (approved late, 2 days)", line.Label);
    }

    // Reverting September sends a later month awaiting approval back to
    // draft, to be re-run — not approved on what it settled for September.
    [Fact]
    public async Task RevertToDraftAsync_SendsALaterRunAwaitingApprovalBackToDraft()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        var september = await FiledThroughApprovalAsync(9);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddMinutes(1)));
        var october = await CreateRunAsync(2026, 10);
        await GenerateOneAsync(october);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == october.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();

        Assert.Contains("October 2026", Assert.Single(await _service.GetRevertImpactAsync(september.Id)));
        var reverted = await _service.RevertToDraftAsync(september.Id);

        Assert.True(reverted.Ok);
        var octoberNow = (await _service.GetAsync(october.Id))!.Run;
        Assert.Equal(PayrollRunStatus.DRAFT, octoberNow.Status);
        Assert.True(octoberNow.IsStale);
        Assert.False((await _service.ApproveAsync(october.Id)).Ok);
    }

    // A settled leave moved to other dates with the same day count still
    // gets a fresh record, so a later holiday change doesn't re-price it.
    [Fact]
    public async Task GenerateAsync_RecordsAnEditedLeaveEvenWhenItsDaysDontChange()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-1)));
        await FiledThroughApprovalAsync(9);
        var moved = Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-1)) with
        {
            StartDate = new DateTime(2026, 9, 21), EndDate = new DateTime(2026, 9, 22),
        };
        Replace(moved);
        var october = await CreateRunAsync(2026, 10);
        Assert.Empty((await GenerateOneAsync(october)).LineItems);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == october.Id)).Status = PayrollRunStatus.PENDING_APPROVAL;
        await _db.SaveChangesAsync();
        Assert.True((await _service.ApproveAsync(october.Id)).Ok);

        Replace(moved with { Days = 1 });   // a holiday added on the 22nd since

        Assert.Empty((await GenerateOneAsync(await CreateRunAsync(2026, 11))).LineItems);
    }

    // Moved out of September (refunded there, docked in October), then moved
    // back: September docks it again.
    [Fact]
    public async Task GenerateAsync_DocksLeaveMovedOutOfAFiledMonthAndBackAgain()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        var inSeptember = Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-30));
        _leave.Parts.Add(inSeptember);
        await FiledThroughApprovalAsync(9);

        Replace(inSeptember with { StartDate = new DateTime(2026, 10, 14), EndDate = new DateTime(2026, 10, 15) });
        await FiledThroughApprovalAsync(10);    // refunds September, docks October

        Replace(inSeptember);                   // back to 14–15 Sep
        var november = await GenerateOneAsync(await CreateRunAsync(2026, 11));

        Assert.Contains(november.LineItems, l => l.Label == "Unpaid Leave – Sep 2026 (approved late, 2 days)");
        Assert.Contains(november.LineItems, l => l.Label == "Unpaid Leave refund – Oct 2026 (2 days)");
    }

    private PayrollRun StoredRun(int month, PayrollRunStatus status, int number, params EmployeeProfile[] people)
    {
        var run = new PayrollRun
        {
            OrganizationId = "org-1", PeriodYear = 2026, PeriodMonth = month, Status = status,
            RunNumber = number, Name = number == 1 ? null : $"Run {number}",
            GeneratedAt = DateTime.UtcNow.AddDays(-1),
        };
        _db.PayrollRuns.Add(run);
        foreach (var person in people)
        {
            _db.PayrollRunMembers.Add(new PayrollRunMember
            {
                OrganizationId = "org-1", PayrollRunId = run.Id, EmployeeProfileId = person.Id,
                PeriodYear = 2026, PeriodMonth = month,
            });
        }
        return run;
    }

    // Split September {Ali} reaches October {Ali, Ben}, which reaches
    // November {Ben}: reverting September takes October back to draft and
    // sends November (awaiting approval) back too — November's figures were
    // built on October's.
    [Fact]
    public async Task RevertToDraftAsync_ReachesRunsLinkedThroughAnotherRun()
    {
        var ali = AddEmployee("usr-1", "Ali");
        var ben = AddEmployee("usr-2", "Ben");
        var septemberAli = StoredRun(9, PayrollRunStatus.SUBMITTED, 1, ali);
        StoredRun(9, PayrollRunStatus.SUBMITTED, 2, ben);
        var october = StoredRun(10, PayrollRunStatus.SUBMITTED, 1, ali, ben);
        var novemberBen = StoredRun(11, PayrollRunStatus.PENDING_APPROVAL, 1, ben);
        await _db.SaveChangesAsync();

        Assert.Equal(2, (await _service.GetRevertImpactAsync(septemberAli.Id)).Count);
        Assert.True((await _service.RevertToDraftAsync(septemberAli.Id)).Ok);

        Assert.Equal(PayrollRunStatus.DRAFT, (await _service.GetAsync(october.Id))!.Run.Status);
        var november = (await _service.GetAsync(novemberBen.Id))!.Run;
        Assert.Equal(PayrollRunStatus.DRAFT, november.Status);
        Assert.True(november.IsStale);
    }

    // A later draft was built on the reverted month's figures, so it must be
    // re-run before it can be sent for approval.
    [Fact]
    public async Task RevertToDraftAsync_MarksLaterDraftsToReRun()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        var august = await FiledThroughApprovalAsync(8);
        var october = await CreateRunAsync(2026, 10);
        await GenerateOneAsync(october);

        Assert.True((await _service.RevertToDraftAsync(august.Id)).Ok);

        Assert.True((await _service.GetAsync(october.Id))!.Run.IsStale);
    }

    // An approved unpaid part that counted 0 days (a weekend) is recorded at
    // 0, so a later change to the work week doesn't dock it.
    [Fact]
    public async Task GenerateAsync_DoesNotDockAZeroDayPartAfterTheWorkWeekChanges()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        var weekend = Leave("leave-a", 9, 2, DateTime.UtcNow.AddDays(-30)) with { Days = 0 };
        _leave.Parts.Add(weekend);
        await FiledThroughApprovalAsync(9);
        Replace(weekend with { Days = 1 });   // now a six-day week

        Assert.Empty((await GenerateOneAsync(await CreateRunAsync(2026, 10))).LineItems);
    }

    // An imported month's figures came from the previous system, which may
    // already have docked it; a month whose unpaid days were typed on the run
    // replaced the Leave module's on purpose. Neither is revisited.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GenerateAsync_LeavesImportedAndTypedMonthsAlone(bool imported, bool typed)
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 3000m);
        var september = await FiledThroughApprovalAsync(9);
        var stored = await _db.PayrollRuns.FirstAsync(r => r.Id == september.Id);
        if (imported) stored.Source = PayrollRunSource.IMPORTED;
        if (typed)
        {
            _db.PayrollRunAdjustments.Add(new PayrollRunAdjustment
            {
                OrganizationId = "org-1", PayrollRunId = september.Id, EmployeeProfileId = profile.Id,
                UnpaidLeaveDays = 0m, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        }
        await _db.SaveChangesAsync();
        _leave.Parts.Add(Leave("leave-a", 9, 2, DateTime.UtcNow.AddMinutes(1)));

        Assert.Empty((await GenerateOneAsync(await CreateRunAsync(2026, 10))).LineItems);
    }

    [Fact]
    public async Task GenerateAsync_AddsNoUnpaidLeaveLineWhenThereIsNone()
    {
        AddEmployee("usr-1", "Aisyah");
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Empty(payslip.LineItems);
        Assert.Null(payslip.UnpaidLeaveDays);
    }

    // ─── Phase 6a: the PCB breakdown snapshot ───────────────────────────

    // The payslip stores the formula that produced ITS deduction, so a
    // Detailed Calculations PDF rendered years later shows the arithmetic
    // that actually applied rather than today's rates.
    [Fact]
    public async Task GenerateAsync_SnapshotsThePcbBreakdownOnEveryPayslip()
    {
        AddEmployee("usr-1", "Aisyah", monthlySalary: 8000m);
        var run = await CreateRunAsync();

        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.NotNull(payslip.PcbCalculationJson);

        var breakdown = System.Text.Json.JsonSerializer.Deserialize<PcbBreakdown>(
            payslip.PcbCalculationJson!,
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            });

        Assert.NotNull(breakdown);
        Assert.Equal(PcbFormula.Resident, breakdown!.Formula);

        // The snapshot explains the figure that was actually withheld.
        Assert.Equal(payslip.PcbNormal, breakdown.PcbNormal);
        Assert.Equal(payslip.PcbAdditional, breakdown.PcbAdditional);
        Assert.Equal(breakdown.YearlyTax, Math.Max(0m, (breakdown.P - breakdown.M) * breakdown.R + breakdown.B));
    }

    // ─── Loan repayments (phase 8a) ─────────────────────────────────────

    // The point of the whole slice: a recorded loan turns into a deduction on
    // the payslip, without anyone typing it into the run.
    [Fact]
    public async Task GenerateAsync_DeductsAnActiveLoanInstallment()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5000m);
        await _loanService.CreateAsync(new SaveEmployeeLoanDto
        {
            EmployeeProfileId = profile.Id,
            PrincipalAmount = 1200m,
            Mode = LoanRepaymentMode.FIXED,
            InstallmentCount = 12,
            StartYear = 2026,
            StartMonth = 1,
        });

        var run = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(run.Id);

        var payslip = (await _service.GetAsync(run.Id))!.Payslips.Single();

        Assert.Contains(payslip.LineItems, li =>
            li.Category == PayrollAdjustmentCategories.DeductLoanRepayment && li.Amount == 100m);

        // And the balance after it is saved with the payslip.
        var statement = Assert.Single(LoanStatements.Parse(_db.Payslips.Single().LoanStatementJson));
        Assert.Equal((100m, 1100m, 11), (statement.PaidThisMonth, statement.Balance, statement.PaymentsLeft));
    }

    // February's statement counted January's repayment as taken.
    [Theory]
    [InlineData(2026, 1, 2026, 2)]
    [InlineData(2026, 12, 2027, 1)]
    public async Task DeletingADraft_MakesLaterLoanStatementsStale(int year, int month, int laterYear, int laterMonth)
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5000m);
        await _loanService.CreateAsync(new SaveEmployeeLoanDto
        {
            EmployeeProfileId = profile.Id,
            PrincipalAmount = 300m,
            Mode = LoanRepaymentMode.FIXED,
            InstallmentCount = 3,
            StartYear = year,
            StartMonth = month,
        });
        var first = await CreateRunAsync(year, month);
        await _service.GenerateAsync(first.Id);
        var later = await CreateRunAsync(laterYear, laterMonth);
        await _service.GenerateAsync(later.Id);
        Assert.False((await _service.GetAsync(later.Id))!.Run.IsStale);

        Assert.True((await _service.DeleteDraftAsync(first.Id)).Ok);

        Assert.True((await _service.GetAsync(later.Id))!.Run.IsStale);
    }

    // Repaying a loan is the employee spending money they earned, not earning
    // less. Every statutory base has to be computed BEFORE it comes off, or
    // the employer under-contributes and LHDN under-collects.
    [Fact]
    public async Task GenerateAsync_ALoanDoesNotShrinkTheStatutoryBases()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5000m);

        // The SAME run generated twice, so the comparison isolates the loan.
        // Comparing two different months would fold in that month's own PCB
        // annualisation and prove nothing.
        var run = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(run.Id);
        var withoutLoan = (await _service.GetAsync(run.Id))!.Payslips.Single();

        await _loanService.CreateAsync(new SaveEmployeeLoanDto
        {
            EmployeeProfileId = profile.Id,
            PrincipalAmount = 1200m,
            Mode = LoanRepaymentMode.FIXED,
            InstallmentCount = 12,
            StartYear = 2026,
            StartMonth = 1,
        });

        await _service.GenerateAsync(run.Id);
        var withLoan = (await _service.GetAsync(run.Id))!.Payslips.Single();

        Assert.Equal(withoutLoan.EpfEmployee, withLoan.EpfEmployee);
        Assert.Equal(withoutLoan.SocsoEmployee, withLoan.SocsoEmployee);
        Assert.Equal(withoutLoan.EisEmployee, withLoan.EisEmployee);
        Assert.Equal(withoutLoan.GrossPay, withLoan.GrossPay);
        Assert.Equal(withoutLoan.Pcb, withLoan.Pcb);

        // Only the take-home moves, and by exactly the installment.
        Assert.Equal(withoutLoan.NetPay - 100m, withLoan.NetPay);
    }

    // An advance is its own line beside a loan, and like a loan it comes off
    // take-home only — unlike "Advance Deduction", which cuts the wage.
    [Fact]
    public async Task GenerateAsync_AnAdvanceIsItsOwnLine_AndOnlyLowersNetPay()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5000m);
        var run = await CreateRunAsync(2026, 1);
        await _service.GenerateAsync(run.Id);
        var before = (await _service.GetAsync(run.Id))!.Payslips.Single();

        foreach (var (type, amount) in new[] { (EmployeeLoanType.LOAN, 100m), (EmployeeLoanType.ADVANCE, 300m) })
        {
            await _loanService.CreateAsync(new SaveEmployeeLoanDto
            {
                EmployeeProfileId = profile.Id,
                Type = type,
                PrincipalAmount = amount,
                Mode = LoanRepaymentMode.FIXED,
                InstallmentCount = 1,
                StartYear = 2026,
                StartMonth = 1,
            });
        }

        await _service.GenerateAsync(run.Id);
        var after = (await _service.GetAsync(run.Id))!.Payslips.Single();

        Assert.Equal(100m, after.LineItems.Single(li => li.Category == PayrollAdjustmentCategories.DeductLoanRepayment).Amount);
        Assert.Equal(300m, after.LineItems.Single(li => li.Category == PayrollAdjustmentCategories.DeductAdvanceRepayment).Amount);
        Assert.Equal(before.GrossPay, after.GrossPay);
        Assert.Equal(before.EpfEmployee, after.EpfEmployee);
        Assert.Equal(before.SocsoEmployee, after.SocsoEmployee);
        Assert.Equal(before.Pcb, after.Pcb);
        Assert.Equal(before.NetPay - 400m, after.NetPay);
    }

    [Fact]
    public async Task GenerateAsync_ACancelledLoanDeductsNothing()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5000m);
        var loan = await _loanService.CreateAsync(new SaveEmployeeLoanDto
        {
            EmployeeProfileId = profile.Id,
            PrincipalAmount = 1200m,
            Mode = LoanRepaymentMode.FIXED,
            InstallmentCount = 12,
            StartYear = 2026,
            StartMonth = 1,
        });
        await _loanService.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);

        var payslip = await GeneratedPayslipAsync(2026, 1);

        Assert.DoesNotContain(payslip.LineItems, li =>
            li.Category == PayrollAdjustmentCategories.DeductLoanRepayment);
    }

    // A loan that has run its course stops on its own, without anyone
    // remembering to close it.
    [Fact]
    public async Task GenerateAsync_ALoanPastItsLastInstallmentDeductsNothing()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 5000m);
        await _loanService.CreateAsync(new SaveEmployeeLoanDto
        {
            EmployeeProfileId = profile.Id,
            PrincipalAmount = 200m,
            Mode = LoanRepaymentMode.FIXED,
            InstallmentCount = 2,
            StartYear = 2026,
            StartMonth = 1,
        });

        var third = await GeneratedPayslipAsync(2026, 3);

        Assert.DoesNotContain(third.LineItems, li =>
            li.Category == PayrollAdjustmentCategories.DeductLoanRepayment);
    }

    private async Task<PayslipDto> GeneratedPayslipAsync(int year, int month)
    {
        var run = await CreateRunAsync(year, month);
        await _service.GenerateAsync(run.Id);

        return (await _service.GetAsync(run.Id))!.Payslips.Single();
    }

    // ─── The previous employer, item by item (TP3) ──────────────────────

    private PcbBreakdown TP3Breakdown(PayslipDto payslip) =>
        System.Text.Json.JsonSerializer.Deserialize<PcbBreakdown>(
            payslip.PcbCalculationJson!,
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            })!;

    private async Task<PayslipDto> JulyJoinerAsync(string prevByCategoryJson, string fixedAllowancesJson)
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 20000m,
            joinDate: new DateTime(2026, 7, 1), fixedAllowancesJson: fixedAllowancesJson);
        profile.PrevEmploymentYear = 2026;
        profile.PrevRemuneration = 60000m;
        profile.PrevByCategoryJson = prevByCategoryJson;
        await _db.SaveChangesAsync();

        var run = await CreateRunAsync(2026, 7);
        return Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);
    }

    // The 2026 MTD test's Employee A: the previous employer already paid
    // RM 3,600 of the RM 6,000 travel exemption. That is not pay and not a
    // relief — July's RM 500 is still exempt, and ΣLP stays empty.
    [Fact]
    public async Task APreviousEmployersExemptAllowance_UsesUpTheCeiling_ButIsNotARelief()
    {
        var payslip = await JulyJoinerAsync(
            """[{"category":"allowance_travel_official","amount":3600}]""",
            """[{"category":"allowance_travel_official","name":"Travel","amount":500}]""");

        var pcb = TP3Breakdown(payslip);
        Assert.Equal(20000m, pcb.Y1);      // the RM 500 is inside what is left
        Assert.Equal(0m, pcb.SumLp);
    }

    // Once the previous employer's use is counted, the ceiling runs out here:
    // RM 5,800 used there leaves RM 200, so RM 300 of July's RM 500 is taxed.
    [Fact]
    public async Task APreviousEmployersExemptAllowance_CanExhaustTheCeiling()
    {
        var payslip = await JulyJoinerAsync(
            """[{"category":"allowance_travel_official","amount":5800}]""",
            """[{"category":"allowance_travel_official","name":"Travel","amount":500}]""");

        Assert.Equal(20300m, TP3Breakdown(payslip).Y1);
    }

    // A TP1 relief the previous employer already gave counts in ΣLP AND uses
    // up its yearly limit: RM 2,500 of lifestyle there leaves nothing here.
    [Fact]
    public async Task APreviousEmployersTp1Relief_IsInSumLp_AndUsesUpTheLimit()
    {
        var payslip = await JulyJoinerAsync(
            """[{"category":"deduct_tp1_lifestyle","amount":2500}]""",
            """[{"category":"deduct_tp1_lifestyle","name":"Lifestyle","amount":800}]""");

        var pcb = TP3Breakdown(payslip);
        Assert.Equal(2500m, pcb.SumLp);
        var lifestyle = Assert.Single(payslip.LineItems, l => l.Category == "deduct_tp1_lifestyle");
        Assert.Equal(0m, lifestyle.PcbTaxableAmount);   // nothing left to grant
    }

    // A TP3 is for ONE year: the items are ignored in any other.
    [Fact]
    public async Task PreviousEmployerItems_ApplyOnlyInTheirYear()
    {
        var profile = AddEmployee("usr-1", "Aisyah", monthlySalary: 20000m,
            fixedAllowancesJson: """[{"category":"allowance_travel_official","name":"Travel","amount":500}]""");
        profile.PrevEmploymentYear = 2025;
        profile.PrevByCategoryJson = """[{"category":"allowance_travel_official","amount":6000}]""";
        await _db.SaveChangesAsync();

        var run = await CreateRunAsync(2026, 1);
        var payslip = Assert.Single((await _service.GenerateAsync(run.Id)).Result!.Detail.Payslips);

        Assert.Equal(20000m, TP3Breakdown(payslip).Y1);   // 2026's own RM 6,000 is untouched
    }

    // ─── An admin limited to some policies ──────────────────────────────
    //
    // They run payroll for their own people: Aisyah is on a policy they
    // cover, Bala isn't. A run is theirs to change only when everyone on it
    // is theirs; any other run they only view.

    private (EmployeeProfile Mine, EmployeeProfile Other) TwoPolicyCompany() =>
        (AddReadyEmployee("usr-1", "Aisyah", "E-001"), AddReadyEmployee("usr-2", "Bala", "E-002"));

    private void LimitTo(EmployeeProfile mine) => _scope.Limit(["usr-admin", mine.UserId], [mine.Id]);

    private Task<List<string>> RosterOfAsync(string runId) =>
        _db.PayrollRunMembers.IgnoreQueryFilters()
            .Where(m => m.PayrollRunId == runId)
            .Select(m => m.EmployeeProfileId)
            .ToListAsync();

    [Fact]
    public async Task ALimitedAdmin_RunsPayrollForTheirOwnPeople()
    {
        var (mine, _) = TwoPolicyCompany();
        LimitTo(mine);

        var created = await _service.CreateAsync(Period());
        Assert.True(created.Ok, created.Error);

        Assert.Null(await _service.OutsideScopeAsync(created.Run!.Id));
        Assert.Equal([mine.Id], await RosterOfAsync(created.Run.Id));   // Bala isn't on it
        Assert.Equal(1, (await _service.GenerateAsync(created.Run.Id)).Result!.PayslipCount);
        Assert.False(Assert.Single(await _service.GetAllAsync()).HasPeopleOutsideYourAccess);
    }

    [Fact]
    public async Task ALimitedAdmin_OnlyViewsARunWithAnyoneElse()
    {
        var (mine, _) = TwoPolicyCompany();
        var run = await CreateRunAsync();   // made by an admin who sees everyone
        LimitTo(mine);

        Assert.Contains("1 person outside the policies", await _service.OutsideScopeAsync(run.Id));
        Assert.True(Assert.Single(await _service.GetAllAsync()).HasPeopleOutsideYourAccess);
    }

    // A run of ONLY the other group's people is none of their business:
    // it isn't listed, and its link doesn't open.
    [Fact]
    public async Task ALimitedAdmin_DoesNotSeeARunWithNoneOfTheirPeople()
    {
        var (mine, _) = TwoPolicyCompany();
        var run = await _service.CreateAsync(new() { PeriodYear = 2026, PeriodMonth = 1, ExcludedEmployeeProfileIds = [mine.Id] });
        Assert.True(run.Ok, run.Error);
        LimitTo(mine);

        Assert.Empty(await _service.GetAllAsync());
        Assert.Null(await _service.GetAsync(run.Run!.Id));
    }

    // The hidden run still counts for the one-unnamed-run-a-month rule, so
    // the picker must say a name is needed — their list can't tell them.
    [Fact]
    public async Task ALimitedAdmin_IsToldToNameARun_WhenTheMonthHasAHiddenUnnamedOne()
    {
        var (mine, _) = TwoPolicyCompany();
        var theirs = await _service.CreateAsync(new() { PeriodYear = 2026, PeriodMonth = 1, ExcludedEmployeeProfileIds = [mine.Id] });
        Assert.True(theirs.Ok, theirs.Error);
        LimitTo(mine);

        Assert.Empty(await _service.GetAllAsync());
        Assert.True((await _service.GetPickerAsync(2026, 1)).MonthHasUnnamedRun);
        Assert.False((await _service.GetPickerAsync(2026, 2)).MonthHasUnnamedRun);
    }

    // One of theirs is enough to keep it listed (view-only, with the rest).
    [Fact]
    public async Task ALimitedAdmin_StillSeesARunWithSomeOfTheirPeople()
    {
        var (mine, _) = TwoPolicyCompany();
        var run = await _service.CreateAsync(Period());
        Assert.True(run.Ok, run.Error);
        LimitTo(mine);

        var listed = Assert.Single(await _service.GetAllAsync());
        Assert.True(listed.HasPeopleOutsideYourAccess);
        var detail = (await _service.GetAsync(run.Run!.Id))!;
        Assert.Equal([mine.Id], detail.MemberEmployeeProfileIds);
        Assert.True(detail.HasRoster);
    }

    // Their filtered view must not mistake the other group's run for an
    // empty one ("everyone"), or pin it to their people.
    [Fact]
    public async Task ALimitedAdmin_AddsTheirRunBesideAnotherGroupsRun()
    {
        var (mine, other) = TwoPolicyCompany();
        var theirs = await _service.CreateAsync(new() { PeriodYear = 2026, PeriodMonth = 1, ExcludedEmployeeProfileIds = [mine.Id] });
        Assert.True(theirs.Ok, theirs.Error);
        LimitTo(mine);

        var created = await _service.CreateAsync(new() { PeriodYear = 2026, PeriodMonth = 1, Name = "Outlet" });

        Assert.True(created.Ok, created.Error);
        Assert.Equal([mine.Id], await RosterOfAsync(created.Run!.Id));
        Assert.Equal([other.Id], await RosterOfAsync(theirs.Run!.Id));
        Assert.Null(await _service.OutsideScopeAsync(created.Run.Id));
        Assert.NotNull(await _service.OutsideScopeAsync(theirs.Run.Id));
    }

    [Fact]
    public async Task ALimitedAdmin_CannotStartARunOfNobody()
    {
        TwoPolicyCompany();
        _scope.Limit(["usr-admin"], []);

        var created = await _service.CreateAsync(Period());

        Assert.False(created.Ok);
        Assert.Contains("None of the people you picked", created.Error);
        Assert.Empty(await _db.PayrollRuns.ToListAsync());
    }

    // A run with no roster is everyone: re-running it pulls in whoever is
    // payable, so payslips that happen to be all theirs don't make it theirs.
    [Fact]
    public async Task ALimitedAdmin_OnlyViewsARunWithNoRoster_EvenIfItsPayslipsAreTheirs()
    {
        var mine = AddEmployee("usr-1", "Aisyah");   // not payroll-ready, so no roster is saved
        var run = await CreateRunAsync();
        Assert.Equal(1, (await _service.GenerateAsync(run.Id)).Result!.PayslipCount);
        LimitTo(mine);

        Assert.Contains("covers the whole company", await _service.OutsideScopeAsync(run.Id));
    }

    // Deleting a run takes its attached claims too; a scoped delete would
    // strand one it can't see, so a claim for someone else makes it not theirs.
    [Fact]
    public async Task ALimitedAdmin_OnlyViewsARunWithSomeoneElsesClaimOnIt()
    {
        var (mine, other) = TwoPolicyCompany();
        var run = await _service.CreateAsync(new() { PeriodYear = 2026, PeriodMonth = 1, ExcludedEmployeeProfileIds = [other.Id] });
        _db.PayrollRunClaims.Add(new PayrollRunClaim
        {
            OrganizationId = "org-1", PayrollRunId = run.Run!.Id, ClaimId = "clm-1",
            EmployeeProfileId = other.Id, Label = "Parking", Amount = 20m,
        });
        await _db.SaveChangesAsync();
        LimitTo(mine);

        Assert.Contains("1 person outside the policies", await _service.OutsideScopeAsync(run.Run.Id));
    }

    // January is all theirs, but February holds Bala too and was computed off
    // January's year-to-date — reverting January would reopen it.
    [Fact]
    public async Task ALimitedAdmin_CannotRevertIntoSomeoneElsesMonth()
    {
        var (mine, other) = TwoPolicyCompany();
        var january = await _service.CreateAsync(new() { PeriodYear = 2026, PeriodMonth = 1, ExcludedEmployeeProfileIds = [other.Id] });
        Assert.True((await _service.GenerateAsync(january.Run!.Id)).Ok);
        var february = await ApprovedMonthAsync(2);
        (await _db.PayrollRuns.FirstAsync(r => r.Id == january.Run.Id)).Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();
        LimitTo(mine);

        var reverted = await _service.RevertToDraftAsync(january.Run.Id);

        Assert.False(reverted.Ok);
        Assert.Contains("February 2026", reverted.Error);
        Assert.Equal(PayrollRunStatus.SUBMITTED, (await _db.PayrollRuns.FirstAsync(r => r.Id == february.Id)).Status);
    }
}
