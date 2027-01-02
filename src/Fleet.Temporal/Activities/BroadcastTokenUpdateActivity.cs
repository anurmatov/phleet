using Fleet.Shared;
using Fleet.Temporal.Services;
using System.Text.Json;
using Fleet.Temporal.Models;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Temporalio.Activities;

namespace Fleet.Temporal.Activities;

/// <summary>
/// Temporal activity that broadcasts a refreshed OAuth token to all agents
/// via the fleet.relay fanout exchange.
/// Supports Claude and Codex providers via the provider field.
/// </summary>
public sealed class BroadcastTokenUpdateActivity
{
    private const string RelayFanoutExchange = RelayBroker.TokenBroadcastExchange;

    private readonly IFleetBus? _bus;
    private readonly IConnectionFactory _connectionFactory;
    private readonly ILogger<BroadcastTokenUpdateActivity> _logger;

    public BroadcastTokenUpdateActivity(
        IConnectionFactory connectionFactory,
        ILogger<BroadcastTokenUpdateActivity> logger,
        IFleetBus? bus = null)
    {
        _bus = bus;
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    /// <summary>
    /// Broadcast the new token to all agents via fleet.relay fanout exchange.
    /// The provider field lets agents route to the correct credentials file.
    /// </summary>
    [Activity]
    public Task BroadcastAsync(
        string provider,
        string accessToken,
        string refreshToken,
        long expiresAt,
        string[]? scopes = null,
        string? subscriptionType = null,
        string? rateLimitTier = null,
        string? idToken = null,
        string? accountId = null) =>
        PublishAsync(new TokenUpdatePayload(provider, accessToken, refreshToken, expiresAt, scopes,
            subscriptionType, rateLimitTier, idToken, accountId));

    // Keep the old activity name and signature for runs that already recorded its command.
    [Activity]
    public Task BroadcastVersionedAsync(AgentTokenResult result) =>
        PublishAsync(new TokenUpdatePayload(result.Provider, result.AccessToken!, result.RefreshToken!,
            result.ExpiresAt!.Value, result.Scopes, result.SubscriptionType, result.RateLimitTier,
            result.IdToken, result.AccountId, result.Generation));

    /// <summary>
    /// Publishes one token update. The default credential goes to every agent on the
    /// <c>fleet.relay</c> fanout, as before; a named profile's (#817) goes only to
    /// <see cref="RelayBroker.ProfileTokenExchange"/> under its routing key, never to the fanout.
    /// </summary>
    internal async Task PublishAsync(TokenUpdatePayload payload)
    {
        var provider = payload.Provider;
        var (exchange, exchangeType, routingKey) = payload.Profile is { } profile
            ? (RelayBroker.ProfileTokenExchange, ExchangeKind.Direct, RelayBroker.ProfileTokenRoutingKey(provider, profile))
            : (RelayFanoutExchange, ExchangeKind.Fanout, "");
        _logger.LogInformation("Broadcasting {Provider} token update via {Exchange}", provider, exchange);

        var tokenJson = JsonSerializer.Serialize(payload);

        // Broadcast to all agents via fleet.relay fanout. Agents filter by provider to decide
        // whether to apply.
        var agentMessage = new RelayMessage(
            ChatId: 0,
            Sender: RelaySender.TemporalBridge,
            Text: tokenJson,
            Timestamp: DateTimeOffset.UtcNow,
            Type: RelayMessageType.TokenUpdate);

        await RelayPublisher.PublishAsync(_bus, _connectionFactory, exchange, routingKey,
            RelayWire.Serialize(agentMessage, RelayShape.Envelope), ActivityExecutionContext.Current.CancellationToken,
            exchangeType, confirm: true);

        _logger.LogInformation("Published {Provider} token update via {Exchange}", provider, exchange);
    }
}
