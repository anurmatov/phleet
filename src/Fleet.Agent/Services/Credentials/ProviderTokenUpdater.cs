using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Shared;
using Microsoft.Extensions.Logging;

namespace Fleet.Agent.Services.Credentials;

/// <summary>
/// Applies an OAuth token broadcast to this agent's own provider: writes the new token into the
/// provider CLI's credential file (claude, codex or gemini, each in its own format) and restarts
/// the provider process so it reads it. A broadcast for another provider, and one for an agent
/// that holds no provider credential (a local Claude model, a hosted Codex provider), changes nothing.
/// </summary>
internal sealed class ProviderTokenUpdater(AgentOptions agentConfig, IAgentExecutor executor, ILogger logger)
{
    private readonly AgentOptions _agentConfig = agentConfig;
    private readonly IAgentExecutor _executor = executor;
    private readonly ILogger _logger = logger;
    private readonly SemaphoreSlim _updateGate = new(1, 1);

    /// <summary>Where a codex token broadcast writes. Settable so tests do not touch the real home.</summary>
    internal string CodexAuthPath { get; set; } = "/root/.codex/auth.json";

    /// <summary>Where a claude token broadcast writes. Settable so tests do not touch the real home.</summary>
    internal string ClaudeCredentialsPath { get; set; } = "/root/.claude/.credentials.json";

    /// <summary>Where a gemini (Antigravity CLI) token broadcast writes. Settable so tests do not touch the real home.</summary>
    internal string GeminiTokenPath { get; set; } = "/root/.gemini/antigravity-cli/antigravity-oauth-token";

    /// <summary>
    /// The persisted generation marker of one credential (#817). Default keeps its existing name;
    /// each named profile counts its own generations, so a switch either way never compares a
    /// profile's generation with the default's.
    /// </summary>
    internal static string GenerationMarkerPath(string credentialPath, string? profile) =>
        profile is null ? credentialPath + ".generation" : $"{credentialPath}.{profile}.generation";

    internal async Task ApplyAsync(string tokenJson)
    {
        var shared = JsonNode.Parse(tokenJson);
        var newAccessToken = shared?["accessToken"]?.GetValue<string>();
        var newRefreshToken = shared?["refreshToken"]?.GetValue<string>();
        var newExpiresAt = shared?["expiresAt"]?.GetValue<long>();
        if (newAccessToken is null || newExpiresAt is null)
        {
            _logger.LogWarning("Invalid token update payload");
            return;
        }

        // Route by provider — default to "claude" for backward compat with old broadcasts
        var provider = shared?["provider"]?.GetValue<string>() ?? "claude";
        var agentProvider = _agentConfig.Provider.ToLowerInvariant();

        if (!provider.Equals(agentProvider, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                "Token update for provider '{Provider}' ignored — this agent uses '{AgentProvider}'",
                provider, agentProvider);
            return;
        }

        // Hosted/local models must not acquire credentials as a side effect of a broadcast.
        if (agentProvider == "codex" && _agentConfig.HostedProvider)
        {
            _logger.LogDebug("Codex token update ignored — this agent routes to a hosted provider");
            return;
        }
        if (ClaudeLocalModel.IsEnabled(agentProvider, _agentConfig.AnthropicBaseUrl))
        {
            _logger.LogInformation("Claude token update ignored — local model mode");
            return;
        }

        // #817: a token is for exactly one credential, the default (no profile) or one named profile.
        // A payload for any other is dropped, whichever queue delivered it: a default token still
        // queued from before a switch to a profile, or the other way round.
        var profile = shared?["profile"] is JsonValue profileValue && profileValue.TryGetValue<string>(out var named) ? named : null;
        if (shared?["profile"] is not null && profile is null)
        {
            _logger.LogWarning("Invalid token update profile");
            return;
        }
        if (!string.Equals(profile, _agentConfig.CredentialProfile, StringComparison.Ordinal))
        {
            _logger.LogInformation("Token update for another credential profile ignored");
            return;
        }

        long? generation = null;
        if (shared?["generation"] is { } generationNode)
        {
            if (generationNode is not JsonValue value || !value.TryGetValue<long>(out var parsed) || parsed <= 0)
            {
                _logger.LogWarning("Invalid token update generation");
                return;
            }
            generation = parsed;
        }

        var path = agentProvider switch
        {
            "codex" => CodexAuthPath,
            "gemini" => GeminiTokenPath,
            "claude" => ClaudeCredentialsPath,
            _ => null,
        };
        if (path is null) return;

        await _updateGate.WaitAsync();
        try
        {
            if (!await AcceptGenerationAsync(GenerationMarkerPath(path, _agentConfig.CredentialProfile), generation)) return;

            if (agentProvider == "codex")
                await ApplyCodexTokenUpdateAsync(shared!, newAccessToken, newRefreshToken, newExpiresAt.Value);
            else if (agentProvider == "gemini")
                await ApplyGeminiTokenUpdateAsync(shared!, newAccessToken, newRefreshToken, newExpiresAt.Value);
            else
                await ApplyClaudeTokenUpdateAsync(newAccessToken, newRefreshToken, newExpiresAt.Value);

            if (!await _executor.TryStopProcessAsync())
                _executor.RequestRestart();
        }
        finally
        {
            _updateGate.Release();
        }
    }

