namespace AltomateHR.Api.Modules.TeamChat;

// Wazzup, for the companies that have a WhatsApp group set up (see
// Organization.WhatsAppChannelId / WhatsAppGroupChatId). Which channel and
// group is per company; the key is the Wazzup account's and is a secret:
// user-secrets locally (Wazzup:ApiKey), an environment variable
// (Wazzup__ApiKey) on the server. No key means nothing is sent anywhere, so a
// dev machine stays quiet even with a company's group filled in.
public class WazzupOptions
{
    public const string SectionName = "Wazzup";

    public string ApiKey { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = "https://api.wazzup24.com/v3/";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}

// The one group a company's messages go to.
public sealed record WhatsAppGroup(string ChannelId, string ChatId)
{
    // Null unless both are set.
    public static WhatsAppGroup? From(string? channelId, string? chatId) =>
        string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(chatId)
            ? null
            : new WhatsAppGroup(channelId.Trim(), chatId.Trim());
}
