using System.Net;
using System.Text.Json;
using AltomateHR.Api.Common;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Organizations.Entities;
using AltomateHR.Api.Modules.TeamChat;
using AltomateHR.Api.Modules.TeamChat.Dtos;
using AltomateHR.Api.Modules.TeamChat.Entities;
using AltomateHR.Api.Tests.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AltomateHR.Api.Tests.TeamChat;

// WhatsApp notification groups (through Wazzup): one group, set up once with
// its own key, serves one or more companies and gets only the notifications
// ticked for it. Nothing reaches Wazzup: the client is pointed at a recording
// handler.
public class WhatsAppGroupTests
{
    private const string ChannelId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string ChatId = "120363000000000000@g.us";
    private static readonly WhatsAppGroup Group = new(ChannelId, ChatId, "key-123");

    private static readonly ISecretBox Secrets = new SecretBox(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Secrets:PortalCredentialsKey"] = "a-test-key" })
            .Build(),
        new StubEnvironment());

    // ---- The client ----

    [Fact]
    public async Task AMessage_IsSentToTheGroup_AsAGroupChat_WithTheGroupsKey()
    {
        var handler = new RecordingHandler(HttpStatusCode.Created, """{"messageId":"m1"}""");

        await Wazzup(handler).SendToGroupAsync(Group, "hello");

        Assert.Equal("https://api.wazzup24.com/v3/message", handler.Url);
        Assert.Equal("Bearer key-123", handler.Authorization);
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal(ChannelId, body.GetProperty("channelId").GetString());
        Assert.Equal("whatsgroup", body.GetProperty("chatType").GetString());
        Assert.Equal(ChatId, body.GetProperty("chatId").GetString());
        Assert.Equal("hello", body.GetProperty("text").GetString());
    }

    [Fact]
    public async Task AGroupWithoutAKey_SendsNothing()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");

        await Wazzup(handler).SendToGroupAsync(Group with { ApiKey = "" }, "hello");

