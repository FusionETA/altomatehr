using System.Security.Claims;
using System.Text.Json;
using AltomateHR.Api.Common;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Announcements;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Email;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Fah;
using AltomateHR.Api.Modules.Notifications.Entities;
using AltomateHR.Api.Modules.Organizations.Entities;
using AltomateHR.Api.Modules.Policies.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AltomateHR.Api.Tests.Fah;

// Announcements FAH sends, through the real app: who they reach, that only
// Confirm sends them, and who has read them.
//
// The boss owns Alpha, is an Admin in Beta and only an Employee in Gamma.
// Alpha: Aisyah (Sales), Ben (no policy → the default, Full-time), Eve
// (Sales, leaving next month), Nia (Sales, no email address) — current;
// Cara (Sales, archived) and Dan (Full-time, left yesterday) — former; Olu,
// an admin who doesn't work there. Beta: Aisyah again, and Faris (Sales).
// Fay is an Admin in Alpha limited to the people on Sales; Cal is an Admin
// in Alpha with Claims only (no Employees). A second, archived Ben left Alpha.
public class FahAnnouncementsTests : IClassFixture<FahAnnouncementsTests.App>
{
    private const string Boss = "usr-boss";
    private readonly App _app;

    public FahAnnouncementsTests(App app) => _app = app;

    [Fact]
    public async Task AWholeCompany_IsItsCurrentStaff_NotFormerEmployeesOrAdminOnlyAccounts()
    {
        var o = await _app.SeedAsync();

        var (plan, error) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(Send("""{"everyone":true}"""), o.Companies));

