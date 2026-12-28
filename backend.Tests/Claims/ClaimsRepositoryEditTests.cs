using System.Data.Common;
using AltomateHR.Api.Common;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Claims;
using AltomateHR.Api.Modules.Claims.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AltomateHR.Api.Tests.Claims;

// A claim's edit is saved by a guarded write: only the form's columns, and only
// while no approver has acted. A whole-row write would put an approval that
// landed in between back to step 0 and wipe who approved it.
public class ClaimsRepositoryEditTests
{
    private readonly string _dbName = $"claims-repo-{Guid.NewGuid()}";

    [Fact]
    public async Task AnUntouchedClaimTakesTheEdit()
    {
        await SeedAsync();
        await using var db = Db();
        var repo = new ClaimsRepository(db);

        var claim = (await repo.GetByIdAsync("c1"))!;
        Edit(claim);
        Assert.True(await repo.SaveEditIfUntouchedAsync(claim));

        var stored = await StoredAsync();
        Assert.Equal(("Edited", 500m, 0), (stored.Title, stored.Amount, stored.CurrentStep));
        Assert.Equal(["/claims/receipts/b.pdf"], stored.SupportingDocumentUrls);
    }

    [Fact]
    public async Task AnApprovalBetweenReadAndSaveWins()
    {
        await SeedAsync();
        await using var db = Db();
        var repo = new ClaimsRepository(db);
        var claim = (await repo.GetByIdAsync("c1"))!;   // the edit's read

        await using (var approver = Db())               // the approval lands now
        {
            var row = await approver.Claims.SingleAsync(c => c.Id == "c1");
            ClaimApprovalTrail.Append(row, ClaimDecisions.Approved, DateTime.UtcNow, "usr-siti", "Siti");
            row.CurrentStep = 1;
            await approver.SaveChangesAsync();
        }

        Edit(claim);
        Assert.False(await repo.SaveEditIfUntouchedAsync(claim));
        await db.SaveChangesAsync();   // a later save must not flush the refused edit

        var stored = await StoredAsync();
        Assert.Equal(("Lunch", 50m, 1), (stored.Title, stored.Amount, stored.CurrentStep));
        Assert.Equal("Siti", Assert.Single(ClaimApprovalTrail.Read(stored)).ApproverName);
    }

    // The SQL MySQL would get, captured without a server.
    [Fact]
    public async Task OnMySqlItIsOneGuardedUpdateOfOnlyTheFormsColumns()
    {
        var capture = new SqlCapture();
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseMySql("Server=127.0.0.1;Port=1;Database=none;User=none;Password=none",
                    new MySqlServerVersion(new Version(8, 0, 0)))
                .AddInterceptors(capture)
                .Options,
            new StubUser());

        var claim = Seeded();
        Edit(claim);
        Assert.True(await new ClaimsRepository(db).SaveEditIfUntouchedAsync(claim));

        var sql = Assert.Single(capture.Commands, c => c.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal));
        var parts = sql.Split("WHERE");
        Assert.Contains("'PENDING'", parts[1]);
        Assert.Contains("`CurrentStep` = 0", parts[1]);
        Assert.Contains("`OrganizationId` = ", parts[1]);   // the tenant filter applies

        foreach (var column in new[] { "Title", "Amount", "ProjectId", "ReceiptUrl", "SupportingDocumentUrls", "UpdatedAt" })
            Assert.Contains($"`{column}` = ", parts[0]);
        foreach (var column in new[] { "Status", "CurrentStep", "Approvals", "EmployeeId", "XeroBillId", "Settlement" })
            Assert.DoesNotContain($"`{column}` = ", parts[0]);
    }

    private static void Edit(Claim claim)
    {
        claim.Title = "Edited";
        claim.Amount = 500m;
        claim.SupportingDocumentUrls = ["/claims/receipts/b.pdf"];
        claim.UpdatedAt = DateTime.UtcNow;
    }

    private static Claim Seeded()
    {
        var claim = ClaimsTestFactory.NewClaim("c1", "usr-emp");
        claim.OrganizationId = "org-1";
        claim.Amount = 50m;
        return claim;
    }

    private async Task SeedAsync()
    {
        await using var db = Db();
        db.Claims.Add(Seeded());
        await db.SaveChangesAsync();
    }

    private async Task<Claim> StoredAsync()
    {
        await using var db = Db();
        return await db.Claims.AsNoTracking().SingleAsync(c => c.Id == "c1");
    }

    private AppDbContext Db() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options, new StubUser());

    private sealed class StubUser : ICurrentUser
    {
        public string? UserId => "usr-emp";
        public string? OrganizationId => "org-1";
        public string? Role => "Employee";
        public string? Email => "emp@acme.test";
        public string? IpAddress => null;
        public bool IsAdmin => false;
        public bool IsAuthenticated => true;
    }

    private sealed class SqlCapture : DbConnectionInterceptor, IDbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());

        public override InterceptionResult ConnectionOpening(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            InterceptionResult.Suppress();

        public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }
    }
}
