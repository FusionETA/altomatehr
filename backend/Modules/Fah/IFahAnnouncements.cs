using System.Text.Json;
using AltomateHR.Api.Modules.Auth;

namespace AltomateHR.Api.Modules.Fah;

// Announcements FAH writes and sends for an admin, in AltomateHR itself (the
// MCP server has no such tools): to whole companies, to the staff on some
// policies, and/or to named people, in any of the companies they administer.
// Each company's part runs in that company (ICompanyScopes) through
// IAnnouncementService, as the admin there.
//
// Sending is like an import: the tool call is answered with what the card
// shows, and nothing is sent until the admin presses Confirm. The audience
// preview and the read status are lookups.
public interface IFahAnnouncements
{
    public const string PreviewTool = "preview_announcement_audience";
    public const string SendTool = "send_announcement";
    public const string ReadStatusTool = "announcement_read_status";

    static bool Handles(string tool) => tool is PreviewTool or SendTool or ReadStatusTool;

    // For an admin of at least one company; none for Fusioneta support.
    IReadOnlyList<FahTool> Tools(IReadOnlyList<UserOrgDto> companies);

    // The lookups: who it would reach, and who has read a past one.
    Task<(string Text, bool IsError)> LookAsync(string tool, JsonElement input, IReadOnlyList<UserOrgDto> companies);

    // The card for send_announcement, or why it can't be made.
    Task<(FahAnnouncementPlan? Plan, string? Error)> PrepareAsync(JsonElement input, IReadOnlyList<UserOrgDto> companies);

    // Confirm: send, company by company. Text says what happened in each;
    // Sent is whether anyone got it.
    Task<(string Text, bool Sent)> RunAsync(FahAnnouncementPlan plan);
}
