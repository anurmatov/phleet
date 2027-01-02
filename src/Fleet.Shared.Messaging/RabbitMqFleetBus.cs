using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Fleet.Shared;

public sealed class RabbitMqFleetBus(ConnectionFactory factory, ILogger logger, bool retry = true,
    string? contentType = null, bool confirmPublishes = true) : IFleetBus
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly ConcurrentDictionary<IChannel, Func<Task>> _exclusive = new();
    private IConnection? _connection;
    private IChannel? _publisher;
    private bool _disposed;

    public bool IsConnected => _connection?.IsOpen == true;

    private async Task<IConnection> ConnectAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _connection ??= retry
            ? await RabbitMqConnectionHelper.ConnectWithRetryAsync(factory, logger, ct)
            : await factory.CreateConnectionAsync(ct);
    }

    // Durable producers await acknowledgement before returning, including on immediate shutdown.
    // Existing fire-and-forget publishers explicitly retain their original channel settings.
    private async Task<IChannel> PublisherAsync(CancellationToken ct)
    {
        var connection = await ConnectAsync(ct);
        return _publisher ??= await connection.CreateChannelAsync(
            new CreateChannelOptions(confirmPublishes, confirmPublishes), ct);
    }

    public async Task DeclareExchangeAsync(string name, ExchangeKind kind, bool durable, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var publisher = await PublisherAsync(ct);
            await publisher.ExchangeDeclareAsync(name, kind.ToString().ToLowerInvariant(), durable,
                autoDelete: false, cancellationToken: ct);
        }
        finally { _gate.Release(); }
    }

    public async Task PublishAsync(string exchange, string routingKey, ReadOnlyMemory<byte> body,
        IReadOnlyDictionary<string, string>? headers = null, long? expirationMs = null, CancellationToken ct = default, bool mandatory = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var publisher = await PublisherAsync(ct);
            await PublishOnAsync(publisher, exchange, routingKey, body, headers, expirationMs, ct, contentType, mandatory);
        }
        finally { _gate.Release(); }
    }

    // Existing publishers can retain their own connection lifetime and recovery policy.
    public static async Task PublishOnAsync(IChannel channel, string exchange, string routingKey,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string>? headers = null,
        long? expirationMs = null, CancellationToken ct = default, string? contentType = null, bool mandatory = false)
    {
        var properties = new BasicProperties
        {
            DeliveryMode = DeliveryModes.Persistent,
            ContentType = contentType,
            Headers = headers?.ToDictionary(p => p.Key, p => (object?)p.Value),
            Expiration = expirationMs?.ToString(CultureInfo.InvariantCulture)
        };
        await channel.BasicPublishAsync(exchange, routingKey, mandatory, properties, body, ct);
    }

    public async Task SetBindingAsync(SubscriptionOptions options, bool bound, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var channel = await PublisherAsync(ct);
            if (bound)
            {
                await channel.QueueDeclareAsync(options.Queue, options.Durable, false, false, options.Arguments, cancellationToken: ct);
                await channel.QueueBindAsync(options.Queue, options.Exchange, options.RoutingKey, cancellationToken: ct);
            }
            else await channel.QueueUnbindAsync(options.Queue, options.Exchange, options.RoutingKey, cancellationToken: ct);
        }
        finally { _gate.Release(); }
    }

    public async Task<IAsyncDisposable> SubscribeAsync(SubscriptionOptions options,
        Func<BusDelivery, Task<DeliveryDisposition>> handler, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        IChannel channel;
        try { channel = await (await ConnectAsync(ct)).CreateChannelAsync(cancellationToken: ct); }
        finally { _gate.Release(); }

        try
        {
            var queue = await channel.QueueDeclareAsync(options.Queue, options.Durable,
                options.ExclusiveAutoDelete, options.ExclusiveAutoDelete, options.Arguments, cancellationToken: ct);
            await channel.QueueBindAsync(queue.QueueName, options.Exchange, options.RoutingKey, cancellationToken: ct);
            if (!options.AutoAck)
                await channel.BasicQosAsync(0, options.Prefetch, false, ct);
            var consumer = new AsyncEventingBasicConsumer(channel);
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            consumer.UnregisteredAsync += (_, _) => { drained.TrySetResult(); return Task.CompletedTask; };
            consumer.ShutdownAsync += (_, _) => { drained.TrySetResult(); return Task.CompletedTask; };
            consumer.ReceivedAsync += async (_, args) =>
            {
                DeliveryDisposition result;
                try { result = await handler(Delivery(args)); }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Bus delivery handler failed");
                    result = DeliveryDisposition.NackRequeue;
                }
                if (options.AutoAck) return;
                if (result == DeliveryDisposition.Ack)
                    await channel.BasicAckAsync(args.DeliveryTag, false);
                else
                    await channel.BasicNackAsync(args.DeliveryTag, false, result == DeliveryDisposition.NackRequeue);
            };
            var tag = await channel.BasicConsumeAsync(queue.QueueName, options.AutoAck, consumer, ct);
            if (options.ExclusiveAutoDelete)
                _exclusive[channel] = () => channel.QueueUnbindAsync(queue.QueueName, options.Exchange, options.RoutingKey);
            return new Subscription(this, channel, tag, drained.Task);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    // RabbitMQ can still route to a disappearing auto-delete queue after cancel/close.
    // Wait for unbind-ok first so a concurrent fanout does not get a publisher nack.
    private async Task UnbindAsync(IChannel channel)
    {
        if (_exclusive.TryRemove(channel, out var unbind) && channel.IsOpen)
            await unbind();
    }

    private sealed class Subscription(RabbitMqFleetBus bus, IChannel channel, string tag, Task drained) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                // Cancel before closing: the dispatcher must finish the last handler's ack/nack.
                await bus.UnbindAsync(channel);
                if (channel.IsOpen)
                {
                    await channel.BasicCancelAsync(tag);
                    await drained;
                }
            }
            finally { await channel.DisposeAsync(); }
        }
    }

    public static BusDelivery Delivery(BasicDeliverEventArgs args) =>
        new(args.RoutingKey, args.Body.ToArray(), args.BasicProperties.Headers?.ToDictionary(p => p.Key,
            p => p.Value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : p.Value?.ToString() ?? ""));

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                foreach (var channel in _exclusive.Keys) await UnbindAsync(channel);
            }
            finally
            {
                if (_connection is not null) await _connection.DisposeAsync();
            }
        }
        finally { _gate.Release(); }
    }
}
