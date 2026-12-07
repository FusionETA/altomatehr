using AltomateHR.Api.Common;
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
//
// Support mode is the one exception, and only for reads marked
// [SupportCanView]: they run, with the figures still sealed, so support can
// see the runs, who is in them and the settings without seeing a number.
// Everything else answers support 403 "payroll_support_view_only" — not a
// 423, since no password of theirs would ever open it.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresUnlockedVaultAttribute() : TypeFilterAttribute(typeof(Filter))
{
    private sealed class Filter(IPayrollVaultService vault, ICurrentUser currentUser) : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (await vault.IsLockedForCallerAsync())
            {
                if (currentUser.IsSupport && !await vault.IsTurningOffAsync())
                {
                    if (context.ActionDescriptor.EndpointMetadata.OfType<SupportCanViewAttribute>().Any())
                    {
                        await next();
                        return;
                    }

                    context.Result = new ObjectResult(new
                    {
                        error = "Support can view this company's payroll with the figures hidden, but can't change it or download from it. "
                            + "Its own admins and owners can.",
                        code = "payroll_support_view_only",
                    })
                    { StatusCode = StatusCodes.Status403Forbidden };
                    return;
                }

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
