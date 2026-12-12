using Fleet.Shared;
using Fleet.Temporal.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleet.Temporal.Services;

/// <summary>
/// Hosted service that bootstraps fleet-temporal-bridge config from the orchestrator on startup
/// and subscribes to <c>config.changed</c> events for live updates.
///
/// Literal keys fetched (declared via PEER_CONFIG_KEYS env var):
///   FLEET_CTO_AGENT                   — updates <see cref="FleetWorkflowConfig.Instance"/>.CtoAgent
///   FLEET_GROUP_CHAT_ID               — updates <see cref="FleetWorkflowConfig.GroupChatId"/>
///   AUTHTOKENREFRESH__CLAUDECLIENTID  — logged; underlying provider reads from compose env at startup
///   AUTHTOKENREFRESH__CODEXCLIENTID   — logged; underlying provider reads from compose env at startup
/// </summary>
public sealed class PeerConfigHostedService : IHostedService, IAsyncDisposable
{
    private readonly PeerConfigClient _client;
    private readonly ILogger<PeerConfigHostedService> _logger;

    public PeerConfigHostedService(ILogger<PeerConfigHostedService> logger)
        : this(logger, PeerConfigClient.FromEnvironment(logger))
    {
    }

    internal PeerConfigHostedService(ILogger<PeerConfigHostedService> logger, PeerConfigClient client)
    {
        _logger = logger;
        _client = client;
        _client.OnChanged = OnConfigSnapshotReceived;
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        StartAsync(_client.BindConfigQueueAsync, _client.BootstrapAsync,
            _client.ConsumeConfigChangesAsync, cancellationToken);

    internal async Task StartAsync(
        Func<CancellationToken, Task<string?>> bindAsync, Func<CancellationToken, Task> bootstrapAsync,
        Func<string?, CancellationToken, Task> consumeAsync,
        CancellationToken cancellationToken)
    {
        // Buffer changes during bootstrap. Dispatching before it completes could let
        // the initial snapshot overwrite a newer coordinator received by the consumer.
        var queueName = await bindAsync(cancellationToken);
        await bootstrapAsync(cancellationToken);
        await consumeAsync(queueName, cancellationToken);

        if (string.IsNullOrWhiteSpace(FleetWorkflowConfig.Instance.CtoAgent))
            _logger.LogWarning("FLEET_CTO_AGENT is not set. Durable-delegation relay sends will wait for peer configuration.");
        else
            MarkPeerConfigReady();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync() => await _client.DisposeAsync();

    private Task OnConfigSnapshotReceived(ConfigSnapshot snapshot)
    {
        if (snapshot.Literals.TryGetValue("FLEET_CTO_AGENT", out var ctoAgent) &&
            !string.IsNullOrWhiteSpace(ctoAgent))
        {
            FleetWorkflowConfig.UpdateCtoAgent(ctoAgent);
            _logger.LogInformation("FleetWorkflowConfig.CtoAgent updated to '{Agent}'", ctoAgent);
        }

        if (snapshot.Literals.TryGetValue("FLEET_GROUP_CHAT_ID", out var chatIdStr) &&
            long.TryParse(chatIdStr, out var chatId) && chatId != 0)
        {
            FleetWorkflowConfig.UpdateGroupChatId(chatId);
            _logger.LogInformation("FleetWorkflowConfig.GroupChatId updated to {ChatId}", chatId);
        }

        // AUTHTOKENREFRESH keys: log receipt for observability; underlying AuthTokenRefreshOptions
        // reads from compose env at startup (phleet uses compile-time constants). When phleet
        // adopts configurable client IDs these values will wire in here.
        if (snapshot.Literals.ContainsKey("AUTHTOKENREFRESH__CLAUDECLIENTID") ||
            snapshot.Literals.ContainsKey("AUTHTOKENREFRESH__CODEXCLIENTID"))
        {
            _logger.LogInformation("AUTHTOKENREFRESH client IDs received via peer-config (applied on next restart)");
        }

        MarkPeerConfigReady();
        return Task.CompletedTask;
    }

    private static void MarkPeerConfigReady()
    {
        // Apply all routing values before releasing queued relay sends.
        if (!FleetWorkflowConfig.PeerConfigLoaded &&
            !string.IsNullOrWhiteSpace(FleetWorkflowConfig.Instance.CtoAgent))
            FleetWorkflowConfig.MarkPeerConfigLoaded();
    }
}
