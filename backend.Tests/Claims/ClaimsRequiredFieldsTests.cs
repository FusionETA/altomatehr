using AltomateHR.Api.Modules.Claims;
using AltomateHR.Api.Modules.Claims.Dtos;
using AltomateHR.Api.Modules.Claims.Entities;
using static AltomateHR.Api.Tests.Claims.ClaimsTestFactory;

namespace AltomateHR.Api.Tests.Claims;

// An expense needs its main receipt and where the money was spent. A mileage
// claim needs neither, unless the company paid for it.
public class ClaimsRequiredFieldsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task CreateAsync_RefusesAnExpenseWithoutItsMainReceipt(string? receiptUrl)
    {
        var dto = Expense();
        dto.ReceiptUrl = receiptUrl;

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            CreateService([]).CreateAsync(dto, "usr-emp"));

        Assert.Equal(nameof(CreateClaimDto.ReceiptUrl), error.Field);
    }

    [Fact]
    public async Task CreateAsync_SupportingDocumentsDoNotStandInForTheMainReceipt()
    {
        var dto = Expense();
        dto.ReceiptUrl = null;
        dto.SupportingDocumentUrls = ["/claims/receipts/support.pdf"];

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            CreateService([]).CreateAsync(dto, "usr-emp"));

        Assert.Equal(nameof(CreateClaimDto.ReceiptUrl), error.Field);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task CreateAsync_RefusesAnOwnMoneyExpenseWithoutSpendingAt(string? spendingAt)
    {
        var dto = Expense();
        dto.SpendingAt = spendingAt;

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            CreateService([]).CreateAsync(dto, "usr-emp"));

        Assert.Equal(nameof(CreateClaimDto.SpendingAt), error.Field);
    }

    // A claim filed before the rule can't be edited around it.
    [Fact]
    public async Task UpdateAsync_RefusesAnExpenseStillWithoutItsMainReceipt()
    {
        var service = CreateService([NewClaim("own", "usr-emp", ClaimStatus.PENDING)]);
        var dto = Expense();
        dto.ReceiptUrl = null;

        var error = await Assert.ThrowsAsync<ClaimValidationException>(() =>
            service.UpdateAsync("own", dto, "usr-emp", isAdmin: false));

        Assert.Equal(nameof(CreateClaimDto.ReceiptUrl), error.Field);
    }

    [Fact]
    public async Task CreateAsync_AcceptsAnExpenseWithBoth()
    {
        var claim = await CreateService([]).CreateAsync(Expense(), "usr-emp");

        Assert.Equal("/claims/receipts/receipt.jpg", claim.ReceiptUrl);
        Assert.Equal("Kedai Ali", claim.SpendingAt);
    }

    private static CreateClaimDto Expense() => new()
    {
        Title = "Lunch",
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
}
