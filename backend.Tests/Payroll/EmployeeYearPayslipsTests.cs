using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.PayrollVault;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AltomateHR.Api.Tests.Payroll;

// One employee's payslips for a year, downloaded from their profile: which
// months are in it, and who may ask for it.
public class EmployeeYearPayslipsTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly StubCurrentUser _currentUser = new() { OrganizationId = "org-1" };
    private readonly FakeAuditService _audit = new();
    private readonly PayslipPasswordService _passwords;
    private readonly StatutoryFileService _service;

    private readonly AltomateHR.Api.Common.ISecretBox _secrets = new AltomateHR.Api.Common.SecretBox(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Secrets:PortalCredentialsKey"] = "a-test-key" })
            .Build(),
        new TestHostEnvironment());

    private sealed class TestHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    public EmployeeYearPayslipsTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"employee-year-payslips-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, _currentUser);

        _passwords = new PayslipPasswordService(
            new EmployeeProfileRepository(_db),
            new PayslipRepository(_db),
            new UserRepository(_db),
            Settings(),
            _secrets,
            _audit,
            _currentUser,
            new PayslipPasswordHistoryRepository(_db));

        var directory = TestDirectory.Over(
            new OrganizationMembershipRepository(_db),
            new UserRepository(_db),
            new EmployeeProfileRepository(_db));

        _service = new StatutoryFileService(
            new PayrollRunRepository(_db),
            new PayslipRepository(_db),
            new PayrollCompanyInfoRepository(_db),
            directory,
            new StubPayrollOrganizations(),
            _currentUser,
            Settings(),
            passwords: _passwords);
    }

    public void Dispose() => _db.Dispose();

    private PayrollSettingsService Settings() => new(new PayrollSettingsRepository(_db), _audit);

    private EmployeeProfile AddEmployee(string userId, string name, string number)
    {
        _db.Users.Add(new User { Id = userId, Email = $"{userId}@x.com", Name = name, PasswordHash = "x" });
        _db.OrganizationMemberships.Add(new OrganizationMembership
        {
            OrganizationId = "org-1",
            UserId = userId,
            Role = "Employee",
            EmployeeNumber = number,
        });
        var profile = new EmployeeProfile { OrganizationId = "org-1", UserId = userId, Nationality = "Malaysian" };
        _db.EmployeeProfiles.Add(profile);
        _db.SaveChanges();
        return profile;
    }

    private PayrollRun AddRun(
        int year, int month, PayrollRunStatus status,
        string? name = null, int runNumber = 1, PayrollRunSource source = PayrollRunSource.COMPUTED)
    {
        var run = new PayrollRun
        {
            OrganizationId = "org-1",
            PeriodYear = year,
            PeriodMonth = month,
            Status = status,
            Name = name,
            RunNumber = runNumber,
            Source = source,
        };
        _db.PayrollRuns.Add(run);
        _db.SaveChanges();
        return run;
    }

    private void AddPayslip(PayrollRun run, EmployeeProfile profile, string name, string number)
    {
        _db.Payslips.Add(new Payslip
        {
            PayrollRunId = run.Id,
            EmployeeProfileId = profile.Id,
            UserId = profile.UserId,
            PeriodYear = run.PeriodYear,
            PeriodMonth = run.PeriodMonth,
            SnapshotName = name,
            SnapshotEmployeeNumber = number,
            BasicPay = 3000m,
            ProratedPay = 3000m,
            GrossPay = 3000m,
            NetPay = 3000m,
        });
        _db.SaveChanges();
    }

    // Aisyah's 2026, with every case beside the ones that count:
    //   Jan  — the month's only run, approved            → in
    //   Feb  — two runs; hers is the named "Workers" one → in (from Workers)
    //   Mar  — still a draft                             → out
    //   Apr  — awaiting approval                         → out
    //   May  — imported from the previous system         → in
    //   Dec 2025 — approved, but another year            → out
    // Ben is in Jan and in Feb's unnamed run; none of his are hers.
    private (EmployeeProfile Aisyah, EmployeeProfile Ben) SeedYear()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah Binti Rahman", "E-001");
        var ben = AddEmployee("usr-2", "Ben Tan", "E-002");

        var jan = AddRun(2026, 1, PayrollRunStatus.SUBMITTED);
        AddPayslip(jan, aisyah, "Aisyah Binti Rahman", "E-001");
        AddPayslip(jan, ben, "Ben Tan", "E-002");

        var febOffice = AddRun(2026, 2, PayrollRunStatus.SUBMITTED);
        AddPayslip(febOffice, ben, "Ben Tan", "E-002");
        var febWorkers = AddRun(2026, 2, PayrollRunStatus.SUBMITTED, name: "Workers", runNumber: 2);
        AddPayslip(febWorkers, aisyah, "Aisyah Binti Rahman", "E-001");

        AddPayslip(AddRun(2026, 3, PayrollRunStatus.DRAFT), aisyah, "Aisyah Binti Rahman", "E-001");
        AddPayslip(AddRun(2026, 4, PayrollRunStatus.PENDING_APPROVAL), aisyah, "Aisyah Binti Rahman", "E-001");
        AddPayslip(AddRun(2026, 5, PayrollRunStatus.SUBMITTED, source: PayrollRunSource.IMPORTED),
            aisyah, "Aisyah Binti Rahman", "E-001");

        AddPayslip(AddRun(2025, 12, PayrollRunStatus.SUBMITTED), aisyah, "Aisyah Binti Rahman", "E-001");
        return (aisyah, ben);
    }

    private static List<(string Name, byte[] Content)> Entries(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        return archive.Entries.Select(e =>
        {
            using var stream = e.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return (e.FullName, copy.ToArray());
        }).ToList();
    }

    // ─── Which months ───────────────────────────────────────────────────

    [Fact]
    public async Task TheYear_IsTheApprovedMonths_FromWhicheverRunHeldThem()
    {
        var (aisyah, _) = SeedYear();

        var year = await _service.GetEmployeeYearPayslipsAsync(aisyah.Id, 2026);

        Assert.Equal(2026, year.Year);
        Assert.Equal([2026, 2025], year.Years);
        Assert.Equal([1, 2, 5], year.Months.Select(m => m.Month));
        Assert.Equal("February 2026 – Workers", year.Months[1].PeriodLabel);
        Assert.Equal([false, false, true], year.Months.Select(m => m.Imported));
    }

    [Fact]
    public async Task WithNoYearAsked_ItIsTheirLatestYearWithPayslips()
    {
        var aisyah = AddEmployee("usr-1", "Aisyah Binti Rahman", "E-001");
        AddPayslip(AddRun(2025, 11, PayrollRunStatus.SUBMITTED), aisyah, "Aisyah Binti Rahman", "E-001");
        AddPayslip(AddRun(2026, 1, PayrollRunStatus.DRAFT), aisyah, "Aisyah Binti Rahman", "E-001");

        var year = await _service.GetEmployeeYearPayslipsAsync(aisyah.Id, null);

        Assert.Equal(2025, year.Year);
        Assert.Equal([11], year.Months.Select(m => m.Month));
    }

    [Fact]
    public async Task TheZip_HoldsThoseMonths_NamedAsTheRunsOwnPayslips()
    {
        var (aisyah, _) = SeedYear();

        var zip = await _service.RenderEmployeeYearPayslipsZipAsync(aisyah.Id, 2026);

        Assert.True(zip.Ok, zip.Error);
        Assert.Equal("Payslips_2026_E-001_Aisyah_Binti_Rahman.zip", zip.FileName);
        Assert.Equal("application/zip", zip.ContentType);
        var entries = Entries(zip.Content!);
        Assert.Equal(
            ["E-001_Aisyah_Binti_Rahman_01-2026.pdf", "E-001_Aisyah_Binti_Rahman_02-2026.pdf", "E-001_Aisyah_Binti_Rahman_05-2026.pdf"],
            entries.Select(e => e.Name));
        Assert.All(entries, e => Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(e.Content, 0, 4)));
        Assert.Null(zip.PasswordHint);
    }

    // The same name and bytes-shape as the run's own ZIP gives for that month.
    [Fact]
    public async Task EachMonth_IsTheSameFileTheRunsZipHolds()
    {
        var (aisyah, _) = SeedYear();
        var jan = await _db.PayrollRuns.SingleAsync(r => r.PeriodYear == 2026 && r.PeriodMonth == 1);

        var runZip = Entries((await _service.RenderAllPayslipsZipAsync(jan.Id)).Content!);
        var yearZip = Entries((await _service.RenderEmployeeYearPayslipsZipAsync(aisyah.Id, 2026)).Content!);

        Assert.Contains(runZip, e => e.Name == yearZip[0].Name);
    }

    [Fact]
    public async Task AYearWithNoApprovedPayslips_IsRefused_NotAnEmptyZip()
    {
        var (aisyah, _) = SeedYear();
        // Only a draft in 2027.
        AddPayslip(AddRun(2027, 1, PayrollRunStatus.DRAFT), aisyah, "Aisyah Binti Rahman", "E-001");

        var zip = await _service.RenderEmployeeYearPayslipsZipAsync(aisyah.Id, 2027);

        Assert.False(zip.Ok);
        Assert.Null(zip.Content);
        Assert.Equal("There are no approved payslips for this person in 2027.", zip.Error);   // → 409
        Assert.Empty((await _service.GetEmployeeYearPayslipsAsync(aisyah.Id, 2027)).Months);
    }

    // With payslip passwords on, every PDF in the ZIP is locked with the
    // person's own password — the one the single download uses.
    [Fact]
    public async Task WithPayslipPasswordsOn_EveryMonthIsLocked_WithTheirPassword()
    {
        var (aisyah, _) = SeedYear();
        await Settings().SavePayslipPasswordAsync(new SavePayslipPasswordDto { LockPayslips = true });

        var zip = await _service.RenderEmployeeYearPayslipsZipAsync(aisyah.Id, 2026);
        Assert.True(zip.Ok, zip.Error);
        Assert.Equal(PayslipLock.Hint, zip.PasswordHint);

        var jan = await _db.PayrollRuns.SingleAsync(r => r.PeriodYear == 2026 && r.PeriodMonth == 1);
        var password = (await _passwords.RevealAsync(jan.Id, aisyah.Id)).Password;
        Assert.NotNull(password);

        var entries = Entries(zip.Content!);
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e =>
        {
            Assert.False(PayslipLockTests.Opens(e.Content, null));
            Assert.True(PayslipLockTests.Opens(e.Content, password));
        });

        // The single download of the same month opens with the same password.
        var single = await _service.RenderPayslipPdfAsync(jan.Id, aisyah.Id);
        Assert.True(PayslipLockTests.Opens(single.Content!, password));
    }

    // ─── The gates ──────────────────────────────────────────────────────

    public static TheoryData<string> Actions =>
    [
        nameof(PayrollEmployeesController.YearPayslips),
        nameof(PayrollEmployeesController.DownloadYearPayslips),
    ];

    // As the run's payslip downloads: Admin/Owner, the Payroll module, an
    // unlocked vault — and never support in a vault company.
    [Theory]
    [MemberData(nameof(Actions))]
    public void GatedLikeTheRunsPayslipDownloads(string action)
    {
        var controller = typeof(PayrollEmployeesController);
        var method = controller.GetMethod(action)!;

        Assert.Equal("Admin,Owner", controller.GetCustomAttribute<AuthorizeAttribute>()?.Roles);
        var module = Assert.Single(controller.CustomAttributes, a => a.AttributeType == typeof(RequireModuleAttribute));
        Assert.Equal(OrgModules.Payroll, module.ConstructorArguments[0].Value);
        Assert.NotNull(controller.GetCustomAttribute<RequiresUnlockedVaultAttribute>());

        var scope = Assert.Single(method.CustomAttributes, a => a.AttributeType == typeof(RequireScopeAttribute));
        Assert.Equal("payroll:read", scope.ConstructorArguments[0].Value);
        Assert.Null(method.GetCustomAttribute<SupportCanViewAttribute>());
        Assert.Null(controller.GetCustomAttribute<SupportCanViewAttribute>());

        // The person must be in a policy-limited admin's scope.
        var inScope = Assert.Single(method.CustomAttributes, a => a.AttributeType == typeof(EmployeeInScopeAttribute));
        Assert.Equal("employeeProfileId", inScope.ConstructorArguments[0].Value);
        Assert.Contains("{employeeProfileId}", method.GetCustomAttribute<HttpGetAttribute>()?.Template);
    }

    // Over HTTP on the demo company: an employee is refused, an Owner gets an
    // answer (409 for a year with nothing in it, not an empty file), and a
    // locked vault locks this too.
    [Fact]
    public async Task OverHttp_TheGatesHold()
    {
        using var app = new App();
        using var owner = app.CreateClient();
        await SignInAsync(owner, "admin@altomate.com");
        using var employee = app.CreateClient();
        await SignInAsync(employee, "employee@altomate.com");

        const string list = "/payroll/employees/no-such-profile/payslips?year=1999";
        const string download = "/payroll/employees/no-such-profile/payslips/1999/download";

        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync(list)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync(download)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(list)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.GetAsync(download)).StatusCode);

        (await owner.PostAsJsonAsync("/payroll/vault/turn-on", new { password = "password123" })).EnsureSuccessStatusCode();
        (await owner.PostAsync("/payroll/vault/lock", null)).EnsureSuccessStatusCode();
        Assert.Equal((HttpStatusCode)423, (await owner.GetAsync(list)).StatusCode);
        Assert.Equal((HttpStatusCode)423, (await owner.GetAsync(download)).StatusCode);
    }

    private static async Task SignInAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync("/auth/login", new { email, password = "password123" });
        res.EnsureSuccessStatusCode();
        var body = (await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync())).RootElement;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    private sealed class App : WebApplicationFactory<Program>
    {
        private const string JwtKey = "test-jwt-key-that-is-long-enough-for-hmac-sha256-signing";
        private readonly string _databaseName = $"altomatehr-tests-{Guid.NewGuid()}";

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
                    ["PayrollVault:Available"] = "true",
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
