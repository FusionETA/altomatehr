using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.TeamChat.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.TeamChat;

public class WhatsAppGroupRepository : IWhatsAppGroupRepository
{
    private readonly AppDbContext _db;

    public WhatsAppGroupRepository(AppDbContext db) => _db = db;

    public Task<List<WhatsAppNotificationGroup>> GetAllAsync() =>
        _db.WhatsAppNotificationGroups.OrderBy(g => g.Name).ToListAsync();

    public Task<WhatsAppNotificationGroup?> GetByIdAsync(string id) =>
        _db.WhatsAppNotificationGroups.FirstOrDefaultAsync(g => g.Id == id);

    public async Task AddAsync(WhatsAppNotificationGroup group)
    {
        _db.WhatsAppNotificationGroups.Add(group);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateAsync(WhatsAppNotificationGroup group)
    {
        group.UpdatedAt = DateTime.UtcNow;
        _db.WhatsAppNotificationGroups.Update(group);
        await _db.SaveChangesAsync();
    }

    public async Task DeleteAsync(string id)
    {
        var linked = await _db.Organizations.Where(o => o.WhatsAppGroupId == id).ToListAsync();
        foreach (var org in linked) org.WhatsAppGroupId = null;
        var group = await _db.WhatsAppNotificationGroups.FirstOrDefaultAsync(g => g.Id == id);
        if (group is not null) _db.WhatsAppNotificationGroups.Remove(group);
        await _db.SaveChangesAsync();
    }

    public async Task<List<WhatsAppLinkedCompany>> GetLinkedCompaniesAsync() =>
        (await _db.Organizations.AsNoTracking()
            .Where(o => o.WhatsAppGroupId != null)
            .Select(o => new { o.Id, o.Name, o.WhatsAppGroupId, o.DeactivatedAt })
            .ToListAsync())
        .Select(o => new WhatsAppLinkedCompany(o.Id, o.Name, o.WhatsAppGroupId!, o.DeactivatedAt != null))
        .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public async Task<Dictionary<string, string>> GetCompanyNamesAsync(IReadOnlyCollection<string> organizationIds)
    {
        // A List, not an array: EF + .NET 10 binds array.Contains to the span
        // overload, which it can't translate.
        var ids = organizationIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        return await _db.Organizations.AsNoTracking()
            .Where(o => ids.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, o => o.Name, StringComparer.Ordinal);
    }

    public async Task LinkAsync(IReadOnlyCollection<string> organizationIds, string? groupId)
    {
        var ids = organizationIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return;
        var orgs = await _db.Organizations.Where(o => ids.Contains(o.Id)).ToListAsync();
        foreach (var org in orgs) org.WhatsAppGroupId = groupId;
        await _db.SaveChangesAsync();
    }

    public async Task<WhatsAppNotificationGroup?> GetForActiveCompanyAsync(string organizationId)
    {
        var groupId = await _db.Organizations.AsNoTracking()
            .Where(o => o.Id == organizationId && o.DeactivatedAt == null)
            .Select(o => o.WhatsAppGroupId)
            .FirstOrDefaultAsync();
        return groupId is null
            ? null
            : await _db.WhatsAppNotificationGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId);
    }
}
