using System.Text.RegularExpressions;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.TeamChat.Dtos;
using AltomateHR.Api.Modules.TeamChat.Entities;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Modules.TeamChat;

public class WhatsAppGroupService : IWhatsAppGroupService
{
    // Wazzup group chat ids are letters, digits and a few separators
    // ("120363…@g.us", "60123456789-1609234567"); never spaces or URLs.
    private static readonly Regex GroupChatIdShape =
        new(@"^[A-Za-z0-9@._:\-]{5,100}$", RegexOptions.CultureInvariant);

    // A Wazzup API key: one token, no spaces.
    private static readonly Regex ApiKeyShape = new(@"^\S{8,300}$", RegexOptions.CultureInvariant);

    private readonly IWhatsAppGroupRepository _groups;
    private readonly IWhatsAppGroupDirectory _directory;
    private readonly IWazzupClient _wazzup;
    private readonly ISecretBox _secrets;
    private readonly IAuditService _audit;
    private readonly ICurrentUser _currentUser;
    private readonly WazzupOptions _options;

    public WhatsAppGroupService(
        IWhatsAppGroupRepository groups,
        IWhatsAppGroupDirectory directory,
        IWazzupClient wazzup,
        ISecretBox secrets,
        IAuditService audit,
        ICurrentUser currentUser,
        IOptions<WazzupOptions> options)
    {
        _groups = groups;
        _directory = directory;
        _wazzup = wazzup;
        _secrets = secrets;
        _audit = audit;
        _currentUser = currentUser;
        _options = options.Value;
    }

    public WhatsAppStatusDto Status() => new() { Configured = _options.IsConfigured, Enabled = _options.Enabled };

    public async Task<List<WhatsAppGroupDto>> ListAsync()
    {
        var companies = await _groups.GetLinkedCompaniesAsync();
        return [.. (await _groups.GetAllAsync()).Select(g => ToDto(g, companies))];
    }

    public async Task<WhatsAppGroupDto> CreateAsync(SaveWhatsAppGroupDto dto)
    {
        var apiKey = dto.ApiKey?.Trim();
        if (string.IsNullOrEmpty(apiKey))
            throw new ArgumentException("Paste the Wazzup API key for this group.");
        var (name, channelId, chatId, notifications, companyNames) = await ValidateAsync(dto, apiKey);

        var group = new WhatsAppNotificationGroup
        {
            Name = name,
            ChannelId = channelId,
            GroupChatId = chatId,
            Notifications = notifications,
        };
        SetKey(group, apiKey);
        await _groups.AddAsync(group);
        await LinkCompaniesAsync(group, companyNames ?? new Dictionary<string, string>());

        await AuditGroupAsync(AuditActions.SupportWhatsAppGroupSave, $"Created WhatsApp group \"{group.Name}\"", group, keyChanged: true);
        return (await ListAsync()).First(g => g.Id == group.Id);
    }

    public async Task<WhatsAppGroupDto?> UpdateAsync(string id, SaveWhatsAppGroupDto dto)
    {
        var group = await _groups.GetByIdAsync(id);
        if (group is null) return null;

        var apiKey = dto.ApiKey?.Trim();
        var (name, channelId, chatId, notifications, companyNames) = await ValidateAsync(dto, apiKey);

        group.Name = name;
        group.ChannelId = channelId;
        group.GroupChatId = chatId;
        group.Notifications = notifications;
        var keyChanged = !string.IsNullOrEmpty(apiKey);
        if (keyChanged) SetKey(group, apiKey!);
        await _groups.UpdateAsync(group);
        if (companyNames is not null) await LinkCompaniesAsync(group, companyNames);

        await AuditGroupAsync(AuditActions.SupportWhatsAppGroupSave, $"Changed WhatsApp group \"{group.Name}\"", group, keyChanged);
        return (await ListAsync()).First(g => g.Id == group.Id);
    }

