using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.TeamChat.Entities;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Modules.TeamChat;

// Where a company's notification goes on WhatsApp, if anywhere: the group it
// is linked to, when that group has chosen this kind of notification and has
// a key to send with (its own, or the server's fallback).
public interface IWhatsAppGroupDirectory
{
    Task<WhatsAppGroup?> ForCompanyAsync(string organizationId, string notification);

    // The groups that get the daily summary, each with its active companies.
    Task<IReadOnlyList<(WhatsAppGroup Group, IReadOnlyList<string> OrganizationIds)>> DailySummaryTargetsAsync();

    // The key a group sends with, decrypted; null when it has none and the
    // server has no fallback, its stored key won't decrypt, or sending is
    // switched off (Wazzup:Enabled).
    string? KeyFor(WhatsAppNotificationGroup group);

    // It has a stored key that won't decrypt — paste it again.
    bool KeyUnreadable(WhatsAppNotificationGroup group);
}

public class WhatsAppGroupDirectory : IWhatsAppGroupDirectory
{
    private readonly IWhatsAppGroupRepository _groups;
    private readonly ISecretBox _secrets;
    private readonly WazzupOptions _options;

    public WhatsAppGroupDirectory(IWhatsAppGroupRepository groups, ISecretBox secrets, IOptions<WazzupOptions> options)
    {
        _groups = groups;
        _secrets = secrets;
        _options = options.Value;
    }

    public async Task<WhatsAppGroup?> ForCompanyAsync(string organizationId, string notification)
    {
        var group = await _groups.GetForActiveCompanyAsync(organizationId);
        return group is null || !WhatsAppNotifications.Parse(group.Notifications).Contains(notification)
            ? null
            : Sendable(group);
    }

    public async Task<IReadOnlyList<(WhatsAppGroup Group, IReadOnlyList<string> OrganizationIds)>> DailySummaryTargetsAsync()
    {
        var groups = (await _groups.GetAllAsync())
            .Where(g => WhatsAppNotifications.Parse(g.Notifications).Contains(WhatsAppNotifications.DailySummary))
            .ToList();
        if (groups.Count == 0) return [];
        var companies = (await _groups.GetLinkedCompaniesAsync()).Where(c => !c.Deactivated).ToList();

        var targets = new List<(WhatsAppGroup, IReadOnlyList<string>)>();
        foreach (var group in groups)
        {
            var ids = companies.Where(c => c.GroupId == group.Id).Select(c => c.OrganizationId).ToList();
            if (ids.Count > 0 && Sendable(group) is { } sendable) targets.Add((sendable, ids));
        }
        return targets;
    }

    public string? KeyFor(WhatsAppNotificationGroup group)
    {
        if (!_options.Enabled) return null;
        // A stored key that won't decrypt (written under another
        // Secrets:PortalCredentialsKey) sends nothing — never quietly the
        // server's key, which belongs to some other Wazzup account.
        if (group.ApiKeyEncrypted is not null)
            return _secrets.Decrypt(group.ApiKeyEncrypted) is { Length: > 0 } own ? own : null;
        return _options.IsConfigured ? _options.ApiKey.Trim() : null;
    }

    public bool KeyUnreadable(WhatsAppNotificationGroup group) =>
        group.ApiKeyEncrypted is not null && string.IsNullOrEmpty(_secrets.Decrypt(group.ApiKeyEncrypted));

    private WhatsAppGroup? Sendable(WhatsAppNotificationGroup group) =>
        KeyFor(group) is { } key && !string.IsNullOrWhiteSpace(group.ChannelId) && !string.IsNullOrWhiteSpace(group.GroupChatId)
            ? new WhatsAppGroup(group.ChannelId, group.GroupChatId, key)
            : null;
}
