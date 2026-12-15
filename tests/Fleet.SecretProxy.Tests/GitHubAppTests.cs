using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Shared;
using static Fleet.SecretProxy.Tests.ProxyHarness;

namespace Fleet.SecretProxy.Tests;

/// <summary>
/// A GitHub App binding: the forwarder holds the private key, mints installation tokens itself, and
/// the agent's placeholder becomes the token of the installation the request is for.
/// </summary>
public sealed class GitHubAppTests : IDisposable
{
    private const string Api = "api.github.com";
    private const string Key = GitHubRoutes.Grant;
    private const string AppId = "424242";

    private readonly RSA _rsa = RSA.Create(2048);
    private int _mints;

    public void Dispose() => _rsa.Dispose();

    private string StoredKey => Convert.ToBase64String(Encoding.UTF8.GetBytes(_rsa.ExportRSAPrivateKeyPem()));

    private async Task<ProxyHarness> StartGitHubAsync(Action<ProxyHarness>? tweak = null)
    {
        var proxy = await StartAsync(writeState: false);
        proxy.WriteState(new SecretProxyState
        {
            Version = SecretProxyState.CurrentVersion,
            GeneratedAtUtc = proxy.Time.GetUtcNow(),
            Bindings = [new(Key, SecretBindingRules.KindGitHubApp, GitHubRoutes.Hosts.Split(','), "Authorization", null)],
            GitHub = new(new Dictionary<long, string> { [424242] = StoredKey },
                [new("acme/widgets", 102, 22, 424242, ["agent1"]), new("solo-dev/notes", 101, 11, 424242, ["agent1"])]),
            Grants = [new SecretProxyGrant("agent1", Loopback, Key, SecretPlaceholders.Hash(proxy.PlaceholderA))],
        });

        proxy.Upstream.Respond = call =>
        {
            if (call.Method == HttpMethod.Get && call.Uri.AbsolutePath.StartsWith("/app/installations/"))
                return Json(JsonSerializer.Serialize(new { id = long.Parse(call.Uri.AbsolutePath.Split('/')[3]),
                    app_id = 424242, permissions = new { contents = "read", members = "read" } }));
            if (call.Uri.AbsolutePath.StartsWith("/app/installations/", StringComparison.Ordinal)
                && call.Uri.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal))
            {
                var id = call.Uri.AbsolutePath.Split('/')[3];
                var n = Interlocked.Increment(ref _mints);
                var expected = id == "22" ? 102 : 101;
                var name = id == "22" ? "acme/widgets" : "solo-dev/notes";
                Assert.Equal(expected, JsonSerializer.Deserialize<JsonElement>(call.BodyText).GetProperty("repository_ids")[0].GetInt32());
                return Json($$"""{"token":"ghs_synthetic_{{id}}_{{n}}","expires_at":"{{proxy.Time.GetUtcNow().AddHours(1):yyyy-MM-ddTHH:mm:ssZ}}","permissions":{"contents":"read"},"repositories":[{"id":{{expected}},"full_name":"{{name}}"}]}""",
                    HttpStatusCode.Created);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("github-ok") };
        };
        tweak?.Invoke(proxy);
        return proxy;
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static UpstreamCall[] Targets(ProxyHarness proxy) =>
        [.. proxy.Upstream.Calls.Where(c => !c.Uri.AbsolutePath.StartsWith("/app/", StringComparison.Ordinal))];

    private static UpstreamCall[] Minting(ProxyHarness proxy) =>
        [.. proxy.Upstream.Calls.Where(c => c.Uri.AbsolutePath.StartsWith("/app/", StringComparison.Ordinal))];

    [Theory]
    [InlineData("/user")]
    [InlineData("/orgs/acme/repos")]
    [InlineData("/repos/acme/unlinked")]
    [InlineData("/repos/unknown/r")]
    [InlineData("/graphql")]
    public async Task UnknownOrMissingRepositoryHasNoDefault(string path)
    {
        await using var proxy = await StartGitHubAsync();
        using var client = proxy.CreateClient();
        using var response = await client.SendAsync(Get($"https://{Api}{path}", "Bearer " + proxy.PlaceholderA));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(proxy.Upstream.Calls);
    }

