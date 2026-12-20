using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Leave;
using AltomateHR.Api.Modules.Leave.Dtos;
using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Overtime;
using AltomateHR.Api.Modules.Overtime.Dtos;
using AltomateHR.Api.Modules.Overtime.Entities;
using AltomateHR.Api.Modules.Teams;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Claims;
using AltomateHR.Api.Tests.Common;
using AltomateHR.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.Leave;

// Requests for days of earned leave (replacement leave): the checks on asking,
// the approval chain, and an admin adding or taking back days.
public class LeaveCreditServiceTests : IDisposable
{
    // Thu 17 Dec 2026 in Malaysia. Sat 12 Dec is a rest day, Fri 11 Dec a
    // working day (Mon–Fri in the fake below).
    private static readonly DateTime Today = new(2026, 12, 17);
    private static readonly DateTime Saturday = new(2026, 12, 12);
    private static readonly DateTime Friday = new(2026, 12, 11);

    private readonly AppDbContext _db;

    public LeaveCreditServiceTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"leave-credits-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, new StubCurrentUser());
        _db.LeaveTypes.Add(new LeaveType
        {
            Id = "t-rl", OrganizationId = "org-1", Code = "REPLACEMENT", Name = "Replacement Leave",
            Paid = true, DaysSource = LeaveDaysSource.EARNED, GrantExpiryDays = 90,
            GrantRule = LeaveGrantRule.WORKED_OFF_DAY,
        });
        _db.LeaveTypes.Add(new LeaveType
        {
            Id = "t-haj", OrganizationId = "org-1", Code = "HAJ", Name = "Haj Leave",
            Paid = true, DaysSource = LeaveDaysSource.EARNED, GrantDays = 40, GrantLimit = LeaveGrantLimit.ONCE,
        });
        _db.LeaveTypes.Add(new LeaveType
        {
            Id = "t-al", OrganizationId = "org-1", Code = "ANNUAL", Name = "Annual", Paid = true, DefaultDays = 14,
        });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private LeaveCreditService Service(
        Dictionary<string, List<List<string>>>? chains = null,
        IEnumerable<OvertimeRequest>? overtime = null,
        DateTime? utcNow = null,
        Dictionary<string, List<string>>? projectsOf = null,
        (string ProjectId, DateTime Date)? projectHoliday = null) =>
        new(
            new LeaveCreditRequestRepository(_db),
            new LeaveCreditRepository(_db),
            new LeaveTypeRepository(_db),
            new LeaveApplicationRepository(_db),
            new FakeApprovalRouter(chains ?? new() { ["usr-emp"] = [["usr-super"]] }),
            new FakeSupervisionService(),
            TestDirectory.Over(new StubMembershipRepository(
                [new EmployeeIdentity("usr-emp", "emp@x.com", "Emp", "Employee")])),
            new FakeTeamService(projectsOf: projectsOf),
            new StubCurrentUser(),
            new FakeRealtimeService(),
            new FakeNotificationService(),
            new WeekdayCalendar(projectHoliday),
            new FakeOvertime(overtime ?? []),
            clock: new FixedClock(utcNow ?? Today.AddHours(2)));

    private static CreateLeaveCreditRequestDto Worked(DateTime day, double days = 1) => new()
    {
        LeaveTypeId = "t-rl", WorkedDate = day, Days = days,
    };

    [Fact]
    public async Task WorkingARestDay_GoesToTheApprover_AndApprovalGrantsADayThatLapsesIn90Days()
    {
        var service = Service();

        var asked = await service.RequestAsync(Worked(Saturday), "usr-emp");
        Assert.True(asked.Ok, asked.Error);
        Assert.Equal(LeaveStatus.PENDING, asked.Request!.Status);
        Assert.Empty(_db.LeaveCredits);

        var decided = await service.ApproveAsync(asked.Request.Id, "usr-super", grantedDays: null);
        Assert.True(decided.Transitioned, decided.Error);

        var credit = Assert.Single(_db.LeaveCredits);
        Assert.Equal(1, credit.Days);
        Assert.Equal(Saturday, credit.EarnedOn);
        Assert.Equal(Saturday.AddDays(90), credit.ExpiresAt);
        Assert.Equal(asked.Request.Id, credit.RequestId);
    }

