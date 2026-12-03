namespace AltomateHR.Api.Modules.TeamChat;

// What a WhatsApp group can be sent, chosen per group on the Support page.
// The keys are stored (WhatsAppNotificationGroup.Notifications) — never
// rename one; add a new key instead.
public static class WhatsAppNotifications
{
    public const string PayrollApproved = "payroll-approved";
    public const string LeaveDecided = "leave-decided";
    public const string ClaimDecided = "claim-decided";
    public const string AttendanceRejected = "attendance-rejected";
    public const string DailySummary = "daily-summary";
    public const string PayrollDeletedOrReverted = "payroll-deleted-reverted";
    public const string PayslipEmailsFailed = "payslip-emails-failed";
    public const string XeroReconnect = "xero-reconnect";
    // Day-to-day activity — WhatsApp only (never the team's Bitrix chat,
    // where every company's clock-ins would drown everything else).
    public const string SignIn = "sign-in";
    public const string LeaveApplied = "leave-applied";
    public const string ClaimSubmitted = "claim-submitted";
    public const string ClockInOut = "clock-in-out";

    // In the order the picker shows them.
    public static readonly IReadOnlyList<string> All =
    [
        PayrollApproved, PayrollDeletedOrReverted, PayslipEmailsFailed,
        LeaveDecided, ClaimDecided, AttendanceRejected,
        SignIn, LeaveApplied, ClaimSubmitted, ClockInOut,
        XeroReconnect, DailySummary,
    ];

    // What a group got before the choice existed, and what a new group starts
    // with.
    public static readonly IReadOnlyList<string> Defaults =
        [PayrollApproved, LeaveDecided, ClaimDecided, AttendanceRejected, DailySummary];

    public static bool IsKnown(string key) => All.Contains(key, StringComparer.Ordinal);

    public static IReadOnlySet<string> Parse(string? stored) =>
        (stored ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsKnown)
            .ToHashSet(StringComparer.Ordinal);

    // Known keys only, in picker order, de-duplicated.
    public static string Serialize(IEnumerable<string> keys)
    {
        var wanted = keys.ToHashSet(StringComparer.Ordinal);
        return string.Join(",", All.Where(wanted.Contains));
    }

    // For the test message: "payroll approved, leave decided, …".
    public static string Describe(string key) => key switch
    {
        PayrollApproved => "payroll approved",
        PayrollDeletedOrReverted => "payroll runs deleted or reverted",
        PayslipEmailsFailed => "payslip emails that failed",
        LeaveDecided => "leave decisions",
        ClaimDecided => "claim decisions",
        AttendanceRejected => "attendance refusals",
        XeroReconnect => "Xero needing reconnecting",
        SignIn => "sign-ins",
        LeaveApplied => "leave applied",
        ClaimSubmitted => "claims submitted",
        ClockInOut => "clock-ins and clock-outs",
        DailySummary => "the 6pm daily summary",
        _ => key,
    };
}
