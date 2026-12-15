using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Handles post-install setup: reading setup status, atomic .env writes,
/// Telegram/GitHub credential validation.
/// Every .env write goes through <see cref="EnvFile"/>, which holds the one write lock.
/// </summary>
public sealed class SetupService : Fleet.Orchestrator.Application.ITelegramSetup
{
    bool Fleet.Orchestrator.Application.ITelegramSetup.IsConfigured => GetStatus().Telegram.Configured;
    long? Fleet.Orchestrator.Application.ITelegramSetup.OwnerUserId => GetTelegramUserId();

    // Known-weak default values that count as "not configured"
    private static readonly HashSet<string> WeakDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "changeme", "your-secret-token-here", "0", "false",
        "minioadmin", "fleetroot", "fleetpass",
        "123456", "base64-encoded-private-key-here",
    };

    private readonly string _envFilePath;
    private readonly string? _baseDir;
    private readonly IConfiguration _config;
    private readonly DockerService _docker;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SetupService> _logger;
    private readonly ICredentialsReader _credentialsReader;
    private readonly JournalTokenService _journalTokens;
    private readonly UsageReadiness _usageReadiness;

    public SetupService(
        IConfiguration config,
        DockerService docker,
        ContainerProvisioningService provisioning,
        IServiceScopeFactory scopeFactory,
        ILogger<SetupService> logger,
        ICredentialsReader credentialsReader,
        UsageReadiness usageReadiness)
    {
        _config = config;
        _docker = docker;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _credentialsReader = credentialsReader;
        _usageReadiness = usageReadiness;
        var provisioningOpts = ProvisioningOptions.From(config);
        _envFilePath = provisioningOpts.EnvFilePath;
        _baseDir = string.IsNullOrWhiteSpace(provisioningOpts.BaseDir)
            ? Path.GetDirectoryName(_envFilePath)
            : provisioningOpts.BaseDir;
        _journalTokens = new JournalTokenService(config);
    }

    // ── Status ────────────────────────────────────────────────────────────────

    public SetupStatusDto GetStatus()
    {
        var chatAvailable = ChatAgents.IsAvailable(_journalTokens);
        var providers = ProviderCredentialsInspector.Inspect(_baseDir);

        Dictionary<string, string> env;
        try { env = LoadEnvFile(_envFilePath); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read .env at {Path} — returning unconfigured integrations", _envFilePath);
            return new SetupStatusDto(
                new TelegramStatusDto(false, false),
                new GitHubStatusDto(false),
                chatAvailable,
                providers, _usageReadiness.Enabled);
        }

        var telegramConfigured =
            IsConfigured(env, "TELEGRAM_CTO_BOT_TOKEN") &&
            IsConfigured(env, "TELEGRAM_NOTIFIER_BOT_TOKEN");

        var groupEnabled =
            IsConfigured(env, "FLEET_GROUP_CHAT_ID") &&
            env.TryGetValue("FLEET_GROUP_CHAT_ID", out var g) && g != "0";

        var githubConfigured =
            IsConfigured(env, "GITHUB_APP_ID") &&
            IsConfigured(env, "GITHUB_APP_PEM");

        return new SetupStatusDto(
            new TelegramStatusDto(telegramConfigured, groupEnabled),
            new GitHubStatusDto(githubConfigured),
            chatAvailable,
            providers, _usageReadiness.Enabled);
    }

    /// <summary>
    /// Returns rich connection status with masked current values and last-validated timestamps.
    /// </summary>
    public RichConnectionsStatusDto GetRichConnectionsStatus()
    {
        Dictionary<string, string> env;
        try { env = LoadEnvFile(_envFilePath); }
        catch { env = new(); }

        string? Mask(string key, int visibleSuffix = 4)
        {
            if (!env.TryGetValue(key, out var v) || string.IsNullOrEmpty(v)) return null;
            if (v.Length <= visibleSuffix) return new string('•', 3) + v;
            return new string('•', 3) + v[^visibleSuffix..];
        }

        var telegramConfigured =
            IsConfigured(env, "TELEGRAM_CTO_BOT_TOKEN") &&
            IsConfigured(env, "TELEGRAM_NOTIFIER_BOT_TOKEN");

        var githubConfigured =
            IsConfigured(env, "GITHUB_APP_ID") &&
            IsConfigured(env, "GITHUB_APP_PEM");

        DateTime? ParseUtc(string key) =>
            env.TryGetValue(key, out var v) && DateTime.TryParse(v, out var dt) ? dt : null;

        var userId = env.TryGetValue("TELEGRAM_USER_ID", out var uid) && !string.IsNullOrEmpty(uid) ? uid : null;

        return new RichConnectionsStatusDto(
            new RichTelegramStatusDto(
                telegramConfigured,
                IsConfigured(env, "FLEET_GROUP_CHAT_ID"),
                IsConfigured(env, "TELEGRAM_CTO_BOT_TOKEN") ? Mask("TELEGRAM_CTO_BOT_TOKEN") : null,
                IsConfigured(env, "TELEGRAM_NOTIFIER_BOT_TOKEN") ? Mask("TELEGRAM_NOTIFIER_BOT_TOKEN") : null,
                env.TryGetValue("FLEET_GROUP_CHAT_ID", out var gr) && !string.IsNullOrEmpty(gr) ? gr : null,
                userId,
                ParseUtc("TELEGRAM_LAST_VALIDATED_UTC"),
                env.GetValueOrDefault("FLEET_CTO_AGENT")),
            new RichGitHubStatusDto(
                githubConfigured,
                Mask("GITHUB_APP_ID"),
                env.TryGetValue("GITHUB_APP_PEM", out var pem) && !string.IsNullOrEmpty(pem)
                    ? $"•••[{pem.Length} chars]" : null,
                ParseUtc("GITHUB_LAST_VALIDATED_UTC")));
    }

    public async Task UpdateLastValidatedAsync(string provider)
    {
        var key = provider.Equals("github", StringComparison.OrdinalIgnoreCase)
            ? "GITHUB_LAST_VALIDATED_UTC"
            : "TELEGRAM_LAST_VALIDATED_UTC";
        try
        {
            await AtomicWriteEnvAsync(new Dictionary<string, string>
            {
                [key] = DateTime.UtcNow.ToString("O")
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write last-validated timestamp for {Provider}", provider);
        }
    }

    private static readonly HashSet<string> SensitiveKeyPatterns =
        new(StringComparer.OrdinalIgnoreCase) { "KEY", "SECRET", "TOKEN", "PASSWORD", "CREDENTIAL", "PEM" };

    private static bool IsSensitive(string key) =>
        SensitiveKeyPatterns.Any(p => key.Contains(p, StringComparison.OrdinalIgnoreCase));

    private static string MaskValue(string key, string value)
    {
        if (!IsSensitive(key)) return value;
        if (value.Length <= 4) return new string('•', 3);
        return "•••" + value[^4..];
    }

    public async Task<List<EnvVarDto>> GetEnvVarsAsync(IServiceScopeFactory scopeFactory, CancellationToken ct = default)
    {
        Dictionary<string, string> env;
        try { env = LoadEnvFile(_envFilePath); }
        catch { env = new(); }

        // Build used-by map from DB
        var usedBy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var refs = await db.AgentEnvRefs
                .Include(r => r.Agent)
                .ToListAsync(ct);
            foreach (var r in refs)
            {
                if (!usedBy.ContainsKey(r.EnvKeyName)) usedBy[r.EnvKeyName] = [];
                usedBy[r.EnvKeyName].Add(r.Agent.Name);
            }
        }
        catch { /* DB optional */ }

        return env
            .Select(kv =>
            {
                var consumers = usedBy.TryGetValue(kv.Key, out var ub) ? [.. ub] : new List<string>();
                return new EnvVarDto(kv.Key, MaskValue(kv.Key, kv.Value), IsSensitive(kv.Key), consumers);
            })
            .OrderBy(v => v.Key)
            .ToList();
    }

    public async Task SetEnvVarAsync(string key, string value)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(key, @"^[A-Z][A-Z0-9_]*$"))
            throw new ArgumentException($"Key '{key}' must be uppercase letters, digits, and underscores.");

        await AtomicWriteEnvAsync(new Dictionary<string, string> { [key] = value });
    }

    public Task DeleteEnvVarAsync(string key) =>
        EnvFile.EditAsync(_envFilePath, lines => EnvFile.Remove(lines, key));

    public string? RevealEnvVar(string key)
    {
        try
        {
            var env = LoadEnvFile(_envFilePath);
            return env.TryGetValue(key, out var v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Returns the installer's Telegram user ID from TELEGRAM_USER_ID in .env,
    /// or null if the key is absent, empty, or a non-numeric value.
    /// </summary>
    public long? GetTelegramUserId()
    {
        var val = _credentialsReader.Get("TELEGRAM_USER_ID");
        if (!string.IsNullOrWhiteSpace(val) && long.TryParse(val, out var id))
            return id;
        return null;
    }

    // ── Telegram ──────────────────────────────────────────────────────────────

    private const string CtoTokenKey = "TELEGRAM_CTO_BOT_TOKEN";
    private const string NotifierTokenKey = "TELEGRAM_NOTIFIER_BOT_TOKEN";

    private static string? SuppliedToken(string? token) =>
        string.IsNullOrWhiteSpace(token) ? null : token.Trim();

    private static (string? Cto, string? Notifier) ResolveTelegramTokens(
        TelegramSetupRequest req, Dictionary<string, string> env)
    {
        var cto = SuppliedToken(req.CtoBotToken) ?? SuppliedToken(env.GetValueOrDefault(CtoTokenKey));
        var savedNotifier = IsConfigured(env, NotifierTokenKey) ? env[NotifierTokenKey] : null;
        var notifier = SuppliedToken(req.NotifierBotToken) ?? savedNotifier ?? cto;
        return (cto, notifier);
    }

    public async Task SaveTelegramAsync(TelegramSetupRequest req, ConfigService config, CancellationToken ct)
    {
        Dictionary<string, string> before = [];
        await EnvFile.EditAsync(_envFilePath, lines =>
        {
            before = EnvFile.Parse(lines);
            var (cto, notifier) = ResolveTelegramTokens(req, before);
            if (cto is null || !IsBotTokenFormat(cto))
                throw new ArgumentException("A valid CTO bot token is required.");
            if (notifier is null || !IsBotTokenFormat(notifier))
                throw new ArgumentException("Notifier bot token format is invalid.");

            var updates = new Dictionary<string, string>
            {
                [CtoTokenKey] = cto,
                [NotifierTokenKey] = notifier,
            };
            foreach (var (key, id) in new[] { ("FLEET_GROUP_CHAT_ID", req.GroupChatId), ("TELEGRAM_USER_ID", req.UserId) })
            {
                if (id is null) continue;
                var value = id.Trim();
                if (value.Length != 0 && (!Regex.IsMatch(value, @"^-?[0-9]+$") || !long.TryParse(value, out _)))
                    throw new ArgumentException($"{key} must be a numeric ID.");
                updates[key] = value;
            }
            return EnvFile.Upsert(lines, updates);
        }, ct);
        await config.ReloadCoreAsync(before, ct);
    }

    public async Task<TelegramValidateResult> ValidateTelegramAsync(TelegramSetupRequest req, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        return await ValidateTelegramAsync(req, http, ct);
    }

    internal async Task<TelegramValidateResult> ValidateTelegramAsync(
        TelegramSetupRequest req, HttpClient http, CancellationToken ct)
    {
        var env = EnvFile.Read(_envFilePath);
        var (cto, notifier) = ResolveTelegramTokens(req, env);
        if (cto is null || !IsBotTokenFormat(cto))
            return TelegramValidateResult.Fail("cto_token_invalid", "Token format invalid");
        if (notifier is null || !IsBotTokenFormat(notifier))
            return TelegramValidateResult.Fail("notifier_token_invalid", "Token format invalid");

        var (ctoOk, ctoBot, ctoError) = await CallTelegramGetMeAsync(http, cto, ct);
        if (!ctoOk) return TelegramValidateResult.Fail("cto_token_invalid", ctoError ?? "");

        var notifierBot = ctoBot;
        if (notifier != cto)
        {
            var (ok, info, error) = await CallTelegramGetMeAsync(http, notifier, ct);
            if (!ok) return TelegramValidateResult.Fail("notifier_token_invalid", error ?? "");
            notifierBot = info;
        }

        GroupInfo? groupInfo = null;
        var gid = (req.GroupChatId ?? env.GetValueOrDefault("FLEET_GROUP_CHAT_ID"))?.Trim();
        if (gid is { Length: > 0 } && gid != "0")
        {
            if (!Regex.IsMatch(gid, @"^-?[0-9]+$") || !long.TryParse(gid, out _))
                return TelegramValidateResult.Fail("group_chat_invalid", "groupChatId must be a numeric string");

            var (ok, info, error) = await CallTelegramGetChatAsync(http, cto, gid, ct);
            if (!ok) return TelegramValidateResult.Fail("group_chat_invalid", error ?? "");
            groupInfo = info;
        }

        return new TelegramValidateResult(true, ctoBot, notifierBot, groupInfo, [], null);
    }

    // ── GitHub ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes GITHUB_APP_ID and/or GITHUB_APP_PEM to .env directly (bypassing the config API
    /// denylist which intentionally blocks GITHUB_APP_PEM from the general PUT /api/config/values
    /// endpoint). Called by POST /api/setup/github/save — auth-gated by ORCHESTRATOR_AUTH_TOKEN.
    /// </summary>
    public async Task SaveGitHubAsync(string? appId, string? pem)
    {
        var updates = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(appId))
            updates["GITHUB_APP_ID"] = appId;
        if (!string.IsNullOrWhiteSpace(pem))
        {
            // .env files cannot hold multi-line values — base64-encode the PEM.
            // Containers decode it at runtime via gh-auth.sh.
            var trimmed = pem.Trim();
            updates["GITHUB_APP_PEM"] = trimmed.StartsWith("-----BEGIN")
                ? Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(trimmed))
                : trimmed; // already base64-encoded
        }
        if (updates.Count > 0)
            await AtomicWriteEnvAsync(updates);
    }

    public async Task<GitHubValidateResult> ValidateGitHubAsync(
        GitHubSetupRequest req, CancellationToken ct)
    {
        // Step 1: numeric app ID
        if (!Regex.IsMatch(req.AppId ?? "", @"^\d+$"))
            return GitHubValidateResult.Fail("app_id_invalid", "appId must be a numeric string");

        // Step 2: PEM structure
        var pem = req.PrivateKeyPem?.Trim() ?? "";
        if (!pem.StartsWith("-----BEGIN") || !pem.Contains("-----END"))
            return GitHubValidateResult.Fail("pem_invalid", "privateKeyPem must be a valid PEM-encoded RSA private key");

        // Step 3: JWT generation test
        string? jwtForStep4 = null;
        try
        {
            jwtForStep4 = GenerateGitHubJwt(req.AppId!, pem);
        }
        catch (Exception ex)
        {
            return GitHubValidateResult.Fail("pem_invalid", $"Could not parse RSA private key: {ex.Message}");
        }

        // Step 4: best-effort GitHub API call
        string? appName = null;
        var warnings = new List<string>();
        try
        {
            using var http = new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(5);
            http.DefaultRequestHeaders.Add("Authorization", $"Bearer {jwtForStep4}");
            http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            http.DefaultRequestHeaders.Add("User-Agent", "fleet-orchestrator");

            var resp = await http.GetAsync("https://api.github.com/app", ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                appName = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
            }
            else
            {
                return GitHubValidateResult.Fail("app_id_mismatch",
                    $"GitHub API returned {(int)resp.StatusCode} — check App ID and private key");
            }
        }
        catch (Exception ex)
        {
            warnings.Add("github_api_unreachable");
            _logger.LogWarning(ex, "GitHub API call failed during validation — proceeding without app name verification");
        }

        return new GitHubValidateResult(true, req.AppId, appName, warnings, null, null);
    }

    // ── Internals ─────────────────────────────────────────────────────────────

    private async Task AtomicWriteEnvAsync(Dictionary<string, string> updates)
    {
        try
        {
            await EnvFile.EditAsync(_envFilePath, lines => EnvFile.Upsert(lines, updates));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Could not atomically write .env — check disk space and file permissions: {ex.Message}", ex);
        }
    }

    internal static string[] UpsertEnvLines(string[] lines, Dictionary<string, string> updates) =>
        EnvFile.Upsert(lines, updates);

    // ── Telegram API helpers ──────────────────────────────────────────────────

    private static bool IsBotTokenFormat(string token) =>
        Regex.IsMatch(token, @"^\d{5,}:[A-Za-z0-9_-]{35,}$");

    private static async Task<(bool ok, Bot? info, string? error)> CallTelegramGetMeAsync(
        HttpClient http, string token, CancellationToken ct)
    {
        try
        {
            var resp = await http.GetAsync($"https://api.telegram.org/bot{token}/getMe", ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"Telegram returned {(int)resp.StatusCode}");

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var result = doc.RootElement.GetProperty("result");
            var id = result.GetProperty("id").GetInt64();
            var username = result.TryGetProperty("username", out var u) ? u.GetString() : null;
            return (true, new Bot(id, username ?? ""), null);
        }
        catch (TaskCanceledException)
        {
            return (false, null, "Telegram API unreachable (timeout)");
        }
        catch (Exception)
        {
            // HTTP exception messages may include the request URL, which contains the token.
            return (false, null, "Telegram API request failed");
        }
    }

    private static async Task<(bool ok, GroupInfo? info, string? error)> CallTelegramGetChatAsync(
        HttpClient http, string token, string chatId, CancellationToken ct)
    {
        try
        {
            var resp = await http.GetAsync(
                $"https://api.telegram.org/bot{token}/getChat?chat_id={Uri.EscapeDataString(chatId)}", ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"Telegram getChat returned {(int)resp.StatusCode} — CTO bot may not be a member of this group");

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var result = doc.RootElement.GetProperty("result");
            var id = result.GetProperty("id").GetInt64();
            var title = result.TryGetProperty("title", out var t) ? t.GetString() : null;
            return (true, new GroupInfo(id, title ?? ""), null);
        }
        catch (TaskCanceledException)
        {
            return (false, null, "Telegram API unreachable (timeout)");
        }
        catch (Exception)
        {
            // HTTP exception messages may include the request URL, which contains the token.
            return (false, null, "Telegram API request failed");
        }
    }

    // ── GitHub JWT ────────────────────────────────────────────────────────────

    internal static string GenerateGitHubJwt(string appId, string pem)
    {
        using var rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportFromPem(pem);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iat = now - 60,
            exp = now + 60,
            iss = appId,
        }));
        var data = Encoding.ASCII.GetBytes($"{header}.{payload}");
        var sig = rsa.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{Base64UrlEncode(sig)}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ── Env file helpers ──────────────────────────────────────────────────────

    internal static bool IsConfigured(Dictionary<string, string> env, string key) =>
        env.TryGetValue(key, out var val) && !WeakDefaults.Contains(val) && IsValidFormat(key, val);

    private static bool IsValidFormat(string key, string val) => key switch
    {
        _ when key.StartsWith("TELEGRAM_", StringComparison.OrdinalIgnoreCase)
             && key.EndsWith("_BOT_TOKEN", StringComparison.OrdinalIgnoreCase) =>
            Regex.IsMatch(val, @"^\d+:[A-Za-z0-9_-]{35,}$"),
        "GITHUB_APP_ID" =>
            val.All(char.IsDigit) && val.Length >= 5,
        _ => true
    };

    // Throws when the file is there and cannot be read: the callers above say so in their own way.
    private static Dictionary<string, string> LoadEnvFile(string path) => EnvFile.ReadOrThrow(path);
}