    [Fact]
    public async Task ANormalWorkingDay_EarnsNoReplacementLeave()
    {
        var result = await Service().RequestAsync(Worked(Friday), "usr-emp");

        Assert.False(result.Ok);
        Assert.Contains("normal working day", result.Error);
    }

    [Fact]
    public async Task AFutureDate_IsRefused()
    {
        var result = await Service().RequestAsync(Worked(new DateTime(2026, 12, 19)), "usr-emp");

        Assert.False(result.Ok);
        Assert.Contains("future", result.Error);
    }

    [Fact]
    public async Task OneWorkedDate_CanOnlyBeClaimedOnce()
    {
        var service = Service();
        Assert.True((await service.RequestAsync(Worked(Saturday), "usr-emp")).Ok);

        var again = await service.RequestAsync(Worked(Saturday, 0.5), "usr-emp");

        Assert.False(again.Ok);
        Assert.Contains("already asked", again.Error);
    }

    [Fact]
    public async Task ADayClaimedAsOvertime_CannotAlsoEarnReplacementLeave()
    {
        var service = Service(overtime:
        [
            new OvertimeRequest { EmployeeId = "usr-emp", WorkDate = Saturday, Status = OvertimeStatus.APPROVED },
        ]);

        var result = await service.RequestAsync(Worked(Saturday), "usr-emp");

        Assert.False(result.Ok);
        Assert.Contains("overtime", result.Error);
    }

    [Fact]
    public async Task OneDayWorked_EarnsAtMostOneDay()
    {
        var result = await Service().RequestAsync(Worked(Saturday, 2), "usr-emp");

        Assert.False(result.Ok);
    }

    [Fact]
    public async Task TheLastApprover_MayGrantFewerDays_ButNeverMore()
    {
        var service = Service();
        var asked = (await service.RequestAsync(Worked(Saturday), "usr-emp")).Request!;

        var tooMany = await service.ApproveAsync(asked.Id, "usr-super", grantedDays: 1.5);
        Assert.False(tooMany.Transitioned);

        var half = await service.ApproveAsync(asked.Id, "usr-super", grantedDays: 0.5);
        Assert.True(half.Transitioned, half.Error);
        Assert.Equal(0.5, Assert.Single(_db.LeaveCredits).Days);
    }

    [Fact]
    public async Task ATwoStepChain_GrantsOnlyAtTheLastStep()
    {
        var service = Service(new() { ["usr-emp"] = [["usr-super"], ["usr-manager"]] });
        var asked = (await service.RequestAsync(Worked(Saturday), "usr-emp")).Request!;

        Assert.False((await service.ApproveAsync(asked.Id, "usr-manager", null)).Transitioned);   // not their step yet
        Assert.True((await service.ApproveAsync(asked.Id, "usr-super", null)).Transitioned);
        Assert.Empty(_db.LeaveCredits);

        Assert.True((await service.ApproveAsync(asked.Id, "usr-manager", null)).Transitioned);
        Assert.Single(_db.LeaveCredits);
    }

    [Fact]
    public async Task WithNobodyAbove_TheRequestIsApprovedOnSubmit()
    {
        var result = await Service(chains: new()).RequestAsync(Worked(Saturday), "usr-emp");

        Assert.Equal(LeaveStatus.APPROVED, result.Request!.Status);
        Assert.Single(_db.LeaveCredits);
    }

    [Fact]
    public async Task ARejectedRequest_GrantsNothing_AndFreesTheDateAgain()
    {
        var service = Service();
        var asked = (await service.RequestAsync(Worked(Saturday), "usr-emp")).Request!;

        Assert.True((await service.RejectAsync(asked.Id, "usr-super", "Wasn't rostered")).Transitioned);

        Assert.Empty(_db.LeaveCredits);
        Assert.True((await service.RequestAsync(Worked(Saturday), "usr-emp")).Ok);
    }

