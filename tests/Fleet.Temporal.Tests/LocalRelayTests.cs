using System.Text;
using Fleet.Shared;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Mcp;
using Fleet.Temporal.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;

namespace Fleet.Temporal.Tests;

public sealed class LocalRelayTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    [Fact]
    public async Task Local_directive_and_reply_complete_the_registered_task_without_a_broker_host()
    {
        var path = Path.Combine(_directory.FullName, "broker.db");
        await using var bridge = new SqliteLocalFleetBus(path);
        await using var agent = new SqliteLocalFleetBus(path);
        var registry = new TaskCompletionRegistry(NullLogger<TaskCompletionRegistry>.Instance);
        await using var listener = new TemporalRelayListener(Options.Create(new RabbitMqOptions { Host = "" }),
            registry, Substitute.For<ITemporalClientFactory>(), NullLogger<TemporalRelayListener>.Instance, bus: bridge);
        await listener.StartAsync(default);
        Assert.Equal("consuming", listener.State);
        await using var worker = await agent.SubscribeAsync(new(RelayBroker.Exchange, ExchangeKind.Direct,
            RelayBroker.AgentQueue("worker"), "worker"), async delivery =>
        {
            var request = RelayWire.Deserialize(Encoding.UTF8.GetString(delivery.Body.Span))!;
            var response = new RelayMessage(0, "worker", request.Text, DateTimeOffset.UtcNow,
                RelayMessageType.Response, TaskId: request.TaskId);
            await agent.PublishAsync(RelayBroker.Exchange, RelayBroker.TemporalBridgeKey,
                RelayWire.Serialize(response, RelayShape.Agent));
            return DeliveryDisposition.Ack;
        });
        var pending = registry.Register("task");
        var directive = new RelayMessage(0, RelaySender.TemporalBridge, "sample", DateTimeOffset.UtcNow,
            RelayMessageType.Directive, TaskId: "task");
        await RelayPublisher.PublishAsync(bridge, Substitute.For<IConnectionFactory>(), RelayBroker.Exchange,
            "worker", RelayWire.Serialize(directive, RelayShape.Delegation), default);
        Assert.Equal("sample", (await pending.Task.WaitAsync(TimeSpan.FromSeconds(10))).Text);
        await listener.StopAsync(default);
    }

    public void Dispose() => _directory.Delete(true);
}
