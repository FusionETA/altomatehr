using System.ComponentModel.DataAnnotations;

namespace AltomateHR.Api.Modules.TeamChat.Dtos;

// One WhatsApp group as the Support page sees it. The API key itself is never
// sent back — only whether one is stored and its last 4 characters.
public class WhatsAppGroupDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string GroupChatId { get; set; } = string.Empty;

    // A key is stored with the group.
    public bool HasApiKey { get; set; }
    public string? ApiKeyHint { get; set; }

    // No key of its own: sends with the server's Wazzup:ApiKey (set before
    // keys were stored with groups). False when the server has none either.
    public bool UsesServerKey { get; set; }

    // Has a key to send with, one way or the other (and sending is on).
    public bool CanSend { get; set; }

    // The stored key won't decrypt (the server's encryption key changed):
    // nothing is sent until it's pasted again.
    public bool ApiKeyUnreadable { get; set; }

    public List<string> Notifications { get; set; } = [];
    public List<WhatsAppGroupCompanyDto> Companies { get; set; } = [];
}

public class WhatsAppGroupCompanyDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    // Deactivated companies stay linked but get nothing.
    public bool Deactivated { get; set; }
}

// Create or edit a group. Ids only, as Wazzup shows them — there's no number
// or recipient to type, so nothing but this group can be messaged.
public class SaveWhatsAppGroupDto
{
    [Required, StringLength(120, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    // The Wazzup account's API key. Required for a new group; on an edit,
    // blank keeps the one stored.
    [MaxLength(300)]
    public string? ApiKey { get; set; }

    // The Wazzup channel (the WhatsApp number) to send from — a UUID.
    [Required, MaxLength(64)]
    public string ChannelId { get; set; } = string.Empty;

    // Wazzup's id for the group chat.
    [Required, MaxLength(100)]
    public string GroupChatId { get; set; } = string.Empty;

    // WhatsAppNotifications keys; at least one.
    public List<string> Notifications { get; set; } = [];

    // The companies it serves. A company already in another group moves here.
    // Null leaves them as they are (changing only what it gets).
    public List<string>? OrganizationIds { get; set; }
}

// Whether the server has a fallback Wazzup key (for groups without their own),
// and whether it sends to WhatsApp at all (Wazzup:Enabled).
public class WhatsAppStatusDto
{
    public bool Configured { get; set; }
    public bool Enabled { get; set; }
}
