using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AltomateHR.Api.Modules.PayrollVault;

// On a payroll controller: while the company's Payroll Vault is on and the
// caller hasn't unlocked it this session, every action answers 423 Locked
// (code "payroll_vault_locked") instead of running. A company without the
// vault — every company today — passes straight through.
//
// Machine callers (API keys) never hold an unlocked key, so they are locked
// out of a vault company's payroll too; that is intended.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresUnlockedVaultAttribute() : TypeFilterAttribute(typeof(Filter))
{
    private sealed class Filter(IPayrollVaultService vault) : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (await vault.IsLockedForCallerAsync())
            {
                context.Result = new ObjectResult(new
                {
                    error = "Payroll is locked. Unlock it with your password to continue.",
                    code = "payroll_vault_locked",
                })
                { StatusCode = StatusCodes.Status423Locked };
                return;
            }

            await next();
        }
    }
}
