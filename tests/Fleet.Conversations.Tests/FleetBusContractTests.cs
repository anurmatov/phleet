using System.Threading.Channels;
using Fleet.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Fleet.Conversations.Tests;

// This suite runs in the CI job with a real RabbitMQ service. Neither backend is skipped.
public sealed class FleetBusContractTests : IDisposable
{
    private readonly string _exchange = "bus." + Guid.NewGuid().ToString("N");
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    private string FileName => Path.Combine(_directory, "bus.db");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private IFleetBus Open(bool local) => FleetBusRegistration.Create(local ? "local" : null, FileName, () =>
        new RabbitMqFleetBus(new ConnectionFactory
        {
            Uri = new Uri(Environment.GetEnvironmentVariable(RabbitMqFixture.Variable)
                ?? throw new InvalidOperationException("The bus contract requires the conversation broker."))
        }, NullLogger.Instance));

    private static Func<BusDelivery, Task<DeliveryDisposition>> Collect(Channel<BusDelivery> sink) =>
        delivery =>
        {
            sink.Writer.TryWrite(delivery);
            return Task.FromResult(DeliveryDisposition.Ack);
        };

    private static Task<BusDelivery> Next(Channel<BusDelivery> sink) =>
        sink.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Topic_matches_whole_words_and_hash_matches_zero_or_more(bool local)
    {
        await using var bus = Open(local);
        await bus.DeclareExchangeAsync(_exchange, ExchangeKind.Topic, true);
        Assert.True(bus.IsConnected);
        var one = Channel.CreateUnbounded<BusDelivery>();
        var many = Channel.CreateUnbounded<BusDelivery>();
        await using var a = await bus.SubscribeAsync(new(_exchange, ExchangeKind.Topic, _exchange + ".a",
            "heartbeat.*", false, true), Collect(one));
        await using var b = await bus.SubscribeAsync(new(_exchange, ExchangeKind.Topic, _exchange + ".b",
            "#.agent1", false, true), Collect(many));
        foreach (string key in new[] { "heartbeat", "agent1", "heartbeat.extra.agent1", "heartbeat.agent1" })
            await bus.PublishAsync(_exchange, key, "ok"u8.ToArray(), new Dictionary<string, string> { ["tag"] = "v" });
        var item = await Next(one);
        Assert.Equal("heartbeat.agent1", item.RoutingKey);
        Assert.Equal("v", item.Headers!["tag"]);
        Assert.Equal("agent1", (await Next(many)).RoutingKey);
        Assert.Equal("heartbeat.extra.agent1", (await Next(many)).RoutingKey);
        Assert.Equal("heartbeat.agent1", (await Next(many)).RoutingKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fanout_isolated_exclusive_queues_disappear_on_unsubscribe_and_disconnect(bool local)
    {
        // The first teardown on a quiet broker can miss the RabbitMQ 4 auto-delete race.
        for (int i = 0; i < 3; i++) await CheckFanoutTeardown(local, $"{_exchange}.{i}");
    }

    private async Task CheckFanoutTeardown(bool local, string exchange)
    {
        await using var bus = Open(local);
        await using var other = Open(local);
        await bus.DeclareExchangeAsync(exchange, ExchangeKind.Fanout, true);
        var options = new SubscriptionOptions(exchange, ExchangeKind.Fanout, exchange, "", false, true);
        var first = Channel.CreateUnbounded<BusDelivery>();
        var second = Channel.CreateUnbounded<BusDelivery>();
        var subscription = await bus.SubscribeAsync(options, Collect(first));
        await other.SubscribeAsync(options with { Queue = exchange + ".b" }, Collect(second));
        await Assert.ThrowsAnyAsync<Exception>(() => other.SubscribeAsync(options, Collect(second)));
        await bus.PublishAsync(exchange, "one", default);
        Assert.Equal("one", (await Next(first)).RoutingKey);
        Assert.Equal("one", (await Next(second)).RoutingKey);
        await subscription.DisposeAsync();
        await other.DisposeAsync();
        await bus.PublishAsync(exchange, "absent", default);
        await using var a = await bus.SubscribeAsync(options, Collect(first));
        await using var b = await bus.SubscribeAsync(options with { Queue = exchange + ".b" }, Collect(second));
        await bus.PublishAsync(exchange, "two", default);
        Assert.Equal("two", (await Next(first)).RoutingKey);
        Assert.Equal("two", (await Next(second)).RoutingKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Durable_direct_queue_survives_reopen_with_expiry_and_dispositions(bool local)
    {
        var options = new SubscriptionOptions(_exchange, ExchangeKind.Direct, _exchange, "agent1",
            Arguments: ConversationBroker.CommandQueueArguments());
        var seen = Channel.CreateUnbounded<BusDelivery>();
        await using (var writer = Open(local))
        {
            await writer.DeclareExchangeAsync(_exchange, ExchangeKind.Direct, true);
            await (await writer.SubscribeAsync(options, Collect(seen))).DisposeAsync();
            await writer.PublishAsync(_exchange, "other", new byte[] { 0 });
            await writer.PublishAsync(_exchange, "agent1", new byte[] { 1 }, expirationMs: 50);
            await writer.PublishAsync(_exchange, "agent1", new byte[] { 2 });
        }
        await Task.Delay(200);
        await using var reader = Open(local);
        var attempts = 0;
        var sub = await reader.SubscribeAsync(options, item =>
        {
            seen.Writer.TryWrite(item);
            return Task.FromResult(++attempts == 1 ? DeliveryDisposition.NackRequeue : DeliveryDisposition.NackDrop);
        });
        Assert.Equal(2, (await Next(seen)).Body.Span[0]);
        Assert.Equal(2, (await Next(seen)).Body.Span[0]);
        await sub.DisposeAsync();
        await using var again = await reader.SubscribeAsync(options, Collect(seen));
        await reader.PublishAsync(_exchange, "agent1", new byte[] { 3 });
        Assert.Equal(3, (await Next(seen)).Body.Span[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_connections_deliver_once_per_queue(bool local)
    {
        await using var reader = Open(local);
        await reader.DeclareExchangeAsync(_exchange, ExchangeKind.Direct, true);
        var seen = Channel.CreateUnbounded<BusDelivery>();
        var options = new SubscriptionOptions(_exchange, ExchangeKind.Direct, _exchange, "key");
        await using var sub = await reader.SubscribeAsync(options, Collect(seen));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(n => Task.Run(async () =>
        {
            await using var writer = Open(local);
            for (int i = 0; i < 10; i++)
                await writer.PublishAsync(_exchange, "key", new byte[] { (byte)(10 * n + i) });
        })));
        var values = new HashSet<byte>();
        for (int i = 0; i < 40; i++) Assert.True(values.Add((await Next(seen)).Body.Span[0]));
        await sub.DisposeAsync();
        await using var next = await reader.SubscribeAsync(options, Collect(seen));
        await reader.PublishAsync(_exchange, "key", new byte[] { 99 });
        Assert.Equal(99, (await Next(seen)).Body.Span[0]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Local_consumer_recovers_after_writer_outlasts_busy_timeout(bool autoAck, bool stopWhileLocked)
    {
        var options = new SubscriptionOptions(_exchange, ExchangeKind.Direct, _exchange, "key", AutoAck: autoAck);
        var seen = Channel.CreateUnbounded<BusDelivery>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var bus = Open(true))
        {
            await bus.DeclareExchangeAsync(_exchange, ExchangeKind.Direct, true);
            await using var writer = new SqliteConnection($"Data Source={FileName};Pooling=False");
            await writer.OpenAsync();
            var calls = 0;
            var sub = await bus.SubscribeAsync(options, async item =>
            {
                seen.Writer.TryWrite(item);
                if (++calls != 1) return DeliveryDisposition.Ack;
                await release.Task.WaitAsync(Timeout);
                return DeliveryDisposition.NackRequeue;
            });
            await bus.PublishAsync(_exchange, "key", new byte[] { 1 });
            Assert.Equal(1, (await Next(seen)).Body.Span[0]);
            // AutoAck will need a write lock for the next claim. Manual ack needs it for requeue.
            if (autoAck) await bus.PublishAsync(_exchange, "key", new byte[] { 2 });
            using (writer.BeginTransaction())
            {
                release.SetResult();
                await Task.Delay(TimeSpan.FromSeconds(5.5));
                Assert.True(bus.IsConnected);
                Assert.Equal(1, Volatile.Read(ref calls));
                if (stopWhileLocked) await sub.DisposeAsync().AsTask().WaitAsync(Timeout);
            }
            if (!stopWhileLocked)
            {
                Assert.Equal(autoAck ? 2 : 1, (await Next(seen)).Body.Span[0]);
                await bus.PublishAsync(_exchange, "key", new byte[] { 3 });
                Assert.Equal(3, (await Next(seen)).Body.Span[0]);
                await sub.DisposeAsync();
            }
        }

        await using var reopened = Open(true);
        await reopened.PublishAsync(_exchange, "key", new byte[] { 4 });
        await using var resumed = await reopened.SubscribeAsync(options, Collect(seen));
        if (stopWhileLocked) Assert.Equal(1, (await Next(seen)).Body.Span[0]);
        Assert.Equal(4, (await Next(seen)).Body.Span[0]);
    }

    [Fact]
    public async Task Local_database_and_live_sidecars_are_private()
    {
        if (OperatingSystem.IsWindows()) return;
        await File.WriteAllBytesAsync(FileName, []);
        File.SetUnixFileMode(FileName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        await using var bus = Open(true);
        await bus.DeclareExchangeAsync(_exchange, ExchangeKind.Topic, true);
        foreach (string suffix in new[] { "", "-wal", "-shm" })
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FileName + suffix));
    }

    [Fact]
    public async Task Only_explicit_local_uses_sqlite_and_bad_configuration_is_not_echoed()
    {
        await using var bus = FleetBusRegistration.ForHost(null, FileName, "", "test", NullLogger.Instance);
        Assert.IsType<RabbitMqFleetBus>(bus);
        Assert.False(File.Exists(FileName));
        foreach (var backend in new[] { "not-a-backend", "", "local" })
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                FleetBusRegistration.ForHost(backend, null, "sensitive", "test", NullLogger.Instance));
            Assert.DoesNotContain("sensitive", error.Message);
            Assert.DoesNotContain("not-a-backend", error.Message);
        }
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
