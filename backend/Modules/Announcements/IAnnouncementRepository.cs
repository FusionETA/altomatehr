using AltomateHR.Api.Modules.Announcements.Entities;

namespace AltomateHR.Api.Modules.Announcements;

public interface IAnnouncementRepository
{
    Task AddAsync(Announcement announcement);
    Task UpdateAsync(Announcement announcement);

    // The current company's newest first.
    Task<List<Announcement>> ListRecentAsync(int take);

    // The current company's row of one send.
    Task<Announcement?> GetByGroupAsync(string groupId);
}
