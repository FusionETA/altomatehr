using AltomateHR.Api.Modules.Announcements.Entities;

namespace AltomateHR.Api.Modules.Announcements.Dtos;

// Who an announcement is for, in one company. Combined as a union: everyone
// (all current staff), or the staff on any of these policies, plus these
// named people. People are found by name, email or employee number.
public sealed record AnnouncementAudienceQuery(
    bool Everyone,
    IReadOnlyList<string> Policies,
    IReadOnlyList<string> People,
    bool NeedEmail);

// One person it would reach. CanEmail: they have an email address to send to.
public sealed record AnnouncementPerson(string UserId, string Name, string? Email, bool CanEmail, string? Policy);

// What a named person turned into in this company.
public enum NamedOutcome
{
    Found,
    NotFound,
    Ambiguous,
    Former,
}

public sealed record AnnouncementNamed(string Asked, NamedOutcome Outcome, string? Detail = null);

// The audience in one company, or why there isn't one (Refusal).
// UnknownPolicies: asked-for policies this company doesn't have; CompanyPolicies
// lists the ones it does, so the admin can be told.
public sealed record AnnouncementAudience(
    string? Refusal,
    IReadOnlyList<AnnouncementPerson> People,
    IReadOnlyList<AnnouncementNamed> Named,
    IReadOnlyList<string> UnknownPolicies,
    IReadOnlyList<string> CompanyPolicies)
{
    public static AnnouncementAudience Refused(string why) => new(why, [], [], [], []);
}

// Send to exactly these people (each re-checked first). Email: whether this
// person gets the email copy here (a person in two companies is emailed once).
public sealed record AnnouncementRecipient(string UserId, bool Email);

public sealed record AnnouncementSendRequest(
    string GroupId,
    string CompanyName,
    string Title,
    string Body,
    AnnouncementChannels Channels,
    string FilterJson,
    IReadOnlyList<AnnouncementRecipient> Recipients);

// What happened in one company. NotSent: people on the card who are no longer
// here (left, or outside the admin's employee limit) — they got nothing.
// EmailTried: who an email was sent to (or tried), so a person whose email
// was meant for another company's line still gets one if that line didn't.
public sealed record AnnouncementSendResult(
    string? Refusal,
    string? AnnouncementId,
    int Bell,
    int Emailed,
    int EmailFailed,
    IReadOnlyList<string> NotSent,
    IReadOnlyList<string> EmailTried);

public sealed record AnnouncementSummary(
    string Id,
    string GroupId,
    string Title,
    string Body,
    AnnouncementChannels Channels,
    DateTime CreatedAt,
    int RecipientCount,
    int EmailCount);

// Who has read one announcement in this company — only people the caller may see.
public sealed record AnnouncementReadStatus(
    AnnouncementSummary Announcement,
    IReadOnlyList<AnnouncementReader> Read,
    IReadOnlyList<string> Unread);

public sealed record AnnouncementReader(string Name, DateTime ReadAt);
