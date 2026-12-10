using System.Text.Json;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.McpTools;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class LocalMediaProvisioningTests
{
    [Theory]
    [InlineData("claude", true, true)]
    [InlineData("codex", true, true)]
    [InlineData("gemini", true, true)]
    [InlineData("codex", false, false)]
    public void GeneratedConfig_RecordsGrantButNeverPublishesEndpointBeforeStartup(string provider, bool enabled, bool expected)
    {
        var agent = new Agent { Name = "agent1", DisplayName = "Agent 1", Role = "test", Model = "test", ContainerName = "agent1", Provider = provider, JournalEnabled = false };
        agent.Tools.Add(new() { ToolName = "mcp__local-media__send_media", IsEnabled = enabled });
        using var config = JsonDocument.Parse(AgentConfigFiles.GenerateMcpJson(agent, "http://memory.example/mcp"));
        Assert.False(config.RootElement.GetProperty("mcpServers").TryGetProperty("local-media", out _));
        Assert.Equal(expected, AgentConfigFiles.HasLocalMediaGrant(agent));
        Assert.Equal(expected, AgentConfigFiles.AllowedToolsFor(agent, "").Contains("mcp__local-media__send_media"));
    }

    [Fact]
    public void ReservedEndpoint_IsNotDiscoveredOrGivenHeaders()
    {
        var agent = new Agent { Name = "agent1", DisplayName = "Agent 1", Role = "test", Model = "test", ContainerName = "agent1", Provider = "codex" };
        agent.McpEndpoints.Add(new() { McpName = "LOCAL-MEDIA", Url = "https://example.test/mcp", TransportType = "http" });
        Assert.Throws<InvalidOperationException>(() => AgentConfigFiles.GenerateMcpJson(agent, "http://memory.example/mcp"));
        Assert.NotNull(McpHeaderMappings.DescribeEndpointFault("LOCAL-MEDIA", "https://example.test/mcp", "http", "codex"));
        Assert.Null(Assert.Single(McpToolPlan.Build(agent, new Dictionary<string, string>(), [], "http://memory.example/mcp", () => null),
            entry => entry.Name == "LOCAL-MEDIA").Target);
    }
}
