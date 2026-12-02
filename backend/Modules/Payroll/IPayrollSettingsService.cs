using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

public sealed record PayslipPasswordSaveResult(PayrollSettingsDto? Settings, string? Error);

public interface IPayrollSettingsService
{
    // Never 404s — an org with no row yet gets the statutory defaults, flagged
    // with IsConfigured = false.
    Task<PayrollSettingsDto> GetAsync();

    // The entity form, for payroll code that needs the rules rather than a
    // response shape. Falls back to a transient default instance.
    Task<PayrollSettings> GetEffectiveAsync();

    Task<PayrollSettingsDto> SaveAsync(SavePayrollSettingsDto dto);

    // When payroll here started, for the year-end forms (PayrollSettings.
    // PayrollStartYear/Month). Year and month together, or both null to clear.
    // Default keeps hand-written test doubles compiling.
    Task SetPayrollStartAsync(int? year, int? month) => Task.CompletedTask;

    // Payslip passwords on or off (PayrollSettings.LockPayslips); each
    // employee's own password is PayslipPasswordService's.
    // Not a payroll input, so drafts aren't marked stale. Default keeps
    // hand-written test doubles compiling.
    // Error is a refused save (nothing saved): turning passwords off while
    // the Payroll Vault is on.
    Task<PayslipPasswordSaveResult> SavePayslipPasswordAsync(SavePayslipPasswordDto dto) =>
        throw new NotSupportedException();

    // Turns the Payroll Vault on (PayrollSettings.PayrollVaultEnabled), and
    // payslip passwords with it. Only PayrollVaultService calls this, after it
    // has set up the keys. Default keeps hand-written test doubles compiling.
    Task EnablePayrollVaultAsync() => throw new NotSupportedException();

    // Starts turning the Payroll Vault off (PayrollSettings.
    // PayrollVaultTurningOff); the decrypt job finishes it. Only
    // PayrollVaultService calls this.
    Task StartTurningOffPayrollVaultAsync() => throw new NotSupportedException();
}
