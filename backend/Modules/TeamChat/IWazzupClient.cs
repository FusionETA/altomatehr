namespace AltomateHR.Api.Modules.TeamChat;

public interface IWazzupClient
{
    bool IsConfigured { get; }

    // Sends one text to a WhatsApp group — only ever a group: the chat type is
    // fixed, so a chat id that isn't a group's is refused by Wazzup rather than
    // reaching a person. Nothing when no API key is set. Throws on failure.
    Task SendToGroupAsync(WhatsAppGroup group, string text, CancellationToken cancellationToken = default);
}
