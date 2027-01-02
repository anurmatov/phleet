using Fleet.Shared;

namespace Fleet.Consultation.Services;

public sealed class PeerConfigHostedService : BackgroundService, IAsyncDisposable
{
    private readonly PeerConfigClient _client;
    private readonly TelegramNotifier _notifier;
    private readonly ILogger<PeerConfigHostedService> _logger;

    public PeerConfigHostedService(TelegramNotifier notifier, ConsultationAccess access, ILogger<PeerConfigHostedService> logger,
        IConfiguration configuration)
    {
        _notifier = notifier;
        _logger = logger;
        _client = PeerConfigClient.FromEnvironment(logger, configuration["Broker:Backend"], configuration["Broker:LocalPath"]);
        _client.OnChanged = OnConfigSnapshotReceived;
        _client.OnKeysChanged = keys => keys.Contains(ConsultationToken.ChangeKey)
            ? access.RefreshAsync(CancellationToken.None) : Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var queue = await _client.BindConfigQueueAsync(ct);
        try { await _client.BootstrapAsync(ct); }
        catch (PeerConfigBootstrapException)
        {
            _logger.LogWarning("Consultation notifier config unavailable; waiting for a config change.");
        }
        await _client.ConsumeConfigChangesAsync(queue, ct);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _client.DisposeAsync();
    }

    private Task OnConfigSnapshotReceived(ConfigSnapshot snapshot)
    {
        // A key missing from the snapshot was removed, so the old bot must stop.
        _notifier.UpdateBotToken(snapshot.Literals.GetValueOrDefault("TELEGRAM_CTO_BOT_TOKEN"));
        return Task.CompletedTask;
    }
}
