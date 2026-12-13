namespace Fleet.Temporal.Configuration;

public class AuthTokenRefreshOptions
{
    public const string Section = "AuthTokenRefresh";

    public string ClaudeClientId { get; set; } = "";
    public string CodexClientId { get; set; } = "";

    // Optional Gemini installed-app OAuth identifiers; defaults are in appsettings.json.
    public string GeminiClientId { get; set; } = "";
    public string GeminiClientSecret { get; set; } = "";
}
