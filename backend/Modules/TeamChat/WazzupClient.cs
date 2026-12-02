using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Modules.TeamChat;

// Typed HttpClient for Wazzup's POST /v3/message. Send-only: it never reads
// chats and never touches the account's webhook setting (one per Wazzup
// account, so changing it would break whatever else uses the number).
public class WazzupClient : IWazzupClient
{
    // Wazzup's chat type for a WhatsApp group.
    public const string GroupChatType = "whatsgroup";

    private readonly HttpClient _http;
    private readonly WazzupOptions _options;

    public WazzupClient(HttpClient http, IOptions<WazzupOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    public bool IsConfigured => _options.IsConfigured;

    public async Task SendToGroupAsync(WhatsAppGroup group, string text, CancellationToken cancellationToken = default)
    {
        if (!_options.IsConfigured) return;

        var url = _options.BaseUrl.Trim().TrimEnd('/') + "/message";
        var json = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["channelId"] = group.ChannelId,
            ["chatType"] = GroupChatType,
            ["chatId"] = group.ChatId,
            ["text"] = text,
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());
        using var response = await _http.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"Wazzup refused the message (HTTP {(int)response.StatusCode}): {body[..Math.Min(body.Length, 200)]}");
        }
    }
}
