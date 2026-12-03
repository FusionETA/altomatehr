using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Auth;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AltomateHR.Api.Modules.PayrollVault;

// On an action that can unlock keys (the Unlock box, recovery, turning on,
// "open my payslips"): after it succeeds, hand the browser this session's
// vault-session cookie at once, so a deploy in the next few minutes doesn't
// cost a password prompt (otherwise it would arrive with the next
// /auth/refresh). HTTP only — the cookie is an HTTP concern.
[AttributeUsage(AttributeTargets.Method)]
public sealed class SetsVaultSessionCookieAttribute : ActionFilterAttribute
{
    public override void OnActionExecuted(ActionExecutedContext context)
    {
        if (context.Exception is not null) return;
        var http = context.HttpContext;
        // The response isn't written yet: read the status from the result.
        var status = (context.Result as Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)?.StatusCode ?? 200;
        if (status is < 200 or >= 300) return;

        var sessionId = http.RequestServices.GetRequiredService<ICurrentUser>().SessionId;
        if (sessionId is null) return;
        if (http.RequestServices.GetRequiredService<IVaultKeyStore>().SecretFor(sessionId) is { } secret)
            SessionCarrierCookie.Set(http, secret);
    }
}
