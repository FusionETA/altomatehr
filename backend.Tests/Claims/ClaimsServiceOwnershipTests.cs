using AltomateHR.Api.Modules.Claims.Dtos;
using AltomateHR.Api.Modules.Claims.Entities;
using AltomateHR.Api.Modules.Claims;
using static AltomateHR.Api.Tests.Claims.ClaimsTestFactory;

namespace AltomateHR.Api.Tests.Claims;

public class ClaimsServiceOwnershipTests
{
    [Fact]
    public async Task CreateAsync_StoresEmployeeIdFromAuthenticatedUserId()
    {
        var service = CreateService([]);

        var claim = await service.CreateAsync(CreateClaimDto(), employeeId: "usr-emp");

        Assert.Equal("usr-emp", claim.EmployeeId);
    }

    [Fact]
    public async Task GetMineAsync_ReturnsOnlyOwnClaims()
    {
        var service = CreateService([
            NewClaim("own", "usr-emp"),
            NewClaim("other", "usr-other"),
        ]);

        var claims = await service.GetMineAsync("usr-emp");

        Assert.Collection(claims, claim => Assert.Equal("own", claim.Id));
    }

    [Fact]
    public async Task GetTeamAsync_ReturnsOnlyCurrentStepApproverClaims()
    {
        var service = CreateService(
            [NewClaim("own", "usr-emp"), NewClaim("other", "usr-other")],
            router: new FakeApprovalRouter(new() { ["usr-emp"] = [["usr-super"]] }));

        var claims = await service.GetTeamAsync("usr-super");

        Assert.Collection(claims, claim => Assert.Equal("own", claim.Id));
    }

    [Fact]
    public async Task UpdateAsync_DoesNotAllowEmployeeToUpdateAnotherUsersClaim()
    {
        var service = CreateService([NewClaim("other", "usr-other")]);

        var updated = await service.UpdateAsync("other", CreateClaimDto(), "usr-emp", isAdmin: false);

        Assert.Null(updated);
    }

    [Fact]
    public async Task UpdateAsync_PreservesClaimOwner()
    {
        var claim = NewClaim("own", "usr-emp");
        var service = CreateService([claim]);

        var updated = await service.UpdateAsync("own", CreateClaimDto(title: "Updated"), "usr-emp", isAdmin: false);

        Assert.NotNull(updated);
        Assert.Equal("usr-emp", claim.EmployeeId);
        Assert.Equal("Updated", claim.Title);
    }

    [Theory]
    [InlineData(ClaimStatus.APPROVED)]
    [InlineData(ClaimStatus.REJECTED)]
    public async Task UpdateAsync_DoesNotAllowReviewedClaimsToBeEdited(ClaimStatus status)
    {
        var claim = NewClaim("own", "usr-emp", status);
        var service = CreateService([claim]);

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            service.UpdateAsync("own", CreateClaimDto(title: "Updated"), "usr-emp", isAdmin: false));

        Assert.Equal("This claim has already been reviewed and can no longer be edited.", error.Message);
        Assert.Equal("Lunch", claim.Title);
    }

    // Siti approved RM 12; the amount must not move under her name. An admin's
    // edit would do the same damage.
    [Theory]
    [InlineData("usr-emp", false)]
    [InlineData("usr-admin", true)]
    public async Task UpdateAsync_IsLockedOnceTheFirstApproverHasApproved(string editor, bool isAdmin)
    {
        var claim = NewClaim("own", "usr-emp");
        var service = CreateService([claim],
            router: new FakeApprovalRouter(new() { ["usr-emp"] = [["usr-siti"], ["usr-lim"]] }));

        await service.ApproveAsync("own", "usr-siti");
        Assert.Equal(ClaimStatus.PENDING, claim.Status);   // still waiting on the second

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            service.UpdateAsync("own", CreateClaimDto(title: "Updated"), editor, isAdmin));

        Assert.Equal("This claim has already been reviewed and can no longer be edited.", error.Message);
        Assert.Equal("Lunch", claim.Title);
        Assert.Equal(12, claim.Amount);
    }

    [Fact]
    public async Task UpdateAsync_DoesNotAllowClaimTypeToChange()
    {
        var claim = NewClaim("own", "usr-emp", ClaimStatus.PENDING);
        var service = CreateService([claim]);
        var dto = CreateClaimDto();
        dto.ClaimType = ClaimType.MILEAGE;

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            service.UpdateAsync("own", dto, "usr-emp", isAdmin: false));

        Assert.Equal("Claim type cannot be changed after submission.", error.Message);
    }

    [Fact]
    public async Task UpdateAsync_DoesNotAllowPaymentTypeToChange()
    {
        var claim = NewClaim("own", "usr-emp", ClaimStatus.PENDING);
        var service = CreateService([claim]);
        var dto = CreateClaimDto();
        dto.PaymentType = PaymentType.COMPANY;

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            service.UpdateAsync("own", dto, "usr-emp", isAdmin: false));

        Assert.Equal("Payment source cannot be changed after submission.", error.Message);
    }

    // The detail view shows "Employee"; without these it printed the raw id.
    [Fact]
    public async Task GetMineAsync_LabelsTheCallersOwnClaimsWithTheirNameAndEmail()
    {
        var supervision = new FakeSupervisionService(new() { ["usr-emp"] = "ahmad@x.com" })
        {
            Names = new() { ["usr-emp"] = " Ahmad Ali " },
        };
        var service = CreateService([NewClaim("claim-1", "usr-emp")], supervision: supervision);

        var claim = Assert.Single(await service.GetMineAsync("usr-emp"));

        Assert.Equal("Ahmad Ali", claim.EmployeeName);
        Assert.Equal("ahmad@x.com", claim.EmployeeEmail);
    }

    private static CreateClaimDto CreateClaimDto(string title = "Lunch") => new()
    {
        Title = title,
        Description = "Team lunch",
        Category = ClaimCategory.MEAL,
        Amount = 12,
        SpentAt = DateTime.UtcNow,
        ClaimType = ClaimType.EXPENSE,
        PaymentType = PaymentType.PERSONAL,
        ChartOfAccountId = "acct-expense",
        SpendingAt = "Kedai Ali",
        ReceiptUrl = "/claims/receipts/receipt.jpg",
    };
    // ---- The team view ----

    [Fact]
    public async Task GetTeamAsync_ShowsSettledTeamClaimsButOnlyMarksTheActionableOnes()
    {
        var pending = NewClaim("pending", "usr-emp", ClaimStatus.PENDING);
        var approved = NewClaim("approved", "usr-emp", ClaimStatus.APPROVED);
        var otherTeam = NewClaim("other", "usr-stranger", ClaimStatus.PENDING);

        var service = CreateService(
            [pending, approved, otherTeam],
            router: new FakeApprovalRouter(new() { ["usr-emp"] = [["usr-approver"]] }),
            teams: new FakeTeamService(new() { ["usr-approver"] = ["usr-emp"] }));

        var team = (await service.GetTeamAsync("usr-approver")).ToList();

        // A decision no longer vanishes from the approver's own screen...
        Assert.Equal(["approved", "pending"], team.Select(c => c.Id).OrderBy(id => id));
        // ...but only the pending one earns Approve/Reject.
        Assert.True(team.Single(c => c.Id == "pending").CanAct);
        Assert.False(team.Single(c => c.Id == "approved").CanAct);
        // Someone else's report is still someone else's business.
        Assert.DoesNotContain("other", team.Select(c => c.Id));
    }
}
