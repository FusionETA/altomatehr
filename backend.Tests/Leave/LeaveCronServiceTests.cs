using AltomateHR.Api.Modules.Policies.Dtos;
using AltomateHR.Api.Tests.Common;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Leave;
using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Policies;
using AltomateHR.Api.Modules.Policies.Entities;

namespace AltomateHR.Api.Tests.Leave;

public class LeaveCronServiceTests
{
    private static readonly DateTime Now = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static int Year => 2026;

    [Fact]
    public async Task Accrual_AddsOneTwelfth_ForProRatedTypes()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 3);
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.PRO_RATED)],
            rows: [row]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(1, result.AccruedCount);
        Assert.Equal(4, row.AccruedDays);       // 3 + 12/12
    }

    [Fact]
    public async Task Accrual_Skips_LumpSumTypes()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [row]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(0, result.AccruedCount);
        Assert.Equal(12, row.AccruedDays);
    }

    [Fact]
    public async Task Accrual_NeverExceedsEntitlement()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 11.5);
        var svc = MakeService(types: [Type("t-al", LeaveAccrualMethod.PRO_RATED)], rows: [row]);

        await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(12, row.AccruedDays);      // capped, not 12.5
    }

    [Fact]
    public async Task Accrual_IsIdempotent_OnceCapped()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        var svc = MakeService(types: [Type("t-al", LeaveAccrualMethod.PRO_RATED)], rows: [row]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(0, result.AccruedCount);   // re-running a capped row is a no-op
    }

    [Fact]
    public async Task Accrual_EmployeeOverride_BeatsTheType()
    {
        // Type says LUMP_SUM, but this employee's row is explicitly PRO_RATED.
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 0);
        row.AccrualMethod = LeaveAccrualMethod.PRO_RATED;
        var svc = MakeService(types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)], rows: [row]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(1, result.AccruedCount);
    }

    [Fact]
    public async Task Accrual_PolicyOverride_BeatsTheType()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 0);
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [row],
            memberships: [Membership("e1", policyId: "p1")],
            policyOverrides: [PolicyOverride("p1", "t-al", LeaveAccrualMethod.PRO_RATED)]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(1, result.AccruedCount);
    }

    [Fact]
    public async Task Sweep_ExpiresCarriedDays_AndRecordsWhatWasForfeited()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        row.CarriedDays = 5;
        row.CarriedExpiresAt = Now.AddDays(-1);          // lapsed yesterday
        var svc = MakeService(types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)], rows: [row]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(1, result.ExpiredCount);
        Assert.Equal(0, row.CarriedDays);
        Assert.True(row.CarriedExpired);
        Assert.Equal(5, row.CarriedExpiredDays);         // audit trail survives
        Assert.Equal(Now, row.CarriedExpiredAt);
    }

    [Fact]
    public async Task Sweep_LeavesUnexpiredCarryAlone()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        row.CarriedDays = 5;
        row.CarriedExpiresAt = Now.AddMonths(3);         // still valid
        var svc = MakeService(types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)], rows: [row]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(0, result.ExpiredCount);
        Assert.Equal(5, row.CarriedDays);
    }

    [Fact]
    public async Task Accrual_IgnoresArchivedTypes()
    {
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 0);
        var type = Type("t-al", LeaveAccrualMethod.PRO_RATED);
        type.IsArchived = true;
        var svc = MakeService(types: [type], rows: [row]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(0, result.AccruedCount);
    }


    // ── year rollover ───────────────────────────────────────────────
    [Fact]
    public async Task Rollover_CreatesOneRowPerEmployeePerActiveType()
    {
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [Membership("e1", null), Membership("e2", null)]);

        var result = await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(2, result.Created);
        Assert.Equal(0, result.Skipped);
        Assert.All(_repo.Rows, r => Assert.Equal(2027, r.Year));
        Assert.All(_repo.Rows, r => Assert.Equal("org-1", r.OrganizationId));  // stamped explicitly
    }

    // ── dated leave days ("from 2027") at rollover ───────────────────
    [Fact]
    public async Task Rollover_Into2027_UsesThe2027Figure_AndLeaves2026Untouched()
    {
        var row2026 = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        var type = Type("t-al", LeaveAccrualMethod.LUMP_SUM);           // 12, the base
        type.DaysChanges = [new() { FromYear = 2028, Days = 20 }];      // not reached yet
        var svc = MakeService(
            types: [type],
            rows: [row2026],
            memberships: [Membership("e1", "pol-1"), Membership("e2", null)],
            policyOverrides:
            [
                new() { PolicyId = "pol-1", LeaveTypeId = "t-al", DefaultDays = 12 },
                new() { PolicyId = "pol-1", LeaveTypeId = "t-al", EffectiveFromYear = 2027, DefaultDays = 14 },
            ]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal((12.0, 12.0), (row2026.EntitledDays, row2026.AccruedDays));   // 2026 as it was
        var opened = _repo.Rows.Where(r => r.Year == 2027).ToDictionary(r => r.EmployeeId);
        Assert.Equal(14, opened["e1"].EntitledDays);    // the policy's 2027 change
        Assert.Equal(14, opened["e1"].AccruedDays);
        Assert.Equal(12, opened["e2"].EntitledDays);    // no policy: the type's base until 2028
    }

    [Fact]
    public async Task Rollover_SomeoneWithNoPolicy_GetsTheirCompanysDefaultPolicy()
    {
        // As PolicyService resolves it (and the balances screen projects it):
        // unassigned staff are on the company's default policy.
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [Membership("e1", null)],
            policyOverrides: [new() { PolicyId = "pol-default", LeaveTypeId = "t-al", EffectiveFromYear = 2027, DefaultDays = 20 }],
            policies: [new EmployeePolicy { Id = "pol-default", OrganizationId = "org-1", IsDefault = true }]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(20, Assert.Single(_repo.Rows).EntitledDays);
    }

    [Fact]
    public async Task Rollover_SomeoneInTwoCompanies_GetsEachCompanysOwnPolicy()
    {
        // The background run spans companies; one person's policy in company A
        // must not decide their days in company B.
        var typeA = Type("t-a", LeaveAccrualMethod.LUMP_SUM);
        var typeB = Type("t-b", LeaveAccrualMethod.LUMP_SUM);
        typeB.OrganizationId = "org-2";
        var inA = Membership("e1", "pol-a");
        var inB = Membership("e1", null);
        inB.OrganizationId = "org-2";
        var svc = MakeService(
            types: [typeA, typeB],
            rows: [],
            memberships: [inA, inB],
            policyOverrides:
            [
                new() { PolicyId = "pol-a", LeaveTypeId = "t-a", DefaultDays = 30 },
                new() { PolicyId = "pol-a", LeaveTypeId = "t-b", DefaultDays = 30 },
            ],
            policies:
            [
                new EmployeePolicy { Id = "pol-a", OrganizationId = "org-1" },
                new EmployeePolicy { Id = "pol-b", OrganizationId = "org-2", IsDefault = true },
            ]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(30, _repo.Rows.Single(r => r.OrganizationId == "org-1").EntitledDays);
        Assert.Equal(12, _repo.Rows.Single(r => r.OrganizationId == "org-2").EntitledDays);   // type's own
    }

    [Fact]
    public async Task Rollover_AddsCarryForward_ToARowOpenedEarly_Once()
    {
        // The 2027 row was opened in December (leave booked ahead, or an admin
        // set the employee's 2027 days): it has no carry-forward yet.
        var prev = Entitlement("e1", "t-al", entitled: 12, accrued: 12);          // 2026, nothing used
        var early = Entitlement("e1", "t-al", entitled: 15, accrued: 15);
        early.Year = 2027;
        var svc = MakeService(
            types: [CarryType("t-al", maxCarry: 5, expiryMonth: 3)],
            rows: [prev, early],
            memberships: [Membership("e1", null)]);

        var first = await svc.RunYearRolloverAsync(2027, Now);
        var second = await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal((0, 1), (first.Created, first.Skipped));
        Assert.Equal(5, early.CarriedDays);                       // capped at 5
        Assert.Equal(new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Utc), early.CarriedExpiresAt);
        Assert.Equal(15, early.EntitledDays);                     // the admin's figure kept
        Assert.Equal(0, second.Created);
        Assert.Equal(5, early.CarriedDays);                       // not added twice
    }

    [Fact]
    public async Task Rollover_CarryForAnEarlyRow_UsesLastYearsMethod()
    {
        // 2026 was PRO_RATED (6 of 12 accrued, 2 used): 4 days are left. The
        // 2027 row was opened early with the employee switched to LUMP_SUM;
        // that must not count 2026 as if all 12 had been earned.
        var type = CarryType("t-al", maxCarry: null, expiryMonth: null);
        type.AccrualMethod = LeaveAccrualMethod.PRO_RATED;
        var prev = Entitlement("e1", "t-al", entitled: 12, accrued: 6);
        var early = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        early.Year = 2027;
        early.AccrualMethod = LeaveAccrualMethod.LUMP_SUM;
        var svc = MakeService(
            types: [type],
            rows: [prev, early],
            memberships: [Membership("e1", null)],
            apps: [Approved("e1", "t-al", 2, 2026)]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(4, early.CarriedDays);
    }

    [Fact]
    public async Task Rollover_APolicysYearSet_AppliesAsAWhole()
    {
        // Full-time's 2027 set leaves Annual blank: from 2027 Annual is the
        // type's own 12, not the base set's 18.
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM), Type("t-mc", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [Membership("e1", "pol-1")],
            policyOverrides:
            [
                new() { PolicyId = "pol-1", LeaveTypeId = "t-al", DefaultDays = 18 },
                new() { PolicyId = "pol-1", LeaveTypeId = "t-mc", EffectiveFromYear = 2027, DefaultDays = 20 },
            ]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(12, _repo.Rows.Single(r => r.LeaveTypeId == "t-al").EntitledDays);
        Assert.Equal(20, _repo.Rows.Single(r => r.LeaveTypeId == "t-mc").EntitledDays);
    }

    [Fact]
    public async Task Rollover_UsesTheTypesChange_ForTheYearBeingOpened()
    {
        var type = Type("t-al", LeaveAccrualMethod.LUMP_SUM);
        type.DaysChanges = [new() { FromYear = 2027, Days = 15 }];
        var svc = MakeService(types: [type], rows: [], memberships: [Membership("e1", null)]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(15, Assert.Single(_repo.Rows).EntitledDays);
    }

    [Fact]
    public async Task Rollover_ADatedPolicyRow_DoesNotBreakTheAccrualOverride()
    {
        // The accrual override lives on the base row; a dated row beside it
        // (no method) must neither clash nor clear it.
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [Membership("e1", "pol-1")],
            policyOverrides:
            [
                new() { PolicyId = "pol-1", LeaveTypeId = "t-al", DefaultDays = 12, AccrualMethod = LeaveAccrualMethod.PRO_RATED },
                new() { PolicyId = "pol-1", LeaveTypeId = "t-al", EffectiveFromYear = 2027, DefaultDays = 24 },
            ]);

        await svc.RunYearRolloverAsync(2027, Now);

        var row = Assert.Single(_repo.Rows);
        Assert.Equal(24, row.EntitledDays);
        Assert.Equal(0, row.AccruedDays);       // PRO_RATED from the base row: starts empty
    }

    [Fact]
    public async Task Rollover_TheStatutoryFloorStillLiftsADatedFigure()
    {
        var veteran = Membership("e1", "pol-1");
        veteran.JoinDate = new DateTime(2012, 3, 1);   // 5+ years → 16
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [veteran],
            policyOverrides: [new() { PolicyId = "pol-1", LeaveTypeId = "t-al", EffectiveFromYear = 2027, DefaultDays = 10 }]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(16, Assert.Single(_repo.Rows).EntitledDays);
    }

    // ── Employment Act floor at rollover ────────────────────────────
    [Fact]
    public async Task Rollover_LiftsAnnualLeaveToTheStatutoryMinimum_ForLongService()
    {
        // Joined 2012: 14 completed years on 1 Jan 2027 → s.60E gives 16, the
        // type only 12. The new row must carry 16.
        var veteran = Membership("e1", null);
        veteran.JoinDate = new DateTime(2012, 3, 1);
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [veteran]);

        await svc.RunYearRolloverAsync(2027, Now);

        var row = Assert.Single(_repo.Rows);
        Assert.Equal(16, row.EntitledDays);
        Assert.Equal(16, row.AccruedDays);     // LUMP_SUM: credited in full
    }

    [Fact]
    public async Task Rollover_NoJoinDate_KeepsThePolicyFigure()
    {
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [Membership("e1", null)]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(12, Assert.Single(_repo.Rows).EntitledDays);
    }

    [Fact]
    public async Task Rollover_PrefersTheProfileJoinDate_OverTheMembership()
    {
        // Membership says a 2026 joiner (minimum 8, so 12 stands); the profile
        // — what HR and the payroll import maintain — says 2020 (6 years → 16).
        var member = Membership("e1", null);
        member.JoinDate = new DateTime(2026, 1, 5);
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [],
            memberships: [member],
            profiles: new FakeJoinDates([new EmployeeJoinDate("org-1", "e1", new DateTime(2020, 1, 1))]));

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(16, Assert.Single(_repo.Rows).EntitledDays);
    }

    [Fact]
    public async Task Rollover_IsIdempotent_SkippingRowsThatAlreadyExist()
    {
        var already = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        already.Year = 2027;
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [already],
            memberships: [Membership("e1", null)]);

        var result = await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(0, result.Created);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public async Task Rollover_ProRated_StartsEmpty_LumpSum_StartsFull()
    {
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.PRO_RATED)],
            rows: [],
            memberships: [Membership("e1", null)]);

        await svc.RunYearRolloverAsync(2027, Now);

        Assert.Equal(0, _repo.Rows.Single().AccruedDays);       // fills monthly
        Assert.Equal(12, _repo.Rows.Single().EntitledDays);
    }

    [Fact]
    public async Task Rollover_CarriesUnusedDays_WhenTheTypeAllowsIt()
    {
        var prev = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        var svc = MakeService(
            types: [CarryType("t-al", maxCarry: null, expiryMonth: 4)],
            rows: [prev],
            memberships: [Membership("e1", null)],
            apps: [Approved("e1", "t-al", 5, Year)]);       // used 5 of 12

        await svc.RunYearRolloverAsync(Year + 1, Now);

        var created = _repo.Rows.Single(r => r.Year == Year + 1);
        Assert.Equal(7, created.CarriedDays);                       // 12 - 5
        Assert.Equal(new DateTime(Year + 1, 4, 1, 0, 0, 0, DateTimeKind.Utc), created.CarriedExpiresAt);
    }

    [Fact]
    public async Task Rollover_CapsCarryForward_AtTheTypeCeiling()
    {
        var prev = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        var svc = MakeService(
            types: [CarryType("t-al", maxCarry: 3, expiryMonth: 4)],
            rows: [prev],
            memberships: [Membership("e1", null)],
            apps: []);                                       // used nothing → 12 available

        await svc.RunYearRolloverAsync(Year + 1, Now);

        Assert.Equal(3, _repo.Rows.Single(r => r.Year == Year + 1).CarriedDays);   // capped
    }

    [Fact]
    public async Task Rollover_CarriesNothing_WhenTheTypeDoesNotAllowIt()
    {
        var prev = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],   // CarryForward = false
            rows: [prev],
            memberships: [Membership("e1", null)]);

        await svc.RunYearRolloverAsync(Year + 1, Now);

        Assert.Equal(0, _repo.Rows.Single(r => r.Year == Year + 1).CarriedDays);
    }

    [Fact]
    public async Task Sweep_ForfeitsOnlyTheUNUSEDCarriedPortion()
    {
        // 12 entitled + 5 carried, 14 used. The current-year bucket (12) is spent
        // first, so 2 of the carried days were used — only 3 should be forfeited.
        var row = Entitlement("e1", "t-al", entitled: 12, accrued: 12);
        row.CarriedDays = 5;
        row.CarriedExpiresAt = Now.AddDays(-1);
        var svc = MakeService(
            types: [Type("t-al", LeaveAccrualMethod.LUMP_SUM)],
            rows: [row],
            apps: [Approved("e1", "t-al", 14, Year)]);

        var result = await svc.RunMonthlyAccrualAsync(Now);

        Assert.Equal(1, result.ExpiredCount);
        Assert.Equal(3, row.CarriedExpiredDays);    // forfeited
        Assert.Equal(2, row.CarriedDays);           // the portion actually spent
    }

    // ── helpers ─────────────────────────────────────────────────────
    private static FakeEntitlementRepo _repo = null!;

    private static LeaveCronService MakeService(
        IEnumerable<LeaveType> types,
        IEnumerable<LeaveEntitlement> rows,
        IEnumerable<OrganizationMembership>? memberships = null,
        IEnumerable<PolicyLeaveEntitlement>? policyOverrides = null,
        IEnumerable<LeaveApplication>? apps = null,
        IEmployeeProfileService? profiles = null,
        IEnumerable<EmployeePolicy>? policies = null)
    {
        _repo = new FakeEntitlementRepo(rows);
        return new LeaveCronService(
            _repo,
            new FakeTypeRepo(types),
            new FakeAppRepo(apps ?? []),
            new FakePolicyService(policyOverrides ?? [], policies),
            TestDirectory.Over(new FakeMembershipRepo(memberships ?? [])),
            profiles);
    }

    private sealed class FakeJoinDates(IEnumerable<EmployeeJoinDate> rows) : IEmployeeProfileService
    {
        public Task<IReadOnlyList<EmployeeJoinDate>> GetJoinDatesAsync() =>
            Task.FromResult<IReadOnlyList<EmployeeJoinDate>>(rows.ToList());
        public Task<AltomateHR.Api.Modules.Employees.Dtos.EmployeeProfileDto?> GetAsync(string userId) =>
            throw new NotSupportedException();
        public Task<AltomateHR.Api.Modules.Employees.Dtos.EmployeeProfileDto?> SaveAsync(
            string userId, AltomateHR.Api.Modules.Employees.Dtos.EmployeeProfileDto dto) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<AltomateHR.Api.Modules.Employees.Dtos.IdentityDocumentsDto>> GetIdentityDocumentsAsync() =>
            throw new NotSupportedException();
    }

    private static LeaveApplication Approved(string emp, string type, double days, int year) => new()
    {
        Id = Guid.NewGuid().ToString(), EmployeeId = emp, LeaveTypeId = type,
        TotalDays = days, Status = LeaveStatus.APPROVED,
        StartDate = new DateTime(year, 3, 1), EndDate = new DateTime(year, 3, 1),
    };

    private sealed class FakeAppRepo(IEnumerable<LeaveApplication> apps) : ILeaveApplicationRepository
    {
        public Task<List<LeaveApplication>> GetAllAsync() => Task.FromResult(apps.ToList());
        public Task<LeaveApplication?> GetByIdAsync(string id) => throw new NotImplementedException();
        public Task<LeaveApplication?> GetByXeroFileIdAsync(string fileId) =>
            Task.FromResult(apps.FirstOrDefault(a => a.XeroFileId == fileId));
        public Task<List<LeaveApplication>> GetByEmployeeAsync(string e) =>
            Task.FromResult(apps.Where(a => a.EmployeeId == e).ToList());
        public Task<LeaveApplication> AddAsync(LeaveApplication a) => throw new NotImplementedException();
        public Task UpdateAsync(LeaveApplication a) => throw new NotImplementedException();
        public Task<bool> SaveEditIfUntouchedAsync(LeaveApplication a) => throw new NotImplementedException();
    }

    private static LeaveType Type(string id, LeaveAccrualMethod method) => new()
    { Id = id, OrganizationId = "org-1", Code = "AL", Name = "Annual", AccrualMethod = method, DefaultDays = 12 };

    private static LeaveEntitlement Entitlement(string emp, string type, double entitled, double accrued) => new()
    { Id = Guid.NewGuid().ToString(), OrganizationId = "org-1", EmployeeId = emp,
      LeaveTypeId = type, Year = Year, EntitledDays = entitled, AccruedDays = accrued };

    private static OrganizationMembership Membership(string userId, string? policyId) => new()
    { UserId = userId, OrganizationId = "org-1", Role = "Employee", PolicyId = policyId };

    private static PolicyLeaveEntitlement PolicyOverride(string policyId, string typeId, LeaveAccrualMethod m) => new()
    { PolicyId = policyId, LeaveTypeId = typeId, AccrualMethod = m };

    private static LeaveType CarryType(string id, double? maxCarry, int? expiryMonth) => new()
    { Id = id, OrganizationId = "org-1", Code = "AL", Name = "Annual", DefaultDays = 12,
      AccrualMethod = LeaveAccrualMethod.LUMP_SUM, CarryForward = true,
      MaxCarryForwardDays = maxCarry, CarryExpiryMonth = expiryMonth };

    private sealed class FakeEntitlementRepo(IEnumerable<LeaveEntitlement> rows) : ILeaveEntitlementRepository
    {
        private readonly List<LeaveEntitlement> _rows = rows.ToList();
        public IReadOnlyList<LeaveEntitlement> Rows => _rows;
        public Task<List<LeaveEntitlement>> GetByYearAsync(int year) =>
            Task.FromResult(_rows.Where(r => r.Year == year).ToList());
        public Task<List<LeaveEntitlement>> GetForEmployeeYearAsync(string employeeId, int year) =>
            Task.FromResult(_rows.Where(r => r.EmployeeId == employeeId && r.Year == year).ToList());
        public Task<List<LeaveEntitlement>> GetCarryExpiringAsync(DateTime asOf) =>
            Task.FromResult(_rows.Where(r => !r.CarriedExpired && r.CarriedDays > 0
                && r.CarriedExpiresAt != null && r.CarriedExpiresAt <= asOf).ToList());
        public Task AddAsync(LeaveEntitlement e) { _rows.Add(e); return Task.CompletedTask; }
        public Task SaveAsync() => Task.CompletedTask;
    }

    private sealed class FakeTypeRepo(IEnumerable<LeaveType> types) : ILeaveTypeRepository
    {
        private readonly List<LeaveType> _types = types.ToList();
        public Task<List<LeaveType>> GetAllAsync() => Task.FromResult(_types);
        public Task<LeaveType?> GetByIdAsync(string id) => Task.FromResult(_types.FirstOrDefault(t => t.Id == id));
        public Task<LeaveType?> GetByCodeAsync(string code) => Task.FromResult(_types.FirstOrDefault(t => t.Code == code));
        public Task<LeaveType> AddAsync(LeaveType t) { _types.Add(t); return Task.FromResult(t); }
        public Task UpdateAsync(LeaveType t) => Task.CompletedTask;
        public Task ReplaceDaysChangesAsync(LeaveType type, IEnumerable<LeaveTypeDaysChange> changes)
        {
            type.DaysChanges = [.. changes];
            return Task.CompletedTask;
        }
    }

    // LeaveCronService asks the Policies SERVICE now, not its repository, so the
    // fake moved up a layer. Only the bulk entitlement read is exercised here.
    private sealed class FakePolicyService(
        IEnumerable<PolicyLeaveEntitlement> rows, IEnumerable<EmployeePolicy>? policies = null)
        : IPolicyService
    {
        public Task<IReadOnlyList<PolicyLeaveEntitlement>> GetAllPolicyEntitlementsAsync() =>
            Task.FromResult<IReadOnlyList<PolicyLeaveEntitlement>>(rows.ToList());

        // The policies given, else one (non-default, org-1) per policy the rows name.
        public Task<IReadOnlyList<EmployeePolicy>> GetAllAcrossOrgsAsync() =>
            Task.FromResult<IReadOnlyList<EmployeePolicy>>(policies?.ToList()
                ?? [.. rows.Select(r => r.PolicyId).Distinct()
                        .Select(id => new EmployeePolicy { Id = id, OrganizationId = "org-1" })]);
        Task<IEnumerable<PolicyDto>> IPolicyService.GetAllAsync() =>
            Task.FromResult<IEnumerable<PolicyDto>>([]);
        public Task<PolicySaveResult> CreateAsync(SavePolicyDto dto) => throw new NotSupportedException();
        public Task<PolicySaveResult> UpdateAsync(string id, SavePolicyDto dto) => throw new NotSupportedException();
        public Task<PolicySaveResult> SetArchivedAsync(string id, bool archived) => throw new NotSupportedException();
        public Task<PolicySaveResult> SetDefaultAsync(string id) => throw new NotSupportedException();
        public Task<EmployeePolicy?> GetEffectivePolicyAsync(string employeeId) =>
            Task.FromResult<EmployeePolicy?>(null);
        public Task<IReadOnlyDictionary<string, EmployeePolicy>>
            GetEffectivePoliciesForEmployeesAsync(IEnumerable<string> employeeIds) =>
            Task.FromResult<IReadOnlyDictionary<string, EmployeePolicy>>(
                new Dictionary<string, EmployeePolicy>());
        public Task<bool> RequiresGeofenceAsync(string employeeId) => Task.FromResult(false);
        public Task<IReadOnlyDictionary<string, double>> GetLeaveEntitlementsAsync(string employeeId, int year) =>
            Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>());
        public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>
            GetLeaveEntitlementsForEmployeesAsync(IEnumerable<string> employeeIds, int year) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>(
                new Dictionary<string, IReadOnlyDictionary<string, double>>());
    
    // Module access is not what these tests are about.
    public Task<AltomateHR.Api.Modules.Policies.PolicyModuleAccess> GetModuleAccessAsync(string employeeId) =>
        Task.FromResult(AltomateHR.Api.Modules.Policies.PolicyModuleAccess.All);
}

    private sealed class FakeMembershipRepo(IEnumerable<OrganizationMembership> rows)
        : IOrganizationMembershipRepository
    {
        public Task<List<OrganizationMembership>> GetAcrossAllOrgsAsync() => throw new NotSupportedException();

        public Task<List<OrganizationMembership>> GetForCurrentOrgAsync() => Task.FromResult(rows.ToList());
        public Task<List<OrganizationMembership>> GetByUserAsync(string userId) => throw new NotImplementedException();
        public Task<OrganizationMembership?> GetAsync(string o, string u) => throw new NotImplementedException();
        public Task<OrganizationMembership?> GetForUserInCurrentOrgAsync(string u) => throw new NotImplementedException();
        public Task<List<OrganizationMembership>> GetBySupervisorAsync(string s) => throw new NotImplementedException();
        public Task<int> CountByShiftIdAsync(string shiftId) => Task.FromResult(0);
        public Task AddAsync(OrganizationMembership m) => throw new NotImplementedException();
        public Task UpdateAsync(OrganizationMembership m) => throw new NotImplementedException();
    }
}
