using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Dtos;

namespace AltomateHR.Api.Modules.PayrollVault;

public sealed class PayrollSupportView(
    ICurrentUser currentUser,
    IPayrollVaultService vault,
    IPayrollSettingsService settings) : IPayrollSupportView
{
    private bool? _active;

    public async Task<bool> IsActiveAsync() =>
        _active ??= currentUser.IsSupport
            && await vault.IsLockedForCallerAsync()
            && !await vault.IsTurningOffAsync();

    public async Task<PayrollSettingsDto> GetSettingsAsync()
    {
        var dto = await settings.GetAsync();
        if (await IsActiveAsync()) dto.EcpPayorAccountNo = null;
        return dto;
    }
}
