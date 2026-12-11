using System.Text.Json;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.McpTools;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// The retired agent-local media server (#660): a stale <c>mcp__local-media__send_media</c> grant is
/// inert. It is still canonicalised in the allow-lists as before, publishes no endpoint, confers no
/// fleet server grant and asks Docker for nothing special; the <c>local-media</c> endpoint name stays reserved.
/// </summary>
public sealed class LocalMediaProvisioningTests
{
    private const string StaleGrant = "mcp__local-media__send_media";

    private static Agent NewAgent(string provider = "codex", string name = "agent1") => new()
    {
        Name = name, DisplayName = "Agent 1", Role = "test", Model = "test", ContainerName = "fleet-" + name,
        Provider = provider, MemoryLimitMb = 512, JournalEnabled = false,
    };

    [Theory]
    [InlineData("claude", "mcp__local-media__send_media", true, true)]
    [InlineData("codex", "mcp__local-media__send_media", true, true)]
    [InlineData("gemini", "mcp__local-media__send_media", true, true)]
    [InlineData("claude", "MCP__Local-Media__Send_Media", true, true)]
    [InlineData("codex", "MCP__LOCAL-MEDIA__SEND_MEDIA", true, true)]
    [InlineData("codex", "mcp__local-media__send_media", false, false)]
    public void StaleGrant_IsCanonicalisedAsBefore_ButPublishesNothing(string provider, string stored, bool enabled, bool listed)
    {
        var agent = NewAgent(provider);
        agent.Tools.Add(new() { ToolName = stored, IsEnabled = enabled });

        using var config = JsonDocument.Parse(AgentConfigFiles.GenerateMcpJson(agent, "http://memory.example/mcp"));
        Assert.False(config.RootElement.GetProperty("mcpServers").TryGetProperty("local-media", out _));

        var allowed = AgentConfigFiles.AllowedToolsFor(agent, "");
        Assert.Equal(listed, allowed.Contains(StaleGrant));
        Assert.DoesNotContain(allowed, t => t.Contains("local-media", StringComparison.OrdinalIgnoreCase) && t != StaleGrant);

        using var settings = JsonDocument.Parse(AgentConfigFiles.GenerateSettingsJson(agent, ""));
        var allow = settings.RootElement.GetProperty("permissions").GetProperty("allow").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(listed, allow.Contains(StaleGrant));
        Assert.DoesNotContain(allow, t => t!.Contains("local-media", StringComparison.OrdinalIgnoreCase) && t != StaleGrant);

        // Not a grant on any fleet server: in particular not fleet-telegram's send_message.
        Assert.DoesNotContain(AgentConfigFiles.EffectiveMcpGrants(agent, ""), g => g.Contains("local-media", StringComparison.OrdinalIgnoreCase)
            || g.StartsWith("mcp__fleet-telegram", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ReservedEndpoint_IsNotDiscoveredOrGivenHeaders()
    {
        var agent = NewAgent();
        agent.McpEndpoints.Add(new() { McpName = "LOCAL-MEDIA", Url = "https://example.test/mcp", TransportType = "http" });
        var refused = Assert.Throws<InvalidOperationException>(() => AgentConfigFiles.GenerateMcpJson(agent, "http://memory.example/mcp"));
        Assert.Equal(AgentConfigFiles.LocalMediaEndpointFault, refused.Message);
        Assert.Equal(AgentConfigFiles.LocalMediaEndpointFault,
            McpHeaderMappings.DescribeEndpointFault("LOCAL-MEDIA", "https://example.test/mcp", "http", "codex")?.Code);
        Assert.Null(Assert.Single(McpToolPlan.Build(agent, new Dictionary<string, string>(), [], "http://memory.example/mcp", () => null),
            entry => entry.Name == "LOCAL-MEDIA").Target);
    }

    /// <summary>
    /// Through the real provisioning service and Docker request: an agent holding the stale grant is
    /// created exactly as it is without it — ordinary Docker IPC, no <c>IpcMode</c>, no startup proof.
    /// </summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task StaleGrant_ProvisionsOrdinaryIpc_SameCreateRequestAsWithout(string provider)
    {
        await using var harness = ProvisioningHarness.Create();
        var agent = NewAgent(provider);
        agent.Tools.Add(new() { ToolName = StaleGrant, IsEnabled = true });
        await harness.SeedAsync(db => db.Agents.Add(agent));

        var withGrant = await harness.Service.ProvisionAsync("agent1");
        Assert.True(withGrant.Success, withGrant.Message);

        await harness.MutateAsync(async db => db.AgentTools.Remove(await db.AgentTools.SingleAsync()));
        var withoutGrant = await harness.Service.ProvisionAsync("agent1");
        Assert.True(withoutGrant.Success, withoutGrant.Message);

        Assert.Equal(2, harness.CreateBodies.Count);
        Assert.Equal(harness.CreateBodies[1], harness.CreateBodies[0]);
        using var body = JsonDocument.Parse(harness.CreateBodies[0]);
        Assert.False(body.RootElement.GetProperty("HostConfig").TryGetProperty("IpcMode", out _));
        Assert.DoesNotContain(body.RootElement.GetProperty("Env").EnumerateArray(),
            e => e.GetString()!.StartsWith("FLEET_LOCAL_MEDIA", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("FLEET_LOCAL_MEDIA_PRIVATE_SHM", harness.CreateBodies[0], StringComparison.OrdinalIgnoreCase);
    }
}