    [Fact]
    public async Task AOnceOnlyType_CanBeGrantedOnce()
    {
        var service = Service(chains: new());
        var haj = new CreateLeaveCreditRequestDto { LeaveTypeId = "t-haj" };

        var first = await service.RequestAsync(haj, "usr-emp");
        Assert.True(first.Ok, first.Error);
        Assert.Equal(40, Assert.Single(_db.LeaveCredits).Days);   // the type's fixed days

        var second = await service.RequestAsync(haj, "usr-emp");
        Assert.False(second.Ok);
        Assert.Contains("once", second.Error);
    }

    [Fact]
    public async Task AYearlyType_CannotBeRequestedAsDays()
    {
        var result = await Service().RequestAsync(new CreateLeaveCreditRequestDto { LeaveTypeId = "t-al", Days = 2 }, "usr-emp");

        Assert.False(result.Ok);
    }

    [Fact]
    public async Task AnAdmin_CanTakeBackUnusedDays_ButNotDaysBookedAsLeave()
    {
        var service = Service();
        var granted = await service.GrantAsync("usr-emp",
            new GrantLeaveCreditDto { LeaveTypeId = "t-rl", Days = 1, EarnedOn = Saturday }, "usr-admin");
        Assert.True(granted.Ok, granted.Error);

        _db.LeaveApplications.Add(new LeaveApplication
        {
            Id = "app-1", OrganizationId = "org-1", EmployeeId = "usr-emp", LeaveTypeId = "t-rl",
            StartDate = new DateTime(2026, 12, 21), EndDate = new DateTime(2026, 12, 21),
            TotalDays = 1, Status = LeaveStatus.PENDING,
        });
        _db.SaveChanges();

        var refused = await service.RevokeAsync(granted.Credit!.Id, "usr-admin", null);
        Assert.False(refused.Ok);
        Assert.Contains("booked as leave", refused.Error);

        _db.LeaveApplications.Single().Status = LeaveStatus.CANCELLED;
        _db.SaveChanges();

        var revoked = await service.RevokeAsync(granted.Credit.Id, "usr-admin", "Entered twice");
        Assert.True(revoked.Ok, revoked.Error);
        Assert.NotNull(_db.LeaveCredits.Single().RevokedAt);
    }

    [Fact]
    public async Task Credits_ShowWhatIsLeftAfterApprovedLeave()
    {
        var service = Service(chains: new());
        await service.RequestAsync(Worked(Saturday), "usr-emp");
        await service.RequestAsync(Worked(Saturday.AddDays(1)), "usr-emp");
        _db.LeaveApplications.Add(new LeaveApplication
        {
            Id = "app-1", OrganizationId = "org-1", EmployeeId = "usr-emp", LeaveTypeId = "t-rl",
            StartDate = new DateTime(2026, 12, 16), EndDate = new DateTime(2026, 12, 16),
            TotalDays = 1, Status = LeaveStatus.APPROVED,
        });
        _db.SaveChanges();

        var result = await service.GetCreditsAsync("usr-emp");

        Assert.True(result.Allowed);
        Assert.Equal(1, result.Credits.Sum(c => c.LeftDays));
        Assert.Equal(1, result.Credits.Sum(c => c.UsedDays));
    }

    // ─── Found by bug-check before the first merge ─────────────────────────

    // Expiry counts from the date worked, so a day worked longer ago than the
    // expiry would be granted already lapsed — and still block its overtime.
    [Fact]
    public async Task ADayWorkedLongerAgoThanTheExpiry_IsRefused()
    {
        var result = await Service().RequestAsync(Worked(new DateTime(2026, 8, 1)), "usr-emp");   // a Saturday

        Assert.False(result.Ok);
        Assert.Contains("already have lapsed", result.Error);
    }

