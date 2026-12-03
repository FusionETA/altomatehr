namespace AltomateHR.Api.Modules.TeamChat;

public interface IWazzupClient
{
    // Sends one text to a WhatsApp group with that group's key — only ever a
    // group: the chat type is fixed, so a chat id that isn't a group's is
    // refused by Wazzup rather than reaching a person. Nothing when the group
    // has no key. Throws on failure.
    Task SendToGroupAsync(WhatsAppGroup group, string text, CancellationToken cancellationToken = default);
}
