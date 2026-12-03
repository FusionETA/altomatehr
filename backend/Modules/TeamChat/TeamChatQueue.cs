using System.Threading.Channels;

namespace AltomateHR.Api.Modules.TeamChat;

// Group set: it goes to that company's WhatsApp group (through Wazzup)
// instead of the channel's Bitrix chat; Channel then only says what it is.
public sealed record TeamChatMessage(TeamChatChannel Channel, string Text, WhatsAppGroup? Group = null);

// Messages waiting to be posted, in two queues so neither can hold up the
// other: the team's Bitrix chats, and companies' WhatsApp groups (a 9am burst
// of clock-ins in a big company must not delay — or crowd out — an
// account-locked alert). A request only drops its line in here and moves on;
// TeamChatSenderBackgroundService posts them. Bounded, so an outage costs
// messages rather than memory.
public interface ITeamChatQueue
{
    // False when that queue is full and the message was dropped.
    bool TryEnqueue(TeamChatMessage message);

    // The team's Bitrix chats (messages with no Group).
    ChannelReader<TeamChatMessage> Reader { get; }

    // Companies' WhatsApp groups (messages with a Group).
    ChannelReader<TeamChatMessage> WhatsAppReader { get; }
}

public sealed class TeamChatQueue : ITeamChatQueue
{
    public const int Capacity = 1_000;
    public const int WhatsAppCapacity = 5_000;

    private readonly Channel<TeamChatMessage> _bitrix = Bounded(Capacity);
    private readonly Channel<TeamChatMessage> _whatsApp = Bounded(WhatsAppCapacity);

    private static Channel<TeamChatMessage> Bounded(int capacity) =>
        Channel.CreateBounded<TeamChatMessage>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });

    // DropWrite makes TryWrite report success even when it discards the
    // message, so fullness is checked first to be able to say so.
    public bool TryEnqueue(TeamChatMessage message)
    {
        var (channel, capacity) = message.Group is null ? (_bitrix, Capacity) : (_whatsApp, WhatsAppCapacity);
        return channel.Reader.Count < capacity && channel.Writer.TryWrite(message);
    }

    public ChannelReader<TeamChatMessage> Reader => _bitrix.Reader;

    public ChannelReader<TeamChatMessage> WhatsAppReader => _whatsApp.Reader;
}
