namespace AltomateHR.Api.Modules.TeamChat;

// Wazzup, for the WhatsApp groups set up on the Support page
// (WhatsAppNotificationGroup). Each group stores its own Wazzup API key
// (encrypted); ApiKey here is only the server-wide FALLBACK for groups saved
// before keys were stored with them — user-secrets locally (Wazzup:ApiKey),
// an environment variable (Wazzup__ApiKey) on the server. A group with no key
// of its own and no fallback sends nothing.
public class WazzupOptions
{
    public const string SectionName = "Wazzup";

    public string ApiKey { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = "https://api.wazzup24.com/v3/";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}

// Where one message goes, and the key to send it with (already decrypted).
// Lives only in process memory (the send queue); ToString never shows the key,
// so logging a message or a group can't leak it.
public sealed record WhatsAppGroup(string ChannelId, string ChatId, string ApiKey)
{
    public override string ToString() => $"WhatsAppGroup {{ ChannelId = {ChannelId}, ChatId = {ChatId} }}";
}
