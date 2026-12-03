using AltomateHR.Api.Modules.TeamChat.Dtos;

namespace AltomateHR.Api.Modules.TeamChat;

// Setting up WhatsApp notification groups (Support page, superadmin only).
public interface IWhatsAppGroupService
{
    WhatsAppStatusDto Status();

    Task<List<WhatsAppGroupDto>> ListAsync();

    // Throws ArgumentException for anything that can't be saved (bad ids, no
    // key on a new group, no notifications, an unknown company).
    Task<WhatsAppGroupDto> CreateAsync(SaveWhatsAppGroupDto dto);

    // Null when the group doesn't exist. Blank ApiKey keeps the stored one.
    Task<WhatsAppGroupDto?> UpdateAsync(string id, SaveWhatsAppGroupDto dto);

    // False when it doesn't exist. Its companies stop getting WhatsApp messages.
    Task<bool> DeleteAsync(string id);

    // Sends one test message to the group now (not queued), so a wrong id or
    // key shows on the spot. False when it doesn't exist. Throws
    // InvalidOperationException when there's no key, HttpRequestException
    // when Wazzup refuses it.
    Task<bool> TestAsync(string id);
}
