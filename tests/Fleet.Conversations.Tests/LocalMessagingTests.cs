using System.Text;
using System.Text.Json;
using Fleet.Comms;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Conversations.Tests;

public sealed class LocalMessagingTests(MySqlFixture mysql) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    [Fact]
    public async Task Independent_hosts_exchange_config_heartbeats_relay_and_committed_conversation_events()
    {
        var path = Path.Combine(_directory.FullName, "broker.db");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var orchestrator = new SqliteLocalFleetBus(path);
        await orchestrator.DeclareExchangeAsync(OrchestratorBroker.Exchange, ExchangeKind.Topic, true);
        var beat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var heartbeat = await orchestrator.SubscribeAsync(new(OrchestratorBroker.Exchange,
            ExchangeKind.Topic, OrchestratorBroker.HeartbeatQueue, "heartbeat.worker"), _ =>
        {
            beat.TrySetResult();
            return Task.FromResult(DeliveryDisposition.Ack);
        });
        await using var peer = new PeerConfigClient("", "", "", OrchestratorBroker.Exchange,
            [], [], NullLogger.Instance, "local", path);
        var change = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.OnKeysChanged = keys => { change.TrySetResult(keys); return Task.CompletedTask; };
        await peer.ConsumeConfigChangesAsync(await peer.BindConfigQueueAsync());
        await orchestrator.PublishAsync(OrchestratorBroker.Exchange, OrchestratorBroker.ConfigChanged,
            JsonSerializer.SerializeToUtf8Bytes(new ConfigChangedEvent(["sample"])));
        Assert.Equal("sample", Assert.Single(await change.Task.WaitAsync(ct)));

        await using var comms = new SqliteLocalFleetBus(path);
        var commands = new LocalOutboxTransport(comms, ConversationBroker.CommandExchange, NullLogger.Instance);
        var events = new LocalOutboxTransport(comms, ConversationBroker.EventExchange, NullLogger.Instance);
        await commands.DeclareExchangesAsync(ct);
        var store = mysql.CreateStore();
        await using var south = await SouthTestHost.StartAsync(store);
        var conversationId = (await store.OpenConversationAsync(new OpenConversationRequest
        {
            ChannelId = "client", ExternalRef = "example", PrincipalId = "reader", AgentName = "example-agent"
        })).ConversationId;
        var submissionId = Ulid.NewUlid();
        var kind = ConversationEventKind.SubmissionCreate;
        await store.AcceptSubmissionAsync(new AcceptSubmissionRequest
        {
            ConversationId = conversationId, ExternalSubmissionId = submissionId,
            PayloadFingerprint = PayloadFingerprint.Compute("hello", null, conversationId), CommandKind = kind,
            CommandPayloadJson = JsonSerializer.Serialize(new
            {
                kind, principalId = "reader", channelId = "client", conversationId, submissionId, payload = new { text = "hello" }
            })
        });
        // No agent has started yet: the producer must bind the durable queue.
        var publisher = new OutboxPublisher(mysql.ConnectionString, OutboxPublisher.CommandTable, commands,
            mysql.Options, NullLogger.Instance);
        Assert.Equal(1, await publisher.DrainOnceAsync(ct));
        await using var runtime = AgentRuntime.Start(new SouthRoundTripTests.StubExecutor("answer", TimeSpan.Zero, 0),
            null, path, south);
        await beat.Task.WaitAsync(ct);

        StoredEvent? final;
        do
        {
            await Task.Delay(25, ct);
            final = (await store.ReadAsync(new ReadConversationRequest
            {
                ConversationId = conversationId, PrincipalId = "reader", AfterSeq = 0, Limit = 100
            })).Events.SingleOrDefault(e => e.Kind == ConversationEventKind.TurnFinal);
        } while (final is null);
        Assert.Contains("answer", final.PayloadJson);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reader = await orchestrator.SubscribeAsync(new(ConversationBroker.EventExchange,
            ExchangeKind.Direct, "reader", conversationId), delivery =>
        {
            if (delivery.Headers?["MessageId"] == final.EventId) observed.TrySetResult();
            return Task.FromResult(DeliveryDisposition.Ack);
        });
        var notices = new OutboxPublisher(mysql.ConnectionString, OutboxPublisher.EventTable, events,
            mysql.Options, NullLogger.Instance);
        Assert.True(await notices.DrainOnceAsync(ct) > 0);
        await observed.Task.WaitAsync(ct);

        var response = new TaskCompletionSource<RelayMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bridge = await orchestrator.SubscribeAsync(new(RelayBroker.Exchange, ExchangeKind.Direct,
            RelayBroker.TemporalBridgeQueue, RelayBroker.TemporalBridgeKey), delivery =>
        {
            response.TrySetResult(RelayWire.Deserialize(Encoding.UTF8.GetString(delivery.Body.Span))!);
            return Task.FromResult(DeliveryDisposition.Ack);
        });
        var directive = new RelayMessage(0, RelaySender.TemporalBridge, "report", DateTimeOffset.UtcNow,
            RelayMessageType.Directive, TaskId: "job");
        await orchestrator.PublishAsync(RelayBroker.Exchange, "worker", RelayWire.Serialize(directive, RelayShape.Delegation));
        var reply = await response.Task.WaitAsync(ct);
        Assert.Equal("job", reply.TaskId);
        Assert.Equal(RelayMessageType.Response, reply.Type);
        Assert.Contains("answer", reply.Text);
    }

    [Fact]
    public async Task A_pending_turn_does_not_block_the_next_command_or_receive_unbound_tokens()
    {
        await using var bus = new SqliteLocalFleetBus(Path.Combine(_directory.FullName, "bus.db"));
        await bus.DeclareExchangeAsync("tokens", ExchangeKind.Fanout, true);
        await bus.DeclareExchangeAsync("commands", ExchangeKind.Direct, true);
        var tokenBinding = new SubscriptionOptions("tokens", ExchangeKind.Fanout, "worker", "");
        await bus.SetBindingAsync(tokenBinding, true);
        await bus.SetBindingAsync(tokenBinding, false);
        await bus.PublishAsync("tokens", "", "unexpected"u8.ToArray());

        var commit = new TaskCompletionSource<DeliveryDisposition>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = System.Threading.Channels.Channel.CreateUnbounded<string>();
        await using var subscription = await bus.SubscribeAsync(new("commands", ExchangeKind.Direct,
            "worker", "worker", Prefetch: 2), delivery =>
        {
            received.Writer.TryWrite(Encoding.UTF8.GetString(delivery.Body.Span));
            return commit.Task;
        });
        try
        {
            await bus.PublishAsync("commands", "worker", "turn"u8.ToArray());
            await bus.PublishAsync("commands", "worker", "cancel"u8.ToArray());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.Equal("turn", await received.Reader.ReadAsync(timeout.Token));
            Assert.Equal("cancel", await received.Reader.ReadAsync(timeout.Token));
        }
        finally { commit.SetResult(DeliveryDisposition.Ack); }
    }

    public void Dispose() => _directory.Delete(true);
}
