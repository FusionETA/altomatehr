using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Projects;
using AltomateHR.Api.Modules.Projects.Dtos;
using AltomateHR.Api.Modules.Projects.Entities;
using AltomateHR.Api.Tests.Audit;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.Projects;

// Renaming a project from its editor (Settings → Projects): the name is
// trimmed, never saved blank, and the activity log says what it was before.
public class ProjectRenameTests
{
    [Fact]
    public async Task ARename_IsSavedTrimmed_AndLoggedWithTheOldName()
    {
        var (service, db, audit) = Make();
        var project = await AddAsync(db, "Fusion Project");

        var saved = await service.UpdateAsync(project.Id, new SaveProjectDto { Name = "  Fusion HQ  ", LunchBreakMinutes = 60 });

        Assert.Equal("Fusion HQ", saved!.Name);
        Assert.Equal("Fusion HQ", (await db.Projects.AsNoTracking().SingleAsync()).Name);
        var entry = Assert.Single(audit.Written, e => e.Action == AuditActions.ProjectUpdate);
        Assert.Equal("Fusion Project → Fusion HQ", entry.Summary);
    }

    [Fact]
    public async Task ABlankName_KeepsTheOldOne()
    {
        var (service, db, _) = Make();
        var project = await AddAsync(db, "Fusion Project");

        var saved = await service.UpdateAsync(project.Id, new SaveProjectDto { Name = "   ", LunchBreakMinutes = 60 });

        Assert.Equal("Fusion Project", saved!.Name);
    }

    [Fact]
    public async Task SavingWithoutARename_LogsJustTheName()
    {
        var (service, db, audit) = Make();
        var project = await AddAsync(db, "Fusion Project");

        await service.UpdateAsync(project.Id, new SaveProjectDto { Name = "Fusion Project", LunchBreakMinutes = 45 });

        Assert.Equal("Fusion Project", Assert.Single(audit.Written).Summary);
    }

    // Xero names its projects; a rename here would be undone by the next sync.
    [Fact]
    public async Task AProjectFromXero_KeepsXerosName()
    {
        var (service, db, _) = Make();
        var project = await AddAsync(db, "Outlet KK");
        project.XeroTrackingOptionId = "opt-1";
        await db.SaveChangesAsync();

        var saved = await service.UpdateAsync(project.Id, new SaveProjectDto { Name = "Kota Kinabalu", LunchBreakMinutes = 60 });

        Assert.Equal("Outlet KK", saved!.Name);
    }

    private static (ProjectService, AppDbContext, FakeAuditService) Make()
    {
        var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"project-rename-{Guid.NewGuid()}").Options,
            new StubCurrentUser { OrganizationId = "org-1" });
        var audit = new FakeAuditService();
        // Teams and the Xero tracking scope aren't used by a rename.
        return (new ProjectService(new ProjectRepository(db), audit, null!, null!), db, audit);
    }

    private static async Task<Project> AddAsync(AppDbContext db, string name)
    {
        var project = new Project { Name = name, OrganizationId = "org-1", CreatedAt = DateTime.UtcNow };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }
}
