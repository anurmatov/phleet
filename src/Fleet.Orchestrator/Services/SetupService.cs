using System.Net;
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
/// Telegram credential validation.
/// Every .env write goes through <see cref="EnvFile"/>, which holds the one write lock.
/// </summary>
public sealed class SetupService : Fleet.Orchestrator.Application.ITelegramSetup
{
    bool Fleet.Orchestrator.Application.ITelegramSetup.IsConfigured => GetStatus().Telegram.Configured;
    long? Fleet.Orchestrator.Application.ITelegramSetup.OwnerUserId => GetTelegramUserId();
    Task<bool> Fleet.Orchestrator.Application.ITelegramSetup.IsServiceRunningAsync(CancellationToken ct) =>
        IsTelegramServiceRunningAsync(ct);

    /// <summary>fleet-telegram, as every agent's MCP configuration names it.</summary>
    internal const string TelegramServiceUrl = "http://fleet-telegram:3800";
    internal const string PlaywrightServiceUrl = "http://fleet-playwright:3200";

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

        var githubConfigured = GitHubConnections.HasConnections(_envFilePath);

        return new SetupStatusDto(
            new TelegramStatusDto(telegramConfigured, groupEnabled),
            new GitHubStatusDto(githubConfigured),
            chatAvailable,
            providers, _usageReadiness.Enabled);
    }

    /// <summary>Setup status plus reachability for optional services.</summary>
    public async Task<SetupStatusDto> GetStatusAsync(CancellationToken ct)
    {
        var status = GetStatus();
        var telegram = status.Telegram.Configured ? IsTelegramServiceRunningAsync(ct) : Task.FromResult(false);
        var playwright = IsPlaywrightAvailableAsync(ct);
        await Task.WhenAll(telegram, playwright);
        return status with
        {
            Telegram = status.Telegram with { ServiceRunning = status.Telegram.Configured ? await telegram : null },
            PlaywrightAvailable = await playwright,
        };
    }

    internal Func<HttpMessageHandler> PlaywrightProbeHandler { get; set; } =
        () => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };

    private async Task<bool> IsPlaywrightAvailableAsync(CancellationToken ct)
    {
        using var http = new HttpClient(PlaywrightProbeHandler()) { Timeout = TimeSpan.FromSeconds(2) };
        // The bundled Playwright MCP responds 400 "Invalid request" on /health without a session.
        // Like its Compose port check, this probes reachability without opening a browser.
        return await ProbeHealthAsync(http, PlaywrightServiceUrl, ct, HttpStatusCode.BadRequest);
    }

    /// <summary>The handler the fleet-telegram probe sends through; tests replace it.</summary>
    internal Func<HttpMessageHandler> TelegramProbeHandler { get; set; } = CreateTelegramHandler;

    /// <summary>fleet-telegram answers its health check within two seconds.</summary>
    public async Task<bool> IsTelegramServiceRunningAsync(CancellationToken ct)
    {
        using var http = new HttpClient(TelegramProbeHandler()) { Timeout = TimeSpan.FromSeconds(2) };
        return await ProbeHealthAsync(http, TelegramServiceUrl, ct);
    }

    /// <summary>A 2xx or the service's known reachability status from <c>/health</c>.</summary>
    internal static async Task<bool> ProbeHealthAsync(HttpClient http, string baseUrl, CancellationToken ct, HttpStatusCode? reachableStatus = null)
    {
        try
        {
            using var response = await http.GetAsync(baseUrl.TrimEnd('/') + "/health", ct);
            return response.IsSuccessStatusCode || response.StatusCode == reachableStatus;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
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

        var githubConfigured = GitHubConnections.HasConnections(_envFilePath);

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
                null, null, null));
    }

    public async Task UpdateTelegramLastValidatedAsync()
    {
        const string key = "TELEGRAM_LAST_VALIDATED_UTC";
        try
        {
            await AtomicWriteEnvAsync(new Dictionary<string, string>
            {
                [key] = DateTime.UtcNow.ToString("O")
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write the Telegram validation timestamp");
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
        using var http = new HttpClient(CreateTelegramHandler()) { Timeout = TimeSpan.FromSeconds(5) };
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

    internal async Task<bool> IsConfiguredTelegramBotAsync(long botId, CancellationToken ct)
    {
        var env = EnvFile.ReadOrThrow(_envFilePath);
        bool Matches(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;
            var value = token.AsSpan().Trim();
            var colon = value.IndexOf(':');
            return colon > 0 && long.TryParse(value[..colon], out var id) && id == botId;
        }

        if (Matches(env.GetValueOrDefault(CtoTokenKey)) || Matches(env.GetValueOrDefault(NotifierTokenKey))
            || Matches(_credentialsReader.Get(CtoTokenKey)) || Matches(_credentialsReader.Get(NotifierTokenKey)))
            return true;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        if (db is null) return false;
        var agents = await db.Agents.AsNoTracking().Include(a => a.EnvRefs).ToListAsync(ct);
        return agents.Any(a => Matches(JournalGrants.ResolveBotToken(a, env)));
    }

    // The token is in the URL. A direct client has no factory loggers; disable HTTP request activities too.
    internal static SocketsHttpHandler CreateTelegramHandler() => new()
    {
        ActivityHeadersPropagator = null, AllowAutoRedirect = false, UseCookies = false,
    };

    internal static bool IsBotTokenFormat(string token) =>
        Regex.IsMatch(token, @"^\d{5,}:[A-Za-z0-9_-]{35,}$");

    internal static async Task<(bool ok, Bot? info, string? error)> CallTelegramGetMeAsync(
        HttpClient http, string token, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync($"https://api.telegram.org/bot{token}/getMe", ct);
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
    bool UsageEnabled = false,
    bool PlaywrightAvailable = false);
/// <param name="ServiceRunning">Whether fleet-telegram answers; only reported once its tokens are saved (#804).</param>
public sealed record TelegramStatusDto(bool Configured, bool GroupChatEnabled, bool? ServiceRunning = null);
public sealed record GitHubStatusDto(bool Configured);
public sealed record ProvidersStatusDto(
    ProviderAuthStatusDto Claude,
    ProviderAuthStatusDto Codex,
    ProviderAuthStatusDto Gemini,
    IReadOnlyList<CredentialProfileStatusDto>? Profiles = null)
{
    public static readonly ProvidersStatusDto None = new(
        ProviderAuthStatusDto.Disconnected,
        ProviderAuthStatusDto.Disconnected,
        ProviderAuthStatusDto.Disconnected);
}
/// <summary>A named credential profile's login (#817), beside the provider's default.</summary>
public sealed record CredentialProfileStatusDto(string Provider, string Profile, bool Connected, bool Expired, DateTime? ExpiresAt);

public sealed record ProviderAuthStatusDto(bool Connected, bool Expired, DateTime? ExpiresAt)
{
    public static readonly ProviderAuthStatusDto Disconnected = new(false, false, null);
}

public sealed record TelegramSetupRequest(
    string? CtoBotToken,
    string? NotifierBotToken,
    string? GroupChatId,
    string? UserId);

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
