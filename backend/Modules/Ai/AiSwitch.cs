namespace AltomateHR.Api.Modules.Ai;

// Master switch for every paid AI call (Gemini, Claude, FAH). `Ai:Enabled` in
// appsettings or the server env (Ai__Enabled=true). Off unless set to true, so
// a missing setting can never start spending tokens.
public static class AiSwitch
{
    public const string OffMessage = "AI features are turned off on this server.";

    // Lenient: anything but a parseable "true" is off. GetValue<bool> throws on
    // "1"/"yes", and this runs in the AI clients' constructors, so a typo in the
    // env would 500 every claims/documents/payroll/FAH request, not just AI ones.
    public static bool IsEnabled(IConfiguration configuration) =>
        bool.TryParse(configuration["Ai:Enabled"], out var on) && on;
}
