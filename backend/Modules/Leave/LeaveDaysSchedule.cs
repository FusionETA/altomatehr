using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Policies.Entities;

namespace AltomateHR.Api.Modules.Leave;

// Leave-day figures are DATED: a base figure, plus optional changes "from year
// Y" (LeaveTypeDaysChange for a type's default, PolicyLeaveEntitlement rows
// with EffectiveFromYear for a policy's). Every place that asks "how many days
// does this type give" asks it FOR A LEAVE YEAR, and this is the one answer:
// the change with the greatest from-year <= that year, else the base.
//
// The figure is only read when an entitlement row is OPENED (rollover,
// EnsureEntitlement, Reset) or projected for a year not yet opened. A stored
// row keeps the figure it was opened with, so adding or editing a change never
// rewrites a year already under way for someone.
//
// Who may schedule what (ChangesProblem):
//   - A NEW change must start next year or later (in Malaysian time). The
//     current year's figure is changed the way it always was — by editing the
//     figure in force — so this year keeps today's behaviour: staff whose year
//     isn't opened yet get the new figure, opened rows keep theirs.
//   - A change whose year has already started is part of history: it can't be
//     removed or moved to another year. Its days can still be edited, which is
//     exactly today's "edit the figure" for the years it covers.
//   - Creating a NEW policy or leave type may include changes of any year
//     (e.g. FAH copying a policy whose change is already in force): nobody is
//     on it yet, so there is no history to protect. Callers pass the incoming
//     changes as `stored` for that.
//   - A change never rewrites a row already opened for its year — someone who
//     booked next year's leave early keeps the figure their row opened with
//     until an admin resets it (Balances → Reset). The editor says so.
public static class LeaveDaysSchedule
{
    private static readonly TimeZoneInfo Myt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kuala_Lumpur");

    // Sanity range for a from-year.
    public const int MinYear = 2000;
    public const int MaxYear = 2100;

    // The current leave year, in Malaysian time (as the rollover picks it).
    public static int CurrentYear(DateTimeOffset utcNow) =>
        TimeZoneInfo.ConvertTime(utcNow, Myt).Year;

    // The figure among (from-year, days) pairs that applies to `year`: the one
    // with the greatest from-year <= year, a null from-year (the base) counting
    // as earlier than any. Null when none reaches the year.
    public static double? Pick(IEnumerable<(int? FromYear, double Days)> figures, int year)
    {
        double? best = null;
        var bestYear = int.MinValue;
        var found = false;
        foreach (var (from, days) in figures)
        {
            var y = from ?? int.MinValue;
            if (y > year) continue;
            if (found && y <= bestYear) continue;
            (best, bestYear, found) = (days, y, true);
        }
        return best;
    }

    // A leave type's own default days for `year`.
    public static double ForYear(LeaveType type, int year) =>
        Pick(type.DaysChanges.Select(c => ((int?)c.FromYear, c.Days))
                .Append((null, type.DefaultDays)), year)
            ?? type.DefaultDays;

    // A policy's figures for `year`, by leave type id. A type the policy has no
    // row reaching `year` for is absent — the type's own figure applies.
    public static IReadOnlyDictionary<string, double> PolicyDaysForYear(
        IEnumerable<PolicyLeaveEntitlement> policyRows, int year)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var group in policyRows.GroupBy(r => r.LeaveTypeId))
        {
            if (Pick(group.Select(r => (r.EffectiveFromYear, r.DefaultDays)), year) is { } days)
                result[group.Key] = days;
        }
        return result;
    }

    // The configured figure for one type and year: the policy's, else the type's.
    // (Before the Employment Act floor — StatutoryLeaveMinimum.Apply lifts it.)
    public static double Configured(IReadOnlyDictionary<string, double> policyDays, LeaveType type, int year) =>
        policyDays.TryGetValue(type.Id, out var days) ? days : ForYear(type, year);

    // Checks a replacement set of dated changes against the stored set (see the
    // rules above). `Key` groups the changes that must not share a year — the
    // leave type; `label` names it in the message.
    public static string? ChangesProblem(
        IReadOnlyCollection<(string Key, int FromYear, double Days)> incoming,
        IReadOnlyCollection<(string Key, int FromYear)> stored,
        int currentYear,
        Func<string, string> label)
    {
        foreach (var c in incoming)
        {
            if (c.FromYear < MinYear || c.FromYear > MaxYear)
                return $"{c.FromYear} isn't a valid year for {label(c.Key)}.";
            if (c.Days < 0 || c.Days > 365)
                return $"The days from {c.FromYear} for {label(c.Key)} must be between 0 and 365.";
        }

        var duplicate = incoming.GroupBy(c => (c.Key, c.FromYear)).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            return $"{label(duplicate.Key.Key)} has more than one change from {duplicate.Key.FromYear}.";

        var storedSet = stored.Select(s => (s.Key, s.FromYear)).ToHashSet();
        var incomingSet = incoming.Select(c => (c.Key, c.FromYear)).ToHashSet();

        var tooEarly = incoming.FirstOrDefault(c => c.FromYear <= currentYear && !storedSet.Contains((c.Key, c.FromYear)));
        if (tooEarly != default)
            return $"A change for {label(tooEarly.Key)} must start next year ({currentYear + 1}) or later. "
                + $"To change {currentYear}, edit the days themselves.";

        var removed = stored.FirstOrDefault(s => s.FromYear <= currentYear && !incomingSet.Contains((s.Key, s.FromYear)));
        if (removed != default)
            return $"The change from {removed.FromYear} for {label(removed.Key)} has already started, "
                + "so it can't be removed. Change its days instead.";

        return null;
    }
}
