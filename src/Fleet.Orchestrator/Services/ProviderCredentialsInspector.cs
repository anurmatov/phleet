using Fleet.Shared;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Reads host-mounted provider OAuth credential files and reports presence/expiry metadata only.
/// Never returns or logs raw token strings, account identifiers, or file contents.
/// </summary>
public static class ProviderCredentialsInspector
{
    public const string ClaudeFileName = ".claude-credentials.json";
    public const string CodexFileName = ".codex-credentials.json";
    public const string GeminiFileName = ".gemini-credentials.json";

    public static ProvidersStatusDto Inspect(string? baseDir, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            return ProvidersStatusDto.None;

        var now = utcNow ?? DateTime.UtcNow;
        return new ProvidersStatusDto(
            InspectClaude(Path.Combine(baseDir, ClaudeFileName), now),
            InspectCodex(Path.Combine(baseDir, CodexFileName), now),
            InspectGemini(Path.Combine(baseDir, GeminiFileName), now),
            InspectProfiles(baseDir, now));
    }

    /// <summary>One provider's credential file, whichever its location.</summary>
    internal static ProviderAuthStatusDto InspectFile(string provider, string path, DateTime utcNow) => provider switch
    {
        AgentProviders.Codex => InspectCodex(path, utcNow),
        AgentProviders.Gemini => InspectGemini(path, utcNow),
        _ => InspectClaude(path, utcNow),
    };

    /// <summary>
    /// Every named credential profile (#817): regular <c>&lt;slug&gt;.json</c> files under
    /// <c>provider-profiles/&lt;provider&gt;/</c>. Symlinks, backups and temporary files are skipped.
    /// </summary>
    internal static List<CredentialProfileStatusDto> InspectProfiles(string baseDir, DateTime utcNow)
    {
        var profiles = new List<CredentialProfileStatusDto>();
        var root = new DirectoryInfo(Path.Combine(baseDir, CredentialProfiles.DirectoryName));
        if (!root.Exists || root.LinkTarget is not null)
            return profiles;
        foreach (var provider in AgentProviders.All)
        {
            var dir = new DirectoryInfo(Path.Combine(root.FullName, provider));
            if (!dir.Exists || dir.LinkTarget is not null)
                continue;
            foreach (var file in dir.EnumerateFiles("*.json").Where(f => f.LinkTarget is null).OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(file.Name);
                if (!CredentialProfiles.IsValid(name))
                    continue;
                var status = InspectFile(provider, file.FullName, utcNow);
                profiles.Add(new CredentialProfileStatusDto(provider, name, status.Connected, status.Expired, status.ExpiresAt));
            }
        }
        return profiles;
    }

    internal static ProviderAuthStatusDto InspectClaude(string path, DateTime utcNow)
    {
        if (!TryReadRoot(path, out var doc))
            return ProviderAuthStatusDto.Disconnected;

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth)
                || oauth.ValueKind != JsonValueKind.Object)
            {
                return ProviderAuthStatusDto.Disconnected;
            }

            var hasRefresh = HasNonEmptyString(oauth, "refreshToken");
            var hasAccess = HasNonEmptyString(oauth, "accessToken");
            if (!hasRefresh && !hasAccess)
                return ProviderAuthStatusDto.Disconnected;

            DateTime? expiresAt = null;
            if (oauth.TryGetProperty("expiresAt", out var expProp))
            {
                if (expProp.ValueKind == JsonValueKind.Number && expProp.TryGetInt64(out var ms) && ms > 0
                    && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                    expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
                else if (expProp.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(expProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                    expiresAt = dto.UtcDateTime;
            }

            var expired = !hasRefresh && expiresAt is { } exp && exp <= utcNow;
            return new ProviderAuthStatusDto(Connected: true, Expired: expired, ExpiresAt: expiresAt);
        }
    }

    internal static ProviderAuthStatusDto InspectCodex(string path, DateTime utcNow)
    {
        if (!TryReadRoot(path, out var doc))
            return ProviderAuthStatusDto.Disconnected;

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("tokens", out var tokens)
                || tokens.ValueKind != JsonValueKind.Object)
            {
                return ProviderAuthStatusDto.Disconnected;
            }

            var hasRefresh = HasNonEmptyString(tokens, "refresh_token");
            var hasAccess = HasNonEmptyString(tokens, "access_token");
            if (!hasRefresh && !hasAccess)
                return ProviderAuthStatusDto.Disconnected;

            DateTime? expiresAt = TryDecodeJwtExpiry(GetString(tokens, "access_token"))
                ?? TryDecodeJwtExpiry(GetString(tokens, "id_token"));

            var expired = !hasRefresh && expiresAt is { } exp && exp <= utcNow;
            return new ProviderAuthStatusDto(Connected: true, Expired: expired, ExpiresAt: expiresAt);
        }
    }

    internal static ProviderAuthStatusDto InspectGemini(string path, DateTime utcNow)
    {
        if (!TryReadRoot(path, out var doc))
            return ProviderAuthStatusDto.Disconnected;

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("token", out var token)
                || token.ValueKind != JsonValueKind.Object)
            {
                return ProviderAuthStatusDto.Disconnected;
            }

            var hasRefresh = HasNonEmptyString(token, "refresh_token");
            var hasAccess = HasNonEmptyString(token, "access_token");
            if (!hasRefresh && !hasAccess)
                return ProviderAuthStatusDto.Disconnected;

            DateTime? expiresAt = null;
            if (GetString(token, "expiry") is { } raw
                && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            {
                expiresAt = dto.UtcDateTime;
            }

            var expired = !hasRefresh && expiresAt is { } exp && exp <= utcNow;
            return new ProviderAuthStatusDto(Connected: true, Expired: expired, ExpiresAt: expiresAt);
        }
    }

    private static bool TryReadRoot(string path, out JsonDocument doc)
    {
        doc = null!;
        try
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            doc = JsonDocument.Parse(stream);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasNonEmptyString(JsonElement obj, string propertyName) =>
        !string.IsNullOrWhiteSpace(GetString(obj, propertyName));

    private static string? GetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    internal static DateTime? TryDecodeJwtExpiry(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            var pad = payload.Length % 4;
            if (pad == 2) payload += "==";
            else if (pad == 3) payload += "=";
            else if (pad != 0) return null;

            var bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(bytes));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("exp", out var expProp)
                && expProp.ValueKind == JsonValueKind.Number
                && expProp.TryGetInt64(out var seconds)
                && seconds > 0)
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
            }
        }
        catch
        {
            // Ignore malformed JWT payloads — presence of tokens still counts.
        }

        return null;
    }
}