// ── DTOs ──────────────────────────────────────────────────────────────────────

public sealed record SetupStatusDto(
    TelegramStatusDto Telegram,
    GitHubStatusDto GitHub,
    bool ChatAvailable = false,
    ProvidersStatusDto? Providers = null,
    bool UsageEnabled = false);
public sealed record TelegramStatusDto(bool Configured, bool GroupChatEnabled);
public sealed record GitHubStatusDto(bool Configured);
public sealed record ProvidersStatusDto(
    ProviderAuthStatusDto Claude,
    ProviderAuthStatusDto Codex,
    ProviderAuthStatusDto Gemini)
{
    public static readonly ProvidersStatusDto None = new(
        ProviderAuthStatusDto.Disconnected,
        ProviderAuthStatusDto.Disconnected,
        ProviderAuthStatusDto.Disconnected);
}
public sealed record ProviderAuthStatusDto(bool Connected, bool Expired, DateTime? ExpiresAt)
{
    public static readonly ProviderAuthStatusDto Disconnected = new(false, false, null);
}

public sealed record TelegramSetupRequest(
    string? CtoBotToken,
    string? NotifierBotToken,
    string? GroupChatId,
    string? UserId);

public sealed record GitHubSetupRequest(
    string? AppId,
    string? PrivateKeyPem);

