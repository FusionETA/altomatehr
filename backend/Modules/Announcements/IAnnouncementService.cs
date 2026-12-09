using AltomateHR.Api.Modules.Announcements.Dtos;

namespace AltomateHR.Api.Modules.Announcements;

// Announcements in the CURRENT company, for its admins (Admin or Owner, not
// Fusioneta support). Only FAH calls this today — there's no screen — and it
// runs each company's part in that company (ICompanyScopes), so the admin's
// own role and employee limit there apply.
//
// Who counts: current staff (MembershipRoles.IsEmployed), not former — a
// profile archived (left, or transferred out) or with a leave date before
// today. A policy-limited admin reaches only the people they cover.
public interface IAnnouncementService
{
    // Who it would reach here. Read-only.
    Task<AnnouncementAudience> FindAudienceAsync(AnnouncementAudienceQuery query);

    // Sends to exactly the people given — never anyone else — after checking
    // each is still current staff the admin may reach. Records the
    // announcement, a bell entry each (web push rides on that), the email copy
    // where asked, and an audit entry.
    Task<AnnouncementSendResult> SendAsync(AnnouncementSendRequest request);

    // This company's announcements, newest first; `search` matches words in
    // the title or message.
    Task<IReadOnlyList<AnnouncementSummary>> ListAsync(string? search, int take = 20);

    // Who has and hasn't read one send here (by its group id).
    Task<AnnouncementReadStatus?> ReadStatusAsync(string groupId);
}
