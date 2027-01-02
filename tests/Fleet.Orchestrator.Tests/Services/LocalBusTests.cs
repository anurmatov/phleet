using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class LocalBusTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public async Task Without_a_rabbit_host_heartbeats_and_buffered_config_changes_use_the_local_bus()
    {
        var path = Path.Combine(_directory, "bus.db");
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Broker:Backend"] = "local", ["Broker:LocalPath"] = path
        }).Build();
        var options = Options.Create(new RabbitMqOptions());
        var registry = new AgentRegistry(new TaskHistoryStore(), NullLogger<AgentRegistry>.Instance);
        await using var publisher = new AgentConfigPublisherService(options,
            NullLogger<AgentConfigPublisherService>.Instance, settings);
        await using var consumer = new HeartbeatConsumerService(options, registry, publisher, settings,
            NullLogger<HeartbeatConsumerService>.Instance);
        await consumer.StartAsync(default);
        Assert.True(consumer.IsConnected);
        Assert.True(publisher.IsEnabled);
        await using var agent = new SqliteLocalFleetBus(path);
        await agent.PublishAsync(OrchestratorBroker.Exchange, "heartbeat.agent1",
            JsonSerializer.SerializeToUtf8Bytes(new AgentHeartbeat("agent1", "idle", DateTimeOffset.UtcNow)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (registry.GetAll().Count == 0) await Task.Delay(10, timeout.Token);
        Assert.Equal("agent1", Assert.Single(registry.GetAll()).AgentName);

        await using var peer = new PeerConfigClient("", "", "", OrchestratorBroker.Exchange,
            [], [], NullLogger.Instance, "local", path);
        var change = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.OnKeysChanged = keys => { change.TrySetResult(keys); return Task.CompletedTask; };
        var queue = await peer.BindConfigQueueAsync();
        await using var config = new ConfigService(settings, options, Substitute.For<IServiceScopeFactory>(),
            NullLogger<ConfigService>.Instance);
        Assert.True(await config.TryPublishAclChangedAsync());
        Assert.False(change.Task.IsCompleted);
        await peer.ConsumeConfigChangesAsync(queue);
        Assert.Equal(ConfigService.AclChangedKey, Assert.Single(await change.Task.WaitAsync(timeout.Token)));
        await consumer.StopAsync(default);
        Assert.False(consumer.IsConnected);
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
