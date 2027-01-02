using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Fleet.Shared;

public enum ExchangeKind { Direct, Topic, Fanout }
public enum DeliveryDisposition { Ack, NackRequeue, NackDrop }

public sealed record SubscriptionOptions(
    string Exchange, ExchangeKind ExchangeKind, string Queue, string RoutingKey,
    bool Durable = true, bool ExclusiveAutoDelete = false,
    IDictionary<string, object?>? Arguments = null, bool AutoAck = false);

public sealed record BusDelivery(string RoutingKey, ReadOnlyMemory<byte> Body,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>One broker connection. Dispose a subscription to stop delivery; ct covers setup only.</summary>
public interface IFleetBus : IAsyncDisposable
{
    bool IsConnected { get; }
    Task DeclareExchangeAsync(string name, ExchangeKind kind, bool durable, CancellationToken ct = default);
    Task PublishAsync(string exchange, string routingKey, ReadOnlyMemory<byte> body,
        IReadOnlyDictionary<string, string>? headers = null, long? expirationMs = null, CancellationToken ct = default);
    Task<IAsyncDisposable> SubscribeAsync(SubscriptionOptions options,
        Func<BusDelivery, Task<DeliveryDisposition>> handler, CancellationToken ct = default);
}

public static class FleetBusRegistration
{
    public static IFleetBus Create(string? backend, string? localPath, Func<RabbitMqFleetBus> rabbit) =>
        backend?.Trim().ToLowerInvariant() switch
        {
            null or "rabbitmq" => rabbit(),
            "local" when !string.IsNullOrWhiteSpace(localPath) => new SqliteLocalFleetBus(localPath),
            "local" => throw new InvalidOperationException("Broker:LocalPath is required for the local bus."),
            _ => throw new InvalidOperationException("Broker:Backend must be rabbitmq or local.")
        };

    public static IFleetBus ForHost(string? backend, string? localPath, string host, string client, ILogger logger) =>
        Create(backend, localPath, () => new RabbitMqFleetBus(new ConnectionFactory
        {
            HostName = host,
            ClientProvidedName = client,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            RequestedHeartbeat = TimeSpan.FromSeconds(30),
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        }, logger, confirmPublishes: false));
}
