namespace AltomateHR.Api.Modules.Leave;

// The balance rule for EARNED leave types, as pure arithmetic (same split as
// LeaveAccrualMath, so it can be tested without fakes).
//
// A person holds credits — granted days, each with its own expiry — and leave
// of the type spends them. Which credit a given leave spends is never stored:
// it is worked out here every time, from the credits and the leave, so a
// cancelled or edited leave can't leave a stale "used" figure behind.
//
// The rule: take the leave in date order, and let each one spend the credit
// that lapses SOONEST among those still valid on its start date. Credits are
// all usable from the moment they exist, so this earliest-deadline-first
// order is the best possible one — if any way of spending the credits covers
// every leave, this one does too.
public static class LeaveCreditMath
{
    private const double Tolerance = 1e-9;

    // One credit. ExpiresAt is the last date leave may START and still use
    // it; null = never lapses.
    public readonly record struct Credit(string Id, double Days, DateTime EarnedOn, DateTime? ExpiresAt);

    // One leave spending credits: its start date and days.
    public readonly record struct Use(string Id, DateTime StartDate, double Days);

    // Days left on each credit after the leave spent them, and the leave days
    // no valid credit could cover (normally zero — a revoked credit, or leave
    // imported from another system, can leave some uncovered).
    public sealed record Allocation(
        IReadOnlyDictionary<string, double> Left,
        double Uncovered);

    public static bool IsValidOn(Credit c, DateTime date) =>
        c.ExpiresAt is null || c.ExpiresAt.Value.Date >= date.Date;

    public static Allocation Allocate(IEnumerable<Credit> credits, IEnumerable<Use> uses)
    {
        var pool = credits
            .Where(c => c.Days > 0)
            .OrderBy(c => c.ExpiresAt ?? DateTime.MaxValue)
            .ThenBy(c => c.EarnedOn)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .ToList();
        var left = pool.ToDictionary(c => c.Id, c => c.Days);
        var uncovered = 0.0;

        foreach (var use in uses.OrderBy(u => u.StartDate).ThenBy(u => u.Id, StringComparer.Ordinal))
        {
            var need = use.Days;
            foreach (var c in pool)
            {
                if (need <= Tolerance) break;
                if (!IsValidOn(c, use.StartDate)) continue;
                var take = Math.Min(left[c.Id], need);
                if (take <= Tolerance) continue;
                left[c.Id] -= take;
                need -= take;
            }
            if (need > Tolerance) uncovered += need;
        }

        return new Allocation(left, uncovered);
    }

    // Unused days on credits still valid on `date`.
    public static double AvailableOn(
        IEnumerable<Credit> credits, Allocation allocation, DateTime date) =>
        credits
            .Where(c => IsValidOn(c, date))
            .Sum(c => allocation.Left.GetValueOrDefault(c.Id));

    // Whether `extra` fits alongside the leave already spending the credits.
    // Judged by how much MORE goes uncovered with it, so leave that was
    // already uncovered (see Allocation) doesn't block an unrelated request.
    public static bool Fits(
        IReadOnlyCollection<Credit> credits, IReadOnlyCollection<Use> existing, Use extra) =>
        Allocate(credits, existing.Append(extra)).Uncovered
        - Allocate(credits, existing).Uncovered <= Tolerance;

    // What a balance shows for one EARNED type, as of a date.
    public sealed record Summary(
        double Remaining,             // unused days still valid on asOf
        double Expired,               // unused days that lapsed before asOf
        DateTime? NextExpiresAt,      // soonest lapse among the remaining
        double NextExpiringDays);     // unused days lapsing on that date

    public static Summary Summarise(
        IReadOnlyCollection<Credit> credits, IReadOnlyCollection<Use> uses, DateTime asOf)
    {
        var allocation = Allocate(credits, uses);
        var day = asOf.Date;
        double Left(Credit c) => allocation.Left.GetValueOrDefault(c.Id);

        // No EarnedOn filter: a credit is spendable from the moment it exists
        // (Allocate and Fits agree), so the balance mustn't hide it.
        var live = credits.Where(c => IsValidOn(c, day) && Left(c) > Tolerance).ToList();
        var next = live.Where(c => c.ExpiresAt is not null).Select(c => c.ExpiresAt!.Value.Date)
            .DefaultIfEmpty().Min();
        var hasNext = live.Any(c => c.ExpiresAt is not null);

        return new Summary(
            Remaining: live.Sum(Left),
            Expired: credits.Where(c => !IsValidOn(c, day)).Sum(Left),
            NextExpiresAt: hasNext ? next : null,
            NextExpiringDays: hasNext ? live.Where(c => c.ExpiresAt?.Date == next).Sum(Left) : 0);
    }
}
