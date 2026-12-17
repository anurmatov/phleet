using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Orchestrator.Tools;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

public sealed class ProjectIntegrationTests : IAsyncLifetime
{
    private const string Hub = "/api/integrations/github";
    private const string Origin = "http://localhost:3700";
    private readonly string _dir = Directory.CreateTempSubdirectory("projects-").FullName;
    private readonly GitHubStub _github = new();
    private SignInHost _host = null!;
    private string _cookie = "";
    private string Settings => Path.Combine(_dir, ".env");

    private sealed class StubSetup : ITelegramSetup, IAclChangeNotifier
    {
        public bool IsConfigured => false;
        public long? OwnerUserId => null;
        public Task PublishAclChangedAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class GitHubStub : HttpMessageHandler
    {
        public readonly string Pem = RSA.Create(2048).ExportRSAPrivateKeyPem();
        public bool Rejected, Empty;
        public int Conversions;
        public long AppId = 123456;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (Rejected) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                { Content = new StringContent("sensitive upstream response") });
            if (path.StartsWith("/app-manifests/"))
            {
                Conversions++;
                Assert.Null(request.Headers.Authorization);
                return Send(new { id = AppId, pem = Pem, client_secret = "discard-me" });
            }
            Assert.NotNull(request.Headers.Authorization);
            if (path == "/app") return Send(new { id = AppId, name = "Example", slug = "example" });
            if (path == "/app/installations")
                return Send(new[] { new { id = 42, account = new { login = "example", type = "Organization" } } });
            if (path == "/app/installations/42/access_tokens") return Send(new { token = "temporary-sample" });
            Assert.Equal("/installation/repositories", path);
            Assert.Equal("temporary-sample", request.Headers.Authorization!.Parameter);
            return Send(new { repositories = Enumerable.Range(1, Empty ? 0 : request.RequestUri.Query.Contains("&page=1") ? 100 : 1)
                .Select(i => new { id = request.RequestUri.Query.Contains("&page=1") ? i : 101,
                    full_name = request.RequestUri.Query.Contains("&page=1") ? $"example/repo-{i}" : "example/shop",
                    default_branch = "main", @private = true, archived = false, temp_clone_token = "discard-me" }) });
        }
        private static Task<HttpResponseMessage> Send(object body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
    }

