using AltomateHR.Api.Modules.Leave;
using Credit = AltomateHR.Api.Modules.Leave.LeaveCreditMath.Credit;
using Use = AltomateHR.Api.Modules.Leave.LeaveCreditMath.Use;

namespace AltomateHR.Api.Tests.Leave;

// The balance rule for earned leave (replacement leave): leave spends the
// credit that lapses soonest among those still valid on its start date.
public class LeaveCreditMathTests
{
    private static readonly DateTime Jan1 = new(2027, 1, 1);

    private static Credit C(string id, double days, DateTime? expires, DateTime? earned = null) =>
        new(id, days, earned ?? Jan1, expires);

    [Fact]
    public void Leave_SpendsTheCreditThatLapsesSoonest()
    {
        var late = C("late", 1, new DateTime(2027, 6, 30));
        var soon = C("soon", 1, new DateTime(2027, 3, 31));

        var result = LeaveCreditMath.Allocate([late, soon], [new Use("a", new DateTime(2027, 2, 1), 1)]);

        Assert.Equal(0, result.Left["soon"]);
        Assert.Equal(1, result.Left["late"]);
        Assert.Equal(0, result.Uncovered);
    }

    [Fact]
    public void ACreditLapsedBeforeTheLeaveStarts_CannotPayForIt()
    {
        var lapsed = C("x", 1, new DateTime(2027, 3, 31));

        var result = LeaveCreditMath.Allocate([lapsed], [new Use("a", new DateTime(2027, 4, 1), 1)]);

        Assert.Equal(1, result.Uncovered);
        Assert.Equal(1, result.Left["x"]);
    }

    [Fact]
    public void LeaveOnTheLastValidDay_StillUsesIt()
    {
        var credit = C("x", 1, new DateTime(2027, 3, 31));

        var result = LeaveCreditMath.Allocate([credit], [new Use("a", new DateTime(2027, 3, 31), 1)]);

        Assert.Equal(0, result.Uncovered);
    }

    [Fact]
    public void OneLeave_CanSpanSeveralCredits()
    {
        var result = LeaveCreditMath.Allocate(
            [C("a", 1, null), C("b", 0.5, null), C("c", 1, null)],
            [new Use("x", new DateTime(2027, 5, 3), 2)]);

        Assert.Equal(0, result.Uncovered);
        Assert.Equal(0.5, result.Left.Values.Sum());
    }

    // Booking later leave first must not starve earlier leave of the credit
    // that only it could use: the order of booking doesn't matter, only dates.
    [Fact]
    public void Fits_JudgesByDate_NotByBookingOrder()
    {
        var soon = C("soon", 1, new DateTime(2027, 3, 31));
        var never = C("never", 1, null);
        var existing = new List<Use> { new("later", new DateTime(2027, 8, 1), 1) };

        Assert.True(LeaveCreditMath.Fits([soon, never], existing, new Use("new", new DateTime(2027, 3, 1), 1)));
    }

    [Fact]
    public void Fits_RefusesWhatTheCreditsCannotCover()
    {
        var existing = new List<Use> { new("a", new DateTime(2027, 2, 1), 1) };

        Assert.False(LeaveCreditMath.Fits([C("x", 1, null)], existing, new Use("b", new DateTime(2027, 2, 8), 0.5)));
    }

    // A revoked credit can leave old leave uncovered; that mustn't block an
    // unrelated new request that the remaining credits do cover.
    [Fact]
    public void Fits_IgnoresLeaveThatWasAlreadyUncovered()
    {
        // December leave whose credit was taken back: nothing valid then.
        var existing = new List<Use> { new("orphan", new DateTime(2027, 12, 10), 1) };
        var credits = new List<Credit> { C("z", 1, new DateTime(2027, 3, 31)) };

        Assert.Equal(1, LeaveCreditMath.Allocate(credits, existing).Uncovered);
        Assert.True(LeaveCreditMath.Fits(credits, existing, new Use("new", new DateTime(2027, 2, 1), 1)));
    }

    [Fact]
    public void Summarise_ReportsRemainingExpiredAndNextLapse()
    {
        var credits = new List<Credit>
        {
            C("old", 1, new DateTime(2027, 1, 31)),     // lapsed unused by 15 Feb
            C("a", 1, new DateTime(2027, 3, 31)),
            C("b", 0.5, new DateTime(2027, 3, 31)),
            C("open", 1, null),
        };
        var uses = new List<Use> { new("x", new DateTime(2027, 2, 10), 0.5) };

        var s = LeaveCreditMath.Summarise(credits, uses, new DateTime(2027, 2, 15));

        Assert.Equal(2, s.Remaining);          // 0.5 + 0.5 + 1
        Assert.Equal(1, s.Expired);
        Assert.Equal(new DateTime(2027, 3, 31), s.NextExpiresAt);
        Assert.Equal(1, s.NextExpiringDays);   // what's left of a + b
    }
}
