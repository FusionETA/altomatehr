using System.Net;
using System.Text.Json;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Organizations.Entities;
using AltomateHR.Api.Modules.TeamChat;
using AltomateHR.Api.Tests.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Tests.TeamChat;

// A company's WhatsApp group (through Wazzup) hears its action-chat news and
// its own part of the daily summary. Nothing reaches Wazzup: the client is
// pointed at a recording handler.
public class WhatsAppGroupTests
{
    private const string ChannelId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private static readonly WhatsAppGroup Group = new(ChannelId, "120363000000000000@g.us");

    // ---- The client ----

    [Fact]
    public async Task AMessage_IsSentToTheGroup_AsAGroupChat()
    {
        var handler = new RecordingHandler(HttpStatusCode.Created, """{"messageId":"m1"}""");

        await Wazzup(handler).SendToGroupAsync(Group, "hello");

        Assert.Equal("https://api.wazzup24.com/v3/message", handler.Url);
        Assert.Equal("Bearer key-123", handler.Authorization);
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal(ChannelId, body.GetProperty("channelId").GetString());
        Assert.Equal("whatsgroup", body.GetProperty("chatType").GetString());
        Assert.Equal("120363000000000000@g.us", body.GetProperty("chatId").GetString());
        Assert.Equal("hello", body.GetProperty("text").GetString());
    }

    [Fact]
    public async Task WithoutAKey_NothingIsSent()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");

        await Wazzup(handler, key: "").SendToGroupAsync(Group, "hello");

