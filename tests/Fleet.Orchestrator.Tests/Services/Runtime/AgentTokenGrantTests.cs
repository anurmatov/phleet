using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Fleet.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Services.Runtime;

/// <summary>
/// What <c>fleet-secrets</c> is told about agents that share one address (#1047): each grant is bound
/// to the token of the run that holds it, and ends with that run.
/// </summary>
public sealed class AgentTokenGrantTests : IAsyncLifetime
{
    private const string Key = "EXAMPLE_API_KEY";

    private readonly InMemoryAgentRuntime _runtime = new();
    private readonly ProvisioningHarness _harness;
    private readonly List<(string? Status, bool Granted)> _published = [];

    public AgentTokenGrantTests()
    {
        _harness = ProvisioningHarness.Create(new Dictionary<string, string?> { ["SecretProxy:Enabled"] = "true" }, _runtime);
        File.AppendAllText(_harness.EnvFile, $"{Key}=synthetic-bound-value\n");
        var ca = Path.Combine(_harness.BaseDir, SecretProxyState.CaDirectory);
        Directory.CreateDirectory(ca);
        File.WriteAllText(Path.Combine(ca, SecretProxyState.CaCertificateFile), "synthetic certificate\n");
        _runtime.TokensChanged = async () =>
        {
            Assert.Null(await _harness.SecretState.WriteAsync());
            _published.Add((await _runtime.GetStatusAsync("fleet-agent1"), Grants("agent1").Count > 0));
        };
    }

    public Task InitializeAsync() => _harness.SeedAsync(db =>
    {
        db.SecretBindings.Add(new SecretBinding { EnvKeyName = Key, Hosts = "api.example.test" });
        db.Agents.AddRange(NewAgent("agent1", 9001), NewAgent("agent2", 9002));
    });

    public async Task DisposeAsync()
    {
        Assert.Equal(0, _harness.DockerRequestCount);
        await _harness.DisposeAsync();
    }

    private static Agent NewAgent(string name, int port) => new()
    {
        Name = name, DisplayName = name, ShortName = name, Role = "tester", Model = "sonnet", Provider = "claude",
        ContainerName = "fleet-" + name, MemoryLimitMb = 512, HostPort = port, EnvRefs = [new() { EnvKeyName = Key }],
    };

    private List<SecretProxyGrant> Grants(string agent)
    {
        var state = SecretProxyState.TryParse(File.ReadAllText(_harness.SecretState.StatePath!), out var fault);
        Assert.Null(fault);
        return [.. state!.Grants.Where(g => g.Agent == agent)];
    }

    /// <summary>The agent holds its grants by the token of its current run, and by nothing else.</summary>
    private async Task<string> AssertHeldAsync(string agent)
    {
        var env = (await _runtime.InspectAsync("fleet-" + agent))!.Env!;
        var placeholder = env.Single(e => e!.StartsWith(Key + "=", StringComparison.Ordinal))![(Key.Length + 1)..];
        var grants = Grants(agent);
        Assert.Equal([Key, GitHubRoutes.Grant], grants.Select(g => g.Key).Order(StringComparer.Ordinal));
        Assert.Equal(SecretPlaceholders.Hash(placeholder), grants.Single(g => g.Key == Key).PlaceholderSha256);
        var token = _runtime.TokenOf("fleet-" + agent)!;
        Assert.All(grants, g => Assert.Equal((null, SecretPlaceholders.Hash(token)), (g.SourceIp, g.AuthTokenSha256)));
        return token;
    }

    [Fact]
    public async Task A_grant_is_bound_to_the_token_of_the_run_and_ends_with_it()
    {
        foreach (var name in new[] { "agent1", "agent2" })
        {
            var result = await _harness.Service.ProvisionAsync(name);
            Assert.True(result.Success, result.Message);
        }
        var first = await AssertHeldAsync("agent1");
        var other = await AssertHeldAsync("agent2");
        Assert.NotEqual(first, other);
        // In force before the agent ran: its first request must not be refused.
        Assert.Equal(("created", true), _published[0]);

        _harness.Registry.PreloadFromDbConfig(NewAgent("agent1", 9001));
        var lifecycle = new AgentLifecycle(
            _harness.Services.GetRequiredService<IServiceScopeFactory>(), _harness.Registry, _runtime, _harness.Service,
            new OperatorStops(), null!);
        var id = (await _runtime.InspectAsync("fleet-agent1"))!.Id;

        Assert.True((await lifecycle.StopAsync("agent1", id)).Saved);
        Assert.Empty(Grants("agent1"));
        Assert.True((await lifecycle.StartAsync("agent1", id)).Saved);
        var started = await AssertHeldAsync("agent1");
        Assert.True((await lifecycle.RestartAsync("agent1", id)).Saved);
        var restarted = await AssertHeldAsync("agent1");
        Assert.True((await _harness.Service.ReprovisionAsync("agent1")).Success);
        var reprovisioned = await AssertHeldAsync("agent1");
        Assert.Equal(5, new[] { first, other, started, restarted, reprovisioned }.Distinct().Count());

        Assert.True((await _harness.Service.DeprovisionAsync("agent1")).Success);
        Assert.Empty(Grants("agent1"));
        Assert.Equal(other, await AssertHeldAsync("agent2"));

        // The token itself is nowhere but in the runtime.
        var written = string.Concat(Directory.EnumerateFiles(_harness.BaseDir, "*", SearchOption.AllDirectories).Select(File.ReadAllText))
            + string.Join("\n", _harness.Logs.Entries.Select(e => e.Message));
        foreach (var token in new[] { first, other, started, restarted, reprovisioned })
            Assert.DoesNotContain(token, written);
    }

    [Fact]
    public void An_agent_without_a_usable_token_has_no_grant_rather_than_one_by_address()
    {
        string[] names = ["agent1", "agent2", "agent3"];
        var hash = SecretPlaceholders.Hash("synthetic");
        var held = names.Select((name, i) => new SecretProxyStateWriter.HeldGrant(i + 1, name, "fleet-" + name, Key, hash)).ToList();
        IReadOnlyList<SecretBinding> bindings = [new() { EnvKeyName = Key, Hosts = "api.example.test" }];
        var env = new Dictionary<string, string> { [Key] = "synthetic-bound-value" };
        SecretProxyState Build(IReadOnlyDictionary<string, string>? tokens) =>
            SecretProxyStateWriter.Build(bindings, held, env, _harness.SecretSettings, tokens: tokens);

        var byToken = Build(new Dictionary<string, string> { ["fleet-agent1"] = hash, ["fleet-agent2"] = "not-a-hash" });
        Assert.Equal(new SecretProxyGrant("agent1", null, Key, hash, hash), Assert.Single(byToken.Grants));
        Assert.Empty(Build(new Dictionary<string, string>()).Grants);

        var byAddress = Build(null);
        Assert.Equal(names, byAddress.Grants.Select(g => g.Agent));
        Assert.Equal(["10.213.96.17", "10.213.96.18", "10.213.96.19"], byAddress.Grants.Select(g => g.SourceIp));
        Assert.DoesNotContain("authToken", byAddress.Serialize());
    }
}
