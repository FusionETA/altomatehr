using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.Announcements.Entities;

// A message an admin sent to a group of employees. One row per company it
// was sent in: a send across several companies shares one GroupId, so "who
// has read it" can be answered for the whole send.
//
// The people it went to are the bell rows it made (Notification.AnnouncementId);
// a row's ReadAt is whether that person has read it. There is no separate
// "I have read and agree" step.
public class Announcement : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant — auto-stamped + auto-filtered

    // Shared by every company's row of one send.
    [MaxLength(40)]
    public string GroupId { get; set; } = string.Empty;

    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    // As the admin wrote it; "{name}" becomes each person's name in their copy.
    public string Body { get; set; } = string.Empty;

    public AnnouncementChannels Channels { get; set; }

    // Who it was meant for, as asked (companies, policies, named people) —
    // a record of the choice, not used to send again.
    public string FilterJson { get; set; } = "{}";

    [MaxLength(40)]
    public string CreatedByUserId { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    // People given a bell entry in this company, and how many emails went out.
    public int RecipientCount { get; set; }
    public int EmailCount { get; set; }

    public AnnouncementSource CreatedVia { get; set; } = AnnouncementSource.FAH;
}

// The bell always; email only when the admin chose it.
public enum AnnouncementChannels
{
    BELL,
    BELL_AND_EMAIL,
}

// Only FAH sends announcements today; there's no screen for it.
public enum AnnouncementSource
{
    FAH,
}