    // 07:30 in Malaysia is still the day before in UTC: the credit must be
    // earned on the Malaysian date, or it lapses a day early.
    [Fact]
    public async Task DaysApprovedEarlyInTheMalaysianMorning_AreEarnedThatDay()
    {
        _db.LeaveTypes.Add(new LeaveType
        {
            Id = "t-study", OrganizationId = "org-1", Code = "STUDY", Name = "Study Leave",
            Paid = true, DaysSource = LeaveDaysSource.EARNED, GrantDays = 1, GrantExpiryDays = 30,
        });
        _db.SaveChanges();
        var service = Service(chains: new(), utcNow: new DateTime(2026, 12, 16, 23, 30, 0));

        var result = await service.RequestAsync(new CreateLeaveCreditRequestDto { LeaveTypeId = "t-study" }, "usr-emp");

        Assert.True(result.Ok, result.Error);
        var credit = Assert.Single(_db.LeaveCredits);
        Assert.Equal(new DateTime(2026, 12, 17), credit.EarnedOn);
        Assert.Equal(new DateTime(2027, 1, 16), credit.ExpiresAt);
    }

    [Fact]
    public async Task AnAdminGrant_CannotBeDatedInTheFuture()
    {
        var result = await Service().GrantAsync("usr-emp",
            new GrantLeaveCreditDto { LeaveTypeId = "t-rl", Days = 1, EarnedOn = new DateTime(2026, 12, 20) }, "usr-admin");

        Assert.False(result.Ok);
    }

    // Taking back the days a worked date earned frees that date: it can be
    // paid as overtime instead, or asked for again.
    [Fact]
    public async Task TakingBackAReplacementCredit_FreesItsWorkedDate()
    {
        var service = Service(chains: new());
        Assert.True((await service.RequestAsync(Worked(Saturday), "usr-emp")).Ok);
        var lookup = new LeaveCreditLookup(new LeaveCreditRequestRepository(_db));
        Assert.True(await lookup.IsWorkedDateClaimedAsync("usr-emp", Saturday));

        Assert.True((await service.RevokeAsync(_db.LeaveCredits.Single().Id, "usr-admin", "Pay as OT")).Ok);

        Assert.False(await lookup.IsWorkedDateClaimedAsync("usr-emp", Saturday));
        Assert.True((await service.RequestAsync(Worked(Saturday), "usr-emp")).Ok);
    }

    // A holiday set for one site counts for the people on it, as it does when
    // their overtime for that day is priced.
    [Fact]
    public async Task AHolidayOnTheirProject_EarnsReplacementLeave()
    {
        var service = Service(
            projectsOf: new() { ["usr-emp"] = ["p-1"] },
            projectHoliday: ("p-1", Friday));

        var result = await service.RequestAsync(Worked(Friday), "usr-emp");

        Assert.True(result.Ok, result.Error);
    }

    // ─── Leave type settings for earned leave ──────────────────────────────

    [Fact]
    public async Task AnEarnedType_CannotHaveYearlyDays()
    {
        var result = await new LeaveTypeService(new LeaveTypeRepository(_db)).CreateAsync(new SaveLeaveTypeDto
        {
            Code = "STUDY", Name = "Study Leave", Paid = true, DefaultDays = 5,
            DaysSource = LeaveDaysSource.EARNED,
        });

        Assert.False(result.Ok);
        Assert.Contains("no yearly days", result.Error);
    }

    [Fact]
    public async Task ATypeCannotSwitchBetweenYearlyAndEarned()
    {
        var result = await new LeaveTypeService(new LeaveTypeRepository(_db)).UpdateAsync("t-rl", new SaveLeaveTypeDto
        {
            Code = "REPLACEMENT", Name = "Replacement Leave", Paid = true, DefaultDays = 0,
            DaysSource = LeaveDaysSource.YEARLY,
        });

        Assert.False(result.Ok);
        Assert.Contains("can't switch", result.Error);
    }

    // A client that predates earned leave renames the type without sending
    // its source: the grant settings must survive.
    [Fact]
    public async Task SavingWithoutASource_KeepsTheGrantSettings()
    {
        var result = await new LeaveTypeService(new LeaveTypeRepository(_db)).UpdateAsync("t-rl", new SaveLeaveTypeDto
        {
            Code = "REPLACEMENT", Name = "Cuti Ganti", Paid = true, DefaultDays = 0,
        });

        Assert.True(result.Ok, result.Error);
        Assert.Equal("Cuti Ganti", result.Type!.Name);
        Assert.Equal(LeaveDaysSource.EARNED, result.Type.DaysSource);
        Assert.Equal(90, result.Type.GrantExpiryDays);
        Assert.Equal(LeaveGrantRule.WORKED_OFF_DAY, result.Type.GrantRule);
    }

