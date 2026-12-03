using AltomateHR.Api.Modules.TeamChat.Entities;

namespace AltomateHR.Api.Modules.TeamChat;

// A company linked to a WhatsApp group (Organization.WhatsAppGroupId).
public sealed record WhatsAppLinkedCompany(string OrganizationId, string Name, string GroupId, bool Deactivated);

// WhatsApp notification groups and which companies they serve. Not
// tenant-scoped: groups span companies, and every caller is either a
// superadmin endpoint or a sender that names the company explicitly.
public interface IWhatsAppGroupRepository
{
    Task<List<WhatsAppNotificationGroup>> GetAllAsync();
    Task<WhatsAppNotificationGroup?> GetByIdAsync(string id);
    Task AddAsync(WhatsAppNotificationGroup group);
    Task UpdateAsync(WhatsAppNotificationGroup group);

    // Removes the group and unlinks its companies.
    Task DeleteAsync(string id);

    // Every company linked to some group (deactivated ones included).
    Task<List<WhatsAppLinkedCompany>> GetLinkedCompaniesAsync();

    // Which of these ids are real companies, with their names.
    Task<Dictionary<string, string>> GetCompanyNamesAsync(IReadOnlyCollection<string> organizationIds);

    // Points these companies at the group (null = no group).
    Task LinkAsync(IReadOnlyCollection<string> organizationIds, string? groupId);

    // The group an ACTIVE company is linked to; null when none or deactivated.
    Task<WhatsAppNotificationGroup?> GetForActiveCompanyAsync(string organizationId);
}
