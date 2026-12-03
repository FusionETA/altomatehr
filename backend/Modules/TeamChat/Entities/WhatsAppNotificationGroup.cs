using System.ComponentModel.DataAnnotations;

namespace AltomateHR.Api.Modules.TeamChat.Entities;

// One WhatsApp group that hears AltomateHR notifications for one or more
// companies (Organization.WhatsAppGroupId points here) — e.g. Globe's three
// companies share one group, set up once. Managed by a Fusioneta superadmin
// on the Support page.
//
// NOT tenant-scoped, like Organization itself: it is platform configuration
// that spans companies, read only by superadmin endpoints and background
// senders (which filter by company explicitly).
public class WhatsAppNotificationGroup
{
    // Ids of groups made from a company's old per-company settings keep that
    // company's id; new ones get a Guid.
    [MaxLength(40)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    // What support calls it ("Globe group").
    [MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    // The Wazzup account's API key, encrypted with ISecretBox. Null = use the
    // server's Wazzup:ApiKey, if one is set (groups made before keys were
    // stored here). Never returned to the browser — only ApiKeyHint is.
    [MaxLength(512)]
    public string? ApiKeyEncrypted { get; set; }

    // The key's last 4 characters, so support can tell which key is stored.
    [MaxLength(8)]
    public string? ApiKeyHint { get; set; }

    // The Wazzup channel (the WhatsApp number) to send from — a UUID.
    [MaxLength(64)]
    public string ChannelId { get; set; } = string.Empty;

    // Wazzup's id for the group chat. Messages only ever go here.
    [MaxLength(100)]
    public string GroupChatId { get; set; } = string.Empty;

    // Which notifications it gets: WhatsAppNotifications keys, comma-separated.
    [MaxLength(400)]
    public string Notifications { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