        Assert.Null(handler.Url);
    }

    [Fact]
    public async Task ARefusal_IsAnError()
    {
        var handler = new RecordingHandler(HttpStatusCode.BadRequest, """{"error":"CHAT_NOT_FOUND"}""");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Wazzup(handler).SendToGroupAsync(Group, "hello"));
        Assert.Contains("CHAT_NOT_FOUND", ex.Message);
    }

    // A queued message carries the decrypted key in memory; printing it
    // (a log line, an exception) must never show it.
    [Fact]
    public void TheKey_NeverShowsWhenAGroupOrMessageIsPrinted()
    {
        Assert.DoesNotContain("key-123", Group.ToString());
        Assert.DoesNotContain("key-123", new TeamChatMessage(TeamChatChannel.Action, "hi", Group).ToString());
    }

    // ---- What goes to the group ----

    [Fact]
    public async Task ADecision_GoesToTheCompanysGroup_WithItsOwnKey_EvenWithNoBitrixChat()
    {
        await using var db = Db();
        await GroupAsync(db, "org-globe");
        var queue = new TeamChatQueue();

        await Alerts(db, queue).ClaimDecidedAsync("org-globe", "usr-x", "Grab to client", "MYR", 42m, true);

        Assert.True(TryRead(queue, out var message));
        Assert.Equal(Group, message!.Group);
        Assert.StartsWith("🧾 Claim approved: usr-x\nCompany: Globe org-globe\nGrab to client · RM 42.00", message.Text);
        Assert.False(TryRead(queue, out _));
    }

    // Globe's three companies share one group, set up once.
    [Fact]
    public async Task EveryCompanyInAGroup_SendsToThatOneGroup()
    {
        await using var db = Db();
        await GroupAsync(db, "org-a", "org-b", "org-c");
        var queue = new TeamChatQueue();

        foreach (var org in new[] { "org-a", "org-b", "org-c" })
            await Alerts(db, queue).LeaveDecidedAsync(org, "usr-x", "Annual", 1, DateTime.Today, DateTime.Today, true, false);

        Assert.Equal(3, Pending(queue));
        for (var i = 0; i < 3; i++)
        {
            Assert.True(TryRead(queue, out var m));
            Assert.Equal(Group, m!.Group);
        }
    }

    // Only what's ticked for the group goes there.
    [Fact]
    public async Task ANotificationNotTicked_StaysOutOfTheGroup()
    {
        await using var db = Db();
        await GroupAsync(db, [WhatsAppNotifications.LeaveDecided], "org-globe");
        var queue = new TeamChatQueue();

        await Alerts(db, queue).ClaimDecidedAsync("org-globe", "usr-x", "Taxi", "MYR", 10m, true);
        Assert.Equal(0, Pending(queue));

        await Alerts(db, queue).LeaveDecidedAsync("org-globe", "usr-x", "Annual", 1, DateTime.Today, DateTime.Today, true, false);
        Assert.Equal(1, Pending(queue));
    }

    // The three that used to go only to our own Bitrix chat can be ticked for
    // a group now; the group sees "System (Support)" rather than our staff.
    [Fact]
    public async Task TheNewChoices_ReachTheGroupWhenTicked()
    {
        await using var db = Db();
        await GroupAsync(db,
            [WhatsAppNotifications.PayrollDeletedOrReverted, WhatsAppNotifications.PayslipEmailsFailed, WhatsAppNotifications.XeroReconnect],
            "org-globe");
        var queue = new TeamChatQueue();
        var alerts = Alerts(db, queue, user: new StubCurrentUser { Email = "zr@fusioneta.test", IsSupport = true });

        await alerts.PayrollRunDeletedAsync("org-globe", "November 2026");
        await alerts.PayrollRunRevertedAsync("org-globe", "October 2026", []);
        await alerts.PayslipEmailsFailedAsync("org-globe", "November 2026", 10, ["Bounced"]);
        await alerts.XeroReconnectRequiredAsync("org-globe", "Globe Sdn Bhd", "Token expired");

        var texts = new List<string>();
        while (TryRead(queue, out var m))
        {
            Assert.Equal(Group, m.Group);
            texts.Add(m.Text);
        }
        Assert.Equal(4, texts.Count);
        Assert.StartsWith("🗑️ Payroll run deleted", texts[0]);
        Assert.EndsWith("By: System (Support)", texts[0]);
        Assert.StartsWith("↩️ Approved payroll reverted", texts[1]);
        Assert.StartsWith("📧 Payslip emails failed", texts[2]);
        Assert.StartsWith("🔌 Xero needs reconnecting", texts[3]);
        Assert.DoesNotContain(texts, t => t.Contains("fusioneta"));
    }

    // Day-to-day activity goes to the company's group only — never the team's
    // Bitrix chat, even when one is set up.
    [Fact]
    public async Task Activity_GoesToTheGroupOnly_NeverBitrix()
    {
        await using var db = Db();
        db.Users.Add(new User { Id = "usr-x", Email = "ali@globe.test", Name = "Ali" });
        await GroupAsync(db, "org-globe");
        var queue = new TeamChatQueue();
        var bitrix = new TeamChatOptions
        {
            WebhookUrl = "https://x.bitrix24.com/rest/1/abc/", ActionDialogId = "chat1", AlertDialogId = "chat2",
        };
        var alerts = Alerts(db, queue, bitrix);
        var nineFiveMyt = new DateTime(2026, 12, 3, 1, 5, 0, DateTimeKind.Utc);

        await alerts.LeaveAppliedAsync("org-globe", "usr-x", "Annual", 2, new DateTime(2026, 12, 8), new DateTime(2026, 12, 9), false);
        await alerts.ClaimSubmittedAsync("org-globe", "usr-x", "Grab to client", "MYR", 42m, autoApproved: true);
        await alerts.ClockedAsync("org-globe", "usr-x", clockIn: true, nineFiveMyt, lateByMin: 5);
        await alerts.ClockedAsync("org-globe", "usr-x", clockIn: false, nineFiveMyt.AddHours(9), lateByMin: null);

        var messages = new List<TeamChatMessage>();
        while (TryRead(queue, out var m)) messages.Add(m);
        Assert.Equal(4, messages.Count);
        Assert.All(messages, m => Assert.Equal(Group, m.Group));
        Assert.Equal("📝 Leave applied: Ali (ali@globe.test)\nCompany: Globe org-globe\nAnnual · 2 days · 8–9 Dec 2026", messages[0].Text);
        Assert.Equal(
            "📥 Claim submitted: Ali (ali@globe.test)\nCompany: Globe org-globe\nGrab to client · RM 42.00\nApproved automatically (no approver above them)",
            messages[1].Text);
        Assert.Equal("🟢 Clocked in: Ali (ali@globe.test)\nCompany: Globe org-globe\n9:05 AM · 5 min late", messages[2].Text);
        Assert.Equal("🔴 Clocked out: Ali (ali@globe.test)\nCompany: Globe org-globe\n6:05 PM", messages[3].Text);
    }

    // The team's Bitrix alert chat keeps the IP; the company's group doesn't get it.
    [Fact]
    public async Task ASignIn_ReachesTheGroupWithoutTheIp()
    {
        await using var db = Db();
        db.Users.Add(new User { Id = "usr-x", Email = "ali@globe.test", Name = "Ali" });
        await GroupAsync(db, [WhatsAppNotifications.SignIn], "org-globe");
        var queue = new TeamChatQueue();
        var alerts = Alerts(db, queue,
            new TeamChatOptions { WebhookUrl = "https://x.bitrix24.com/rest/1/abc/", AlertDialogId = "chat2" },
            new StubCurrentUser { Email = null, IpAddress = "203.0.113.9" });

        await alerts.SignedInAsync("usr-x", "Employee", "org-globe", "password");

        Assert.True(TryRead(queue, out var bitrix));
        Assert.True(TryRead(queue, out var group));
        Assert.Null(bitrix!.Group);
        Assert.Contains("203.0.113.9", bitrix.Text);
        Assert.Equal(Group, group!.Group);
        Assert.Equal("🔑 Sign-in: Ali (ali@globe.test)\nCompany: Globe org-globe · Employee\nVia: password", group.Text);
    }

    // Off unless ticked: a group with the five defaults hears none of it.
    [Fact]
    public async Task Activity_IsOffUnlessTicked()
    {
        await using var db = Db();
        await GroupAsync(db, WhatsAppNotifications.Defaults, "org-globe");
        var queue = new TeamChatQueue();
        var alerts = Alerts(db, queue);

        await alerts.SignedInAsync("usr-x", "Employee", "org-globe", "password");
        await alerts.ClockedAsync("org-globe", "usr-x", clockIn: true, DateTime.UtcNow, null);
        await alerts.LeaveAppliedAsync("org-globe", "usr-x", "Annual", 1, DateTime.Today, DateTime.Today, false);
        await alerts.ClaimSubmittedAsync("org-globe", "usr-x", "Taxi", "MYR", 10m, false);

        Assert.Equal(0, Pending(queue));
    }

    [Fact]
    public async Task WithBitrixToo_EachGetsItsOwnCopy()
    {
        await using var db = Db();
        await GroupAsync(db, "org-globe");
        var queue = new TeamChatQueue();
        var bitrix = new TeamChatOptions { WebhookUrl = "https://x.bitrix24.com/rest/1/abc/", ActionDialogId = "chat1" };

        await Alerts(db, queue, bitrix).PayrollRunApprovedAsync("org-globe", "November 2026", 12, 1000m, false);

        Assert.Equal(2, Pending(queue));
        Assert.True(TryRead(queue, out var first));
        Assert.True(TryRead(queue, out var second));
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
        await GroupAsync(db, "org-globe");
        var queue = new TeamChatQueue();
        var alerts = Alerts(db, queue,
            new TeamChatOptions { WebhookUrl = "https://x.bitrix24.com/rest/1/abc/", ActionDialogId = "chat1" },
            new StubCurrentUser { Email = "zr@fusioneta.test", IsSupport = true });

        await alerts.PayrollRunApprovedAsync("org-globe", "November 2026", 12, 1000m, false);

        Assert.True(TryRead(queue, out var bitrix));
        Assert.True(TryRead(queue, out var group));
        Assert.EndsWith("By: zr@fusioneta.test", bitrix!.Text);
        Assert.EndsWith("By: System (Support)", group!.Text);
        Assert.DoesNotContain("fusioneta", group.Text);
    }

    [Fact]
    public async Task NoGroup_NoKey_OrDeactivated_SendsNothingThere()
    {
        await using var db = Db();
        db.Organizations.Add(new Organization { Id = "org-plain", Name = "Plain Co" });
        await GroupAsync(db, "org-globe", "org-gone");
        (await db.Organizations.FirstAsync(o => o.Id == "org-gone")).DeactivatedAt = DateTime.UtcNow;
        var keyless = new WhatsAppNotificationGroup
        {
            Id = "g-keyless", Name = "No key", ChannelId = ChannelId, GroupChatId = "g2@g.us",
            Notifications = WhatsAppNotifications.Serialize(WhatsAppNotifications.All),
        };
        db.WhatsAppNotificationGroups.Add(keyless);
        db.Organizations.Add(new Organization { Id = "org-keyless", Name = "Keyless", WhatsAppGroupId = keyless.Id });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();

        await Alerts(db, queue).ClaimDecidedAsync("org-plain", "usr-x", "Taxi", "MYR", 10m, true);
        await Alerts(db, queue).ClaimDecidedAsync("org-gone", "usr-x", "Taxi", "MYR", 10m, true);
        await Alerts(db, queue).ClaimDecidedAsync("org-keyless", "usr-x", "Taxi", "MYR", 10m, true);

        Assert.Equal(0, Pending(queue));
    }

    // A group saved before keys were stored with groups sends with the
    // server's Wazzup:ApiKey until support pastes one.
    [Fact]
    public async Task AGroupWithNoKeyOfItsOwn_UsesTheServersKey()
    {
        await using var db = Db();
        db.WhatsAppNotificationGroups.Add(new WhatsAppNotificationGroup
        {
            Id = "org-old", Name = "Old Co", ChannelId = ChannelId, GroupChatId = ChatId,
            Notifications = WhatsAppNotifications.Serialize(WhatsAppNotifications.Defaults),
        });
        db.Organizations.Add(new Organization { Id = "org-old", Name = "Old Co", WhatsAppGroupId = "org-old" });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();

        await Alerts(db, queue, serverKey: "server-key").ClaimDecidedAsync("org-old", "usr-x", "Taxi", "MYR", 10m, true);

        Assert.True(TryRead(queue, out var m));
        Assert.Equal("server-key", m!.Group!.ApiKey);
    }

    // New companies and deactivations are the team's business, not the group's.
    [Fact]
    public async Task CompanyEvents_StayOutOfTheGroup()
    {
        await using var db = Db();
        await GroupAsync(db, "org-globe");
        var queue = new TeamChatQueue();

        await Alerts(db, queue).CompanyCreatedAsync("org-globe", null, "AltomateHR");
        await Alerts(db, queue).CompanyStatusChangedAsync("org-globe", true, "Unpaid");

        Assert.Equal(0, Pending(queue));
    }

    // ---- The daily summary ----

    [Fact]
    public async Task TheDailySummary_SendsAGroupItsCompaniesInOneMessage()
    {
        await using var db = Db();
        await GroupAsync(db, "org-a", "org-b", "org-gone");
        var repo = new FakeActivity(
        [
            Quiet("org-b", "Bravo") with { SignIns = 3, PeopleSignedIn = 2 },
            Quiet("org-a", "Alpha"),
            Quiet("org-other", "Other Co") with { SignIns = 9, PeopleSignedIn = 9 },
        ]);
        var queue = new TeamChatQueue();

        var queued = await Summary(db, repo, queue).PostAsync(new DateOnly(2026, 11, 12), new DateTime(2026, 11, 12, 10, 5, 0, DateTimeKind.Utc));

        // org-gone isn't among the active companies (deactivated), so it's left out.
        Assert.Equal(1, queued);
        Assert.True(TryRead(queue, out var message));
        Assert.Equal(Group, message!.Group);
        Assert.Equal(TeamChatChannel.Daily, message.Channel);
        Assert.Equal(
            "📊 Daily summary · Thu 12 Nov 2026 (6pm Wed – 6pm Thu)\n\n"
            + "🏢 Alpha\n• Quiet: no sign-ins, payroll, leave, claims or clock-ins\n\n"
            + "🏢 Bravo\n• Sign-ins: 3 (2 people)",
            message.Text);
        Assert.True(repo.Claimed);
    }

    [Fact]
    public async Task TheDailySummary_SkipsAGroupThatDidntTickIt()
    {
        await using var db = Db();
        await GroupAsync(db, [WhatsAppNotifications.ClaimDecided], "org-a");
        var repo = new FakeActivity([Quiet("org-a", "Alpha")]);

        Assert.Equal(0, await Summary(db, repo, new TeamChatQueue()).PostAsync(new DateOnly(2026, 11, 12), DateTime.UtcNow));
        Assert.False(repo.Read);
        Assert.False(repo.Claimed);
    }

    [Fact]
    public void AQuietDay_SaysSo()
    {
        Assert.Equal(
            "📊 Daily summary · Thu 12 Nov 2026 (6pm Wed – 6pm Thu)\n\n🏢 Globe Engineering\n• Quiet: no sign-ins, payroll, leave, claims or clock-ins",
            TeamChatDailySummaryService.CompanySummaryMessage(new DateOnly(2026, 11, 12), Quiet("org-globe", "Globe Engineering")));
    }

    // ---- Setting groups up (Support page) ----

    [Fact]
    public async Task Creating_StoresTheKeyEncrypted_AndNeverReturnsIt()
    {
        await using var db = Db();
        db.Organizations.AddRange(Org("org-a"), Org("org-b"));
        await db.SaveChangesAsync();
        var audit = new FakeAuditService();

        var dto = await Service(db, audit).CreateAsync(Save("Globe group", "wz-secret-key-9876", "org-a", "org-b"));

        var row = await db.WhatsAppNotificationGroups.SingleAsync();
        Assert.NotEqual("wz-secret-key-9876", row.ApiKeyEncrypted);
        Assert.Equal("wz-secret-key-9876", Secrets.Decrypt(row.ApiKeyEncrypted));
        Assert.True(dto.HasApiKey);
        Assert.Equal("9876", dto.ApiKeyHint);
        Assert.True(dto.CanSend);
        Assert.DoesNotContain("wz-secret-key-9876", JsonSerializer.Serialize(dto));
        Assert.Equal(["org-a", "org-b"], dto.Companies.Select(c => c.Id).Order());
        Assert.Equal(dto.Id, (await db.Organizations.FindAsync("org-a"))!.WhatsAppGroupId);

        // Each company's own log says it was added; the internal log has the
        // group — and neither has the key.
        Assert.Equal(2, audit.Written.Count(e => e.Action == AuditActions.SupportWhatsAppGroupSet));
        var groupEntry = Assert.Single(audit.WrittenInternally);
        Assert.DoesNotContain("wz-secret-key-9876", JsonSerializer.Serialize(groupEntry.Metadata));
        Assert.DoesNotContain(audit.Written, e => JsonSerializer.Serialize(e).Contains("wz-secret-key-9876"));
    }

    [Fact]
    public async Task Creating_WithoutAKey_IsRefused()
    {
        await using var db = Db();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Service(db).CreateAsync(Save("G", apiKey: null)));
        Assert.Contains("API key", ex.Message);
    }

    [Theory]
    [InlineData("not-a-uuid", ChatId, "channel id")]
    [InlineData(ChannelId, "has spaces in it", "group chat id")]
    public async Task BadIds_AreRefused(string channelId, string chatId, string expected)
    {
        await using var db = Db();
        var dto = Save("G", "wz-secret-key-9876");
        dto.ChannelId = channelId;
        dto.GroupChatId = chatId;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Service(db).CreateAsync(dto));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task NoNotifications_OrAnUnknownOne_OrAnUnknownCompany_IsRefused()
    {
        await using var db = Db();
        var none = Save("G", "wz-secret-key-9876");
        none.Notifications = [];
        var unknown = Save("G", "wz-secret-key-9876");
        unknown.Notifications = ["payroll-approved", "everything"];
        var ghost = Save("G", "wz-secret-key-9876", "org-nope");

        await Assert.ThrowsAsync<ArgumentException>(() => Service(db).CreateAsync(none));
        await Assert.ThrowsAsync<ArgumentException>(() => Service(db).CreateAsync(unknown));
        await Assert.ThrowsAsync<ArgumentException>(() => Service(db).CreateAsync(ghost));
        Assert.Empty(db.WhatsAppNotificationGroups);
    }

    [Fact]
    public async Task Editing_WithABlankKey_KeepsTheStoredOne_AndMovesCompanies()
    {
        await using var db = Db();
        db.Organizations.AddRange(Org("org-a"), Org("org-b"), Org("org-c"));
        await db.SaveChangesAsync();
        var audit = new FakeAuditService();
        var service = Service(db, audit);
        var first = await service.CreateAsync(Save("First", "wz-first-key-1111", "org-a", "org-b"));
        var second = await service.CreateAsync(Save("Second", "wz-second-key-2222", "org-c"));
        audit.Written.Clear();

        // org-a leaves First, org-c moves in from Second.
        var updated = await service.UpdateAsync(first.Id, Save("First renamed", "", "org-b", "org-c"));

        Assert.Equal("First renamed", updated!.Name);
        Assert.Equal("1111", updated.ApiKeyHint);
        Assert.Equal("wz-first-key-1111", Secrets.Decrypt((await db.WhatsAppNotificationGroups.FindAsync(first.Id))!.ApiKeyEncrypted));
        Assert.Equal(["org-b", "org-c"], updated.Companies.Select(c => c.Id).Order());
        Assert.Null((await db.Organizations.FindAsync("org-a"))!.WhatsAppGroupId);
        Assert.Empty((await service.ListAsync()).Single(g => g.Id == second.Id).Companies);
        Assert.Contains(audit.Written, e => e.TargetId == "org-a" && e.Action == AuditActions.SupportWhatsAppGroupClear);
        Assert.Contains(audit.Written, e => e.TargetId == "org-c" && e.Summary.Contains("moved"));
    }

    [Fact]
    public async Task Deleting_UnlinksItsCompanies()
    {
        await using var db = Db();
        db.Organizations.Add(Org("org-a"));
        await db.SaveChangesAsync();
        var service = Service(db);
        var group = await service.CreateAsync(Save("G", "wz-secret-key-9876", "org-a"));

        Assert.True(await service.DeleteAsync(group.Id));

        Assert.Empty(db.WhatsAppNotificationGroups);
        Assert.Null((await db.Organizations.FindAsync("org-a"))!.WhatsAppGroupId);
        Assert.False(await service.DeleteAsync(group.Id));
    }

    [Fact]
    public async Task TheTest_GoesToTheGroupWithItsKey_AndSaysWhatItWillGet()
    {
        await using var db = Db();
        db.Organizations.AddRange(Org("org-a"), Org("org-b"));
        await db.SaveChangesAsync();
        var handler = new RecordingHandler(HttpStatusCode.Created, "{}");
        var service = Service(db, handler: handler);
        var save = Save("Globe group", "wz-secret-key-9876", "org-a", "org-b");
        save.Notifications = [WhatsAppNotifications.DailySummary, WhatsAppNotifications.PayrollApproved];
        var group = await service.CreateAsync(save);

        Assert.True(await service.TestAsync(group.Id));

        Assert.Equal("Bearer wz-secret-key-9876", handler.Authorization);
        var text = JsonDocument.Parse(handler.Body!).RootElement.GetProperty("text").GetString();
        Assert.Contains("Companies: Globe org-a, Globe org-b", text);
        Assert.Contains("This group will get: payroll approved, the 6pm daily summary.", text);
    }

    // ---- Bug-check fixes ----

    // The master switch: a dev machine with a group saved under a real key
    // sends nothing at all.
    [Fact]
    public async Task WithSendingSwitchedOff_NothingIsQueuedOrSent()
    {
        await using var db = Db();
        await GroupAsync(db, "org-globe");
        var queue = new TeamChatQueue();
        var off = new WhatsAppGroupDirectory(new WhatsAppGroupRepository(db), Secrets,
            Options.Create(new WazzupOptions { Enabled = false, ApiKey = "server-key" }));
        var alerts = new TeamChatAlerts(queue, new UserRepository(db), new OrganizationRepository(db),
            new StubCurrentUser { Email = null }, Options.Create(new TeamChatOptions()),
            NullLogger<TeamChatAlerts>.Instance, off);

        await alerts.ClaimDecidedAsync("org-globe", "usr-x", "Taxi", "MYR", 10m, true);
        Assert.Equal(0, Pending(queue));

        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        await new WazzupClient(new HttpClient(handler), Options.Create(new WazzupOptions { Enabled = false }))
            .SendToGroupAsync(Group, "hello");
        Assert.Null(handler.Url);
    }

    // A stored key that no longer decrypts sends nothing — not the server's
    // key, which belongs to another Wazzup account — and says so.
    [Fact]
    public async Task AnUnreadableStoredKey_NeverFallsBackToTheServersKey()
    {
        await using var db = Db();
        db.WhatsAppNotificationGroups.Add(new WhatsAppNotificationGroup
        {
            Id = "g1", Name = "G", ChannelId = ChannelId, GroupChatId = ChatId,
            ApiKeyEncrypted = "not-something-this-server-wrote", ApiKeyHint = "abcd",
            Notifications = WhatsAppNotifications.Serialize(WhatsAppNotifications.All),
        });
        db.Organizations.Add(new Organization { Id = "org-a", Name = "A", WhatsAppGroupId = "g1" });
        await db.SaveChangesAsync();
        var queue = new TeamChatQueue();

        await Alerts(db, queue, serverKey: "server-key").ClaimDecidedAsync("org-a", "usr-x", "Taxi", "MYR", 10m, true);

        Assert.Equal(0, Pending(queue));
        var dto = (await Service(db).ListAsync()).Single();
        Assert.True(dto.ApiKeyUnreadable);
        Assert.False(dto.CanSend);
    }

    // Changing only what a group gets (companies null) leaves its companies
    // alone — a stale list can't move a company back.
    [Fact]
    public async Task SavingWithoutCompanies_LeavesThemAsTheyAre()
    {
        await using var db = Db();
        db.Organizations.AddRange(Org("org-a"), Org("org-b"));
        await db.SaveChangesAsync();
        var service = Service(db);
        var group = await service.CreateAsync(Save("G", "wz-secret-key-9876", "org-a", "org-b"));

        var only = Save("G", "");
        only.OrganizationIds = null;
        only.Notifications = [WhatsAppNotifications.ClockInOut];
        var saved = await service.UpdateAsync(group.Id, only);

        Assert.Equal(["org-a", "org-b"], saved!.Companies.Select(c => c.Id).Order());
        Assert.Equal([WhatsAppNotifications.ClockInOut], saved.Notifications);
    }

    // WhatsApp has its own queue: a burst of clock-ins can't crowd out the
    // team's Bitrix alerts.
    [Fact]
    public void AFullWhatsAppQueue_LeavesBitrixUntouched()
    {
        var queue = new TeamChatQueue();
        for (var i = 0; i < TeamChatQueue.WhatsAppCapacity; i++)
            Assert.True(queue.TryEnqueue(new TeamChatMessage(TeamChatChannel.Action, "clock-in", Group)));

        Assert.False(queue.TryEnqueue(new TeamChatMessage(TeamChatChannel.Action, "one too many", Group)));
        Assert.True(queue.TryEnqueue(new TeamChatMessage(TeamChatChannel.Alert, "🔒 Account locked")));
        Assert.Equal(1, queue.Reader.Count);
    }

    // ---- Helpers ----

    private static WazzupClient Wazzup(RecordingHandler handler) =>
        new(new HttpClient(handler), Options.Create(new WazzupOptions()));

    private static WhatsAppGroupDirectory Directory(AppDbContext db, string serverKey = "") =>
        new(new WhatsAppGroupRepository(db), Secrets, Options.Create(new WazzupOptions { ApiKey = serverKey }));

    private static TeamChatAlerts Alerts(
        AppDbContext db, TeamChatQueue queue, TeamChatOptions? bitrix = null, StubCurrentUser? user = null,
        string serverKey = "") =>
        new(queue, new UserRepository(db), new OrganizationRepository(db), user ?? new StubCurrentUser { Email = null },
            Options.Create(bitrix ?? new TeamChatOptions()), NullLogger<TeamChatAlerts>.Instance,
            Directory(db, serverKey));

    private static TeamChatDailySummaryService Summary(AppDbContext db, FakeActivity repo, TeamChatQueue queue) =>
        new(repo, queue, Options.Create(new TeamChatOptions()), NullLogger<TeamChatDailySummaryService>.Instance, Directory(db));

    private static WhatsAppGroupService Service(AppDbContext db, FakeAuditService? audit = null, RecordingHandler? handler = null) =>
        new(new WhatsAppGroupRepository(db), Directory(db),
            Wazzup(handler ?? new RecordingHandler(HttpStatusCode.OK, "{}")), Secrets, audit ?? new FakeAuditService(),
            new StubCurrentUser { UserId = "usr-support", Email = "zr@fusioneta.test", IsSupport = true },
            Options.Create(new WazzupOptions()));

    private static SaveWhatsAppGroupDto Save(string name, string? apiKey, params string[] organizationIds) => new()
    {
        Name = name,
        ApiKey = apiKey,
        ChannelId = ChannelId,
        GroupChatId = ChatId,
        Notifications = [.. WhatsAppNotifications.Defaults],
        OrganizationIds = [.. organizationIds],
    };

    private static Organization Org(string id) => new() { Id = id, Name = $"Globe {id}" };

    // A group with key-123 and every notification (or those given), serving these companies.
    private static Task GroupAsync(AppDbContext db, params string[] organizationIds) =>
        GroupAsync(db, WhatsAppNotifications.All, organizationIds);

    private static async Task GroupAsync(AppDbContext db, IEnumerable<string> notifications, params string[] organizationIds)
    {
        var group = new WhatsAppNotificationGroup
        {
            Name = "Group", ChannelId = ChannelId, GroupChatId = ChatId,
            ApiKeyEncrypted = Secrets.Encrypt("key-123"), ApiKeyHint = "-123",
            Notifications = WhatsAppNotifications.Serialize(notifications),
        };
        db.WhatsAppNotificationGroups.Add(group);
        foreach (var id in organizationIds)
            db.Organizations.Add(new Organization { Id = id, Name = $"Globe {id}", WhatsAppGroupId = group.Id });
        await db.SaveChangesAsync();
    }

    // Both queues, the team's Bitrix one first.
    private static int Pending(TeamChatQueue queue) => queue.Reader.Count + queue.WhatsAppReader.Count;

    private static bool TryRead(TeamChatQueue queue, out TeamChatMessage message) =>
        queue.Reader.TryRead(out message!) || queue.WhatsAppReader.TryRead(out message!);

    private static CompanyActivity Quiet(string id, string name) => new(id, name, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static AppDbContext Db() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"whatsapp-group-{Guid.NewGuid()}")
                .Options,
            new StubCurrentUser { OrganizationId = null });

    private sealed class FakeActivity(IReadOnlyList<CompanyActivity> companies) : ITeamChatActivityRepository
    {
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
    }

    private sealed class StubEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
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
