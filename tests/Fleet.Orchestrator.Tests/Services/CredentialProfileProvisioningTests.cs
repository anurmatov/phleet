using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// #817: a named credential profile is mounted at the provider's seed path instead of the default,
/// and a profiled agent is refused — never given the default — when its profile, login mode or
/// effective image (overrides included, single and bulk) cannot carry it.
/// </summary>
public sealed class CredentialProfileProvisioningTests
{
    private const string Supported = "fleet:agent-profiles";
    private const string Unsupported = "fleet:agent-old";

    private static Agent NewAgent(string name, string? profile, string provider = "claude") => new()
    {
        Name = name,
        DisplayName = name,
        Role = "developer",
        Model = provider == "codex" ? "gpt-5" : "claude-sonnet-4-6",
        Provider = provider,
        ContainerName = $"fleet-{name}",
        MemoryLimitMb = 512,
        CredentialProfile = profile,
    };

    private static ProvisioningHarness Harness()
    {
        var harness = ProvisioningHarness.Create();
        harness.ImageLabels[Supported] = new Dictionary<string, string> { ["io.phleet.credential-profiles"] = "1" };
        harness.ImageLabels[Unsupported] = new Dictionary<string, string>();
        harness.ImageLabels[ProvisioningOptions.DefaultAgentImage] = harness.ImageLabels[Supported];
        WriteClaude(Path.Combine(harness.BaseDir, ".claude-credentials.json"));
        WriteClaude(Path.Combine(harness.BaseDir, "provider-profiles", "claude", "work.json"));
        return harness;
    }

    private static void WriteClaude(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var expires = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeMilliseconds();
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            claudeAiOauth = new { accessToken = "sample-access", refreshToken = "sample-refresh", expiresAt = expires },
        }));
    }

    private static List<string> Binds(string createBody) =>
        JsonNode.Parse(createBody)!["HostConfig"]!["Binds"]!.AsArray().Select(b => b!.GetValue<string>()).ToList();

    [Fact]
    public async Task A_profiled_agent_mounts_its_profile_at_the_seed_path_and_its_settings_name_the_profile()
    {
        await using var harness = Harness();
        await harness.SeedAsync(db => db.Agents.Add(NewAgent("agent1", "work")));

        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        var binds = Binds(Assert.Single(harness.CreateBodies));
        Assert.Contains(binds, b => b.EndsWith("/provider-profiles/claude/work.json:/root/.claude-host/.credentials.json:ro", StringComparison.Ordinal));
        Assert.DoesNotContain(binds, b => b.Contains(".claude-credentials.json", StringComparison.Ordinal));
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(harness.GeneratedDir("fleet-agent1"), "appsettings.json")))!;
        Assert.Equal("work", settings["Agent"]!["CredentialProfile"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_default_agent_keeps_the_default_mount_and_its_settings_name_no_profile()
    {
        await using var harness = Harness();
        await harness.SeedAsync(db => db.Agents.Add(NewAgent("agent1", null)));

        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        var binds = Binds(Assert.Single(harness.CreateBodies));
        Assert.Contains(binds, b => b.EndsWith("/.claude-credentials.json:/root/.claude-host/.credentials.json:ro", StringComparison.Ordinal));
        Assert.DoesNotContain(binds, b => b.Contains("provider-profiles", StringComparison.Ordinal));
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(harness.GeneratedDir("fleet-agent1"), "appsettings.json")))!;
        Assert.Null(settings["Agent"]!["CredentialProfile"]);
    }

    [Theory]
    [InlineData("missing-profile")]
    [InlineData("pinned-old-image")]
    [InlineData("image-not-inspectable")]
    [InlineData("local-model")]
    public async Task A_profiled_agent_that_cannot_use_its_profile_is_refused_before_any_container_change(string scenario)
    {
        await using var harness = Harness();
        var agent = NewAgent("agent1", scenario == "missing-profile" ? "team-a" : "work");
        if (scenario == "pinned-old-image") agent.Image = Unsupported;
        if (scenario == "image-not-inspectable") agent.Image = "fleet:never-pulled";
        if (scenario == "local-model")
        {
            agent.LocalBaseUrl = "http://inference-host:11434";
            agent.Model = "qwen3.8:27b-agent";
        }
        await harness.SeedAsync(db => db.Agents.Add(agent));

        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.False(result.Success);
        Assert.Contains(CredentialProfileGuard.Unavailable, result.Message);
        Assert.Empty(harness.CreateBodies);
    }

    [Fact]
    public async Task A_single_reprovision_override_without_profile_support_is_refused()
    {
        await using var harness = Harness();
        await harness.SeedAsync(db => db.Agents.Add(NewAgent("agent1", "work")));
        harness.ContainerExists = true;

        var refused = await harness.Service.ReprovisionAsync("agent1", Unsupported);
        Assert.False(refused.Success);
        Assert.Contains(CredentialProfileGuard.Unavailable, refused.Message);
        Assert.Empty(harness.CreateBodies);

        var accepted = await harness.Service.ReprovisionAsync("agent1", Supported);
        Assert.True(accepted.Success, accepted.Message);
    }

    [Fact]
    public async Task A_bulk_override_without_profile_support_refuses_only_the_profiled_agents()
    {
        await using var harness = Harness();
        await harness.SeedAsync(db =>
        {
            db.Agents.Add(NewAgent("agent1", "work"));
            db.Agents.Add(NewAgent("agent2", null));
        });
        harness.RunningContainers = ["fleet-agent1", "fleet-agent2"];
        harness.ContainerExists = true;

        var results = await harness.Service.ReprovisionRunningAsync(Unsupported);

        var profiled = Assert.Single(results, r => r.AgentName == "agent1");
        Assert.False(profiled.Success);
        Assert.Contains(CredentialProfileGuard.Unavailable, profiled.Message);
        Assert.True(Assert.Single(results, r => r.AgentName == "agent2").Success);
    }
}
