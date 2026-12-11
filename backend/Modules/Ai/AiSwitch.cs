namespace AltomateHR.Api.Modules.Ai;

// Master switch for every paid AI call (Gemini, Claude, FAH). `Ai:Enabled` in
// appsettings or the server env (Ai__Enabled=true). Off unless set to true, so
// a missing setting can never start spending tokens.
public static class AiSwitch
{
    public const string OffMessage = "AI features are turned off on this server.";

    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue<bool>("Ai:Enabled");
}