public sealed record Bot(long Id, string Username);
public sealed record GroupInfo(long Id, string Title);

public sealed record TelegramValidateResult(
    bool Valid,
    Bot? CtoBot,
    Bot? NotifierBot,
    GroupInfo? GroupChat,
    List<string> Warnings,
    string? ErrorCode,
    string? ErrorDetail = null)
{
    public static TelegramValidateResult Fail(string code, string detail) =>
        new(false, null, null, null, [], code, detail);
}

public sealed record GitHubValidateResult(
    bool Valid,
    string? AppId,
    string? AppName,
    List<string> Warnings,
    string? ErrorCode,
    string? ErrorDetail)
{
    public static GitHubValidateResult Fail(string code, string detail) =>
        new(false, null, null, [], code, detail);
}

public sealed record SetupWriteResult(
    bool Success,
    List<string> Written,
    List<string> Restarted,
    List<string> Warnings,
    Dictionary<string, string> RestartErrors,
    string? ErrorCode,
    string? ErrorDetail)
{
    public static SetupWriteResult Fail(string code, string detail) =>
        new(false, [], [], [], [], code, detail);
}

public sealed record RichConnectionsStatusDto(RichTelegramStatusDto Telegram, RichGitHubStatusDto GitHub);

public sealed record RichTelegramStatusDto(
    bool Configured,
    bool GroupChatEnabled,
    string? MaskedCtoBotToken,
    string? MaskedNotifierBotToken,
    string? GroupChatId,
    string? UserId,
    DateTime? LastValidatedUtc,
    string? CtoAgent);

public sealed record RichGitHubStatusDto(
    bool Configured,
    string? MaskedAppId,
    string? MaskedPrivateKey,
    DateTime? LastValidatedUtc);

public sealed record EnvVarDto(string Key, string MaskedValue, bool IsSensitive, List<string> UsedBy);

// ── Sentinel exceptions ───────────────────────────────────────────────────────

public sealed class DbUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);
