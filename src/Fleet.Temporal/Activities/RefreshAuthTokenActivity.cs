using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Shared;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace Fleet.Temporal.Activities;

/// <summary>
/// Temporal activity that checks OAuth token expiry and refreshes directly via HTTP.
/// Supports Claude, Codex, and Gemini providers. No agent delegation needed — avoids the
/// chicken-and-egg problem where an expired token prevents the agent from refreshing.
/// </summary>
public sealed class RefreshAuthTokenActivity
{
    // --- Claude constants ---
    internal string ClaudeCredentialsPath { get; set; } = "/root/.claude/.credentials.json";
    private const string ClaudeTokenEndpoint = "https://platform.claude.com/v1/oauth/token";
    private static readonly TimeSpan ClaudeRefreshThreshold = TimeSpan.FromMinutes(45);

    // --- Codex constants ---
    internal string CodexCredentialsPath { get; set; } = "/root/.codex/auth.json";
    private const string CodexTokenEndpoint = "https://auth.openai.com/oauth/token";
    private static readonly TimeSpan CodexRefreshThreshold = TimeSpan.FromDays(1);

    // --- Gemini (Antigravity CLI) constants ---
    private const string DefaultGeminiCredentialsPath = "/root/.gemini-host/antigravity-oauth-token";
    private const string LegacyGeminiCredentialsPath = "/root/.gemini/oauth_creds.json";
    private const string AgyCliBin = "agy";
    // Google access tokens are valid for 1 hour; refresh 15 minutes before expiry.
    private static readonly TimeSpan GeminiRefreshThreshold = TimeSpan.FromMinutes(15);

    /// <summary>Primary host-mounted Antigravity OAuth token path. Settable for tests.</summary>
    internal string GeminiCredentialsPath { get; set; } = DefaultGeminiCredentialsPath;

    /// <summary>Fallback mount path used by older compose files. Settable for tests.</summary>
    internal string GeminiFallbackCredentialsPath { get; set; } = LegacyGeminiCredentialsPath;

    /// <summary>Where the bridge mounts the named credential profiles (#817). Settable for tests.</summary>
    internal string ProfilesDirectory { get; set; } = CredentialProfiles.BridgeDirectory;

    /// <summary>Where credential generations are ordered (shared with the orchestrator). Settable for tests.</summary>
    internal string StateDirectory { get; set; } = ProviderCredentialOrder.BridgeStateDirectory;

    /// <summary>Runs <c>agy usage --json</c> against an isolated working HOME to trigger native OAuth refresh.</summary>
    internal Func<string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>> AgyRefreshRunner { get; set; } = RunAgyUsageAsync;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<RefreshAuthTokenActivity> _logger;
    private readonly AuthTokenRefreshOptions _opts;

    public RefreshAuthTokenActivity(
        IHttpClientFactory httpClientFactory,
        IOptions<AuthTokenRefreshOptions> opts,
        ILogger<RefreshAuthTokenActivity> logger)
    {
        _httpClientFactory = httpClientFactory;
        _opts = opts.Value;
        _logger = logger;
    }

    /// <summary>
    /// The pre-#817 activity: refreshes the default credential and returns the token to the workflow.
    /// Kept, unchanged in name and signature, so histories that recorded it replay. New runs use
    /// <see cref="RefreshAndBroadcastTokenActivity"/>, which keeps token bytes out of history.
    /// </summary>
    [Activity]
    public Task<AgentTokenResult> CheckAndRefreshAsync(string provider = "claude", bool forceRefresh = false) =>
        RefreshForAsync(provider, null, forceRefresh, ActivityExecutionContext.Current.CancellationToken);

    /// <summary>
    /// The valid named profiles of <paramref name="provider"/>, by name: regular <c>&lt;slug&gt;.json</c>
    /// files under <see cref="ProfilesDirectory"/>. Symlinks, backups and temporary files are skipped.
    /// </summary>
    [Activity]
    public Task<string[]> ListCredentialProfilesAsync(string provider)
    {
        var dir = Path.Combine(ProfilesDirectory, NormalizeProvider(provider));
        if (!Directory.Exists(dir) || new DirectoryInfo(dir).LinkTarget is not null)
            return Task.FromResult(Array.Empty<string>());
        var profiles = new DirectoryInfo(dir).EnumerateFiles("*.json")
            .Where(f => f.LinkTarget is null)
            .Select(f => Path.GetFileNameWithoutExtension(f.Name))
            .Where(CredentialProfiles.IsValid)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return Task.FromResult(profiles);
    }

