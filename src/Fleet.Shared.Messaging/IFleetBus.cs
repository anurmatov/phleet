using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Fleet.Shared;

public enum ExchangeKind { Direct, Topic, Fanout }
public enum DeliveryDisposition { Ack, NackRequeue, NackDrop }

public sealed record SubscriptionOptions(
    string Exchange, ExchangeKind ExchangeKind, string Queue, string RoutingKey,
    bool Durable = true, bool ExclusiveAutoDelete = false,
    IDictionary<string, object?>? Arguments = null, bool AutoAck = false, ushort Prefetch = 1);

public sealed record BusDelivery(string RoutingKey, ReadOnlyMemory<byte> Body,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>One broker connection. Dispose a subscription to stop delivery; ct covers setup only.</summary>
public interface IFleetBus : IAsyncDisposable
{
    bool IsConnected { get; }
    Task DeclareExchangeAsync(string name, ExchangeKind kind, bool durable, CancellationToken ct = default);
    Task PublishAsync(string exchange, string routingKey, ReadOnlyMemory<byte> body,
        IReadOnlyDictionary<string, string>? headers = null, long? expirationMs = null, CancellationToken ct = default,
        bool mandatory = false);
    // Durable bindings can precede the first consumer (conversation commands).
    Task SetBindingAsync(SubscriptionOptions options, bool bound, CancellationToken ct = default);
    Task<IAsyncDisposable> SubscribeAsync(SubscriptionOptions options,
        Func<BusDelivery, Task<DeliveryDisposition>> handler, CancellationToken ct = default);
}

public static class FleetBusRegistration
{
    public static bool IsLocal(string? backend, string? localPath) =>
        backend?.Trim().ToLowerInvariant() switch
        {
            null or "rabbitmq" => false,
            "local" when !string.IsNullOrWhiteSpace(localPath) => true,
            "local" => throw new InvalidOperationException("Broker:LocalPath is required for the local bus."),
            _ => throw new InvalidOperationException("Broker:Backend must be rabbitmq or local.")
        };

    // Hosts with existing RabbitMQ channel lifetimes only inject a replacement in local mode.
    public static bool AddLocalBus(this IServiceCollection services, string? backend, string? localPath)
    {
        if (!IsLocal(backend, localPath)) return false;
        services.AddSingleton<IFleetBus>(_ => new SqliteLocalFleetBus(localPath!));
        return true;
    }

    public static IFleetBus Create(string? backend, string? localPath, Func<RabbitMqFleetBus> rabbit) =>
        IsLocal(backend, localPath) ? new SqliteLocalFleetBus(localPath!) : rabbit();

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
