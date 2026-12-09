using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Announcements.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.Announcements;

// Tenant-filtered: every read is the current company's only.
public class AnnouncementRepository : IAnnouncementRepository
{
    private readonly AppDbContext _db;

    public AnnouncementRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(Announcement announcement)
    {
        _db.Announcements.Add(announcement);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateAsync(Announcement announcement)
    {
        _db.Announcements.Update(announcement);
        await _db.SaveChangesAsync();
    }

    public Task<List<Announcement>> ListRecentAsync(int take) =>
        _db.Announcements.OrderByDescending(a => a.CreatedAt).Take(take).ToListAsync();

    public Task<Announcement?> GetByGroupAsync(string groupId) =>
        _db.Announcements.FirstOrDefaultAsync(a => a.GroupId == groupId);
}