    /// <summary>
    /// Checks and, when due, refreshes one credential: the default (<paramref name="profile"/> null)
    /// or a named profile. Generations are ordered per credential. Throws a categorized
    /// <see cref="ApplicationFailureException"/>, never an upstream body.
    /// </summary>
    internal async Task<AgentTokenResult> RefreshForAsync(string provider, string? profile, bool forceRefresh, CancellationToken ct)
    {
        try
        {
            var normalized = NormalizeProvider(provider);
            var target = profile is null ? this : ForProfile(normalized, profile);
            return await ProviderCredentialOrder.RunAsync(StateDirectory,
                normalized, async next =>
                {
                    // A crash may leave a gap but can never reuse a generation.
                    var generation = next();
                    var result = await target.CheckAndRefreshAsync(provider, forceRefresh, ct);
                    return result.Refreshed ? result with { Generation = generation } : result;
                }, ct, profile);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Neither Temporal failure history nor worker logs should carry upstream bodies.
            throw new ApplicationFailureException(TokenRefreshFailure.Categorize(ex.Message),
                nonRetryable: ex is ApplicationFailureException { NonRetryable: true });
        }
    }

    /// <summary>
    /// A copy of this activity that reads and writes a named profile's file instead of the default
    /// credential, refusing a missing file or a symlink. The default paths are never touched.
    /// </summary>
    private RefreshAuthTokenActivity ForProfile(string provider, string profile)
    {
        var path = CredentialProfiles.PathUnder(ProfilesDirectory, provider, profile);
        if (!File.Exists(path))
            throw new InvalidOperationException($"Credential profile file not found for {provider}/{profile}");
        if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget is not null)
            throw new InvalidOperationException($"Credential profile {provider}/{profile} is a symlink");
        return new RefreshAuthTokenActivity(_httpClientFactory, Options.Create(_opts), _logger)
        {
            ClaudeCredentialsPath = path,
            CodexCredentialsPath = path,
            GeminiCredentialsPath = path,
            GeminiFallbackCredentialsPath = path,
            AgyRefreshRunner = AgyRefreshRunner,
            ProfilesDirectory = ProfilesDirectory,
            StateDirectory = StateDirectory,
            ReplaceFiles = true,
        };
    }

    private static string NormalizeProvider(string provider) => provider.ToLowerInvariant() switch
    {
        "codex" => "codex",
        "gemini" => "gemini",
        _ => "claude",
    };

    internal async Task<AgentTokenResult> CheckAndRefreshAsync(string provider, bool forceRefresh, CancellationToken ct)
    {
        return NormalizeProvider(provider) switch
        {
            "codex" => await RefreshCodexAsync(ct, forceRefresh),
            "gemini" => await RefreshGeminiAsync(ct, forceRefresh),
            _ => await RefreshClaudeAsync(ct, forceRefresh),
        };
    }

    /// <summary>
    /// #817: a named profile lives in a mounted directory, not a single-file bind mount, so its file
    /// and backup are replaced atomically at 0600 and never written through a symlink.
    /// </summary>
    internal bool ReplaceFiles { get; init; }

    private async Task WritePrivateCredentialAsync(string path, string content, CancellationToken ct)
    {
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (ReplaceFiles)
        {
            if (new FileInfo(path).LinkTarget is not null)
                throw new InvalidOperationException("Refusing to write a credential through a symlink.");
            var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            var create = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows()) create.UnixCreateMode = mode;
            try
            {
                await using (var replacement = new FileStream(tmp, create))
                {
                    await replacement.WriteAsync(Encoding.UTF8.GetBytes(content), ct);
                    replacement.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            return;
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = mode;

        // Do not replace the inode: Docker single-file bind mounts keep reading it.
        await using var file = new FileStream(path, options);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file.SafeFileHandle, mode);
        var bytes = Encoding.UTF8.GetBytes(content);
        await file.WriteAsync(bytes, ct);
        file.SetLength(bytes.Length);
    }

    // -------------------------------------------------------------------------
    // Claude
    // -------------------------------------------------------------------------

    private async Task<AgentTokenResult> RefreshClaudeAsync(CancellationToken ct, bool forceRefresh = false)
    {
        if (!File.Exists(ClaudeCredentialsPath))
            throw new InvalidOperationException($"Credentials file not found at {ClaudeCredentialsPath}");

        var json = await File.ReadAllTextAsync(ClaudeCredentialsPath, ct);
        var creds = JsonNode.Parse(json)
            ?? throw new InvalidOperationException("Failed to parse Claude credentials JSON");

        var oauth = creds["claudeAiOauth"]
            ?? throw new InvalidOperationException("No claudeAiOauth section in credentials");

        var expiresAt = oauth["expiresAt"]?.GetValue<long>()
            ?? throw new InvalidOperationException("Missing expiresAt in credentials");

        var refreshToken = oauth["refreshToken"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Missing refreshToken in credentials");

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var expiresInMs = expiresAt - nowMs;

        if (!forceRefresh && expiresInMs > ClaudeRefreshThreshold.TotalMilliseconds)
        {
            _logger.LogInformation(
                "Claude token still valid for {Minutes:F0} minutes, no refresh needed",
                expiresInMs / 60_000.0);
            return new AgentTokenResult(Refreshed: false, Provider: "claude");
        }

        if (forceRefresh)
            _logger.LogInformation("Force-refreshing Claude token (remaining: {Minutes:F0} minutes)", expiresInMs / 60_000.0);

        _logger.LogInformation(
            "Claude token expires in {Minutes:F0} minutes (threshold: {Threshold}m), refreshing",
            expiresInMs / 60_000.0, ClaudeRefreshThreshold.TotalMinutes);

        await WritePrivateCredentialAsync(ClaudeCredentialsPath + ".backup.json", json, ct);

        using var client = _httpClientFactory.CreateClient();
        var requestContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = _opts.ClaudeClientId,
            ["refresh_token"] = refreshToken,
        });

        var response = await client.PostAsync(ClaudeTokenEndpoint, requestContent, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException(
                $"Claude token refresh failed with {response.StatusCode}: {body}");
        }

        var responseJson = await response.Content.ReadAsStringAsync(ct);
        var tokenResponse = JsonNode.Parse(responseJson);

        var newAccessToken = tokenResponse?["access_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Missing access_token in Claude refresh response");
        var newRefreshToken = tokenResponse?["refresh_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Missing refresh_token in Claude refresh response");
        var expiresIn = tokenResponse?["expires_in"]?.GetValue<long>()
            ?? throw new InvalidOperationException("Missing expires_in in Claude refresh response");

        var newExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + expiresIn * 1000;

        oauth["accessToken"] = newAccessToken;
        oauth["refreshToken"] = newRefreshToken;
        oauth["expiresAt"] = newExpiresAt;

        await WritePrivateCredentialAsync(ClaudeCredentialsPath,
            creds.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);

        var scopes = oauth["scopes"]?.AsArray()
            .Select(s => s?.GetValue<string>())
            .Where(s => s is not null)
            .Cast<string>()
            .ToArray();
        var subscriptionType = oauth["subscriptionType"]?.GetValue<string>();
        var rateLimitTier = oauth["rateLimitTier"]?.GetValue<string>();

        _logger.LogInformation("Claude token refreshed, new expiry in {ExpiresIn}s", expiresIn);

        return new AgentTokenResult(
            Refreshed: true,
            Provider: "claude",
            AccessToken: newAccessToken,
            RefreshToken: newRefreshToken,
            ExpiresAt: newExpiresAt,
            Scopes: scopes,
            SubscriptionType: subscriptionType,
            RateLimitTier: rateLimitTier);
    }

    // -------------------------------------------------------------------------
    // Codex
    // -------------------------------------------------------------------------

    private async Task<AgentTokenResult> RefreshCodexAsync(CancellationToken ct, bool forceRefresh = false)
    {
        if (!File.Exists(CodexCredentialsPath))
            throw new InvalidOperationException($"Codex credentials file not found at {CodexCredentialsPath}");

        var json = await File.ReadAllTextAsync(CodexCredentialsPath, ct);
        var auth = JsonNode.Parse(json)
            ?? throw new InvalidOperationException("Failed to parse Codex auth.json");

        var tokens = auth["tokens"]
            ?? throw new InvalidOperationException("No tokens section in Codex auth.json");

        var accessToken = tokens["access_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Missing tokens.access_token in Codex auth.json");

        var refreshToken = tokens["refresh_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Missing tokens.refresh_token in Codex auth.json");

        var accountId = tokens["account_id"]?.GetValue<string>();
        var existingIdToken = tokens["id_token"]?.GetValue<string>();

        // Decode JWT exp claim (Unix seconds) to determine remaining validity
        long expSeconds;
        try
        {
            expSeconds = DecodeJwtExpiry(accessToken);
        }
        catch (Exception)
        {
            _logger.LogWarning("Could not decode Codex access_token JWT exp claim — refreshing unconditionally");
            expSeconds = 0;
        }

        var nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var remainingSeconds = expSeconds - nowSeconds;

        if (!forceRefresh && remainingSeconds > CodexRefreshThreshold.TotalSeconds)
        {
            _logger.LogInformation(
                "Codex token still valid for {Days:F1} days, no refresh needed",
                remainingSeconds / 86400.0);
            return new AgentTokenResult(Refreshed: false, Provider: "codex");
        }

        if (forceRefresh)
            _logger.LogInformation("Force-refreshing Codex token (remaining: {Days:F1} days)", remainingSeconds / 86400.0);

        _logger.LogInformation(
            "Codex token expires in {Days:F1} days (threshold: {Threshold}d), refreshing",
            remainingSeconds / 86400.0, CodexRefreshThreshold.TotalDays);

        await WritePrivateCredentialAsync(CodexCredentialsPath + ".backup.json", json, ct);

        using var client = _httpClientFactory.CreateClient();
        var requestContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = _opts.CodexClientId,
            ["refresh_token"] = refreshToken,
        });

        var response = await client.PostAsync(CodexTokenEndpoint, requestContent, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            // 401 = refresh token revoked — not retryable, requires manual re-login
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                throw new ApplicationFailureException(
                    $"Codex refresh token revoked (401). Manual re-login required via `codex login` on host machine. Body: {body}",
                    nonRetryable: true);

            throw new InvalidOperationException(
                $"Codex token refresh failed with {response.StatusCode}: {body}");
        }

        var responseJson = await response.Content.ReadAsStringAsync(ct);
        var tokenResponse = JsonNode.Parse(responseJson);

        var newAccessToken = tokenResponse?["access_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Missing access_token in Codex refresh response");
        var newRefreshToken = tokenResponse?["refresh_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Missing refresh_token in Codex refresh response");
        var newIdToken = tokenResponse?["id_token"]?.GetValue<string>() ?? existingIdToken;

        // Decode new expiry for broadcast
        long newExpSeconds;
        try { newExpSeconds = DecodeJwtExpiry(newAccessToken); }
        catch { newExpSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (int)TimeSpan.FromDays(10).TotalSeconds; }

        var newExpiresAt = newExpSeconds * 1000L; // convert to milliseconds for broadcast consistency

        // Update auth.json in place, preserving auth_mode, OPENAI_API_KEY, account_id
        tokens["access_token"] = newAccessToken;
        tokens["refresh_token"] = newRefreshToken;
        if (newIdToken is not null)
            tokens["id_token"] = newIdToken;
        auth["last_refresh"] = DateTimeOffset.UtcNow.ToString("O");

        await WritePrivateCredentialAsync(CodexCredentialsPath,
            auth.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);

        _logger.LogInformation("Codex token refreshed, new expiry: {Expiry}",
            DateTimeOffset.FromUnixTimeSeconds(newExpSeconds));

        return new AgentTokenResult(
            Refreshed: true,
            Provider: "codex",
            AccessToken: newAccessToken,
            RefreshToken: newRefreshToken,
            ExpiresAt: newExpiresAt,
            IdToken: newIdToken,
            AccountId: accountId);
    }

    // -------------------------------------------------------------------------
    // Gemini (Antigravity CLI)
    // -------------------------------------------------------------------------

    private async Task<AgentTokenResult> RefreshGeminiAsync(CancellationToken ct, bool forceRefresh = false)
    {
        var sourcePath = File.Exists(GeminiCredentialsPath)
            ? GeminiCredentialsPath
            : File.Exists(GeminiFallbackCredentialsPath)
                ? GeminiFallbackCredentialsPath
                : throw new InvalidOperationException(
                    $"Antigravity credentials file not found at {GeminiCredentialsPath}");

        var json = await File.ReadAllTextAsync(sourcePath, ct);
        var creds = JsonNode.Parse(json) as JsonObject
            ?? throw new InvalidOperationException("Failed to parse Antigravity OAuth token JSON");

        var token = creds["token"] as JsonObject
            ?? throw new InvalidOperationException("Missing token object in Antigravity OAuth token file");

        var existingRefreshToken = token["refresh_token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(existingRefreshToken))
            throw new InvalidOperationException("Missing token.refresh_token in Antigravity OAuth token file");

        var email = creds["id_token_email"]?.GetValue<string>();
        var expiryRaw = token["expiry"]?.GetValue<string>();
        var remaining = TimeSpan.Zero;
        if (!string.IsNullOrWhiteSpace(expiryRaw) &&
            DateTimeOffset.TryParse(expiryRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiryDto))
        {
            remaining = expiryDto - DateTimeOffset.UtcNow;
        }

        if (!forceRefresh && remaining > GeminiRefreshThreshold)
        {
            _logger.LogInformation(
                "Gemini (Antigravity) token still valid for {Minutes:F0} minutes, no refresh needed",
                remaining.TotalMinutes);
            return new AgentTokenResult(Refreshed: false, Provider: "gemini");
        }

        if (forceRefresh)
            _logger.LogInformation("Force-refreshing Gemini (Antigravity) token (remaining: {Minutes:F0} minutes)", remaining.TotalMinutes);
        else
            _logger.LogInformation(
                "Gemini (Antigravity) token expires in {Minutes:F0} minutes (threshold: {Threshold}m), refreshing via agy",
                remaining.TotalMinutes, GeminiRefreshThreshold.TotalMinutes);

        // Work inside an isolated temp HOME so agy's atomic rename never hits EBUSY on a Docker
        // single-file bind mount, and force expiry into the past so agy always refreshes now.
        var workHome = Directory.CreateTempSubdirectory("agy-refresh-").FullName;
        var cliDir = Path.Combine(workHome, ".gemini", "antigravity-cli");
        var cfgDir = Path.Combine(workHome, ".gemini", "config");
        var workTokenPath = Path.Combine(cliDir, "antigravity-oauth-token");

        try
        {
            Directory.CreateDirectory(cliDir);
            Directory.CreateDirectory(cfgDir);

            await File.WriteAllTextAsync(
                Path.Combine(cfgDir, "config.json"),
                """{"userSettings":{"useAiCredits":false}}""" + "\n", ct);
            await File.WriteAllTextAsync(
                Path.Combine(cliDir, "settings.json"),
                """{"useG1Credits":false}""" + "\n", ct);

            var workingCreds = creds.DeepClone().AsObject();
            workingCreds["token"]!.AsObject()["expiry"] = "1970-01-01T00:00:00Z";
            await WritePrivateCredentialAsync(
                workTokenPath,
                workingCreds.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);

            var (exitCode, stdout, stderr) = await AgyRefreshRunner(workHome, ct);
            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                if (IsRevokedAuthOutput(detail))
                {
                    throw new ApplicationFailureException(
                        $"Antigravity refresh token rejected or signed out (exit {exitCode}). " +
                        $"Re-login via `agy login --no-browser` and update .gemini-credentials.json. Detail: {Truncate(detail, 400)}",
                        nonRetryable: true);
                }

                throw new InvalidOperationException(
                    $"Antigravity token refresh via `agy usage --json` failed (exit {exitCode}): {Truncate(detail, 400)}");
            }

            if (!File.Exists(workTokenPath))
                throw new InvalidOperationException("Antigravity CLI removed the working token file during refresh");

            var updatedJson = await File.ReadAllTextAsync(workTokenPath, ct);
            var updatedCreds = JsonNode.Parse(updatedJson) as JsonObject
                ?? throw new InvalidOperationException("Failed to parse refreshed Antigravity OAuth token JSON");
            var updatedToken = updatedCreds["token"] as JsonObject
                ?? throw new InvalidOperationException("Missing token object in refreshed Antigravity OAuth token file");

            var newAccessToken = updatedToken["access_token"]?.GetValue<string>()
                ?? throw new InvalidOperationException("Missing token.access_token after Antigravity refresh");
            var newRefreshToken = updatedToken["refresh_token"]?.GetValue<string>() ?? existingRefreshToken;
            var newExpiryRaw = updatedToken["expiry"]?.GetValue<string>()
                ?? throw new InvalidOperationException("Missing token.expiry after Antigravity refresh");

            if (!DateTimeOffset.TryParse(newExpiryRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var newExpiryDto))
                throw new InvalidOperationException($"Unparseable token.expiry '{newExpiryRaw}' after Antigravity refresh");

            if (newExpiryDto <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException(
                    $"Antigravity token was not refreshed (expiry is still {newExpiryRaw}).");

            var newExpiresAtMs = newExpiryDto.ToUnixTimeMilliseconds();
            var updatedEmail = updatedCreds["id_token_email"]?.GetValue<string>() ?? email;

            try { await WritePrivateCredentialAsync(sourcePath + ".backup.json", json, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not write backup beside {Path}", sourcePath);
            }

            await WritePrivateCredentialAsync(sourcePath, updatedJson, ct);

            _logger.LogInformation(
                "Gemini (Antigravity) token refreshed via agy, new expiry: {Expiry}", newExpiryDto);

            return new AgentTokenResult(
                Refreshed: true,
                Provider: "gemini",
                AccessToken: newAccessToken,
                RefreshToken: newRefreshToken,
                ExpiresAt: newExpiresAtMs,
                AccountId: updatedEmail);
        }
        finally
        {
            try
            {
                if (Directory.Exists(workHome))
                    Directory.Delete(workHome, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAgyUsageAsync(
        string workHome, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = AgyCliBin,
            WorkingDirectory = workHome,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("usage");
        psi.ArgumentList.Add("--json");
        psi.Environment["HOME"] = workHome;
        psi.Environment["XDG_CONFIG_HOME"] = Path.Combine(workHome, ".config");
        psi.Environment["XDG_DATA_HOME"] = Path.Combine(workHome, ".local", "share");
        psi.Environment["XDG_CACHE_HOME"] = Path.Combine(workHome, ".cache");
        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        psi.Environment.Remove("GEMINI_API_KEY");
        psi.Environment.Remove("GOOGLE_API_KEY");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start `{AgyCliBin} usage --json`");
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static bool IsRevokedAuthOutput(string text) =>
        text.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("not signed in", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("revoked", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("please sign in", StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text.Trim() : text[..maxLen].Trim() + "...";

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>Decodes the exp claim (Unix seconds) from a JWT without a full JWT library.</summary>
    private static long DecodeJwtExpiry(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2)
            throw new InvalidOperationException("Invalid JWT format — expected 3 parts");

        // Base64Url → Base64
        var base64 = parts[1].Replace('-', '+').Replace('_', '/');
        var padding = (4 - base64.Length % 4) % 4;
        base64 += new string('=', padding);

        var payloadJson = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        var node = JsonNode.Parse(payloadJson);
        return node?["exp"]?.GetValue<long>()
            ?? throw new InvalidOperationException("Missing exp claim in JWT payload");
    }
}