        Assert.Null(handler.Url);
    }

    [Fact]
    public async Task ARefusal_IsAnError()
    {
        var handler = new RecordingHandler(HttpStatusCode.BadRequest, """{"error":"CHAT_NOT_FOUND"}""");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Wazzup(handler).SendToGroupAsync(Group, "hello"));
        Assert.Contains("CHAT_NOT_FOUND", ex.Message);
    }

    // ---- What goes to the group ----

    [Fact]
    public async Task ADecision_GoesToTheCompanysGroup_EvenWithNoBitrixChat()
    {
        await using var db = Db();
        db.Organizations.Add(new Organization
        {
            Id = "org-globe", Name = "Globe Engineering",
            WhatsAppChannelId = Group.ChannelId, WhatsAppGroupChatId = Group.ChatId,
        });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();

        await Alerts(db, queue).ClaimDecidedAsync("org-globe", "usr-x", "Grab to client", "MYR", 42m, true);

        Assert.True(queue.Reader.TryRead(out var message));
        Assert.Equal(Group, message!.Group);
        Assert.StartsWith("🧾 Claim approved: usr-x\nCompany: Globe Engineering\nGrab to client · RM 42.00", message.Text);
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task WithBitrixToo_EachGetsItsOwnCopy()
    {
        await using var db = Db();
        db.Organizations.Add(new Organization
        {
            Id = "org-globe", Name = "Globe Engineering",
            WhatsAppChannelId = Group.ChannelId, WhatsAppGroupChatId = Group.ChatId,
        });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();
        var bitrix = new TeamChatOptions { WebhookUrl = "https://x.bitrix24.com/rest/1/abc/", ActionDialogId = "chat1" };

        await Alerts(db, queue, bitrix).PayrollRunApprovedAsync("org-globe", "November 2026", 12, 1000m, false);

        Assert.Equal(2, queue.Reader.Count);
        Assert.True(queue.Reader.TryRead(out var first));
        Assert.True(queue.Reader.TryRead(out var second));
        Assert.Null(first!.Group);
        Assert.Equal(Group, second!.Group);
        Assert.Equal(first.Text, second.Text);
    }

    // Fusioneta staff acting in support mode are "System (Support)" to the
    // company, as in its own log; the team's Bitrix chat still names them.
    [Fact]
    public async Task InSupportMode_TheGroupSeesSystemSupport_NotTheStaffEmail()
    {
        await using var db = Db();
        db.Organizations.Add(new Organization
        {
            Id = "org-globe", Name = "Globe Engineering",
            WhatsAppChannelId = Group.ChannelId, WhatsAppGroupChatId = Group.ChatId,
        });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();
        var support = new StubCurrentUser { Email = "zr@fusioneta.test", IsSupport = true };
        var alerts = new TeamChatAlerts(
            queue, new UserRepository(db), new OrganizationRepository(db), support,
            Options.Create(new TeamChatOptions { WebhookUrl = "https://x.bitrix24.com/rest/1/abc/", ActionDialogId = "chat1" }),
            NullLogger<TeamChatAlerts>.Instance, Wazzup(new RecordingHandler(HttpStatusCode.OK, "{}")));

        await alerts.PayrollRunApprovedAsync("org-globe", "November 2026", 12, 1000m, false);

        Assert.True(queue.Reader.TryRead(out var bitrix));
        Assert.True(queue.Reader.TryRead(out var group));
        Assert.EndsWith("By: zr@fusioneta.test", bitrix!.Text);
        Assert.EndsWith("By: System (Support)", group!.Text);
        Assert.DoesNotContain("fusioneta", group.Text);
    }

    [Fact]
    public async Task ACompanyWithoutAGroup_OrNoWazzupKey_SendsNothingThere()
    {
        await using var db = Db();
        db.Organizations.AddRange(
            new Organization { Id = "org-plain", Name = "Plain Co" },
            new Organization
            {
                Id = "org-globe", Name = "Globe Engineering",
                WhatsAppChannelId = Group.ChannelId, WhatsAppGroupChatId = Group.ChatId,
            });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();

        await Alerts(db, queue).ClaimDecidedAsync("org-plain", "usr-x", "Taxi", "MYR", 10m, true);
        await Alerts(db, queue, wazzupKey: "").ClaimDecidedAsync("org-globe", "usr-x", "Taxi", "MYR", 10m, true);

        Assert.Equal(0, queue.Reader.Count);
    }

    // New companies and deactivations are the team's business, not the group's.
    [Fact]
    public async Task CompanyEvents_StayOutOfTheGroup()
    {
        await using var db = Db();
        db.Organizations.Add(new Organization
        {
            Id = "org-globe", Name = "Globe Engineering",
            WhatsAppChannelId = Group.ChannelId, WhatsAppGroupChatId = Group.ChatId,
        });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();

        await Alerts(db, queue).CompanyCreatedAsync("org-globe", null, "AltomateHR");
        await Alerts(db, queue).CompanyStatusChangedAsync("org-globe", true, "Unpaid");

        Assert.Equal(0, queue.Reader.Count);
    }

    // ---- The daily summary ----

    [Fact]
    public async Task TheDailySummary_SendsEachGroupItsOwnCompany_WithNoBitrixChat()
    {
        var globe = Quiet("org-globe", "Globe Engineering") with { SignIns = 3, PeopleSignedIn = 2 };
        var repo = new FakeActivity([globe, Quiet("org-other", "Other Co") with { SignIns = 9, PeopleSignedIn = 9 }])
        {
            Groups = [("org-globe", Group), ("org-gone", new WhatsAppGroup(ChannelId, "gone@g.us"))],
        };
        var queue = new TeamChatQueue();
        var service = new TeamChatDailySummaryService(
            repo, queue, Options.Create(new TeamChatOptions()),
            NullLogger<TeamChatDailySummaryService>.Instance, Wazzup(new RecordingHandler(HttpStatusCode.OK, "{}")));

        var queued = await service.PostAsync(new DateOnly(2026, 11, 12), new DateTime(2026, 11, 12, 10, 5, 0, DateTimeKind.Utc));

        // org-gone isn't among the active companies (deactivated), so it hears nothing.
        Assert.Equal(1, queued);
        Assert.True(queue.Reader.TryRead(out var message));
        Assert.Equal(Group, message!.Group);
        Assert.Equal(TeamChatChannel.Daily, message.Channel);
        Assert.Equal(
            "📊 Daily summary · Thu 12 Nov 2026 (6pm Wed – 6pm Thu)\n\n🏢 Globe Engineering\n• Sign-ins: 3 (2 people)",
            message.Text);
        Assert.True(repo.Claimed);
    }

    [Fact]
    public void AQuietDay_SaysSo()
    {
        Assert.Equal(
            "📊 Daily summary · Thu 12 Nov 2026 (6pm Wed – 6pm Thu)\n\n🏢 Globe Engineering\n• Quiet: no sign-ins, payroll, leave, claims or clock-ins",
            TeamChatDailySummaryService.CompanySummaryMessage(new DateOnly(2026, 11, 12), Quiet("org-globe", "Globe Engineering")));
    }

    [Fact]
    public async Task WithNeitherBitrixNorAKey_NothingIsReadOrClaimed()
    {
        var repo = new FakeActivity([]) { Groups = [("org-globe", Group)] };
        var service = new TeamChatDailySummaryService(
            repo, new TeamChatQueue(), Options.Create(new TeamChatOptions()),
            NullLogger<TeamChatDailySummaryService>.Instance,
            Wazzup(new RecordingHandler(HttpStatusCode.OK, "{}"), key: ""));

        Assert.Equal(0, await service.PostAsync(new DateOnly(2026, 11, 12), DateTime.UtcNow));
        Assert.False(repo.Read);
        Assert.False(repo.Claimed);
    }

    [Fact]
    public async Task TheRepository_ListsOnlyActiveCompaniesWithBothIds()
    {
        await using var db = Db();
        db.Organizations.AddRange(
            new Organization { Id = "a", Name = "A", WhatsAppChannelId = ChannelId, WhatsAppGroupChatId = "g1@g.us" },
            new Organization { Id = "b", Name = "B", WhatsAppChannelId = ChannelId },
            new Organization
            {
                Id = "c", Name = "C", WhatsAppChannelId = ChannelId, WhatsAppGroupChatId = "g3@g.us",
                DeactivatedAt = DateTime.UtcNow,
            },
            new Organization { Id = "d", Name = "D" });
        await db.SaveChangesAsync();

        var groups = await new TeamChatActivityRepository(db).GetWhatsAppGroupsAsync();

        var (orgId, group) = Assert.Single(groups);
        Assert.Equal("a", orgId);
        Assert.Equal(new WhatsAppGroup(ChannelId, "g1@g.us"), group);
    }

    // ---- Helpers ----

    private static WazzupClient Wazzup(RecordingHandler handler, string key = "key-123") =>
        new(new HttpClient(handler), Options.Create(new WazzupOptions { ApiKey = key }));

    private static TeamChatAlerts Alerts(
        AppDbContext db, TeamChatQueue queue, TeamChatOptions? bitrix = null, string wazzupKey = "key-123") =>
        new(queue, new UserRepository(db), new OrganizationRepository(db), new StubCurrentUser { Email = null },
            Options.Create(bitrix ?? new TeamChatOptions()), NullLogger<TeamChatAlerts>.Instance,
            Wazzup(new RecordingHandler(HttpStatusCode.OK, "{}"), wazzupKey));

    private static CompanyActivity Quiet(string id, string name) => new(id, name, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static AppDbContext Db() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"whatsapp-group-{Guid.NewGuid()}")
                .Options,
            new StubCurrentUser { OrganizationId = null });

    private sealed class FakeActivity(IReadOnlyList<CompanyActivity> companies) : ITeamChatActivityRepository
    {
        public IReadOnlyList<(string OrganizationId, WhatsAppGroup Group)> Groups { get; init; } = [];
        public bool Read { get; private set; }
        public bool Claimed { get; private set; }

        public Task<IReadOnlyList<CompanyActivity>> GetAsync(DateTime fromUtc, DateTime toUtc, DateTime monthStartUtc)
        {
            Read = true;
            return Task.FromResult(companies);
        }

        public Task<bool> TryClaimDayAsync(DateOnly day, DateTime windowEndUtc, DateTime utcNow)
        {
            Claimed = true;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<(string OrganizationId, WhatsAppGroup Group)>> GetWhatsAppGroupsAsync() =>
            Task.FromResult(Groups);
    }

    private sealed class RecordingHandler(HttpStatusCode status, string reply) : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Body { get; private set; }
        public string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri!.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(reply) };
        }
    }
}
