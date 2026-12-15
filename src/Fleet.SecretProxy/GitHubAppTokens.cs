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
    private readonly ConcurrentDictionary<long, (string Version, App App)> _routed = new();
    // Only called after the current snapshot authorized this agent and repository.
    // A cache hit cannot authorize a request. A changed key or installation gets a new entry.
    internal async Task<(string? Token, string? Reason)> GetRoutedTokenAsync(
        GitHubRoute route, string key, CancellationToken ct)
    {
        var version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{route.AppId}/{route.InstallationId}/{route.FullName}\n{key}")));
        var app = _routed.AddOrUpdate(route.RepositoryId, _ => (version, new App()),
            (_, existing) => existing.Version == version ? existing : (version, new App())).App;

        await app.Gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (app.FailedUntil > now) return (null, app.FailureReason);
            if (app.Token is { } cached && cached.ExpiresAt - now > TokenRenewBefore)
                return (cached.Token, null);

            var binding = new SecretProxyBinding(GitHubRoutes.Grant, SecretBindingRules.KindGitHubApp,
                GitHubRoutes.Hosts.Split(','), SecretBindingRules.DefaultHeader, key, route.AppId.ToString());
            var (token, expiresAt, fault) = await MintAsync(binding, route.InstallationId, ct, route);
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

    private async Task<(string? Token, DateTimeOffset ExpiresAt, string? Fault)> MintAsync(
        SecretProxyBinding binding, long installationId, CancellationToken ct, GitHubRoute route)
    {
        if (CreateJwt(binding) is not { } jwt)
            return (null, default, "github_app_key_invalid");

        using var request = Request(HttpMethod.Post, $"/app/installations/{installationId}/access_tokens", jwt);
        request.Content = new StringContent(JsonSerializer.Serialize(new { repository_ids = new[] { route.RepositoryId } }),
            Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("SecretProxy GitHub App {Key}: minting a token returned {Status}",
                    binding.Key, (int)response.StatusCode);
                return (null, default, "github_app_rejected");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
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
                logger.LogInformation("SecretProxy GitHub App {Key}: minted an installation token", binding.Key);
                return (value, expiresAt, null);
            }
            return (null, default, "github_app_response_invalid");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("SecretProxy GitHub App {Key}: minting a token failed ({Error})",
                binding.Key, ex.GetBaseException().GetType().Name);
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
    /// not a usable RSA key. <c>.env</c> holds the PEM base64-encoded; a bare PEM is accepted too.
    /// </summary>
    private string? CreateJwt(SecretProxyBinding binding)
    {
        try
        {
            var stored = binding.Value!.Trim();
            var pem = stored.Contains("-----BEGIN", StringComparison.Ordinal)
                ? stored
                : Encoding.UTF8.GetString(Convert.FromBase64String(stored));

            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);

            var now = _time.GetUtcNow().ToUnixTimeSeconds();
            var header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
            var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(
                new Dictionary<string, object> { ["iat"] = now - 60, ["exp"] = now + 540, ["iss"] = binding.AppId!.Trim() }));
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
