using Fleet.Shared;
using RabbitMQ.Client;

namespace Fleet.Temporal.Services;

internal static class RelayPublisher
{
    // Both delegation paths use a transient channel. Only token updates require confirms.
    internal static async Task PublishAsync(IFleetBus? bus, IConnectionFactory factory,
        string exchange, string routingKey, byte[] body, CancellationToken ct,
        ExchangeKind kind = ExchangeKind.Direct, bool confirm = false)
    {
        if (bus is not null)
        {
            await bus.DeclareExchangeAsync(exchange, kind, true, ct);
            await bus.PublishAsync(exchange, routingKey, body, ct: ct);
            return;
        }

        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(
            confirm ? new CreateChannelOptions(true, true) : null, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(exchange, kind == ExchangeKind.Direct ? ExchangeType.Direct : ExchangeType.Fanout,
            durable: true, autoDelete: false, cancellationToken: ct);
        await RabbitMqFleetBus.PublishOnAsync(channel, exchange, routingKey, body, ct: ct);
    }
}
