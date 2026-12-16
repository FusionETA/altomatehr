using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Leave;
using AltomateHR.Api.Modules.Leave.Dtos;
using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Policies;
using AltomateHR.Api.Modules.Policies.Dtos;
using AltomateHR.Api.Modules.Policies.Entities;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.Leave;

// Leave-day figures dated "from year Y": which figure a year resolves to, and
// the rules for scheduling, editing and removing a change (LeaveDaysSchedule),
// through the policy and leave-type services that store them.
public class LeaveDaysFromYearTests : IDisposable
{
    // 16 Dec 2026 in Malaysia: "this year" is 2026, the earliest new change 2027.
    private static readonly FixedClock In2026 = new(new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero));
    private static readonly FixedClock In2028 = new(new DateTimeOffset(2028, 3, 1, 8, 0, 0, TimeSpan.Zero));

    private readonly AppDbContext _db;

    public LeaveDaysFromYearTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"leave-days-from-year-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, new StubCurrentUser());
        _db.EmployeePolicies.Add(new EmployeePolicy { Id = "pol-1", OrganizationId = "org-1", Name = "Office", IsDefault = true });
        _db.LeaveTypes.Add(new LeaveType { Id = "t-al", OrganizationId = "org-1", Code = "AL", Name = "Annual", DefaultDays = 12 });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    // ── resolution ──────────────────────────────────────────────────
    [Theory]
    [InlineData(2025, 12)]
    [InlineData(2026, 12)]
    [InlineData(2027, 14)]
    [InlineData(2028, 14)]
    [InlineData(2029, 16)]
    [InlineData(2035, 16)]
    public void ATypeGivesTheLatestChangeThatHasStarted_ElseTheBase(int year, double expected)
    {
        var type = new LeaveType
        {
            DefaultDays = 12,
            DaysChanges = [new() { FromYear = 2029, Days = 16 }, new() { FromYear = 2027, Days = 14 }],
        };

        Assert.Equal(expected, LeaveDaysSchedule.ForYear(type, year));
    }

    [Fact]
    public void APolicysYearSet_AppliesAsAWhole()
    {
        PolicyLeaveEntitlement[] rows =
        [
            new() { LeaveTypeId = "t-mc", DefaultDays = 20 },                              // base set
            new() { LeaveTypeId = "t-al", EffectiveFromYear = 2027, DefaultDays = 14 },    // 2027 set: AL only
            new() { LeaveTypeId = "t-mc", EffectiveFromYear = 2028, DefaultDays = 22 },    // 2028 set: MC only
        ];

        var in2026 = LeaveDaysSchedule.PolicyDaysForYear(rows, 2026);
        var in2027 = LeaveDaysSchedule.PolicyDaysForYear(rows, 2027);
        var in2028 = LeaveDaysSchedule.PolicyDaysForYear(rows, 2028);

        Assert.Equal(["t-mc"], in2026.Keys);              // AL: the type's own figure
        Assert.Equal(20, in2026["t-mc"]);
        Assert.Equal(["t-al"], in2027.Keys);              // MC left blank in 2027: the type's own,
        Assert.Equal(14, in2027["t-al"]);                 // not the base set's 20
        Assert.Equal(["t-mc"], in2028.Keys);
        Assert.Equal(22, in2028["t-mc"]);
        Assert.Equal(22, LeaveDaysSchedule.PolicyDaysForYear(rows, 2040)["t-mc"]);   // a set lasts until the next
    }

    [Fact]
    public void ThePolicyFigureWinsOverTheTypes_InTheSameYear()
    {
        var type = new LeaveType { Id = "t-al", DefaultDays = 12, DaysChanges = [new() { FromYear = 2027, Days = 18 }] };
        var policy = new Dictionary<string, double> { ["t-al"] = 15 };

        Assert.Equal(15, LeaveDaysSchedule.Configured(policy, type, 2027));
        Assert.Equal(18, LeaveDaysSchedule.Configured(new Dictionary<string, double>(), type, 2027));
    }

    [Fact]
    public void TheStatutoryFloorStillLiftsADatedFigure()
    {
        // From 2027 the type drops to 6 — below the Act's 8 for a new joiner.
        var type = new LeaveType
        {
            Code = "ANNUAL", DefaultDays = 12,
            DaysChanges = [new() { FromYear = 2027, Days = 6 }],
        };
        var configured = LeaveDaysSchedule.ForYear(type, 2027);

        Assert.Equal(8, StatutoryLeaveMinimum.Apply(
            configured, type, new DateTime(2026, 6, 1), 2027, LeaveAccrualMethod.LUMP_SUM));
    }

    [Fact]
    public void TheCurrentYearIsMalaysian()
    {
        // 31 Dec 2026 17:00 UTC is already 1 Jan 2027 in Kuala Lumpur.
        Assert.Equal(2027, LeaveDaysSchedule.CurrentYear(new DateTimeOffset(2026, 12, 31, 17, 0, 0, TimeSpan.Zero)));
    }

    // ── policy changes ──────────────────────────────────────────────
    [Fact]
    public async Task APolicyChangeFromNextYear_IsSavedAndReadBack_WithTheBaseInTheOldField()
    {
        var saved = await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12, (2027, 14)));

        Assert.True(saved.Ok, saved.Error);
        var dto = (await Policies(In2026).GetAllAsync()).Single();
        Assert.Equal(12, Assert.Single(dto.LeaveEntitlements).DefaultDays);     // old field: the base
        var change = Assert.Single(dto.LeaveEntitlementChanges);
        Assert.Equal(("t-al", 2027, 14.0), (change.LeaveTypeId, change.FromYear, change.DefaultDays));
    }

    [Fact]
    public async Task ThePoliciesFiguresResolvePerYear()
    {
        await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12, (2027, 14)));

        Assert.Equal(12, (await Policies(In2026).GetLeaveEntitlementsAsync("usr-1", 2026))["t-al"]);
        Assert.Equal(14, (await Policies(In2026).GetLeaveEntitlementsAsync("usr-1", 2027))["t-al"]);
        Assert.Equal(14, (await Policies(In2026).GetLeaveEntitlementsForEmployeesAsync(["usr-1"], 2030))["usr-1"]["t-al"]);
    }

    [Fact]
    public async Task ASaveThatSaysNothingAboutChanges_KeepsThem()
    {
        await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12, (2027, 14)));

        // An older client (API key, FAH) sends only the base figures.
        var older = new SavePolicyDto
        {
            Name = "Office",
            LeaveEntitlements = [new() { LeaveTypeId = "t-al", DefaultDays = 13 }],
        };
        Assert.True((await Policies(In2026).UpdateAsync("pol-1", older)).Ok);

        var dto = (await Policies(In2026).GetAllAsync()).Single();
        Assert.Equal(13, Assert.Single(dto.LeaveEntitlements).DefaultDays);
        Assert.Equal(14, Assert.Single(dto.LeaveEntitlementChanges).DefaultDays);
    }

    [Fact]
    public async Task AnEmptyList_RemovesAFutureChange()
    {
        await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12, (2027, 14)));

        Assert.True((await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12))).Ok);

        Assert.Empty((await Policies(In2026).GetAllAsync()).Single().LeaveEntitlementChanges);
    }

    [Theory]
    [InlineData(2026)]   // this year: edit the figure itself instead
    [InlineData(2020)]
    public async Task ANewChange_MustStartNextYearOrLater(int fromYear)
    {
        var result = await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12, (fromYear, 14)));

        Assert.False(result.Ok);
        Assert.Contains("next year (2027)", result.Error);
    }

    [Fact]
    public async Task TwoChangesFromTheSameYear_AreRefused()
    {
        var result = await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12, (2027, 14), (2027, 15)));

        Assert.False(result.Ok);
        Assert.Contains("more than one change from 2027", result.Error);
    }

    [Fact]
    public async Task AChangeThatHasStarted_CanHaveItsDaysEdited_ButNotBeRemoved()
    {
        await Policies(In2026).UpdateAsync("pol-1", PolicyWith(12, (2027, 14)));

        // In 2028 the 2027 change is in force: removing it would rewrite 2027.
        var removed = await Policies(In2028).UpdateAsync("pol-1", PolicyWith(12));
        Assert.False(removed.Ok);
        Assert.Contains("already started", removed.Error);

        // Editing its days is today's "edit the figure in force".
        var edited = await Policies(In2028).UpdateAsync("pol-1", PolicyWith(12, (2027, 15)));
        Assert.True(edited.Ok, edited.Error);
        Assert.Equal(15, (await Policies(In2028).GetLeaveEntitlementsAsync("usr-1", 2028))["t-al"]);
    }

    [Fact]
    public async Task InAStartedSet_ATypeCanBeBlanked_ButTheSetCantBeRemoved()
    {
        var both = PolicyWith(12, (2027, 14));
        both.LeaveEntitlementChanges!.Add(new() { LeaveTypeId = "t-mc", FromYear = 2027, DefaultDays = 20 });
        Assert.True((await Policies(In2026).UpdateAsync("pol-1", both)).Ok);

        // 2028: the 2027 set has started. Blanking MC in it is an edit…
        var edited = await Policies(In2028).UpdateAsync("pol-1", PolicyWith(12, (2027, 14)));
        Assert.True(edited.Ok, edited.Error);
        // …emptying it is removing it.
        var removed = await Policies(In2028).UpdateAsync("pol-1", PolicyWith(12));
        Assert.False(removed.Ok);
        Assert.Contains("from 2027 have already started", removed.Error);
    }

    [Fact]
    public async Task ABaseRowKeepsItsAccrualOverride_WhenThePolicyIsSaved()
    {
        _db.PolicyLeaveEntitlements.Add(new PolicyLeaveEntitlement
        {
            OrganizationId = "org-1", PolicyId = "pol-1", LeaveTypeId = "t-al", DefaultDays = 12,
            AccrualMethod = LeaveAccrualMethod.PRO_RATED,
        });
        await _db.SaveChangesAsync();

        await Policies(In2026).UpdateAsync("pol-1", PolicyWith(13, (2027, 14)));

        var rows = await _db.PolicyLeaveEntitlements.AsNoTracking().ToListAsync();
        Assert.Equal(LeaveAccrualMethod.PRO_RATED, rows.Single(r => r.EffectiveFromYear is null).AccrualMethod);
        Assert.Null(rows.Single(r => r.EffectiveFromYear == 2027).AccrualMethod);
    }

    // ── leave-type changes ──────────────────────────────────────────
    [Fact]
    public async Task ATypeChange_IsSavedLoadedWithTheTypeAndKeptByAnOlderSave()
    {
        var saved = await Types(In2026).UpdateAsync("t-al", TypeWith(12, [(2027, 14)]));
        Assert.True(saved.Ok, saved.Error);
        Assert.Equal(14, Assert.Single(saved.Type!.DefaultDaysChanges).DefaultDays);

        // A client that doesn't know the field leaves the changes alone.
        Assert.True((await Types(In2026).UpdateAsync("t-al", TypeWith(12))).Ok);
        _db.ChangeTracker.Clear();
        var type = await new LeaveTypeRepository(_db).GetByIdAsync("t-al");
        Assert.Equal(14, LeaveDaysSchedule.ForYear(type!, 2027));
        Assert.Equal(12, LeaveDaysSchedule.ForYear(type!, 2026));
    }

    [Fact]
    public async Task ATypeChange_FollowsTheSameRules()
    {
        Assert.Contains("next year (2027)",
            (await Types(In2026).UpdateAsync("t-al", TypeWith(12, [(2026, 14)]))).Error);

        await Types(In2026).UpdateAsync("t-al", TypeWith(12, [(2027, 14)]));
        Assert.True((await Types(In2026).UpdateAsync("t-al", TypeWith(12, []))).Ok);   // future: removable
        _db.ChangeTracker.Clear();
        Assert.Empty((await new LeaveTypeRepository(_db).GetByIdAsync("t-al"))!.DaysChanges);
    }

    [Fact]
    public async Task ATypeAddedLater_MayJoinAYearTheCompanySetAlreadyHas()
    {
        // The 2027 set was made in 2026; in 2028 a new paid type is added and
        // given its 2027 figure (the year in force) — that's editing the days
        // in force, not scheduling a new year.
        await Types(In2026).UpdateAsync("t-al", TypeWith(12, [(2027, 14)]));
        _db.LeaveTypes.Add(new LeaveType { Id = "t-st", OrganizationId = "org-1", Code = "ST", Name = "Study", DefaultDays = 5 });
        await _db.SaveChangesAsync();

        var study = TypeWith(5, [(2027, 6)]);
        study.Code = "ST";
        study.Name = "Study";
        var joined = await Types(In2028).UpdateAsync("t-st", study);
        Assert.True(joined.Ok, joined.Error);

        // A started year nobody has is still refused.
        var other = TypeWith(5, [(2027, 6), (2028, 7)]);
        other.Code = "ST";
        other.Name = "Study";
        Assert.Contains("next year (2029)", (await Types(In2028).UpdateAsync("t-st", other)).Error);
    }

    [Fact]
    public async Task UnpaidLeave_CannotBeGivenDaysFromAYear()
    {
        var dto = TypeWith(0, [(2027, 5)]);
        dto.Paid = false;

        Assert.Equal("Unpaid leave cannot have entitlement days", (await Types(In2026).UpdateAsync("t-al", dto)).Error);
    }

    [Fact]
    public async Task MakingATypeUnpaid_WithoutSendingChanges_ClearsItsDays()
    {
        await Types(In2026).UpdateAsync("t-al", TypeWith(12, [(2027, 14)]));

        // In 2028 the 2027 change has started; an older client then makes it unpaid.
        var unpaid = TypeWith(0);
        unpaid.Paid = false;
        Assert.True((await Types(In2028).UpdateAsync("t-al", unpaid)).Ok);

        _db.ChangeTracker.Clear();
        var type = (await new LeaveTypeRepository(_db).GetByIdAsync("t-al"))!;
        Assert.Equal(0, LeaveDaysSchedule.ForYear(type, 2028));
        Assert.Equal([(2027, 0.0)], type.DaysChanges.Select(c => (c.FromYear, c.Days)));
    }

    [Fact]
    public async Task ANewPolicyOrType_MayIncludeAChangeThatHasStarted()
    {
        // Nobody is on it yet, so there's no history to protect (FAH copies
        // a policy whose change is already in force this way).
        var policy = PolicyWith(12, (2025, 14));
        policy.Name = "Copied";
        Assert.True((await Policies(In2026).CreateAsync(policy)).Ok);

        var type = TypeWith(12, [(2025, 14)]);
        type.Code = "AL2";
        Assert.True((await Types(In2026).CreateAsync(type)).Ok);
    }

    // ── helpers ─────────────────────────────────────────────────────
    private PolicyService Policies(TimeProvider clock) => new(
        new EmployeePolicyRepository(_db),
        new PolicyLeaveEntitlementRepository(_db),
        TestDirectory.Over(
            new OrganizationMembershipRepository(_db),
            new UserRepository(_db),
            new EmployeeProfileRepository(_db)),
        clock: clock);

    private LeaveTypeService Types(TimeProvider clock) => new(new LeaveTypeRepository(_db), clock);

    private static SavePolicyDto PolicyWith(double baseDays, params (int FromYear, double Days)[] changes) => new()
    {
        Name = "Office",
        LeaveEntitlements = [new() { LeaveTypeId = "t-al", DefaultDays = baseDays }],
        LeaveEntitlementChanges = [.. changes.Select(c => new PolicyLeaveEntitlementChangeDto
        {
            LeaveTypeId = "t-al", FromYear = c.FromYear, DefaultDays = c.Days,
        })],
    };

    // No changes (null) = an older client that doesn't send the field;
    // an empty list = "no changes".
    private static SaveLeaveTypeDto TypeWith(double baseDays, (int FromYear, double Days)[]? changes = null) => new()
    {
        Code = "AL",
        Name = "Annual",
        DefaultDays = baseDays,
        DefaultDaysChanges = changes?.Select(c => new LeaveDaysChangeDto { FromYear = c.FromYear, DefaultDays = c.Days }).ToList(),
    };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