    [Fact]
    public async Task Tokens_AreCachedPerRepository_AndReMintedBeforeTheyExpire()
    {
        await using var proxy = await StartGitHubAsync();
        using var client = proxy.CreateClient();

        using var first = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));
        using var second = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets/issues", "Bearer " + proxy.PlaceholderA));
        using var other = await client.SendAsync(Get($"https://{Api}/repos/solo-dev/notes", "Bearer " + proxy.PlaceholderA));

        var targets = Targets(proxy);
        Assert.Equal(targets[0].Header("Authorization"), targets[1].Header("Authorization"));
        Assert.NotEqual(targets[0].Header("Authorization"), targets[2].Header("Authorization"));
        Assert.DoesNotContain(Minting(proxy), c => c.Uri.AbsolutePath == "/app/installations");
        Assert.Equal(2, Minting(proxy).Count(c => c.Uri.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal)));

        // 56 minutes later the token has under five minutes left. The orchestrator has kept the state fresh.
        proxy.Time.Advance(TimeSpan.FromMinutes(56));
        proxy.WriteState(new SecretProxyState
        {
            Version = SecretProxyState.CurrentVersion,
            GeneratedAtUtc = proxy.Time.GetUtcNow(),
            Bindings = [new(Key, SecretBindingRules.KindGitHubApp, GitHubRoutes.Hosts.Split(','), "Authorization", null)],
            GitHub = new(new Dictionary<long, string> { [424242] = StoredKey },
                [new("acme/widgets", 102, 22, 424242, ["agent1"]), new("solo-dev/notes", 101, 11, 424242, ["agent1"])]),
            Grants = [new SecretProxyGrant("agent1", Loopback, Key, SecretPlaceholders.Hash(proxy.PlaceholderA))],
        });
        using var later = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));

        Assert.NotEqual(targets[0].Header("Authorization"), Targets(proxy)[^1].Header("Authorization"));
        Assert.Equal(3, Minting(proxy).Count(c => c.Uri.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MintingRequests_CarryAnRs256JwtSignedByTheStoredKey_AndGoToTheGitHubApiOnly()
    {
        await using var proxy = await StartGitHubAsync();
        using var client = proxy.CreateClient();

        using var response = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));

        var minting = Minting(proxy);
        Assert.Equal(2, minting.Length);
        Assert.Equal(HttpMethod.Get, minting[0].Method);
        Assert.Equal("/app/installations/22", minting[0].Uri.AbsolutePath);
        Assert.All(minting, call => Assert.Equal("https://api.github.com", call.Uri.GetLeftPart(UriPartial.Authority)));
        Assert.Equal(HttpMethod.Post, minting[1].Method);
        Assert.Equal("/app/installations/22/access_tokens", minting[1].Uri.AbsolutePath);

        foreach (var call in minting)
        {
            var jwt = call.Header("Authorization")!["Bearer ".Length..].Split('.');
            Assert.Equal(3, jwt.Length);
            Assert.Equal("""{"alg":"RS256","typ":"JWT"}""", Encoding.UTF8.GetString(FromBase64Url(jwt[0])));
            using var payload = JsonDocument.Parse(FromBase64Url(jwt[1]));
            Assert.Equal(AppId, payload.RootElement.GetProperty("iss").GetString());
            var iat = payload.RootElement.GetProperty("iat").GetInt64();
            var exp = payload.RootElement.GetProperty("exp").GetInt64();
            Assert.Equal(proxy.Time.GetUtcNow().ToUnixTimeSeconds() - 60, iat);
            Assert.Equal(600, exp - iat);
            Assert.True(_rsa.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), FromBase64Url(jwt[2]),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task WhenGitHubRejectsTheApp_TheRequestIsRefused_AndNothingReachesTheTarget(HttpStatusCode status)
    {
        await using var proxy = await StartGitHubAsync(p => p.Upstream.Respond = _ => new HttpResponseMessage(status));
        using var client = proxy.CreateClient();

        using var response = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));
        using var again = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("secret_unavailable", response.Headers.GetValues(InjectingForwarder.ErrorHeader).Single());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, again.StatusCode);
        Assert.Empty(Targets(proxy));
        // The second request falls inside the back-off: GitHub is asked once, not once per request.
        Assert.Single(Minting(proxy));
    }

    [Fact]
    public async Task LegacyAppBindingCannotMintOrForward()
    {
        await using var proxy = await StartGitHubAsync();
        proxy.WriteState(new SecretProxyState
        {
            Version = SecretProxyState.CurrentVersion,
            GeneratedAtUtc = proxy.Time.GetUtcNow(),
            Bindings = [new("GITHUB_APP_PEM", SecretBindingRules.KindGitHubApp, [Api], "Authorization", StoredKey, AppId)],
            Grants = [new("agent1", Loopback, "GITHUB_APP_PEM", SecretPlaceholders.Hash(proxy.PlaceholderA))],
        });
        using var client = proxy.CreateClient();
        using var response = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(proxy.Upstream.Calls);
    }

    [Fact]
    public async Task RotatedKey_DropsTheOldAppsCachedTokens()
    {
        await using var proxy = await StartGitHubAsync();
        using var client = proxy.CreateClient();
        using var first = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));
        var before = Minting(proxy).Length;

        using var rotated = RSA.Create(2048);
        proxy.WriteState(new SecretProxyState
        {
            Version = SecretProxyState.CurrentVersion,
            GeneratedAtUtc = proxy.Time.GetUtcNow(),
            Bindings = [new(Key, SecretBindingRules.KindGitHubApp, GitHubRoutes.Hosts.Split(','), "Authorization", null)],
            GitHub = new(new Dictionary<long, string> { [424242] = rotated.ExportRSAPrivateKeyPem() },
                [new("acme/widgets", 102, 22, 424242, ["agent1"]), new("solo-dev/notes", 101, 11, 424242, ["agent1"])]),
            Grants = [new SecretProxyGrant("agent1", Loopback, Key, SecretPlaceholders.Hash(proxy.PlaceholderA))],
        });
        using var second = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(before + 2, Minting(proxy).Length);
        Assert.NotEqual(Targets(proxy)[0].Header("Authorization"), Targets(proxy)[1].Header("Authorization"));
    }

    [Fact]
    public async Task NeitherThePrivateKeyNorAnInstallationToken_ReachesTheAgentOrTheLogs()
    {
        await using var proxy = await StartGitHubAsync();
        using var client = proxy.CreateClient();

        using var response = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));

        var seen = await response.Content.ReadAsStringAsync()
            + string.Join("\n", response.Headers.SelectMany(h => h.Value)) + proxy.Logs.All;
        Assert.DoesNotContain("ghs_synthetic_", seen);
        Assert.DoesNotContain(StoredKey, seen);
        Assert.DoesNotContain(proxy.PlaceholderA, seen);
        Assert.Contains("key=" + Key, proxy.Logs.All);
    }

    [Fact]
    public async Task RevokedGrant_StopsGitHubAccessAtOnce_EvenWithACachedToken()
    {
        await using var proxy = await StartGitHubAsync();
        using var client = proxy.CreateClient();
        using var before = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        proxy.WriteState(new SecretProxyState
        {
            Version = SecretProxyState.CurrentVersion,
            GeneratedAtUtc = proxy.Time.GetUtcNow(),
            Bindings = [new(Key, SecretBindingRules.KindGitHubApp, GitHubRoutes.Hosts.Split(','), "Authorization", null)],
            GitHub = new(new Dictionary<long, string> { [424242] = StoredKey },
                [new("acme/widgets", 102, 22, 424242, ["agent1"]), new("solo-dev/notes", 101, 11, 424242, ["agent1"])]),
            Grants = [],
        });
        using var after = await client.SendAsync(Get($"https://{Api}/repos/acme/widgets", "Bearer " + proxy.PlaceholderA));

        Assert.Equal(HttpStatusCode.Forbidden, after.StatusCode);
        Assert.Single(Targets(proxy));
    }

    [Theory]
    [InlineData("https://api.github.com/repos/acme/widgets/pulls", "acme/widgets")]
    [InlineData("https://api.github.com/graphql", null)]
    [InlineData("https://api.github.com/repos/bad_name!/x", null)]
    [InlineData("https://uploads.github.com/repos/acme/widgets/releases/1/assets", "acme/widgets")]
    [InlineData("https://uploads.github.com/acme/widgets", null)]
    [InlineData("https://github.com/acme/widgets.git/info/refs", "acme/widgets")]
    [InlineData("https://github.com/acme", null)]
    [InlineData("https://github.com/", null)]
    public void ReadsTheRepositoryFromTheUrlThatIsSent(string url, string? repository) =>
        Assert.Equal(repository, InjectingForwarder.RepositoryOf(new Uri(url), null));

    private static byte[] FromBase64Url(string text)
    {
        text = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(text.PadRight(text.Length + (4 - text.Length % 4) % 4, '='));
    }
}