    public async Task<bool> DeleteAsync(string id)
    {
        var group = await _groups.GetByIdAsync(id);
        if (group is null) return false;
        var linked = (await _groups.GetLinkedCompaniesAsync()).Where(c => c.GroupId == id).ToList();

        await _groups.DeleteAsync(id);
        foreach (var company in linked)
            await CompanyAuditAsync(company.OrganizationId, AuditActions.SupportWhatsAppGroupClear,
                $"Fusioneta support removed the WhatsApp group \"{group.Name}\" — this company's notifications no longer go there");
        await AuditGroupAsync(AuditActions.SupportWhatsAppGroupDelete, $"Deleted WhatsApp group \"{group.Name}\"", group, keyChanged: false);
        return true;
    }

    public async Task<bool> TestAsync(string id)
    {
        var group = await _groups.GetByIdAsync(id);
        if (group is null) return false;
        if (!_options.Enabled)
            throw new InvalidOperationException("Sending to WhatsApp is switched off on this server (Wazzup:Enabled).");
        var key = _directory.KeyFor(group)
            ?? throw new InvalidOperationException(_directory.KeyUnreadable(group)
                ? "This group's stored API key can't be read any more. Edit it and paste the key again."
                : "This group has no Wazzup API key, so nothing can be sent. Edit it and paste the key.");

        var companies = (await _groups.GetLinkedCompaniesAsync())
            .Where(c => c.GroupId == id && !c.Deactivated)
            .Select(c => TeamChatAlerts.Clean(c.Name))
            .ToList();
        var chosen = WhatsAppNotifications.All
            .Where(WhatsAppNotifications.Parse(group.Notifications).Contains)
            .Select(WhatsAppNotifications.Describe)
            .ToList();
        var text = string.Join("\n",
            $"✅ AltomateHR test message for {TeamChatAlerts.Clean(group.Name)}",
            companies.Count == 0 ? "No companies linked yet." : $"Companies: {string.Join(", ", companies)}",
            $"This group will get: {string.Join(", ", chosen)}.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await _wazzup.SendToGroupAsync(new WhatsAppGroup(group.ChannelId, group.GroupChatId, key), text, timeout.Token);
        return true;
    }

    // ---- Helpers ----

    private async Task<(string Name, string ChannelId, string ChatId, string Notifications, Dictionary<string, string>? Companies)>
        ValidateAsync(SaveWhatsAppGroupDto dto, string? apiKey)
    {
        var name = dto.Name.Trim();
        if (name.Length == 0) throw new ArgumentException("Give the group a name, e.g. \"Globe group\".");
        var channelId = dto.ChannelId.Trim();
        var chatId = dto.GroupChatId.Trim();
        if (!Guid.TryParse(channelId, out _))
            throw new ArgumentException("The channel id is a UUID, as Wazzup shows it for the number (e.g. 3fa85f64-5717-4562-b3fc-2c963f66afa6).");
        if (!GroupChatIdShape.IsMatch(chatId))
            throw new ArgumentException("That doesn't look like a Wazzup group chat id: letters, digits, @ . _ - only, no spaces.");
        if (!string.IsNullOrEmpty(apiKey) && !ApiKeyShape.IsMatch(apiKey))
            throw new ArgumentException("That doesn't look like a Wazzup API key: one piece of text, no spaces.");

        var unknown = dto.Notifications.Where(k => !WhatsAppNotifications.IsKnown(k)).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"Unknown notification: {string.Join(", ", unknown)}.");
        var notifications = WhatsAppNotifications.Serialize(dto.Notifications);
        if (notifications.Length == 0) throw new ArgumentException("Choose at least one notification for this group.");

        // Null: leave the companies as they are.
        if (dto.OrganizationIds is null) return (name, channelId, chatId, notifications, null);
        var companies = await _groups.GetCompanyNamesAsync(dto.OrganizationIds);
        if (companies.Count != dto.OrganizationIds.Distinct(StringComparer.Ordinal).Count())
            throw new ArgumentException("One of those companies doesn't exist.");
        return (name, channelId, chatId, notifications, companies);
    }

