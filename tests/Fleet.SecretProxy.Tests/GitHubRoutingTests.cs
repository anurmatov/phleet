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

    private static bool IsInstallation(UpstreamCall call) => call.Method == HttpMethod.Get &&
        call.Uri.AbsolutePath.StartsWith("/app/installations/", StringComparison.Ordinal);

    private static HttpResponseMessage Installation(UpstreamCall call)
    {
        var id = long.Parse(call.Uri.AbsolutePath.Split('/')[3]);
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
        {
            id, app_id = id == 11 ? 1 : 2,
            permissions = new { metadata = "read", contents = "read", issues = "write", checks = "write",
                members = "read", administration = "write", organization_projects = "write" },
        }) };
    }

    private static HttpResponseMessage Answer(UpstreamCall call, ProxyHarness proxy)
    {
        if (IsInstallation(call)) return Installation(call);
        if (!call.Uri.AbsolutePath.EndsWith("/access_tokens")) return new HttpResponseMessage(HttpStatusCode.OK);
        var request = JsonSerializer.Deserialize<JsonElement>(call.BodyText);
        var expected = JsonSerializer.SerializeToElement(new
        {
            metadata = "read", contents = "read", issues = "write", checks = "read",
        });
        Assert.True(JsonElement.DeepEquals(expected, request.GetProperty("permissions")));
        var ids = request.GetProperty("repository_ids");
        var id = Assert.Single(ids.EnumerateArray()).GetInt64();
        var name = id switch { 101 => "example/shop", 102 => "example/web", _ => "example/other" };
        return new(HttpStatusCode.Created) { Content = JsonContent.Create(new
        {
            permissions = expected, token = "synthetic-" + id, expires_at = proxy.Time.GetUtcNow().AddHours(1),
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
        Assert.Equal(3, proxy.Upstream.Calls.Count(IsInstallation));
        var calls = proxy.Upstream.Calls.Where(c => !IsInstallation(c)).ToArray();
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
        Assert.Equal("/app/installations/22/access_tokens", proxy.Upstream.Calls.ToArray()[4].Uri.AbsolutePath);
        proxy.WriteState(original with { GitHub = original.GitHub! with { Repositories = [] } });
        using var denied = await Request();
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(6, proxy.Upstream.Calls.Count);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("example/renamed", 101)]
    [InlineData("example/shop", 999)]
    public async Task RejectsAnInstallationTokenWithoutProofOfTheRequestedRepository(string? name, long id)
    {
        await using var proxy = await StartAsync(writeState: false);
        proxy.WriteState(State(proxy, First));
        proxy.Upstream.Respond = call => IsInstallation(call) ? Installation(call) : new(HttpStatusCode.Created) { Content = JsonContent.Create(new
        {
            permissions = new { contents = "read" }, token = "synthetic-broad", expires_at = proxy.Time.GetUtcNow().AddHours(1),
            repositories = name is null ? null : new[] { new { id, full_name = name } },
        }) };
        using var client = proxy.CreateClient();
        using var response = await client.SendAsync(Get("https://api.github.com/repos/example/shop", "Bearer " + proxy.PlaceholderA));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.EndsWith("/access_tokens", Assert.Single(proxy.Upstream.Calls, c => !IsInstallation(c)).Uri.AbsolutePath);
    }

    [Theory]
    [InlineData("members", "read")]
    [InlineData("organization_projects", "write")]
    [InlineData("administration", "write")]
    [InlineData("contents", "write")]
    [InlineData("checks", "write")]
    [InlineData("contents", "admin")]
    [InlineData(null, null)]
    public async Task GraphQlNeverReceivesOrCachesAnOverprivilegedOrUnverifiedToken(string? permission, string? level)
    {
        await using var proxy = await StartAsync(writeState: false);
        proxy.WriteState(State(proxy, First));
        proxy.Upstream.Respond = call => IsInstallation(call) ? Installation(call) :
            new(HttpStatusCode.Created) { Content = JsonContent.Create(new
            {
                token = "synthetic-unverified", expires_at = proxy.Time.GetUtcNow().AddHours(1),
                repositories = new[] { new { id = 101, full_name = First.FullName } },
                permissions = permission is null ? null : new Dictionary<string, string?>
                {
                    ["metadata"] = "read", [permission] = level,
                },
            }) };
        using var client = proxy.CreateClient();
        async Task<HttpResponseMessage> Request()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.github.com/graphql")
            {
                Content = JsonContent.Create(new { query = "{ viewer { login } }" }),
            };
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + proxy.PlaceholderA + ".example/shop");
            return await client.SendAsync(request);
        }
        using var refused = await Request();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(2, proxy.Upstream.Calls.Count);
        Assert.All(proxy.Upstream.Calls, c => Assert.StartsWith("/app/installations/", c.Uri.AbsolutePath));

        // Once the failure backoff expires, a new, reduced token must be minted before forwarding.
        proxy.Time.Advance(TimeSpan.FromSeconds(16));
        proxy.Upstream.Respond = call => Answer(call, proxy);
        using var accepted = await Request();
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var target = Assert.Single(proxy.Upstream.Calls, c => c.Uri.AbsolutePath == "/graphql");
        Assert.Equal("Bearer synthetic-101", target.Header("Authorization"));
        Assert.DoesNotContain("synthetic-unverified", proxy.Logs.All);
    }

    // #808: workflows only for an agent that opted in, and then only as far as the installation grants.
    [Theory]
    [InlineData(false, "write", null)]
    [InlineData(false, null, null)]
    [InlineData(true, "write", "write")]
    [InlineData(true, "read", "read")]
    [InlineData(true, null, null)]
    public async Task WorkflowsOnlyForAnOptedInAgent_UpToWhatTheInstallationGrants(bool optedIn, string? granted, string? requested)
    {
        await using var proxy = await StartAsync(writeState: false);
        proxy.WriteState(State(proxy, optedIn ? First with { WorkflowAgents = ["agent1"] } : First));
        JsonElement? sent = null;
        proxy.Upstream.Respond = call =>
        {
            if (IsInstallation(call))
            {
                var permissions = new Dictionary<string, string> { ["metadata"] = "read", ["contents"] = "write" };
                if (granted is not null) permissions["workflows"] = granted;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = 11, app_id = 1, permissions }) };
            }
            if (!call.Uri.AbsolutePath.EndsWith("/access_tokens")) return new HttpResponseMessage(HttpStatusCode.OK);
            sent = JsonSerializer.Deserialize<JsonElement>(call.BodyText).GetProperty("permissions").Clone();
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new
            {
                permissions = sent, token = "synthetic-101", expires_at = proxy.Time.GetUtcNow().AddHours(1),
                repositories = new[] { new { id = 101, full_name = First.FullName } },
            }) };
        };
        using var client = proxy.CreateClient();
        using var response = await client.SendAsync(Get(
            "https://api.github.com/repos/example/shop/contents/.github/workflows/ci.yml", "Bearer " + proxy.PlaceholderA));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var permissions = Assert.NotNull(sent);
        Assert.Equal("write", permissions.GetProperty("contents").GetString());
        if (requested is null) Assert.False(permissions.TryGetProperty("workflows", out _));
        else Assert.Equal(requested, permissions.GetProperty("workflows").GetString());
        Assert.Equal("Bearer synthetic-101", Assert.Single(proxy.Upstream.Calls, c => c.Uri.AbsolutePath.StartsWith("/repos/")).Header("Authorization"));
    }

    // #808: on one repository an opted-in agent and a default one get separate tokens, each cached on
    // its own, so a token with workflows: write never reaches the agent that did not opt in.
    [Fact]
    public async Task AnOptedInAgentAndADefaultOne_GetSeparateCachedTokens()
    {
        await using var proxy = await StartAsync(writeState: false);
        var route = First with { Agents = ["agent1", "agent2"], WorkflowAgents = ["agent1"] };
        var state = State(proxy, route);
        proxy.WriteState(state with { Grants = [.. state.Grants,
            new("agent2", Loopback, GitHubRoutes.Grant, SecretPlaceholders.Hash(proxy.PlaceholderB))] });
        var minted = new List<JsonElement>();
        proxy.Upstream.Respond = call =>
        {
            if (IsInstallation(call))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    id = 11, app_id = 1, permissions = new { metadata = "read", contents = "write", workflows = "write" },
                }) };
            if (!call.Uri.AbsolutePath.EndsWith("/access_tokens")) return new HttpResponseMessage(HttpStatusCode.OK);
            var requested = JsonSerializer.Deserialize<JsonElement>(call.BodyText).GetProperty("permissions").Clone();
            minted.Add(requested);
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new
            {
                permissions = requested, expires_at = proxy.Time.GetUtcNow().AddHours(1),
                token = requested.TryGetProperty("workflows", out _) ? "synthetic-workflows" : "synthetic-base",
                repositories = new[] { new { id = 101, full_name = First.FullName } },
            }) };
        };
        using var client = proxy.CreateClient();
        async Task<string?> TokenSentFor(string placeholder)
        {
            var before = proxy.Upstream.Calls.Count;
            using var response = await client.SendAsync(Get("https://api.github.com/repos/example/shop", "Bearer " + placeholder));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return proxy.Upstream.Calls.Skip(before).Single(c => c.Uri.AbsolutePath == "/repos/example/shop").Header("Authorization");
        }

        Assert.Equal("Bearer synthetic-workflows", await TokenSentFor(proxy.PlaceholderA));
        Assert.Equal("Bearer synthetic-base", await TokenSentFor(proxy.PlaceholderB));
        Assert.Equal("Bearer synthetic-workflows", await TokenSentFor(proxy.PlaceholderA));
        Assert.Equal("Bearer synthetic-base", await TokenSentFor(proxy.PlaceholderB));

        Assert.Equal(2, minted.Count);
        Assert.Equal("write", minted[0].GetProperty("workflows").GetString());
        Assert.False(minted[1].TryGetProperty("workflows", out _));
    }

    [Fact]
    public async Task OrganizationPermissionsAloneNeverTriggerTokenMinting()
    {
        await using var proxy = await StartAsync(writeState: false);
        proxy.WriteState(State(proxy, First));
        proxy.Upstream.Respond = _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new
        {
            id = 11, app_id = 1, permissions = new { members = "read" },
        }) };
        using var client = proxy.CreateClient();
        using var response = await client.SendAsync(Get("https://api.github.com/graphql",
            "Bearer " + proxy.PlaceholderA + ".example/shop"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(IsInstallation(Assert.Single(proxy.Upstream.Calls)));
    }
}