    private static async Task<bool> AcceptGenerationAsync(string path, long? generation)
    {
        long previous = 0;
        try
        {
            previous = long.Parse(await File.ReadAllTextAsync(path), NumberStyles.None, CultureInfo.InvariantCulture);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        if (!generation.HasValue) return previous == 0;
        if (generation.Value < previous) return false;
        if (generation.Value > previous)
        {
            // Fence older deliveries before writing credentials. A same-generation retry can
            // finish applying the same payload if the process stopped between the writes.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmpPath = path + ".tmp";
            await File.WriteAllTextAsync(tmpPath, generation.Value.ToString(CultureInfo.InvariantCulture));
            File.Move(tmpPath, path, overwrite: true);
        }
        return true;
    }

    private async Task ApplyClaudeTokenUpdateAsync(string newAccessToken, string? newRefreshToken, long newExpiresAt)
    {
        var credsPath = ClaudeCredentialsPath;

        JsonNode creds;
        if (File.Exists(credsPath))
        {
            creds = JsonNode.Parse(await File.ReadAllTextAsync(credsPath))!;
        }
        else
        {
            _logger.LogInformation("Claude credentials file not found, creating from token update");
            Directory.CreateDirectory(Path.GetDirectoryName(credsPath)!);
            creds = JsonNode.Parse("{}")!;
        }

        var oauth = creds["claudeAiOauth"];
        if (oauth is null)
        {
            oauth = JsonNode.Parse("{}")!;
            creds["claudeAiOauth"] = oauth;
        }

        oauth["accessToken"] = newAccessToken;
        oauth["expiresAt"] = newExpiresAt;
        if (newRefreshToken is not null)
            oauth["refreshToken"] = newRefreshToken;

        var tmpPath = credsPath + ".tmp";
        await File.WriteAllTextAsync(tmpPath, creds!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmpPath, credsPath, overwrite: true);

        _logger.LogInformation("Claude credentials updated, new expiry: {ExpiresAt}", newExpiresAt);
    }

    private async Task ApplyCodexTokenUpdateAsync(JsonNode payload, string newAccessToken, string? newRefreshToken, long newExpiresAt)
    {
        var authPath = CodexAuthPath;

        var newIdToken = payload["idToken"]?.GetValue<string>();
        var newAccountId = payload["accountId"]?.GetValue<string>();

        JsonNode auth;
        if (File.Exists(authPath))
        {
            auth = JsonNode.Parse(await File.ReadAllTextAsync(authPath))!;
        }
        else
        {
            _logger.LogInformation("Codex auth.json not found, creating from token update");
            Directory.CreateDirectory(Path.GetDirectoryName(authPath)!);
            auth = JsonNode.Parse("""{"auth_mode":"chatgpt","OPENAI_API_KEY":null,"tokens":{}}""")!;
        }

        var tokens = auth["tokens"];
        if (tokens is null)
        {
            tokens = JsonNode.Parse("{}")!;
            auth["tokens"] = tokens;
        }

        tokens["access_token"] = newAccessToken;
        if (newRefreshToken is not null)
            tokens["refresh_token"] = newRefreshToken;
        if (newIdToken is not null)
            tokens["id_token"] = newIdToken;
        if (newAccountId is not null)
            tokens["account_id"] = newAccountId;
        auth["last_refresh"] = DateTimeOffset.UtcNow.ToString("O");

        var tmpPath = authPath + ".tmp";
        await File.WriteAllTextAsync(tmpPath, auth.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmpPath, authPath, overwrite: true);

        _logger.LogInformation("Codex auth.json updated, new expiry: {ExpiresAt}", newExpiresAt);
    }

    private async Task ApplyGeminiTokenUpdateAsync(
        JsonNode payload, string newAccessToken, string? newRefreshToken, long newExpiresAt)
    {
        var tokenPath = GeminiTokenPath;

        JsonObject creds;
        if (File.Exists(tokenPath) && JsonNode.Parse(await File.ReadAllTextAsync(tokenPath)) is JsonObject existing)
        {
            creds = existing;
        }
        else
        {
            _logger.LogInformation("Antigravity oauth token file not found, creating from token update");
            Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);
            creds = new JsonObject
            {
                ["auth_method"] = "consumer",
                ["token"] = new JsonObject { ["token_type"] = "Bearer" },
            };
        }

        if (creds["token"] is not JsonObject token)
        {
            token = new JsonObject { ["token_type"] = "Bearer" };
            creds["token"] = token;
        }

        var expiryDto = DateTimeOffset.FromUnixTimeMilliseconds(newExpiresAt).ToUniversalTime();
        var expiresInSeconds = Math.Max(0L, (long)(expiryDto - DateTimeOffset.UtcNow).TotalSeconds);

        token["access_token"] = newAccessToken;
        if (token["token_type"] is null)
            token["token_type"] = "Bearer";
        if (!string.IsNullOrEmpty(newRefreshToken))
            token["refresh_token"] = newRefreshToken;
        token["expiry"] = expiryDto.ToString("O");
        token["expires_in"] = expiresInSeconds;

        if (creds["auth_method"] is null)
            creds["auth_method"] = "consumer";
        if (payload["accountId"]?.GetValue<string>() is { Length: > 0 } email)
            creds["id_token_email"] = email;

        var content = creds.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);
            await WriteCredentialFileAsync(tokenPath, content);
            _logger.LogInformation("Antigravity oauth token updated, new expiry: {Expiry}", expiryDto);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write Antigravity oauth token (path: {Path})", tokenPath);
        }
    }

    // Write credential content to a bind-mounted file via copy-then-delete.
    // File.Move / rename(2) fails with EBUSY on Docker bind-mount targets; writing
    // through an open file descriptor (File.Copy overwrite) succeeds because it
    // opens the existing inode for writing rather than replacing the directory entry.
    internal static async Task WriteCredentialFileAsync(string finalPath, string content)
    {
        var tmpPath = finalPath + ".tmp";
        await File.WriteAllTextAsync(tmpPath, content);
        try
        {
            File.Copy(tmpPath, finalPath, overwrite: true);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(finalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            try { File.Delete(tmpPath); } catch { }
        }
    }
}