    public async Task InitializeAsync()
    {
        await File.WriteAllTextAsync(Settings, "KEEP=1\n");
        _host = await SignInHost.StartAsync(durable: true, configure: b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Provisioning:EnvFilePath"] = Settings,
                ["Provisioning:BaseDir"] = _dir, ["SecretProxy:Enabled"] = "true" });
            b.Services.AddSingleton(SecretProxySettings.ForTests());
            b.Services.AddSingleton<SecretProxyStateWriter>();
            b.Services.AddSingleton<SecretStateSaveInterceptor>();
            GitHubConnections.AddTo(b.Services);
            b.Services.AddHttpClient(GitHubConnections.Client).ConfigurePrimaryHttpMessageHandler(() => _github);
            b.Services.AddSingleton<ITelegramSetup, StubSetup>();
            b.Services.AddSingleton<IAclChangeNotifier, StubSetup>();
            b.Services.AddSingleton<AgentConfigPublisherService>();
            b.Services.AddAgentWrites();
            b.Services.AddSingleton<ContainerProvisioningService>();
            b.Services.AddSingleton<ICredentialsReader, EnvFileCredentialsReader>();
            b.Services.AddSingleton<UsageReadiness>();
            b.Services.AddSingleton<SetupService>();
            b.Services.AddSingleton<ConfigService>();
            b.Services.AddSingleton<TemporalClientRegistry>();
        }, map: app =>
        {
            app.MapProjectIntegrationEndpoints();
            app.MapAgentConfigEndpoints();
            app.MapSetupEndpoints();
        });
        _cookie = await _host.SignInBrowserAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_dir, true);
    }

    private async Task<HttpResponseMessage> Post(string url, object body, string? cookie = null, string origin = Origin)
    {
        var request = SignInHost.Request(HttpMethod.Post, url, cookie: cookie ?? _cookie, requestHeader: true, body: body);
        request.Headers.Add("Origin", origin);
        return await _host.Client().SendAsync(request);
    }

    private async Task Change(string action, string name, string? value = null) =>
        (await Post("/api/projects", new ProjectChange(action, name, value))).EnsureSuccessStatusCode();

    private async Task<ProjectList> Read() =>
        (await (await _host.SendAsync(HttpMethod.Get, "/api/projects", cookie: _cookie)).Content.ReadFromJsonAsync<ProjectList>())!;

    [Fact]
    public async Task MultipleProjectsPreserveMembershipMemoryAndVersionHistory()
    {
        await _host.SeedAgentAsync("agent1", false);
        await Change("create", "shop", "A small shop");
        await Change("create", "travel");
        await Change("assign", "shop", "agent1");
        await Change("assign", "travel", "agent1");
        await Change("assign", "travel", "agent1");
        Assert.All((await Read()).Projects, p => Assert.Equal(["agent1"], p.Agents));
        await Change("unassign", "travel", "agent1");
        await Change("archive", "travel");
        var list = await Read();
        Assert.Empty(list.Projects.Single(p => !p.IsActive).Agents);
        var project = list.Projects.Single(p => p.IsActive);
        Assert.Equal("A small shop", project.Description);
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal("shop", (await db.AgentProjectAccess.SingleAsync()).Project);
        Assert.Equal(2, await db.ProjectContextVersions.CountAsync());
        Assert.Empty(db.AgentEnvRefs);
    }

    [Fact]
    public async Task LegacyGitHubCredentialsAreIgnoredAndNeverOverwritten()
    {
        const string old = "GITHUB_APP_ID=123456\nGITHUB_APP_PEM=c3ludGhldGlj\n";
        await File.WriteAllTextAsync(Settings, old);
        var setup = _host.Services.GetRequiredService<SetupService>();
        Assert.False(setup.GetStatus().GitHub.Configured);
        Assert.Empty(await _host.Services.GetRequiredService<GitHubConnections>().ListAsync(default));
        await Connect();
        Assert.True(setup.GetStatus().GitHub.Configured);
        (await _host.SendAsync(HttpMethod.Delete, Hub + "/123456", cookie: _cookie, requestHeader: true)).EnsureSuccessStatusCode();
        Assert.False(setup.GetStatus().GitHub.Configured);
        Assert.Equal(old, await File.ReadAllTextAsync(Settings));
    }

    [Fact]
    public async Task ManifestIsSingleUseBoundToTheOwnerSessionAndOrigin()
    {
        var (_, _, _, access) = await _host.EnrolledAppAsync();
        foreach (var token in new[] { access, SignInHost.ServiceToken })
            Assert.Equal(HttpStatusCode.Forbidden, (await _host.SendAsync(HttpMethod.Get, Hub, bearer: token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(Hub + "/manifest", new { origin = "https://example.invalid" })).StatusCode);
        var start = await Post(Hub + "/manifest", new { origin = Origin, organization = "example" });
        var result = await start.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith("https://github.com/organizations/example/settings/apps/new?", result.GetProperty("url").GetString());
        Assert.Equal(Origin + "/github-return.html", result.GetProperty("manifest").GetProperty("redirect_url").GetString());
        var hook = result.GetProperty("manifest").GetProperty("hook_attributes");
        Assert.False(hook.GetProperty("active").GetBoolean());
        Assert.Equal("https://phleet.org", hook.GetProperty("url").GetString());
        // The manifest requests exactly the proxy's ceiling: workflow files included, administration never.
        var permissions = result.GetProperty("manifest").GetProperty("default_permissions");
        Assert.Equal("write", permissions.GetProperty("workflows").GetString());
        Assert.Equal(GitHubRoutes.RepositoryPermissions.Count, permissions.EnumerateObject().Count());
        Assert.False(permissions.TryGetProperty("administration", out _));
        var input = new { code = "registration", state = result.GetProperty("state").GetString() };
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(Hub + "/complete", input, await _host.SignInBrowserAsync())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(Hub + "/complete", input, origin: "https://example.invalid")).StatusCode);
        var complete = await Post(Hub + "/complete", input);
        complete.EnsureSuccessStatusCode();
        var body = await complete.Content.ReadAsStringAsync();
        Assert.DoesNotContain("PRIVATE KEY", body);
        Assert.DoesNotContain("temporary-sample", body);
        Assert.DoesNotContain("discard-me", body);
        Assert.Contains("example/shop", body);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(Hub + "/complete", input)).StatusCode);
        Assert.Equal(1, _github.Conversions);
        Assert.Equal("KEEP=1\n", await File.ReadAllTextAsync(Settings));
    }

    [Fact]
    public async Task ProjectAccessRefreshesAtEachMembershipChangeWithoutOptIn()
    {
        await _host.SeedAgentAsync("agent1", false);
        await _host.SeedAgentAsync("agent2", false);
        await Connect();
        foreach (var project in new[] { "shop", "shared" })
        {
            await Change("create", project);
            (await Post(Hub + "/import", new GitHubImport(123456, 42, 101, project))).EnsureSuccessStatusCode();
        }
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        // Both agents hold a placeholder. Only the first receives project membership.
        foreach (var agent in await db.Agents.ToListAsync())
            agent.GitHubGrantHash = SecretPlaceholders.Hash(SecretPlaceholders.Create());
        db.AgentProjectAccess.AddRange(
            new AgentProjectAccess { AgentName = "agent2", Project = "*" },
            new AgentProjectAccess { AgentName = "agent2", Project = "shop" });
        await db.SaveChangesAsync();
        var path = _host.Services.GetRequiredService<SecretProxyStateWriter>().StatePath!;
        SecretProxyState Current() => SecretProxyState.TryParse(File.ReadAllText(path), out _)!;
        Assert.Equal(2, Current().Grants.Count);
        Assert.Empty(Current().GitHub!.Repositories);
        await Change("assign", "shop", "agent1");
        await Change("assign", "shared", "agent1");
        Assert.Equal(["agent1"], Assert.Single(Current().GitHub!.Repositories).Agents);
        await Change("unassign", "shop", "agent1");
        Assert.Single(Current().GitHub!.Repositories);
        await Change("archive", "shared");
        Assert.Empty(Current().GitHub!.Repositories);
        await Change("restore", "shared");
        Assert.Single(Current().GitHub!.Repositories);
        await Change("unlink", "shared", "shop");
        Assert.Empty(Current().GitHub!.Repositories);
        await Change("link", "shared", "shop");
        Assert.Single(Current().GitHub!.Repositories);
        await Change("unassign", "shared", "agent1");
        Assert.Empty(Current().GitHub!.Repositories);
        await Change("assign", "shop", "agent1");
        Assert.Single(Current().GitHub!.Repositories);
        (await _host.SendAsync(HttpMethod.Delete, Hub + "/123456", cookie: _cookie, requestHeader: true)).EnsureSuccessStatusCode();
        Assert.Empty(Current().GitHub!.Repositories);
        await Connect();
        Assert.Single(Current().GitHub!.Repositories);
    }

    private async Task Connect() =>
        (await Post(Hub + "/connect", new GitHubManualInput(_github.AppId.ToString(), _github.Pem))).EnsureSuccessStatusCode();

    [Fact]
    public async Task VerifiedImportIsIdempotentSupportsMultipleProjectsAndSurvivesDisconnect()
    {
        await Connect();
        await Change("create", "shop");
        await Change("create", "admin");
        foreach (var project in new[] { "shop", "shop", "admin" })
            (await Post(Hub + "/import", new GitHubImport(123456, 42, 101, project))).EnsureSuccessStatusCode();
        var catalog = await Read();
        Assert.Equal("example/shop", Assert.Single(catalog.Repositories).FullName);
        Assert.All(catalog.Projects, p => Assert.Equal(["shop"], p.Repositories));
        _github.Empty = true;
        Assert.Equal(HttpStatusCode.Conflict, (await Post(Hub + "/import", new GitHubImport(123456, 42, 101))).StatusCode);
        _github.Empty = false;
        Assert.False(EnvFile.Read(Settings).ContainsKey("GITHUB_APP_ID"));
        var previous = await File.ReadAllTextAsync(Settings);
        _github.Rejected = true;
        var refused = await Post(Hub + "/connect", new GitHubManualInput("123456", _github.Pem, 123456));
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        Assert.DoesNotContain("sensitive upstream", await refused.Content.ReadAsStringAsync());
        Assert.Equal(previous, await File.ReadAllTextAsync(Settings));
        _github.Rejected = false;
        (await _host.SendAsync(HttpMethod.Delete, Hub + "/123456", cookie: _cookie, requestHeader: true)).EnsureSuccessStatusCode();
        Assert.False(EnvFile.Read(Settings).ContainsKey("GITHUB_APP_PEM"));
        Assert.Single((await Read()).Repositories);
    }

    [Fact]
    public async Task MultipleAppsDoNotModifyTheDeploymentEnv()
    {
        await File.WriteAllTextAsync(Settings, "GITHUB_APP_ID=123456\nGITHUB_APP_PEM=base64-encoded-private-key-here\n");
        await Connect();
        var before = await File.ReadAllTextAsync(Settings);
        _github.AppId = 654321;
        await Connect();
        var apps = await (await _host.SendAsync(HttpMethod.Get, Hub, cookie: _cookie)).Content.ReadFromJsonAsync<GitHubConnection[]>();
        Assert.Equal(2, apps!.Length);
        Assert.Contains(apps, a => a.AppId == 123456);
        (await Post(Hub + "/import", new GitHubImport(654321, 42, 101))).EnsureSuccessStatusCode();
        Assert.Equal(654321, Assert.Single((await Read()).Repositories).GitHubAppId);
        Assert.True(before == await File.ReadAllTextAsync(Settings));
    }

    [Fact]
    public async Task ExpiredOrDeclinedLinksCannotMutateTheInstallation()
    {
        var requests = _host.Services.GetRequiredService<IntegrationRequests>();
        var action = requests.Request("agent1", "create", null, "example/shop", null);
        var url = "/api/integrations/requests/" + action.Id;
        (await Post(url, new { cancel = true })).EnsureSuccessStatusCode();
        Assert.Equal("cancelled", requests.Get(action.Id).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(url, new { cancel = false })).StatusCode);
        var later = requests.Request("agent1", "connect", null, null, null);
        _host.Time.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/api/integrations/requests/" + later.Id, new { cancel = false })).StatusCode);
        Assert.Empty((await Read()).Repositories);
    }

    [Fact]
    public async Task AgentRequestRequiresOwnerDecisionAndVerifiesTheExactRepo()
    {
        await Connect();
        await Change("create", "shop");
        var services = _host.Services;
        var context = new DefaultHttpContext { RequestServices = services };
        AgentCallerHttp.Set(context, new AgentCaller("agent1", AgentCallerKind.Agent));
        var tools = new ProjectIntegrationTools(services.GetRequiredService<IServiceScopeFactory>(),
            new HttpContextAccessor { HttpContext = context }, services.GetRequiredService<IntegrationRequests>(),
            services.GetRequiredService<GitHubConnections>());
        var json = await tools.RequestAsync("access", "shop", "example/shop", 123456);
        var action = JsonSerializer.Deserialize<IntegrationAction>(json, JsonSerializerOptions.Web)!;
        Assert.Contains("#integrations/" + action.Id, action.Url);
        var url = "/api/integrations/requests/" + action.Id;
        (await _host.SendAsync(HttpMethod.Get, url, cookie: _cookie)).EnsureSuccessStatusCode();
        Assert.Empty((await Read()).Repositories);
        _github.Empty = true;
        Assert.Equal(HttpStatusCode.Conflict, (await Post(url, new { cancel = false })).StatusCode);
        _github.Empty = false;
        (await Post(url, new { cancel = false })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await Post(url, new { cancel = false })).StatusCode);
        Assert.Equal(["shop"], (await Read()).Projects.Single().Repositories);
        Assert.Equal("completed", services.GetRequiredService<IntegrationRequests>().Get(action.Id, "agent1").Status);
        Assert.Throws<CatalogError>(() => services.GetRequiredService<IntegrationRequests>().Get(action.Id, "agent2"));
    }
}
