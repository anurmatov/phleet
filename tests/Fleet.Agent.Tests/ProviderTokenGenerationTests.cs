using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Fleet.Agent.Services.Credentials;
using Fleet.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Fleet.Agent.Tests;

public sealed class ProviderTokenGenerationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("token-generation-");

    [Fact]
    public void LegacyPayloadDoesNotSerializeGeneration()
    {
        var payload = Message("legacy", null);
        Assert.False(JsonSerializer.SerializeToElement(payload).TryGetProperty("generation", out _));
    }

    [Fact]
    public async Task DelayedOldBroadcastCannotOverwriteReplacementAfterReceiverRestart()
    {
        var executor = Substitute.For<IAgentExecutor>();
        executor.TryStopProcessAsync().Returns(true);
        var path = Path.Combine(_dir.FullName, "credentials.json");
        var options = new AgentOptions { Name = "agent1", Role = "developer", Provider = "claude", WorkDir = _dir.FullName };
        ProviderTokenUpdater Receiver() => new(options, executor, NullLogger.Instance) { ClaudeCredentialsPath = path };

        await Receiver().ApplyAsync(JsonSerializer.Serialize(Message("replacement", 2)));
        var restarted = Receiver();
        await restarted.ApplyAsync(JsonSerializer.Serialize(Message("old", 1) with { ExpiresAt = 2_100_000_000_000 }));
        await restarted.ApplyAsync(JsonSerializer.Serialize(Message("legacy", null)));

        var oauth = JsonNode.Parse(await File.ReadAllTextAsync(path))!["claudeAiOauth"]!;
        Assert.Equal("replacement", oauth["accessToken"]!.GetValue<string>());
        await executor.Received(1).TryStopProcessAsync();
    }

    private static TokenUpdatePayload Message(string accessToken, long? generation) => new(
        "claude", accessToken, "sample-refresh", 2_000_000_000_000, null, null, null, null, null, generation);

    public void Dispose() => _dir.Delete(recursive: true);
}
