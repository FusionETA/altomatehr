namespace AltomateHR.Api.Modules.TeamChat;

// One company's day, for the 18:00 summary in the daily chat. The "Waiting"
// counts are as of now, not of the day. Attendance's is split by when the clock
// was submitted — this Malaysian month, or before it — because a backlog left
// for months otherwise reads as one day's work.
public sealed record CompanyActivity(
    string OrganizationId,
    string Company,
    int SignIns,
    int PeopleSignedIn,
    int RunsApproved,
    int RunsSentForApproval,
    int LeaveApplied,
    int LeaveApproved,
    int LeaveWaiting,
    int ClaimsSubmitted,
    int ClaimsWaiting,
    int PeopleClockedIn,
    int AttendanceWaitingThisMonth,
    int AttendanceWaitingOlder)
{
    public bool IsQuiet =>
        SignIns == 0 && RunsApproved == 0 && RunsSentForApproval == 0 && LeaveApplied == 0
        && LeaveApproved == 0 && ClaimsSubmitted == 0 && PeopleClockedIn == 0;
}

// Reads across every company — it runs from a background job with no
// signed-in user, so no tenant filter applies.
public interface ITeamChatActivityRepository
{
    // Active (not deactivated) companies only, whether or not anything happened,
    // for what happened in [fromUtc, toUtc). Pending attendance submitted on or
    // after `monthStartUtc` counts as this month's, anything before as older.
    Task<IReadOnlyList<CompanyActivity>> GetAsync(DateTime fromUtc, DateTime toUtc, DateTime monthStartUtc);

    // Marks the summary of the window ending `windowEndUtc` (on Malaysian date
    // `day`) as posted. False when it already was — by this server before a
    // restart, or by another one. A claim made before the window ended (the
    // old 08:00 schedule's, on the day of a deploy) doesn't count.
    Task<bool> TryClaimDayAsync(DateOnly day, DateTime windowEndUtc, DateTime utcNow);

    // Active companies with a WhatsApp group set up, for their own part of
    // the summary.
    Task<IReadOnlyList<(string OrganizationId, WhatsAppGroup Group)>> GetWhatsAppGroupsAsync() =>
        Task.FromResult<IReadOnlyList<(string, WhatsAppGroup)>>([]);
}
