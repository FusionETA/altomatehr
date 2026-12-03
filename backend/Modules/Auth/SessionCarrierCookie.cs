namespace AltomateHR.Api.Modules.Auth;

// The vault-session cookie: a per-session secret that lets the Payroll
// Vault's unlocked keys survive a server restart (see VaultSessionKey). The
// server keeps it only in memory; the browser keeps it here. Same rules as the
// refresh cookie — httpOnly, Path=/auth (so it only ever travels with
// /auth/refresh), Secure outside development — and it never outlives the
// keys' own 12-hour limit.
public static class SessionCarrierCookie
{
    public const string Name = "ahr_vault_session";

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    public static void Set(HttpContext http, string value) =>
        http.Response.Cookies.Append(Name, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = !http.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment(),
            SameSite = SameSiteMode.Lax,
            Path = "/auth",
            Expires = DateTimeOffset.UtcNow.Add(Lifetime),
        });

    public static void Delete(HttpResponse response) =>
        response.Cookies.Delete(Name, new CookieOptions { Path = "/auth" });

    public static string? Read(HttpRequest request) =>
        request.Cookies.TryGetValue(Name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
}