        Assert.Null(error);
        Assert.Equal(["Aisyah", "Ben", "Eve", "Nia"], Assert.Single(plan!.Companies).People.Select(p => p.Name));
    }

    [Fact]
    public async Task APolicy_IsTheStaffOnIt_WithTheDefaultForPeopleWithoutOne()
    {
        var o = await _app.SeedAsync();

        var (sales, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(Send("""{"policies":["sales"]}"""), o.Companies));
        var (fullTime, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(Send("""{"policies":["Full-time"]}"""), o.Companies));
        var (_, unknown) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(Send("""{"policies":["Drivers"]}"""), o.Companies));

        Assert.Equal(["Aisyah", "Eve", "Nia"], sales!.Companies[0].People.Select(p => p.Name));
        Assert.Equal(["Ben"], fullTime!.Companies[0].People.Select(p => p.Name));   // Dan has left
        Assert.Contains("No company has a policy named \"Drivers\"", unknown);
    }

    [Fact]
    public async Task NamedPeople_AreFoundByNameOrEmail_AndSomeoneWhoLeftIsLeftOut()
    {
        var o = await _app.SeedAsync();

        var (plan, error) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(
            Send("""{"people":["ben","cara@x.test"],"policies":["Sales"]}"""), o.Companies));
        var (_, nobody) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(Send("""{"people":["Zed"]}"""), o.Companies));

        Assert.Null(error);
        var alpha = Assert.Single(plan!.Companies);
        Assert.Equal(["Aisyah", "Ben", "Eve", "Nia"], alpha.People.Select(p => p.Name));
        Assert.Contains("Cara has left — not included.", alpha.Notes);
        Assert.Contains("No current employee matches \"Zed\"", nobody);
    }

    // Only companies they administer: Gamma, where they're staff, is refused
    // and never looked in.
    [Fact]
    public async Task ACompanyWhereTheyreNotAnAdmin_IsRefused()
    {
        var o = await _app.SeedAsync();

        var (plan, error) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(
            Send("""{"companies":["Alpha","Gamma"],"everyone":true}"""), o.Companies));

        Assert.Null(plan);
        Assert.Contains("\"Gamma\" isn't one of the companies the admin administers", error);
        Assert.DoesNotContain(o.Companies, c => c.Name == "Gamma");
    }

    [Fact]
    public async Task ALimitedAdmin_ReachesOnlyThePeopleTheyCover()
    {
        var o = await _app.SeedAsync();

        var (plan, _) = await _app.AsAsync(o.Alpha, "Admin", c => c.PrepareAsync(Send("""{"everyone":true}"""), o.FayCompanies), o.Fay);
        var (_, outside) = await _app.AsAsync(o.Alpha, "Admin", c => c.PrepareAsync(Send("""{"people":["Ben"]}"""), o.FayCompanies), o.Fay);

        Assert.Equal(["Aisyah", "Eve", "Nia"], Assert.Single(plan!.Companies).People.Select(p => p.Name));
        Assert.Contains("No current employee matches \"Ben\"", outside);
    }

    [Fact]
    public async Task WithoutAnAnswerOnEmail_ThereIsNoCard()
    {
        var o = await _app.SeedAsync();

        var (plan, error) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(
            Input("""{"everyone":true,"title":"Hi","message":"Hello"}"""), o.Companies));

        Assert.Null(plan);
        Assert.Contains("bell only, or bell and email", error);
    }

    // The card sends nothing; Confirm sends to exactly its people — a bell
    // entry in each company, one email per person — and "who has read it"
    // is those bell entries.
    [Fact]
    public async Task OnlyConfirmSends_AndReadStatusFollowsTheBell()
    {
        var o = await _app.SeedAsync();
        var input = Input("""
            {"companies":["Alpha","Beta"],"policies":["Sales"],"title":"Half day Friday",
             "message":"Hi {name}, the office closes at 1pm on Friday.","email":true}
            """);

        var (plan, error) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(input, o.Companies));

        Assert.Null(error);
        Assert.Equal((4, 3), (plan!.People, plan.Emails));   // Aisyah, Eve, Nia, Faris; Aisyah emailed once, Nia has no address
        Assert.True(plan.Companies.Single(c => c.Company == "Alpha").People.Single(p => p.Name == "Nia").NoEmail);
        Assert.Empty(await _app.AnnouncementBellAsync());
        Assert.Empty(_app.Emails);

        var (text, sent) = await _app.AsAsync(o.Alpha, "Owner", c => c.RunAsync(plan));

        Assert.True(sent, text);
        Assert.Contains("- Alpha: sent to 3 in the bell, 2 emailed.", text);
        Assert.Contains("- Beta: sent to 2 in the bell, 1 emailed.", text);
        var bell = await _app.AnnouncementBellAsync();
        Assert.Equal(5, bell.Count);
        Assert.All(bell, n => Assert.NotNull(n.AnnouncementId));
        Assert.Contains(bell, n => n.UserId == o.Aisyah && n.Body == "Hi Aisyah, the office closes at 1pm on Friday.");
        Assert.Equal(2, bell.Count(n => n.UserId == o.Aisyah));   // a bell entry in each company…
        Assert.Single(_app.Emails, e => e.To == "aisyah@x.test");  // …but one email
        Assert.DoesNotContain(_app.Emails, e => e.To == "");
        Assert.Equal(2, await _app.AuditCountAsync("announcement.send"));

        await _app.MarkReadAsync(o.Alpha, o.Aisyah);
        var (status, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.LookAsync(
            IFahAnnouncements.ReadStatusTool, Input("""{"announcement":"half day"}"""), o.Companies));

        Assert.Contains("Alpha: 1 read, 2 not yet.", status);
        Assert.Contains("Not read yet: Eve, Nia", status);
        Assert.Contains("Beta: 0 read, 2 not yet.", status);
    }

    // Confirm checks again: a company where they're no longer an admin gets
    // nothing, and nobody is added who wasn't on the card.
    [Fact]
    public async Task Confirm_ChecksTheirAccessAndThePeopleAgain()
    {
        var o = await _app.SeedAsync();
        var (plan, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(
            Send("""{"companies":["all"],"policies":["Sales"]}"""), o.Companies));
        await _app.SetRoleAsync(o.Beta, Boss, "Employee");
        await _app.ArchiveAsync(o.Alpha, o.Eve);

        var (text, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.RunAsync(plan!));

        Assert.Contains("- Beta: not sent — the admin is no longer an admin there.", text);
        Assert.Contains("Not sent to Eve — no longer current here.", text);
        var bell = await _app.AnnouncementBellAsync();
        Assert.Equal(new[] { o.Aisyah, o.Nia }.Order(), bell.Select(n => n.UserId).Order());
    }

    // Announcing means listing people, so an admin without Employees access
    // can't — not even a preview.
    [Fact]
    public async Task AnAdminWithoutEmployeesAccess_CantAnnounce()
    {
        var o = await _app.SeedAsync();

        var (plan, error) = await _app.AsAsync(o.Alpha, "Admin", c => c.PrepareAsync(Send("""{"everyone":true}"""), o.CalCompanies), o.Cal);
        var (preview, _) = await _app.AsAsync(o.Alpha, "Admin", c => c.LookAsync(
            IFahAnnouncements.PreviewTool, Input("""{"everyone":true}"""), o.CalCompanies), o.Cal);

        Assert.Null(plan);
        Assert.Contains("with access to Employees", error);
        Assert.DoesNotContain("Aisyah", preview);
    }

    // A name means a current person first: a former employee with the same
    // name neither blocks the send nor shows up as a choice.
    [Fact]
    public async Task ANameSharedWithSomeoneWhoLeft_FindsTheCurrentPerson()
    {
        var o = await _app.SeedAsync();

        var (plan, error) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(Send("""{"people":["Ben","Dan"]}"""), o.Companies));

        Assert.Null(error);
        var alpha = Assert.Single(plan!.Companies);
        Assert.Equal(o.Ben, Assert.Single(alpha.People).UserId);
        Assert.Contains("Dan has left — not included.", alpha.Notes);
    }

    // The email meant for someone's first company still goes out from the
    // next one if the first doesn't send it.
    [Fact]
    public async Task AnEmailMeantForACompanyThatDropsThem_GoesFromTheNextOne()
    {
        var o = await _app.SeedAsync();
        var input = Input("""{"companies":["Alpha","Beta"],"policies":["Sales"],"title":"T","message":"M","email":true}""");
        var (plan, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(input, o.Companies));
        await _app.ArchiveAsync(o.Alpha, o.Aisyah);   // transferred out before Confirm

        await _app.AsAsync(o.Alpha, "Owner", c => c.RunAsync(plan!));

        Assert.Single(_app.Emails, e => e.To == "aisyah@x.test");
    }

    // A limited admin doesn't see sends that reached none of their people.
    [Fact]
    public async Task ALimitedAdmin_DoesntSeeAnnouncementsToPeopleTheyDontCover()
    {
        var o = await _app.SeedAsync();
        var (plan, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.PrepareAsync(
            Input("""{"people":["Ben"],"title":"Probation","message":"About your probation","email":false}"""), o.Companies));
        await _app.AsAsync(o.Alpha, "Owner", c => c.RunAsync(plan!));

        var (fay, _) = await _app.AsAsync(o.Alpha, "Admin", c => c.LookAsync(
            IFahAnnouncements.ReadStatusTool, Input("{}"), o.FayCompanies), o.Fay);
        var (owner, _) = await _app.AsAsync(o.Alpha, "Owner", c => c.LookAsync(
            IFahAnnouncements.ReadStatusTool, Input("{}"), o.Companies));

        Assert.DoesNotContain("Probation", fay);
        Assert.Contains("Probation", owner);
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(4000, 180)]
    public void APush_IsShortenedToFitThePushServicesLimit(int length, int expected) =>
        Assert.Equal(expected, Modules.Notifications.WebPushService.Shorten(new string('字', length), 180).Length);

    private static JsonElement Send(string audience)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(audience)!.AsObject();
        node["title"] = "Notice";
        node["message"] = "Hello {name}";
        node["email"] = false;
        return JsonSerializer.SerializeToElement(node);
    }

    private static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public sealed record Seeded(
        string Alpha, string Beta, string Gamma, string Aisyah, string Ben, string Eve, string Nia, string Fay, string Cal,
        List<Modules.Auth.UserOrgDto> Companies, List<Modules.Auth.UserOrgDto> FayCompanies,
        List<Modules.Auth.UserOrgDto> CalCompanies);

    public sealed class App : WebApplicationFactory<Program>
    {
        private readonly string _databaseName = $"altomatehr-fah-announcements-{Guid.NewGuid()}";

        public List<(string To, string Subject, string Html)> Emails { get; } = [];

        public async Task<Seeded> SeedAsync()
        {
            Emails.Clear();
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var today = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(now, "Asia/Kuala_Lumpur").Date;

            // A fresh world per test: the previous one's rows go.
            db.Notifications.RemoveRange(await db.Notifications.IgnoreQueryFilters().ToListAsync());
            db.Announcements.RemoveRange(await db.Announcements.IgnoreQueryFilters().ToListAsync());
            db.AuditLogs.RemoveRange(await db.AuditLogs.IgnoreQueryFilters().ToListAsync());
            db.OrganizationMemberships.RemoveRange(await db.OrganizationMemberships.IgnoreQueryFilters().ToListAsync());
            db.EmployeeProfiles.RemoveRange(await db.EmployeeProfiles.IgnoreQueryFilters().ToListAsync());
            db.Users.RemoveRange(await db.Users.ToListAsync());
            await db.SaveChangesAsync();

            User Person(string name, string? email = null, string? id = null) =>
                new() { Id = id ?? Guid.NewGuid().ToString(), Name = name, Email = email ?? $"{name.ToLowerInvariant()}@x.test", PasswordHash = "x", CreatedAt = now };
            var boss = Person("Boss", "boss@x.test", Boss);
            var (aisyah, ben, cara, dan, eve, nia, olu, faris, gina, fay) = (
                Person("Aisyah"), Person("Ben"), Person("Cara"), Person("Dan"), Person("Eve"),
                Person("Nia", email: ""), Person("Olu"), Person("Faris"), Person("Gina"), Person("Fay"));
            var (oldBen, cal) = (Person("Ben", email: "ben.old@x.test"), Person("Cal"));
            db.Users.AddRange(boss, aisyah, ben, cara, dan, eve, nia, olu, faris, gina, fay, oldBen, cal);

            var (alpha, beta, gamma) = (new Organization { Name = "Alpha" }, new Organization { Name = "Beta" }, new Organization { Name = "Gamma" });
            db.Organizations.AddRange(alpha, beta, gamma);

            EmployeePolicy Policy(Organization org, string name, bool isDefault = false) =>
                new() { OrganizationId = org.Id, Name = name, IsDefault = isDefault, CreatedAt = now, UpdatedAt = now };
            var (fullTime, alphaSales, betaSales) = (Policy(alpha, "Full-time", isDefault: true), Policy(alpha, "Sales"), Policy(beta, "Sales"));
            db.EmployeePolicies.AddRange(fullTime, alphaSales, betaSales);

            void Seat(Organization org, User user, string role, EmployeePolicy? policy = null, bool archived = false, DateTime? left = null)
            {
                db.OrganizationMemberships.Add(new OrganizationMembership
                {
                    OrganizationId = org.Id, UserId = user.Id, Role = role, PolicyId = policy?.Id, CreatedAt = now, UpdatedAt = now,
                });
                db.EmployeeProfiles.Add(new EmployeeProfile
                {
                    OrganizationId = org.Id, UserId = user.Id, IsArchived = archived, LeaveDate = left, CreatedAt = now, UpdatedAt = now,
                });
            }
            Seat(alpha, boss, "Owner");
            Seat(alpha, aisyah, "Employee", alphaSales);
            Seat(alpha, ben, "Employee");
            Seat(alpha, cara, "Employee", alphaSales, archived: true);
            Seat(alpha, dan, "Employee", fullTime, left: today.AddDays(-1));
            Seat(alpha, eve, "Employee", alphaSales, left: today.AddMonths(1));
            Seat(alpha, nia, "Employee", alphaSales);
            Seat(alpha, olu, "Admin");
            Seat(alpha, oldBen, "Employee", archived: true);
            Seat(beta, boss, "Admin");
            Seat(beta, aisyah, "Employee", betaSales);
            Seat(beta, faris, "Employee", betaSales);
            Seat(gamma, boss, "Employee");
            Seat(gamma, gina, "Employee");
            db.OrganizationMemberships.Add(new OrganizationMembership
            {
                OrganizationId = alpha.Id, UserId = fay.Id, Role = "Admin", PolicyScope = alphaSales.Id,
                Modules = "employees", CreatedAt = now, UpdatedAt = now,
            });
            db.OrganizationMemberships.Add(new OrganizationMembership
            {
                OrganizationId = alpha.Id, UserId = cal.Id, Role = "Admin", Modules = "claims", CreatedAt = now, UpdatedAt = now,
            });

            await db.SaveChangesAsync();

            async Task<List<Modules.Auth.UserOrgDto>> CompaniesOf(string userId, string role) =>
                await AsAsync(alpha.Id, role, async (_, sp) =>
                    (await sp.GetRequiredService<Modules.Auth.IAuthService>().GetOrgsAsync(userId))
                        .Where(c => !c.IsFormer && OrgRoles.IsAdministrative(c.Role)).ToList(), userId);
            return new Seeded(alpha.Id, beta.Id, gamma.Id, aisyah.Id, ben.Id, eve.Id, nia.Id, fay.Id, cal.Id,
                await CompaniesOf(Boss, "Owner"), await CompaniesOf(fay.Id, "Admin"), await CompaniesOf(cal.Id, "Admin"));
        }

        public Task<T> AsAsync<T>(string organizationId, string role, Func<IFahAnnouncements, Task<T>> work, string userId = Boss) =>
            AsAsync(organizationId, role, (a, _) => work(a), userId);

        // A request from this person, signed into this company with this role there.
        public async Task<T> AsAsync<T>(
            string organizationId, string role, Func<IFahAnnouncements, IServiceProvider, Task<T>> work, string userId = Boss)
        {
            using var scope = Services.CreateScope();
            var http = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            http.HttpContext = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Role, role),
                    new Claim("org", organizationId),
                ], "Test")),
            };
            try
            {
                return await work(scope.ServiceProvider.GetRequiredService<IFahAnnouncements>(), scope.ServiceProvider);
            }
            finally
            {
                http.HttpContext = null;
            }
        }

        public async Task<List<Notification>> AnnouncementBellAsync()
        {
            using var scope = Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Notifications.IgnoreQueryFilters()
                .Where(n => n.Type == NotificationType.ANNOUNCEMENT).ToListAsync();
        }

        public async Task<int> AuditCountAsync(string action)
        {
            using var scope = Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.IgnoreQueryFilters()
                .CountAsync(a => a.Action == action);
        }

        public async Task MarkReadAsync(string organizationId, string userId)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var n in await db.Notifications.IgnoreQueryFilters()
                         .Where(n => n.OrganizationId == organizationId && n.UserId == userId).ToListAsync())
                n.ReadAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        public async Task SetRoleAsync(string organizationId, string userId, string role)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.OrganizationMemberships.IgnoreQueryFilters()
                .SingleAsync(m => m.OrganizationId == organizationId && m.UserId == userId)).Role = role;
            await db.SaveChangesAsync();
        }

        public async Task ArchiveAsync(string organizationId, string userId)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.EmployeeProfiles.IgnoreQueryFilters()
                .SingleAsync(p => p.OrganizationId == organizationId && p.UserId == userId)).IsArchived = true;
            await db.SaveChangesAsync();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = "Server=localhost;Database=tests;User=test;Password=test",
                    ["Jwt:Key"] = "test-jwt-key-that-is-long-enough-for-hmac-sha256-signing",
                    ["Jwt:Issuer"] = "altomatehr-api",
                    ["Jwt:Audience"] = "altomatehr-client",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7",
                    ["Seed:DemoData"] = "false",
                    // No pushes and no real emails, whatever the machine's secrets say.
                    ["Vapid:PublicKey"] = "",
                    ["Vapid:PrivateKey"] = "",
                    ["EngineMailer:ApiKey"] = "",
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(_databaseName));
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(new RecordingEmail(Emails));
            });
        }
    }

    private sealed class RecordingEmail(List<(string To, string Subject, string Html)> sent) : IEmailSender
    {
        public Task<bool> SendAsync(string toEmail, string subject, string htmlBody,
            IReadOnlyList<EmailAttachment>? attachments = null, CancellationToken cancellationToken = default)
        {
            lock (sent) sent.Add((toEmail, subject, htmlBody));
            return Task.FromResult(true);
        }
    }
}