    private void SetKey(WhatsAppNotificationGroup group, string apiKey)
    {
        group.ApiKeyEncrypted = _secrets.Encrypt(apiKey);
        group.ApiKeyHint = apiKey.Length >= 4 ? apiKey[^4..] : null;
    }

    // Makes the group's companies exactly these: links the new ones (moving
    // them from any other group) and unlinks the ones left out — each written
    // to that company's own log.
    private async Task LinkCompaniesAsync(WhatsAppNotificationGroup group, Dictionary<string, string> wanted)
    {
        var linked = await _groups.GetLinkedCompaniesAsync();
        var current = linked.Where(c => c.GroupId == group.Id).Select(c => c.OrganizationId).ToHashSet(StringComparer.Ordinal);

        var add = wanted.Keys.Where(id => !current.Contains(id)).ToList();
        var remove = current.Where(id => !wanted.ContainsKey(id)).ToList();
        await _groups.LinkAsync(add, group.Id);
        await _groups.LinkAsync(remove, null);

        foreach (var id in add)
        {
            var from = linked.FirstOrDefault(c => c.OrganizationId == id);
            await CompanyAuditAsync(id, AuditActions.SupportWhatsAppGroupSet,
                from is null
                    ? $"Fusioneta support added this company to the WhatsApp group \"{group.Name}\" — its notifications also go there"
                    : $"Fusioneta support moved this company to the WhatsApp group \"{group.Name}\"");
        }
        foreach (var id in remove)
            await CompanyAuditAsync(id, AuditActions.SupportWhatsAppGroupClear,
                $"Fusioneta support took this company out of the WhatsApp group \"{group.Name}\" — its notifications no longer go there");
    }

    // Into the company's log, masked like every support action.
    private async Task CompanyAuditAsync(string organizationId, string action, string summary)
    {
        if (_currentUser.UserId is not { } supportUserId) return;
        await _audit.WriteAsync(new AuditEvent(
            action,
            summary,
            TargetType: "Organization",
            TargetId: organizationId,
            OrganizationId: organizationId,
            Support: new SupportActor(supportUserId, _currentUser.Email ?? string.Empty)));
    }

    // The group itself belongs to no one company: the internal support log.
    // Never the key — only whether it changed.
    private Task AuditGroupAsync(string action, string summary, WhatsAppNotificationGroup group, bool keyChanged) =>
        _audit.WriteInternalAsync(new AuditEvent(
            action,
            summary,
            TargetType: "WhatsAppGroup",
            TargetId: group.Id,
            Metadata: new
            {
                group.Name,
                group.ChannelId,
                group.GroupChatId,
                Notifications = WhatsAppNotifications.Parse(group.Notifications).ToList(),
                ApiKeyChanged = keyChanged,
            }));

    private WhatsAppGroupDto ToDto(WhatsAppNotificationGroup g, List<WhatsAppLinkedCompany> companies)
    {
        var hasOwn = g.ApiKeyEncrypted is not null;
        return new WhatsAppGroupDto
        {
            Id = g.Id,
            Name = g.Name,
            ChannelId = g.ChannelId,
            GroupChatId = g.GroupChatId,
            HasApiKey = hasOwn,
            ApiKeyHint = hasOwn ? g.ApiKeyHint : null,
            UsesServerKey = !hasOwn && _options.IsConfigured,
            CanSend = _directory.KeyFor(g) is not null,
            ApiKeyUnreadable = _directory.KeyUnreadable(g),
            Notifications = [.. WhatsAppNotifications.All.Where(WhatsAppNotifications.Parse(g.Notifications).Contains)],
            Companies =
            [
                .. companies.Where(c => c.GroupId == g.Id)
                    .Select(c => new WhatsAppGroupCompanyDto { Id = c.OrganizationId, Name = c.Name, Deactivated = c.Deactivated }),
            ],
        };
    }
}
