using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Shared;
using static Fleet.SecretProxy.Tests.ProxyHarness;

namespace Fleet.SecretProxy.Tests;

public sealed class GitHubRoutingTests
{
    private static readonly GitHubRoute First = new("example/shop", 101, 11, 1, ["agent1"]);
    private static readonly GitHubRoute Second = new("example/web", 102, 22, 2, ["agent1"]);
    private static readonly GitHubRoute Other = new("example/other", 103, 11, 1, ["agent2"]);

    private static SecretProxyState State(ProxyHarness proxy, params GitHubRoute[] routes)
    {
        using var rsa = RSA.Create(2048);
        var pem = Convert.ToBase64String(Encoding.UTF8.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        return new SecretProxyState
        {
            Version = SecretProxyState.CurrentVersion, GeneratedAtUtc = proxy.Time.GetUtcNow(),
            Bindings = [new(GitHubRoutes.Grant, SecretBindingRules.KindGitHubApp,
                GitHubRoutes.Hosts.Split(','), "Authorization", null)],
            Grants = [new("agent1", Loopback, GitHubRoutes.Grant, SecretPlaceholders.Hash(proxy.PlaceholderA))],
            GitHub = new(new Dictionary<long, string> { [1] = pem, [2] = pem }, routes),
        };
    }

    private static HttpResponseMessage Answer(UpstreamCall call, ProxyHarness proxy)
    {
        if (!call.Uri.AbsolutePath.EndsWith("/access_tokens")) return new HttpResponseMessage(HttpStatusCode.OK);
        var ids = JsonSerializer.Deserialize<JsonElement>(call.BodyText).GetProperty("repository_ids");
        var id = Assert.Single(ids.EnumerateArray()).GetInt64();
        var name = id switch { 101 => "example/shop", 102 => "example/web", _ => "example/other" };
        return new(HttpStatusCode.Created) { Content = JsonContent.Create(new
        {
            token = "synthetic-" + id, expires_at = proxy.Time.GetUtcNow().AddHours(1),
            repositories = new[] { new { id, full_name = name } },
        }) };
    }

    [Fact]
    public async Task RouteByRepoAcrossTwoAppsAndScopeEachMintEvenWithinOneInstallation()
    {
        await using var proxy = await StartAsync(writeState: false);
        proxy.WriteState(State(proxy, First, Second, Other with { Agents = ["agent1"] }));
        proxy.Upstream.Respond = call => Answer(call, proxy);
        using var client = proxy.CreateClient();
        var auth = "Bearer " + proxy.PlaceholderA;
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + proxy.PlaceholderA));
        using var a = await client.SendAsync(Get("https://api.github.com/repos/EXAMPLE/shop/issues", auth));
        using var b = await client.SendAsync(Get("https://api.github.com/graphql", auth + ".example/web"));
        using var c = await client.SendAsync(Get("https://github.com/example/shop.git/info/refs", "Basic " + basic));
        using var d = await client.SendAsync(Get("https://uploads.github.com/repos/example/other/releases/1/assets", auth));
        Assert.All(new[] { a, b, c, d }, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var calls = proxy.Upstream.Calls.ToArray();
        Assert.Equal(7, calls.Length);
        Assert.Equal("/app/installations/11/access_tokens", calls[0].Uri.AbsolutePath);
        Assert.Equal("Bearer synthetic-101", calls[1].Header("Authorization"));
        Assert.Equal("/app/installations/22/access_tokens", calls[2].Uri.AbsolutePath);
        Assert.Equal("Bearer synthetic-102", calls[3].Header("Authorization"));
        Assert.Equal("x-access-token:synthetic-101", Encoding.UTF8.GetString(Convert.FromBase64String(calls[4].Header("Authorization")![6..])));
        Assert.Equal("/app/installations/11/access_tokens", calls[5].Uri.AbsolutePath);
        Assert.Equal("Bearer synthetic-103", calls[6].Header("Authorization"));
        Assert.DoesNotContain(proxy.PlaceholderA, proxy.Logs.All);
        Assert.DoesNotContain("synthetic-101", proxy.Logs.All);
    }

    [Fact]
    public async Task RejectsUnassignedConflictingOrMissingTargetsBeforeContactingGitHub()
    {
        await using var proxy = await StartAsync(writeState: false);
        proxy.WriteState(State(proxy, First, Other));
        using var client = proxy.CreateClient();
        foreach (var (path, suffix) in new[]
        {
            ("/repos/example/other", ""), ("/repos/example/web", ".example/shop"),
            ("/repos/example/shop", ".example/other"), ("/graphql", ".example/other"),
            ("/graphql", ".example"), ("/graphql", ""), ("/user", ""), ("/repos/example", ""),
        })
        {
            using var response = await client.SendAsync(Get("https://api.github.com" + path, "token " + proxy.PlaceholderA + suffix));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        Assert.Empty(proxy.Upstream.Calls);
    }

    [Fact]
    public async Task ChangedRouteAndRevocationOverrideCachedTokenWithTheSamePlaceholder()
    {
        await using var proxy = await StartAsync(writeState: false);
        var original = State(proxy, First);
        proxy.WriteState(original);
        proxy.Upstream.Respond = call => Answer(call, proxy);
        using var client = proxy.CreateClient();
        Task<HttpResponseMessage> Request() => client.SendAsync(Get("https://api.github.com/repos/example/shop", "Bearer " + proxy.PlaceholderA));
        using var before = await Request();
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        proxy.WriteState(original with { GitHub = original.GitHub! with { Repositories = [First with { AppId = 2, InstallationId = 22 }] } });
        using var after = await Request();
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal("/app/installations/22/access_tokens", proxy.Upstream.Calls.ToArray()[2].Uri.AbsolutePath);
        proxy.WriteState(original with { GitHub = original.GitHub! with { Repositories = [] } });
        using var denied = await Request();
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(4, proxy.Upstream.Calls.Count);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("example/renamed", 101)]
    [InlineData("example/shop", 999)]
    public async Task RejectsAnInstallationTokenWithoutProofOfTheRequestedRepository(string? name, long id)
    {
        await using var proxy = await StartAsync(writeState: false);
        proxy.WriteState(State(proxy, First));
        proxy.Upstream.Respond = _ => new(HttpStatusCode.Created) { Content = JsonContent.Create(new
        {
            token = "synthetic-broad", expires_at = proxy.Time.GetUtcNow().AddHours(1),
            repositories = name is null ? null : new[] { new { id, full_name = name } },
        }) };
        using var client = proxy.CreateClient();
        using var response = await client.SendAsync(Get("https://api.github.com/repos/example/shop", "Bearer " + proxy.PlaceholderA));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.EndsWith("/access_tokens", Assert.Single(proxy.Upstream.Calls).Uri.AbsolutePath);
    }
}
