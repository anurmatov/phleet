using Fleet.Memory.Configuration;
using Fleet.Memory.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Memory.Tests;

/// <summary>
/// Unit tests for AclCacheService.CanRead() — verifies project-scoped ACL logic without
/// a live orchestrator or RabbitMQ connection.
///
/// AclCacheService is exercised via its internal InjectAcl helper (test-only) and the
/// public CanRead() / IsAclEnabled / IsAvailable surface.
/// </summary>
public class MemoryAclTests
{
    private sealed class BootstrapHandler : HttpMessageHandler
    {
        public string Body { get; set; } = "{\"acl\":{\"agent1\":[\"alpha\"]}}";
        public System.Net.HttpStatusCode Status { get; set; } = System.Net.HttpStatusCode.OK;
        public string? Authorization { get; private set; }
        public Uri? Url { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Authorization = request.Headers.Authorization?.ToString();
            Url = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task DisposeAsync_AfterHostShutdown_CanRunTwice()
    {
        var cache = MakeDisabled();
        await cache.StartAsync(CancellationToken.None);
        await cache.StopAsync(CancellationToken.None);

        await cache.DisposeAsync();
        await cache.DisposeAsync();
    }

    [Fact]
    public async Task Bootstrap_SendsOwnServiceIdentity_AndDoesNotReplaceSnapshotOnFailure()
    {
        var handler = new BootstrapHandler();
        await using var cache = new AclCacheService(Options.Create(new AclOptions { EnableProjectScopedAcl = true }),
            Options.Create(new OrchestratorOptions { BaseUrl = "https://orchestrator.example.test" }),
            NullLogger<AclCacheService>.Instance, new HttpClient(handler), new Fleet.Shared.Mcp.AgentIdentitySettings([new byte[32]]));
        await cache.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !cache.IsAvailable; i++) await Task.Delay(10);
        Assert.True(cache.IsAvailable);
        Assert.True(Fleet.Shared.AgentIdentityTokens.TryVerify(Fleet.Shared.AgentIdentityTokens.BearerOf(handler.Authorization),
            [new byte[32]], out var purpose, out var subject));
        Assert.Equal(("service", "fleet-memory"), (purpose, subject));
        Assert.Equal("https://orchestrator.example.test/internal/agent-project-access", handler.Url!.AbsoluteUri);
        Assert.True(cache.CanRead("agent1", "alpha").allowed);
        handler.Status = System.Net.HttpStatusCode.Unauthorized;
        handler.Body = "{\"acl\":{\"agent1\":[\"beta\"]}}";
        using var bound = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.RefreshAsync(bound.Token));
        Assert.True(cache.CanRead("agent1", "alpha").allowed);
        Assert.False(cache.CanRead("agent1", "beta").allowed);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("file:///secret")]
    [InlineData("https://user:password@example.test")]
    [InlineData("https://example.test?token=secret")]
    [InlineData("https://example.test#secret")]
    public void Bootstrap_InvalidDestinationRefusesWithoutEcho(string url)
    {
        var fault = Assert.Throws<InvalidOperationException>(() => new AclCacheService(Options.Create(new AclOptions()),
            Options.Create(new OrchestratorOptions { BaseUrl = url }), NullLogger<AclCacheService>.Instance,
            new Fleet.Shared.Mcp.AgentIdentitySettings([new byte[32]])));
        Assert.StartsWith("agent_identity_misconfigured", fault.Message);
        Assert.DoesNotContain(url, fault.Message);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates an AclCacheService with ACL enabled and a pre-populated cache.
    /// Bypasses HTTP and RabbitMQ (StartAsync is not called).
    /// </summary>
    private static AclCacheService MakeService(
        Dictionary<string, List<string>> acl,
        string[] publicProjects = null!,
        string operatorAgent = "",
        bool allowNoProject = false)
    {
        var aclOpts = Options.Create(new AclOptions
        {
            EnableProjectScopedAcl = true,
            AclPublicProjects = publicProjects ?? [],
            AclOperatorAgent = operatorAgent,
            AclAllowNoProject = allowNoProject,
        });
        var orchOpts = Options.Create(new OrchestratorOptions { BaseUrl = "http://unused" });
        var svc = new AclCacheService(aclOpts, orchOpts, NullLogger<AclCacheService>.Instance, new Fleet.Shared.Mcp.AgentIdentitySettings([new byte[32]]));
        svc.InjectAclForTesting(acl);
        return svc;
    }

    /// <summary>Creates a service with ACL disabled (feature flag off).</summary>
    private static AclCacheService MakeDisabled()
    {
        var aclOpts = Options.Create(new AclOptions { EnableProjectScopedAcl = false });
        var orchOpts = Options.Create(new OrchestratorOptions { BaseUrl = "http://unused" });
        var svc = new AclCacheService(aclOpts, orchOpts, NullLogger<AclCacheService>.Instance, new Fleet.Shared.Mcp.AgentIdentitySettings([new byte[32]]));
        svc.InjectAclForTesting([]);
        return svc;
    }

    // ── EnableProjectScopedAcl = false bypasses all filtering ─────────────────

    [Fact]
    public void Disabled_AllAgentsReadEverything()
    {
        var svc = MakeDisabled();
        var (allowed, _) = svc.CanRead("agent-x", "beta");
        Assert.True(allowed);
    }

    [Fact]
    public void Disabled_NoProjectMemoryReadable()
    {
        var svc = MakeDisabled();
        var (allowed, _) = svc.CanRead("agent-x", "");
        Assert.True(allowed);
    }

    // ── Agent with allow-list ["alpha"] ───────────────────────────────────────

    [Fact]
    public void AllowedProject_CanRead()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] });
        var (allowed, _) = svc.CanRead("agent-a", "alpha");
        Assert.True(allowed);
    }

    [Fact]
    public void DeniedProject_CannotRead()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] });
        var (allowed, reason) = svc.CanRead("agent-a", "beta");
        Assert.False(allowed);
        Assert.NotNull(reason);
    }

    [Fact]
    public void NoProjectSet_DeniedToNonWildcard()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] });
        var (allowed, _) = svc.CanRead("agent-a", "");
        Assert.False(allowed);
    }

    [Fact]
    public void NoProjectSet_DeniedToNullProject()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] });
        var (allowed, _) = svc.CanRead("agent-a", null);
        Assert.False(allowed);
    }

    // ── Agent with no rows (empty allow-list) ─────────────────────────────────

    [Fact]
    public void AgentNoRows_CannotReadProjectBeta()
    {
        var svc = MakeService(new()); // empty ACL map
        var (allowed, _) = svc.CanRead("new-agent", "beta");
        Assert.False(allowed);
    }

    [Fact]
    public void AgentNoRows_CannotReadNoProjectMemory()
    {
        var svc = MakeService(new());
        var (allowed, _) = svc.CanRead("new-agent", "");
        Assert.False(allowed);
    }

    // ── Wildcard agent ────────────────────────────────────────────────────────

    [Fact]
    public void WildcardAgent_CanReadAllProjects()
    {
        var svc = MakeService(new() { ["acto"] = ["*"] });
        Assert.True(svc.CanRead("acto", "alpha").allowed);
        Assert.True(svc.CanRead("acto", "beta").allowed);
        Assert.True(svc.CanRead("acto", "").allowed);  // no-project memory
    }

    [Fact]
    public void WildcardAgent_CanReadNullProject()
    {
        var svc = MakeService(new() { ["acto"] = ["*"] });
        var (allowed, _) = svc.CanRead("acto", null);
        Assert.True(allowed);
    }

    // ── Public projects ───────────────────────────────────────────────────────

    [Fact]
    public void PublicProject_AnyAgentCanRead()
    {
        var svc = MakeService(
            acl: new() { ["agent-a"] = ["alpha"] },
            publicProjects: ["runbooks"]);
        var (allowed, _) = svc.CanRead("agent-a", "runbooks");
        Assert.True(allowed);
    }

    [Fact]
    public void PublicProject_AgentWithNoRows_CanRead()
    {
        var svc = MakeService(
            acl: new(),
            publicProjects: ["runbooks"]);
        var (allowed, _) = svc.CanRead("new-agent", "runbooks");
        Assert.True(allowed);
    }

    // ── Agent name case-insensitivity ─────────────────────────────────────────

    [Fact]
    public void AgentNameCaseInsensitive()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] });
        Assert.True(svc.CanRead("AGENT-A", "alpha").allowed);
        Assert.True(svc.CanRead("Agent-A", "alpha").allowed);
    }

    // ── AclAllowNoProject flag ────────────────────────────────────────────────

    [Fact]
    public void AllowNoProject_False_DeniesNoProjectMemory()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] }, allowNoProject: false);
        var (allowed, _) = svc.CanRead("agent-a", "");
        Assert.False(allowed);
    }

    [Fact]
    public void AllowNoProject_True_PermitsNoProjectMemory()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] }, allowNoProject: true);
        var (allowed, _) = svc.CanRead("agent-a", "");
        Assert.True(allowed);
    }

    [Fact]
    public void AllowNoProject_True_PermitsNullProject()
    {
        var svc = MakeService(new() { ["agent-a"] = ["alpha"] }, allowNoProject: true);
        var (allowed, _) = svc.CanRead("agent-a", null);
        Assert.True(allowed);
    }

    [Fact]
    public void AllowNoProject_True_AgentWithNoRows_PermitsNoProjectMemory()
    {
        var svc = MakeService(new(), allowNoProject: true);
        var (allowed, _) = svc.CanRead("new-agent", "");
        Assert.True(allowed);
    }

    // ── IsAclEnabled flag ─────────────────────────────────────────────────────

    [Fact]
    public void IsAclEnabled_TrueWhenFlagOn()
    {
        var svc = MakeService(new());
        Assert.True(svc.IsAclEnabled);
    }

    [Fact]
    public void IsAclEnabled_FalseWhenFlagOff()
    {
        var svc = MakeDisabled();
        Assert.False(svc.IsAclEnabled);
    }
}
