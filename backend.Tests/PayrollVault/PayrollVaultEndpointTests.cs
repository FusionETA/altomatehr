using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.PayrollVault;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AltomateHR.Api.Tests.PayrollVault;

// The vault through HTTP: a company without it is untouched; with it on, a
// payroll endpoint answers 423 until the admin unlocks — and the vault's own
// endpoints stay open, since they are the way back in.
public class PayrollVaultEndpointTests
{
    private const string Owner = "admin@altomate.com";   // the demo company's Owner
    private const string Employee = "employee@altomate.com";
    private const string Password = "password123";

    [Fact]
    public async Task WithoutTheVault_PayrollWorksAsAlways()
    {
        using var app = new App(available: true);
        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);

        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/payroll/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/payroll/settings")).StatusCode);

        var status = await Json(await owner.GetAsync("/payroll/vault"));
        Assert.False(status.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task WhereTheServerDoesntOfferIt_TurnOnIsRefused()
    {
        using var app = new App(available: false);
        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);

        var res = await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/payroll/runs")).StatusCode);
    }

    [Fact]
    public async Task WithTheVaultOn_PayrollIsLockedUntilUnlocked()
    {
        using var app = new App(available: true);
        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);

        var turnedOn = await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password });
        Assert.Equal(HttpStatusCode.OK, turnedOn.StatusCode);
        Assert.False(string.IsNullOrEmpty((await Json(turnedOn)).GetProperty("recoveryCode").GetString()));

        // Unlocked in the session that turned it on.
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/payroll/runs")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync("/payroll/vault/lock", null)).StatusCode);
        var locked = await owner.GetAsync("/payroll/runs");
        Assert.Equal((HttpStatusCode)423, locked.StatusCode);
        Assert.Equal("payroll_vault_locked", (await Json(locked)).GetProperty("code").GetString());
        Assert.Equal((HttpStatusCode)423, (await owner.GetAsync("/payroll/settings")).StatusCode);

        // The vault's own endpoints stay open.
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/payroll/vault")).StatusCode);

        var wrong = await owner.PostAsJsonAsync("/payroll/vault/unlock", new { password = "nope" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        var unlocked = await owner.PostAsJsonAsync("/payroll/vault/unlock", new { password = Password });
        Assert.Equal(HttpStatusCode.OK, unlocked.StatusCode);
        Assert.True((await Json(unlocked)).GetProperty("unlocked").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/payroll/runs")).StatusCode);
    }

    // Signing in with a password opens payroll for an admin who holds the key
    // — no second password box — and each sign-in is its own: locking one
    // leaves the other open.
    [Fact]
    public async Task EachPasswordSignIn_OpensPayroll_AndLocksOnItsOwn()
    {
        using var app = new App(available: true);
        using var first = app.CreateClient();
        await SignInAsync(first, Owner);
        (await first.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();

        using var second = app.CreateClient();
        await SignInAsync(second, Owner);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/payroll/runs")).StatusCode);

        (await first.PostAsync("/payroll/vault/lock", null)).EnsureSuccessStatusCode();
        Assert.Equal((HttpStatusCode)423, (await first.GetAsync("/payroll/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/payroll/runs")).StatusCode);
    }

    // An employee of a vault company: their payslips come from their own
    // copies, opened by their sign-in — the same figures as before the vault.
    // Before their copies are made, and after a restart drops their key,
    // they're told what to do rather than shown 0s.
    [Fact]
    public async Task AnEmployeeSeesTheirOwnPayslips_ThroughTheirCopies()
    {
        using var app = new App(available: true);
        using var employee = app.CreateClient();
        await SignInAsync(employee, Employee);
        var before = Figures(await employee.GetStringAsync("/payslips"));
        Assert.NotEmpty(before);
        Assert.Contains(before, row => !row.Contains("|0|"));

        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);
        var org = (await Json(await owner.GetAsync("/organizations/current"))).GetProperty("id").GetString()!;
        (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();
        await app.WaitUntilAsync(() => app.CountAsync(org, sealedRows: false), left => left == 0);

        // Still signed in from before the vault: no key of their own yet.
        var locked = await employee.GetAsync("/payslips");
        Assert.Equal((HttpStatusCode)423, locked.StatusCode);
        Assert.Equal(VaultLockedException.EmployeeCode, (await Json(locked)).GetProperty("code").GetString());

        // Signing in makes their key pair; the copies follow the next time an
        // admin holding the key signs in.
        using var employeeAgain = app.CreateClient();
        await SignInAsync(employeeAgain, Employee);
        using var ownerAgain = app.CreateClient();
        await SignInAsync(ownerAgain, Owner);
        await app.WaitUntilAsync(() => app.UsersNeedingCopiesAsync(org), left => left == 0);

        Assert.Equal(before, Figures(await employeeAgain.GetStringAsync("/payslips")));

        // A restart drops every open key, and until the page reloads (whose
        // refresh would bring them back) their payslips ask for the password.
        ((VaultKeyStore)app.Services.GetRequiredService<IVaultKeyStore>()).ForgetEverythingInMemory();
        Assert.True((await Json(await employeeAgain.GetAsync("/payslips/vault"))).GetProperty("locked").GetBoolean());
        Assert.Equal((HttpStatusCode)423, (await employeeAgain.GetAsync("/payslips")).StatusCode);

        var wrong = await employeeAgain.PostAsJsonAsync("/payslips/vault/unlock", new { password = "nope" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        (await employeeAgain.PostAsJsonAsync("/payslips/vault/unlock", new { password = Password })).EnsureSuccessStatusCode();
        Assert.Equal(before, Figures(await employeeAgain.GetStringAsync("/payslips")));

        // And never anyone else's: their copies open with their key only.
        Assert.Equal((HttpStatusCode)403, (await employeeAgain.GetAsync("/payroll/runs")).StatusCode);
    }

    // A deploy restarts the server. Everyone signed in keeps payroll and their
    // payslips open: the browser's vault-session cookie brings the keys back
    // on its next /auth/refresh — no password. Signing out ends it for good.
    [Fact]
    public async Task AfterARestart_ARefreshBringsTheKeysBack_WithoutAPassword()
    {
        using var app = new App(available: true);
        using var employee = app.CreateClient();
        await SignInAsync(employee, Employee);
        var before = Figures(await employee.GetStringAsync("/payslips"));

        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);
        var org = (await Json(await owner.GetAsync("/organizations/current"))).GetProperty("id").GetString()!;
        (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();
        await app.WaitUntilAsync(() => app.CountAsync(org, sealedRows: false), left => left == 0);

        using var employeeAgain = app.CreateClient();
        await SignInAsync(employeeAgain, Employee);
        using var ownerAgain = app.CreateClient();
        await SignInAsync(ownerAgain, Owner);
        await app.WaitUntilAsync(() => app.UsersNeedingCopiesAsync(org), left => left == 0);
        Assert.Equal(before, Figures(await employeeAgain.GetStringAsync("/payslips")));
        Assert.Equal(HttpStatusCode.OK, (await ownerAgain.GetAsync("/payroll/runs")).StatusCode);
        // Their sealed copies are written in the background.
        await app.WaitUntilAsync(app.SessionKeyCountAsync, n => n >= 3);

        // The restart: every key gone from memory.
        ((VaultKeyStore)app.Services.GetRequiredService<IVaultKeyStore>()).ForgetEverythingInMemory();
        Assert.Equal((HttpStatusCode)423, (await employeeAgain.GetAsync("/payslips")).StatusCode);
        Assert.Equal((HttpStatusCode)423, (await ownerAgain.GetAsync("/payroll/runs")).StatusCode);

        // The page reloads: its refresh carries the cookie, and they're back.
        await RefreshAsync(employeeAgain);
        await RefreshAsync(ownerAgain);
        Assert.Equal(before, Figures(await employeeAgain.GetStringAsync("/payslips")));
        Assert.Equal(HttpStatusCode.OK, (await ownerAgain.GetAsync("/payroll/runs")).StatusCode);

        // Signing out deletes the sealed copies: after another restart,
        // there's nothing to bring back.
        (await employeeAgain.PostAsync("/auth/logout", null)).EnsureSuccessStatusCode();
        await app.WaitUntilAsync(() => app.SessionKeyCountAsync(Employee), n => n == 0);
    }

    private static async Task RefreshAsync(HttpClient client)
    {
        var res = await client.PostAsync("/auth/refresh", null);
        res.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", (await Json(res)).GetProperty("token").GetString());
    }

    // The money on each payslip in the list — the payslip-password hint is
    // left out: turning the vault on turns payslip passwords on, by design.
    private static List<string> Figures(string payslipsJson) =>
        JsonDocument.Parse(payslipsJson).RootElement.EnumerateArray()
            .Select(p => string.Join("|", new[] { "id", "grossPay", "netPay", "epfEmployee", "socsoEmployee", "eisEmployee", "pcb" }
                .Select(f => p.GetProperty(f).ToString())))
            .ToList();

    // Someone in several companies: a password sign-in opens the vault of
    // every company they're in, so switching into a vault company later —
    // which asks for no password — doesn't ask for it again either.
    [Fact]
    public async Task SigningIn_OpensTheVaultOfEveryCompany_NotJustTheOneLandedIn()
    {
        using var app = new App(available: true);
        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);
        var home = await CurrentOrgAsync(owner);

        var created = await owner.PostAsJsonAsync("/organizations", new { name = "Second Co" });
        created.EnsureSuccessStatusCode();
        var second = (await Json(created)).GetProperty("id").GetString()!;
        await SwitchAsync(owner, second);
        (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();

        using var again = app.CreateClient();
        await SignInAsync(again, Owner);
        Assert.Equal(home, await CurrentOrgAsync(again));   // landed in the other company
        await SwitchAsync(again, second);

        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/payroll/runs")).StatusCode);
        Assert.True((await Json(await again.GetAsync("/payroll/vault"))).GetProperty("unlocked").GetBoolean());
    }

    // An admin setting an employee's password renews the employee's key with
    // it and — being unlocked — makes their copies at once: the employee's
    // payslips open on their first sign-in, with nothing else to wait for.
    [Fact]
    public async Task AnAdminSettingAPassword_LetsTheEmployeeOpenTheirPayslipsRightAway()
    {
        using var app = new App(available: true);
        using var employee = app.CreateClient();
        await SignInAsync(employee, Employee);
        var before = Figures(await employee.GetStringAsync("/payslips"));

        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);
        var org = await CurrentOrgAsync(owner);
        (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();
        await app.WaitUntilAsync(() => app.CountAsync(org, sealedRows: false), left => left == 0);

        var employeeId = (await Json(await owner.GetAsync("/employees"))).EnumerateArray()
            .First(e => e.GetProperty("email").GetString() == Employee).GetProperty("id").GetString();
        var set = await owner.PostAsJsonAsync($"/employees/{employeeId}/password", new { newPassword = "brand-new-pass-9" });
        Assert.True(set.IsSuccessStatusCode, await set.Content.ReadAsStringAsync());
        await app.WaitUntilAsync(() => app.UsersNeedingCopiesAsync(org), left => left == 0);

        using var signedIn = app.CreateClient();
        var login = await signedIn.PostAsJsonAsync("/auth/login", new { email = Employee, password = "brand-new-pass-9" });
        login.EnsureSuccessStatusCode();
        signedIn.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", (await Json(login)).GetProperty("token").GetString());

        Assert.Equal(before, Figures(await signedIn.GetStringAsync("/payslips")));
    }

    private static async Task<string> CurrentOrgAsync(HttpClient client) =>
        (await Json(await client.GetAsync("/organizations/current"))).GetProperty("id").GetString()!;

    private static async Task SwitchAsync(HttpClient client, string organizationId)
    {
        var res = await client.PostAsync($"/auth/switch-org/{organizationId}", null);
        res.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", (await Json(res)).GetProperty("token").GetString());
    }

    // Changing your password keeps your payroll access — the same keys,
    // locked with the new password.
    [Fact]
    public async Task ChangingYourPassword_KeepsYourPayrollAccess()
    {
        using var app = new App(available: true);
        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);
        (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();

        var changed = await owner.PostAsJsonAsync("/auth/change-password",
            new { currentPassword = Password, newPassword = "a-new-password-456" });
        Assert.True(changed.IsSuccessStatusCode);

        using var again = app.CreateClient();
        var login = await again.PostAsJsonAsync("/auth/login", new { email = Owner, password = "a-new-password-456" });
        login.EnsureSuccessStatusCode();
        again.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", (await Json(login)).GetProperty("token").GetString());

        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/payroll/runs")).StatusCode);
        var status = await Json(await again.GetAsync("/payroll/vault"));
        Assert.Equal("GRANTED", status.GetProperty("myAccess").GetString());
    }

    [Fact]
    public async Task TurningOnSealsTheExistingPayroll_AndTurningOffPutsItBack()
    {
        using var app = new App(available: true);
        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);
        var org = (await Json(await owner.GetAsync("/organizations/current"))).GetProperty("id").GetString()!;
        var runsBefore = (await owner.GetStringAsync("/payroll/runs"));
        Assert.True(await app.CountAsync(org, sealedRows: false) > 0);   // the demo company has payroll

        (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();
        await app.WaitUntilAsync(() => app.CountAsync(org, sealedRows: false), left => left == 0);

        // In the database: sealed, the money columns empty.
        var raw = await app.RawPayslipAsync(org);
        Assert.NotNull(raw.VaultSealed);
        Assert.Equal(0m, raw.GrossPay);

        // Through the app, unlocked: the very same figures.
        Assert.Equal(runsBefore, await owner.GetStringAsync("/payroll/runs"));

        var off = await owner.PostAsJsonAsync("/payroll/vault/turn-off", new { password = Password });
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.True((await Json(off)).GetProperty("turningOff").GetBoolean());
        await app.WaitUntilAsync(async () => (await Json(await owner.GetAsync("/payroll/vault")))
            .GetProperty("enabled").GetBoolean() ? 1 : 0, left => left == 0);

        Assert.Equal(0, await app.CountAsync(org, sealedRows: true));
        var plain = await app.RawPayslipAsync(org);
        Assert.Null(plain.VaultSealed);
        Assert.NotEqual(0m, plain.GrossPay);
        Assert.Equal(0, await app.CountKeysAsync(org));
        Assert.Equal(runsBefore, await owner.GetStringAsync("/payroll/runs"));
    }

    // Running payroll on sealed data — salaries read from sealed profiles,
    // year-to-date from sealed payslips, the new payslips saved sealed — gives
    // exactly the payslips the same company gets without the vault.
    [Fact]
    public async Task RunningPayrollWithTheVaultOn_GivesTheSamePayslips()
    {
        var plain = await GenerateDecemberAsync(vault: false);
        var vaulted = await GenerateDecemberAsync(vault: true);

        Assert.NotEmpty(plain);
        Assert.All(plain, row => Assert.DoesNotContain("|-", row));   // every figure was there to compare
        Assert.Contains(plain, row => !row.Contains("|0|"));           // and not all zeros
        Assert.Equal(plain, vaulted);
    }

    private static async Task<List<string>> GenerateDecemberAsync(bool vault)
    {
        using var app = new App(available: true);
        using var owner = app.CreateClient();
        await SignInAsync(owner, Owner);
        var org = (await Json(await owner.GetAsync("/organizations/current"))).GetProperty("id").GetString()!;

        if (vault)
        {
            (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = Password })).EnsureSuccessStatusCode();
            await app.WaitUntilAsync(() => app.CountAsync(org, sealedRows: false), left => left == 0);
        }

        var created = await owner.PostAsJsonAsync("/payroll/runs", new { periodYear = 2026, periodMonth = 12 });
        created.EnsureSuccessStatusCode();
        var runId = (await Json(created)).GetProperty("id").GetString()!;
        (await owner.PostAsync($"/payroll/runs/{runId}/generate", null)).EnsureSuccessStatusCode();

        if (vault)
        {
            // Saved sealed.
            Assert.Equal(0, await app.CountAsync(org, sealedRows: false));
        }

        var detail = await Json(await owner.GetAsync($"/payroll/runs/{runId}"));
        return detail.GetProperty("payslips").EnumerateArray()
            .Select(p => string.Join("|",
                new[] { "snapshotName", "grossPay", "netPay", "pcb", "epfEmployee", "socsoEmployee", "totalCostToEmployer" }
                    .Select(f => p.TryGetProperty(f, out var v) ? v.ToString() : "-")))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public async Task AnEmployee_CantReachTheVault()
    {
        using var app = new App(available: true);
        using var employee = app.CreateClient();
        await SignInAsync(employee, Employee);

        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync("/payroll/vault")).StatusCode);
    }

    private static async Task SignInAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        res.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", (await Json(res)).GetProperty("token").GetString());
    }

    private static async Task<JsonElement> Json(HttpResponseMessage res) =>
        (await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync())).RootElement.Clone();

    private sealed class App(bool available) : WebApplicationFactory<Program>
    {
        private const string JwtKey = "test-jwt-key-that-is-long-enough-for-hmac-sha256-signing";
        private readonly string _databaseName = $"altomatehr-tests-{Guid.NewGuid()}";

        // Straight to the database, with no key: what is actually stored.
        public async Task<int> CountAsync(string org, bool sealedRows)
        {
            using var scope = Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IVaultMigrationRepository>()
                .CountAsync(org, sealedRows);
        }

        public async Task<Payslip> RawPayslipAsync(string org)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Payslips.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.OrganizationId == org).OrderBy(p => p.Id).FirstAsync();
        }

        public async Task<int> UsersNeedingCopiesAsync(string org)
        {
            using var scope = Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<IVaultMigrationRepository>()
                .UsersNeedingCopiesAsync(org)).Count;
        }

        public async Task<int> CountKeysAsync(string org)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.VaultCompanyKeys.IgnoreQueryFilters().CountAsync(k => k.OrganizationId == org)
                   + await db.VaultUserKeys.IgnoreQueryFilters().CountAsync(k => k.OrganizationId == org);
        }

        // Sealed session keys stored (of one person, by email, or everyone's).
        public async Task<int> SessionKeyCountAsync() => await SessionKeyCountAsync(null);

        public async Task<int> SessionKeyCountAsync(string? email)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (email is null) return await db.VaultSessionKeys.CountAsync();
            var userId = await db.Users.Where(u => u.Email == email).Select(u => u.Id).FirstAsync();
            return await db.VaultSessionKeys.CountAsync(k => k.UserId == userId);
        }

        public async Task WaitUntilAsync(Func<Task<int>> read, Func<int, bool> done)
        {
            for (var i = 0; i < 300; i++)
            {
                if (done(await read())) return;
                await Task.Delay(100);
            }
            Assert.Fail("The Payroll Vault job didn't finish within 30 seconds.");
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Jwt:Key", JwtKey);
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = "Server=localhost;Database=tests;User=test;Password=test",
                    ["Jwt:Key"] = JwtKey,
                    ["Jwt:Issuer"] = "altomatehr-api",
                    ["Jwt:Audience"] = "altomatehr-client",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7",
                    ["Seed:DemoData"] = "true",
                    ["Bitrix:WebhookUrl"] = "",
                    ["PayrollVault:Available"] = available ? "true" : "false",
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            });
        }
    }
}
