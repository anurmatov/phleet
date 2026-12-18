using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Shared;

namespace Fleet.SecretProxy;

/// <summary>
/// Mints GitHub App installation tokens for a <see cref="SecretBindingRules.KindGitHubApp"/> binding.
/// The App's private key stays here: an agent holds a placeholder, and a request it sends to a bound
/// GitHub host leaves with an installation token it never sees.
/// </summary>
internal sealed class GitHubAppTokens(
    HttpMessageInvoker http, SecretProxyOptions options, ILogger<GitHubAppTokens> logger, TimeProvider? time = null)
{
    private static readonly TimeSpan TokenRenewBefore = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // Keyed by repository and workflow opt-in (#808): a token minted with workflows: write for an
    // opted-in agent is never handed to one that did not opt in.
    private readonly ConcurrentDictionary<(long RepositoryId, bool AllowWorkflowWrite), (string Version, App App)> _routed = new();
    // Only called after the current snapshot authorized this agent and repository.
    // A cache hit cannot authorize a request. A changed key or installation gets a new entry.
    internal async Task<(string? Token, string? Reason)> GetRoutedTokenAsync(
        GitHubRoute route, string key, bool allowWorkflowWrite, CancellationToken ct)
    {
        var version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{route.AppId}/{route.InstallationId}/{route.FullName}\n{key}")));
        var app = _routed.AddOrUpdate((route.RepositoryId, allowWorkflowWrite), _ => (version, new App()),
            (_, existing) => existing.Version == version ? existing : (version, new App())).App;

        await app.Gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (app.FailedUntil > now) return (null, app.FailureReason);
            if (app.Token is { } cached && cached.ExpiresAt - now > TokenRenewBefore)
                return (cached.Token, null);

            var (token, expiresAt, fault) = await MintAsync(route, key, allowWorkflowWrite, ct);
            if (token is null) return Fail(app, now, fault!);
            app.Token = (token, expiresAt);
            return (token, null);
        }
        finally { app.Gate.Release(); }
    }

    private (string? Token, string? Reason) Fail(App app, DateTimeOffset now, string reason)
    {
        app.FailedUntil = now + FailureBackoff;
        app.FailureReason = reason;
        return (null, reason);
    }

    // A repository ID does not restrict the installation's organization permissions. At mint
    // time intersect the current installation grants with the repository permissions Phleet uses;
    // workflows only for an agent that opted in (#808).
    private async Task<Dictionary<string, string>?> RepositoryPermissionsAsync(
        GitHubRoute route, string jwt, bool allowWorkflowWrite, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"/app/installations/{route.InstallationId}", jwt);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return null;

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var installation = document.RootElement;
        if (!installation.TryGetProperty("id", out var id) || !id.TryGetInt64(out var installationId) ||
            installationId != route.InstallationId ||
            !installation.TryGetProperty("app_id", out var app) || !app.TryGetInt64(out var appId) || appId != route.AppId ||
            installation.TryGetProperty("suspended_at", out var suspended) && suspended.ValueKind != JsonValueKind.Null ||
            !installation.TryGetProperty("permissions", out var granted) || granted.ValueKind != JsonValueKind.Object)
            return null;

        var requested = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var permission in granted.EnumerateObject())
        {
            var ceiling = permission.Name == "metadata" ? "read" :
                permission.Name == GitHubRoutes.WorkflowPermission ? (allowWorkflowWrite ? "write" : null) :
                GitHubRoutes.RepositoryPermissions.GetValueOrDefault(permission.Name);
            if (ceiling is null) continue;
            var level = permission.Value.GetString();
            if (level is "read" or "write")
                requested[permission.Name] = level == "read" ? "read" : ceiling;
        }
        // Never send an empty permissions object or retry without a restriction.
        return requested.Count == 0 ? null : requested;
    }

    private static bool PermissionsMatch(JsonElement response, Dictionary<string, string> requested)
    {
        if (!response.TryGetProperty("permissions", out var granted) || granted.ValueKind != JsonValueKind.Object ||
            granted.GetPropertyCount() == 0)
            return false;
        foreach (var permission in granted.EnumerateObject())
        {
            if (!requested.TryGetValue(permission.Name, out var limit)) return false;
            var level = permission.Value.GetString();
            if (level != "read" && !(level == "write" && limit == "write")) return false;
        }
        return true;
    }

    private async Task<(string? Token, DateTimeOffset ExpiresAt, string? Fault)> MintAsync(
        GitHubRoute route, string key, bool allowWorkflowWrite, CancellationToken ct)
    {
        if (CreateJwt(route.AppId, key) is not { } jwt)
            return (null, default, "github_app_key_invalid");

        try
        {
            var permissions = await RepositoryPermissionsAsync(route, jwt, allowWorkflowWrite, ct);
            if (permissions is null) return (null, default, "github_installation_unverified");

            using var request = Request(HttpMethod.Post, $"/app/installations/{route.InstallationId}/access_tokens", jwt);
            request.Content = new StringContent(JsonSerializer.Serialize(new { repository_ids = new[] { route.RepositoryId }, permissions }),
                Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("SecretProxy GitHub App {Key}: minting a token returned {Status}",
                    GitHubRoutes.Grant, (int)response.StatusCode);
                return (null, default, "github_app_rejected");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!PermissionsMatch(document.RootElement, permissions))
                return (null, default, "github_permissions_unverified");
            if (!document.RootElement.TryGetProperty("repositories", out var repos) ||
                 repos.ValueKind != JsonValueKind.Array || repos.GetArrayLength() != 1 ||
                 !repos[0].TryGetProperty("id", out var id) || !id.TryGetInt64(out var returnedId) || returnedId != route.RepositoryId ||
                 !repos[0].TryGetProperty("full_name", out var fullName) ||
                 !string.Equals(fullName.GetString(), route.FullName, StringComparison.OrdinalIgnoreCase))
                return (null, default, "github_repository_unverified");

            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("token", out var token) && token.GetString() is { Length: > 0 } value
                && document.RootElement.TryGetProperty("expires_at", out var expires)
                && expires.TryGetDateTimeOffset(out var expiresAt))
            {
                logger.LogInformation("SecretProxy GitHub App {Key}: minted an installation token", GitHubRoutes.Grant);
                return (value, expiresAt, null);
            }
            return (null, default, "github_app_response_invalid");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("SecretProxy GitHub App {Key}: minting a token failed ({Error})",
                GitHubRoutes.Grant, ex.GetBaseException().GetType().Name);
            return (null, default, "github_app_unreachable");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string pathAndQuery, string jwt)
    {
        var request = new HttpRequestMessage(method, options.GitHubApiBaseUrl.TrimEnd('/') + pathAndQuery);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("User-Agent", "fleet-secrets");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    /// <summary>
    /// An RS256 App JWT: issued 60 s ago for clock skew, valid 9 minutes. Null when the stored key is
    /// not a usable RSA key. The integration store holds the PEM base64-encoded; a bare PEM is accepted too.
    /// </summary>
    private string? CreateJwt(long appId, string key)
    {
        try
        {
            var stored = key.Trim();
            var pem = stored.Contains("-----BEGIN", StringComparison.Ordinal)
                ? stored
                : Encoding.UTF8.GetString(Convert.FromBase64String(stored));

            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);

            var now = _time.GetUtcNow().ToUnixTimeSeconds();
            var header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
            var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(
                new Dictionary<string, object> { ["iat"] = now - 60, ["exp"] = now + 540, ["iss"] = appId.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
            var signature = rsa.SignData(
                Encoding.ASCII.GetBytes(header + "." + payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return header + "." + payload + "." + Base64Url(signature);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class App
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public (string Token, DateTimeOffset ExpiresAt)? Token { get; set; }
        public DateTimeOffset FailedUntil { get; set; }
        public string? FailureReason { get; set; }
    }
}
