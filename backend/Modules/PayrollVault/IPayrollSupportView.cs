using AltomateHR.Api.Modules.Payroll.Dtos;

namespace AltomateHR.Api.Modules.PayrollVault;

// Support looking at a Payroll Vault company it can't unlock. Payroll reads
// marked [SupportCanView] are let through, and sealed figures already load as
// 0s — but a few money and bank fields are NOT sealed (loan amounts, the
// payroll debit account). The reads that carry them blank them through here.
public interface IPayrollSupportView
{
    // Support, vault on, locked for the caller, and not being turned off.
    Task<bool> IsActiveAsync();

    // Payroll settings for the screen, with the debit account blanked in
    // support view.
    Task<PayrollSettingsDto> GetSettingsAsync();
}
