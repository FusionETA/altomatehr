using System.Threading.Channels;

namespace AltomateHR.Api.Modules.TeamChat.Cron;

// Posts what TeamChatAlerts queued, one message at a time, off the request
// path. A message that fails is logged and dropped: these are heads-ups for
// the team, not records anyone is owed, and retrying would back the queue up
// behind a Bitrix outage.
public class TeamChatSenderBackgroundService : BackgroundService
{
    // Bitrix webhooks allow about two calls a second; a burst of sign-ins at
    // 9am is spread out rather than refused.
    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(600);

    // Wazzup, separately paced: its own queue, so the two never wait on each other.
    private static readonly TimeSpan WhatsAppGap = TimeSpan.FromMilliseconds(250);

    private readonly ITeamChatQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TeamChatSenderBackgroundService> _logger;

    public TeamChatSenderBackgroundService(
        ITeamChatQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<TeamChatSenderBackgroundService> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            DrainAsync(_queue.Reader, Gap, stoppingToken),
            DrainAsync(_queue.WhatsAppReader, WhatsAppGap, stoppingToken));

    private async Task DrainAsync(ChannelReader<TeamChatMessage> reader, TimeSpan gap, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    if (message.Group is { } group)
                        await scope.ServiceProvider.GetRequiredService<IWazzupClient>()
                            .SendToGroupAsync(group, message.Text, timeout.Token);
                    else
                        await scope.ServiceProvider.GetRequiredService<IBitrixClient>()
                            .PostAsync(message.Channel, message.Text, timeout.Token);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(e, message.Group is null
                        ? "Couldn't post an alert to the team chat."
                        : "Couldn't send an alert to a company's WhatsApp group.");
                }
                await Task.Delay(gap, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down; whatever is still queued is dropped.
        }
    }
}
