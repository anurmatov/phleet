using System.Text.Json;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// The <c>fleet-comms</c> MCP entry (#868): it carries a token that sends as the agent and does
/// nothing else, it is written only for the chat service's own address, and an agent without the
/// entry is provisioned as before.
/// </summary>
public sealed class ChatSendProvisioningTests
{
    private const string SouthUrl = "http://chat.example.test:9000";
    private static readonly string Key = Convert.ToBase64String(new byte[32]).TrimEnd('=');

    private static Dictionary<string, string?> Config(string? key = null) =>
        new() { ["Journal:TokenKey"] = key ?? Key, ["Chat:SouthUrl"] = SouthUrl };

    private static JournalTokenService Tokens(string? key = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(Config(key)).Build());

    private static Agent NewAgent(string? sendUrl, string provider = "claude", bool chat = true) => new()
    {
        Name = "agent1", DisplayName = "Agent1", Role = "test", ContainerName = "fleet-agent1", WorkDir = "/workspace",
        Provider = provider, Model = "model", ChatEnabled = chat,
        EnvRefs = provider == "gemini" ? [new() { EnvKeyName = "GEMINI_API_KEY" }] : [],
        Networks = [new() { NetworkName = "fleet-net" }],
        McpEndpoints = sendUrl is null ? [] : [new() { McpName = SignIn.SendServer, Url = sendUrl, TransportType = "http" }],
        Tools = [new() { ToolName = "mcp__fleet-comms__send_to_owner", IsEnabled = true }],
    };

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("gemini")]
    public async Task TheEntry_CarriesTheAgentsSendToken_AndNoFileHoldsTheSouthTokenBesideIt(string provider)
    {
        await using var harness = ProvisioningHarness.Create(Config());
        File.AppendAllText(harness.EnvFile, "GEMINI_API_KEY=synthetic-gemini-api-key\n");
        await harness.SeedAsync(db => db.Agents.Add(NewAgent($"{SouthUrl}/mcp", provider)));

        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        var raw = await File.ReadAllTextAsync(Path.Combine(harness.GeneratedDir("fleet-agent1"), ".mcp.json"));
        using var mcp = JsonDocument.Parse(raw);
        var entry = mcp.RootElement.GetProperty("mcpServers").GetProperty(SignIn.SendServer);
        Assert.Equal($"{SouthUrl}/mcp", entry.GetProperty("url").GetString());
        var authorization = entry.GetProperty("headers").GetProperty("Authorization").GetString()!;
        Assert.StartsWith("Bearer ", authorization);
        Assert.True(Tokens().TryVerify(authorization["Bearer ".Length..], SignIn.SendTokenPurpose, out var subject));
        Assert.Equal("agent1", subject);
        Assert.DoesNotContain("cj1.south.", raw);
        // The token is in this one place and in no log line.
        Assert.Equal(2, raw.Split("cj1.").Length);
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Message.Contains("cj1.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://elsewhere.example.test:9000/mcp", true, true, "chat_send_origin_untrusted")]
    [InlineData("http://chat.example.test/mcp", true, true, "chat_send_origin_untrusted")]
    [InlineData("https://chat.example.test:9000/mcp", true, true, "chat_send_origin_untrusted")]
    [InlineData("http://chat.example.test:9000@elsewhere.example.test/mcp", true, true, "chat_send_origin_untrusted")]
    [InlineData("not a url", true, true, "chat_send_origin_untrusted")]
    [InlineData(SouthUrl + "/mcp", false, true, "chat_send_unavailable")]
    [InlineData(SouthUrl + "/mcp", true, false, "chat_send_unavailable")]
    public async Task AnEntryThatMayNotHaveTheToken_StopsProvisioningBeforeDocker(string url, bool chat, bool key, string expected)
    {
        await using var harness = ProvisioningHarness.Create(Config(key ? null : ""));
        await harness.SeedAsync(db => db.Agents.Add(NewAgent(url, chat: chat)));

        Assert.Contains((await harness.Service.PreviewAsync("agent1")).Diffs, d => d.StartsWith(expected, StringComparison.Ordinal));
        var asked = harness.DockerRequestCount;

        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.False(result.Success);
        Assert.StartsWith(expected, result.Message);
        Assert.Equal(asked, harness.DockerRequestCount);
        Assert.False(File.Exists(Path.Combine(harness.GeneratedDir("fleet-agent1"), ".mcp.json")));
        Assert.Null(ChatAgents.SendTokenFor(NewAgent(url, chat: chat), Tokens(key ? null : ""), SouthUrl));
    }

    /// <summary>
    /// The grant alone changes nothing: without the entry no send token is minted, whether or not
    /// chat applies, and nothing is refused.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutTheEntry_NothingIsMintedOrRefused(bool chat)
    {
        await using var harness = ProvisioningHarness.Create(Config());
        await harness.SeedAsync(db => db.Agents.Add(NewAgent(sendUrl: null, chat: chat)));

        Assert.DoesNotContain((await harness.Service.PreviewAsync("agent1")).Diffs, d => d.Contains("chat_send", StringComparison.Ordinal));
        var result = await harness.Service.ProvisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        foreach (var name in new[] { ".mcp.json", "appsettings.json", "settings.json" })
            Assert.DoesNotContain("cj1.send.", await File.ReadAllTextAsync(Path.Combine(harness.GeneratedDir("fleet-agent1"), name)));
    }
}
