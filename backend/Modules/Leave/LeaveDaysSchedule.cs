using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Policies.Entities;

namespace AltomateHR.Api.Modules.Leave;

// Leave-day figures are DATED, in whole per-year SETS: admins edit "the days
// up to 2026" and "the days from 2027" as one set each, all leave types
// together (year tabs on the Policies editor, Leave → Types and an employee's
// leave). Every place that asks "how many days does this type give" asks it
// FOR A LEAVE YEAR, and this is the one answer.
//
//   - A policy's set from year Y is its PolicyLeaveEntitlement rows with
//     EffectiveFromYear Y (null = the base set). Year Y uses the set with the
//     greatest from-year <= Y, as a whole: a leave type left blank in that set
//     has no policy figure from that year — the type's own applies, not an
//     older set's (PolicyDaysForYear).
//   - The company's leave-type set from Y is each type's LeaveTypeDaysChange
//     for Y (LeaveType.DefaultDays = the base set). The screen saves every
//     paid type in a set, so per type it is the latest change <= Y, else the
//     base (ForYear); a type added later simply has no row in older sets.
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
//     exactly today's "edit the figure" for the years it covers. For a policy
//     this holds per SET: a started set can't be removed, but a type in it may
//     be changed or blanked.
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

    // A policy's figures for `year`, by leave type id: its set in force that
    // year (the latest from-year <= year, else the base set), as a whole. A
    // type absent from that set is absent here — the type's own figure applies.
    public static IReadOnlyDictionary<string, double> PolicyDaysForYear(
        IEnumerable<PolicyLeaveEntitlement> policyRows, int year)
    {
        var rows = policyRows as IReadOnlyCollection<PolicyLeaveEntitlement> ?? policyRows.ToList();
        var setYear = SetInForce(rows.Select(r => r.EffectiveFromYear), year);
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var r in rows.Where(r => r.EffectiveFromYear == setYear))
            result[r.LeaveTypeId] = r.DefaultDays;
        return result;
    }

    // Which set applies to `year`: the greatest from-year <= year, else null
    // (the base set).
    public static int? SetInForce(IEnumerable<int?> fromYears, int year) =>
        fromYears.Where(y => y is not null && y <= year).Max();

    // The configured figure for one type and year: the policy's, else the type's.
    // (Before the Employment Act floor — StatutoryLeaveMinimum.Apply lifts it.)
    public static double Configured(IReadOnlyDictionary<string, double> policyDays, LeaveType type, int year) =>
        policyDays.TryGetValue(type.Id, out var days) ? days : ForYear(type, year);

    // Checks a replacement set of dated changes against the stored set (see the
    // rules above). `Key` is the leave type (one figure per type and year);
    // `label` names it in the message. `bySet`: whether a year starts and
    // stays as a whole set (a policy's) rather than per type.
    public static string? ChangesProblem(
        IReadOnlyCollection<(string Key, int FromYear, double Days)> incoming,
        IReadOnlyCollection<(string Key, int FromYear)> stored,
        int currentYear,
        Func<string, string> label,
        bool bySet = false,
        IReadOnlySet<int>? companySetYears = null)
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

        if (bySet)
        {
            var storedYears = stored.Select(s => s.FromYear).ToHashSet();
            var incomingYears = incoming.Select(c => c.FromYear).ToHashSet();
            var newTooEarly = incomingYears.Where(y => y <= currentYear && !storedYears.Contains(y)).Order().FirstOrDefault();
            if (newTooEarly != 0)
                return $"New leave days must start next year ({currentYear + 1}) or later, not {newTooEarly}. "
                    + $"To change {currentYear}, edit the days in force.";
            var gone = storedYears.Where(y => y <= currentYear && !incomingYears.Contains(y)).Order().FirstOrDefault();
            if (gone != 0)
                return $"The leave days from {gone} have already started, so they can't be removed. "
                    + "Change the days instead (leave at least one leave type filled in).";
            return null;
        }

        var storedSet = stored.Select(s => (s.Key, s.FromYear)).ToHashSet();
        var incomingSet = incoming.Select(c => (c.Key, c.FromYear)).ToHashSet();

        // A type may join a started year the company's set already has (a type
        // added since, say): that is editing the days in force for that year.
        var tooEarly = incoming.FirstOrDefault(c => c.FromYear <= currentYear
            && !storedSet.Contains((c.Key, c.FromYear))
            && companySetYears?.Contains(c.FromYear) != true);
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
