using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Fleet.Shared;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

public sealed class LocalTokenRelayTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    [Theory]
    [InlineData(null)]
    [InlineData("example")]
    public async Task Token_updates_reach_the_handler_without_logging_credentials(string? profile)
    {
        await using var bus = new SqliteLocalFleetBus(Path.Combine(_directory.FullName, "broker.db"));
        var logger = new CapturingLogger<GroupRelayService>();
        var agent = new AgentOptions
        {
            Name = "worker", ShortName = "worker", Role = "worker", WorkDir = _directory.FullName,
            Provider = "claude", CredentialProfile = profile
        };
        await using var relay = new GroupRelayService(Options.Create(agent), Options.Create(new RabbitMqOptions()), logger, bus);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        relay.MessageReceived += (_, _, text, _, _, _, _, _, _, _, _) => received.TrySetResult(text);
        await relay.InitializeAsync(default);

        var payload = JsonSerializer.Serialize(new TokenUpdatePayload("claude", "sample-access", "sample-refresh", 123,
            null, null, null, null, null, Profile: profile));
        var update = new RelayMessage(0, RelaySender.TemporalBridge, payload, DateTimeOffset.UtcNow, RelayMessageType.TokenUpdate);
        await bus.PublishAsync(profile is null ? RelayBroker.TokenBroadcastExchange : RelayBroker.ProfileTokenExchange,
            profile is null ? "" : RelayBroker.ProfileTokenRoutingKey("claude", profile),
            RelayWire.Serialize(update, RelayShape.Envelope), mandatory: true);

        Assert.Equal(payload, await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains(logger.Entries, e => e.Message.Contains(RelayMessageType.TokenUpdate));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("sample-access") || e.Message.Contains("sample-refresh"));
    }

    public void Dispose() => _directory.Delete(true);
}
