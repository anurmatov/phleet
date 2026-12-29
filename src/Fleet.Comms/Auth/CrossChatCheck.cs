using System.Text.Json;
using Fleet.Shared;

namespace Fleet.Comms.Auth;

/// <summary>
/// Asks whether an agent may use a tool on conversations that are not its own (#986). The
/// orchestrator owns both permissions, so every use asks it and no answer is remembered.
/// </summary>
public interface ICrossChatCheck
{
    /// <summary>Null when it may; otherwise why not. <see cref="Unavailable"/> when nobody could say.</summary>
    Task<string?> RefusalAsync(string agent, string tool, CancellationToken ct);

    public const string Unavailable = "unavailable";
}

/// <summary><see cref="ICrossChatCheck"/> over the orchestrator's <see cref="SignIn.CrossChatPath"/>.</summary>
/// <param name="http">Owned by this instance.</param>
public sealed class OrchestratorCrossChatCheck(
    HttpClient http, string orchestratorUrl, byte[] key, ILogger<OrchestratorCrossChatCheck> logger)
    : ICrossChatCheck, IDisposable
{
    private readonly OrchestratorQuestion _question =
        new(http, orchestratorUrl, SignIn.CrossChatPath, key, "cross-chat check", logger);

    public void Dispose() => _question.Dispose();

    public async Task<string?> RefusalAsync(string agent, string tool, CancellationToken ct)
    {
        using var json = await _question.AskAsync(new { agent, tool }, ct);
        if (json is null) return ICrossChatCheck.Unavailable;
        if (json.RootElement.TryGetProperty("allowed", out var allowed) && allowed.ValueKind == JsonValueKind.True) return null;

        return json.RootElement.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String
            && refusal.GetString() is SignIn.SendNotGranted or SignIn.CrossChatNotAllowed
            ? refusal.GetString()
            : ICrossChatCheck.Unavailable;
    }
}