    // Mon–Fri working week, no public holidays.
    // Optionally one public holiday set for a single project only.
    private sealed class WeekdayCalendar((string ProjectId, DateTime Date)? projectHoliday = null) : IOtRateService
    {
        public Task<OtDayType> ResolveDayTypeAsync(string employeeId, DateTime date, string? projectId) =>
            Task.FromResult(
                projectHoliday is { } h && h.ProjectId == projectId && h.Date == date.Date ? OtDayType.PUBLIC_HOLIDAY
                : date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? OtDayType.REST_DAY
                : OtDayType.NORMAL_DAY);

        public Task<OtRateResolution> ResolveAsync(string employeeId, DateTime date, string? projectId) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<DateTime, OtDayType>> ResolveDayTypesAsync(
            string employeeId, DateTime from, DateTime to, string? projectId) =>
            throw new NotSupportedException();
    }

    private sealed class FakeOvertime(IEnumerable<OvertimeRequest> rows) : IOvertimeService
    {
        public Task<IReadOnlyList<OvertimeRequest>> GetByEmployeeAsync(string employeeId) =>
            Task.FromResult<IReadOnlyList<OvertimeRequest>>(rows.Where(r => r.EmployeeId == employeeId).ToList());

        public Task<IEnumerable<OvertimeRequestDto>> GetMineAsync(string userId) => throw new NotSupportedException();
        public Task<IEnumerable<OvertimeRequestDto>> GetTeamAsync(string userId) => throw new NotSupportedException();
        public Task<IEnumerable<OvertimeRequestDto>> GetAllForAdminAsync() => throw new NotSupportedException();
        public Task<OvertimeRequestDto?> GetVisibleByIdAsync(string id, string userId, bool isAdmin) => throw new NotSupportedException();
        public Task<OvertimeSubmitResult> SubmitAsync(CreateOvertimeRequestDto dto, string employeeId) => throw new NotSupportedException();
        public Task<OvertimeTransitionResult> AttachAfterPhotoAsync(string id, string userId, AttachOvertimeAfterPhotoDto dto) => throw new NotSupportedException();
        public Task<OvertimeTransitionResult> DeleteAfterPhotoAsync(string id, string userId) => throw new NotSupportedException();
        public Task<OvertimeTransitionResult> DeleteAttachmentAsync(string id, string attachmentId, string userId) => throw new NotSupportedException();
        public Task<OvertimeTransitionResult> ApproveAsync(string id, string approverId) => throw new NotSupportedException();
        public Task<OvertimeBulkResult> BulkApproveAsync(IReadOnlyList<string> ids, string approverId) => throw new NotSupportedException();
        public Task<OvertimeTransitionResult> RejectAsync(string id, string approverId, string? reviewNotes) => throw new NotSupportedException();
        public Task<OvertimeTransitionResult> CancelAsync(string id, string userId) => throw new NotSupportedException();
        public Task<OvertimePhotoUploadResult> StorePhotoAsync(OvertimePhotoUpload upload) => throw new NotSupportedException();
        public Task<AltomateHR.Api.Modules.Xero.XeroFileContent?> GetXeroPhotoForUserAsync(string xeroFileId, string userId, bool isAdmin) => throw new NotSupportedException();
        public Task<OvertimePhotoFileResult?> GetPhotoForUserAsync(string fileName, string userId, bool isAdmin) => throw new NotSupportedException();
        public Task<int> ReconcileUnreachableApprovalsAsync(bool apply) => throw new NotSupportedException();
        public Task<IReadOnlyList<AltomateHR.Api.Modules.Overtime.Dtos.OrgApprovalDigestEntryDto>> GetOrgApprovalDigestAsync() => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }
}
