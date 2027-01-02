using System.Text;
using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Journal.Client;
using Fleet.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Fleet.Agent.Services;

/// <summary>
/// Publishes heartbeat and registration messages to the fleet.orchestrator topic exchange
/// so the Fleet.Orchestrator service can track agent state in real time.
///
/// Routing keys:
///   registration.{shortName} — published once on startup
///   heartbeat.{shortName}    — published every 30 seconds
///   usage.{shortName}        — one frozen row per finished provider turn, when usage is on
///   activity.{shortName}     — the steps of every turn, when the activity feed is on
///
/// Gracefully disables itself when RabbitMQ is not configured or unreachable.
/// </summary>
public sealed class OrchestratorHeartbeatService : IHostedService, IAsyncDisposable
{
    private const string OrchestratorExchange = OrchestratorBroker.Exchange;
    private const int HeartbeatIntervalSeconds = 30;

    private readonly AgentOptions _agentConfig;
    private readonly RabbitMqOptions _rabbitConfig;
    private readonly TaskManager _taskManager;
    private readonly IFleetConnectionState _connectionState;
    private readonly ILogger<OrchestratorHeartbeatService> _logger;
    private readonly JournalDrainer? _journal;
    private readonly TurnBindingPublisher? _turnBindings;
    private readonly AgentHarness? _harness;
    private readonly UsageReporter? _usage;
    private readonly ActivityReporter? _activity;

    private readonly IFleetBus? _bus;
    private IConnection? _connection;
    private IChannel? _channel;

    // Usage rows go out on their own channel of the same connection, so a publish never interleaves
    // with a heartbeat write on one channel.
    private IChannel? _usageChannel;
    private Task? _usageLoop;

    // The same for activity events (#876).
    private IChannel? _activityChannel;
    private Task? _activityLoop;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>How long one usage publish may take before the row is dropped.</summary>
    internal static readonly TimeSpan UsagePublishDeadline = TimeSpan.FromSeconds(2);

    /// <summary>A row older than this when its turn comes is dropped instead of published.</summary>
    internal static readonly TimeSpan UsageMaxAge = TimeSpan.FromSeconds(60);
    private Timer? _heartbeatTimer;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public OrchestratorHeartbeatService(
        IOptions<AgentOptions> agentConfig,
        IOptions<RabbitMqOptions> rabbitConfig,
        TaskManager taskManager,
        IFleetConnectionState connectionState,
        ILogger<OrchestratorHeartbeatService> logger,
        JournalDrainer? journal = null, TurnBindingPublisher? turnBindings = null,
        AgentHarness? harness = null, UsageReporter? usage = null, ActivityReporter? activity = null, IFleetBus? bus = null)
    {
        _bus = bus;
        _harness = harness;
        _usage = usage;
        _activity = activity;
        _journal = journal;
        _turnBindings = turnBindings;
        _agentConfig = agentConfig.Value;
        _rabbitConfig = rabbitConfig.Value;
        _taskManager = taskManager;
        _connectionState = connectionState;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (_bus is null && string.IsNullOrEmpty(_rabbitConfig.Host))
        {
            _logger.LogDebug("RabbitMQ not configured — orchestrator heartbeat disabled");
            return;
        }

        try
        {
            if (_bus is not null)
                await _bus.DeclareExchangeAsync(OrchestratorExchange, ExchangeKind.Topic, true, ct);
            else
                await ConnectRabbitAsync(ct);

            _logger.LogInformation("OrchestratorHeartbeatService connected to {Exchange}", OrchestratorExchange);

            // Registration message — announce once on startup
            await PublishAsync(OrchestratorBroker.Registration, ct);

            // Periodic heartbeat timer
            _heartbeatTimer = new Timer(
                _ => _ = PublishHeartbeatFireAndForgetAsync(),
                null,
                TimeSpan.FromSeconds(HeartbeatIntervalSeconds),
                TimeSpan.FromSeconds(HeartbeatIntervalSeconds));

            // Immediate heartbeat on state change (task started or completed)
            _taskManager.OnStatusChanged += () => _ = PublishHeartbeatFireAndForgetAsync();

            if (_usage is { Enabled: true })
            {
                _usageChannel = _connection is null ? null : await _connection.CreateChannelAsync(cancellationToken: ct);
                _usageLoop = Task.Run(() => PublishUsageLoopAsync(_usage, _usageChannel, _stopping.Token));
            }

            if (_activity is { Enabled: true })
            {
                _activityChannel = _connection is null ? null : await _connection.CreateChannelAsync(cancellationToken: ct);
                _activityLoop = Task.Run(() => PublishActivityLoopAsync(_activity, _activityChannel, _stopping.Token));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OrchestratorHeartbeatService failed to start — heartbeats disabled");
        }
    }

    private async Task ConnectRabbitAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = _rabbitConfig.Host,
            ClientProvidedName = $"{_agentConfig.Name}-heartbeat",
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            RequestedHeartbeat = TimeSpan.FromSeconds(30),
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
        };

        _connection = await RabbitMqConnectionHelper.ConnectWithRetryAsync(factory, _logger, ct);
        _connection.ConnectionShutdownAsync += (_, args) =>
        {
            _logger.LogWarning("Orchestrator heartbeat RabbitMQ connection lost (reason: {Reason})", args.ReplyText);
            return Task.CompletedTask;
        };

        _channel = await _connection.CreateChannelAsync(cancellationToken: ct);

        await _channel.ExchangeDeclareAsync(
            OrchestratorExchange,
            ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            cancellationToken: ct);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_heartbeatTimer is not null)
            await _heartbeatTimer.DisposeAsync();

        _stopping.Cancel();
        if (_usageLoop is not null)
            await _usageLoop.WaitAsync(ct).ContinueWith(_ => { }, TaskScheduler.Default);
        if (_activityLoop is not null)
            await _activityLoop.WaitAsync(ct).ContinueWith(_ => { }, TaskScheduler.Default);

        await DisposeAsync();
    }

    /// <summary>
    /// Publishes queued usage rows one at a time, as frozen, until stopped. Best effort: a row past
    /// <see cref="UsageMaxAge"/>, or one whose publish fails or takes longer than
    /// <see cref="UsagePublishDeadline"/>, is dropped and counted by reason, never retried.
    /// </summary>
    internal async Task PublishUsageLoopAsync(UsageReporter usage, IChannel? channel, CancellationToken stopping)
    {
        var routingKey = OrchestratorBroker.AgentKey(OrchestratorBroker.Usage, _agentConfig.ShortName.ToLowerInvariant());
        var props = new BasicProperties { Expiration = OrchestratorBroker.UsageExpirationMilliseconds };
        try
        {
            await foreach (var row in usage.Rows.ReadAllAsync(stopping))
            {
                if (DateTimeOffset.UtcNow - row.FrozenAt > UsageMaxAge)
                {
                    usage.RecordDrop("expired");
                    continue;
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                deadline.CancelAfter(UsagePublishDeadline);
                try
                {
                    await PublishRowAsync(channel, routingKey, props, row.Body, deadline.Token);
                }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                {
                    usage.RecordDrop("publish_timeout");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    usage.RecordDrop(ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Publishes queued activity events in order until stopped. Best effort: one whose publish fails or
    /// takes longer than <see cref="UsagePublishDeadline"/> is dropped and counted, never retried.
    /// </summary>
    internal async Task PublishActivityLoopAsync(ActivityReporter activity, IChannel? channel, CancellationToken stopping)
    {
        var routingKey = OrchestratorBroker.AgentKey(OrchestratorBroker.Activity, _agentConfig.ShortName.ToLowerInvariant());
        var props = new BasicProperties { Expiration = OrchestratorBroker.ActivityExpirationMilliseconds };
        try
        {
            await foreach (var body in activity.Rows.ReadAllAsync(stopping))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                deadline.CancelAfter(UsagePublishDeadline);
                try
                {
                    await PublishRowAsync(channel, routingKey, props, body, deadline.Token);
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    activity.RecordDrop(ex is OperationCanceledException ? "publish_timeout" : ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    private async Task PublishHeartbeatFireAndForgetAsync()
    {
        try
        {
            await PublishAsync(OrchestratorBroker.Heartbeat, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to publish heartbeat");
        }
    }

    private async Task PublishAsync(string messageType, CancellationToken ct)
    {
        if (_bus is null && _channel is null)
            return;

        var (status, currentTask, currentTaskId) = GetAgentStatus();
        var shortName = _agentConfig.ShortName.ToLowerInvariant();
        var buildCommit = Environment.GetEnvironmentVariable("FLEET_BUILD_COMMIT");

        var containerName = Environment.GetEnvironmentVariable("CONTAINER_NAME")
                         ?? Environment.GetEnvironmentVariable("HOSTNAME");

        var queueSnapshot = _taskManager.GetQueueSnapshot();
        var queuedMessages = queueSnapshot
            .Take(5)
            .Select(q => new QueuedMessageInfo(
                Preview: TaskManager.TruncateText(q.DisplayText, 80),
                Source: q.Source.ToString().ToLowerInvariant(),
                QueuedAt: q.QueuedAt,
                Priority: q.Priority == Models.TaskPriority.PrimaryHuman))
            .ToArray();

        var backgroundTasks = _taskManager.GetActiveBackgroundTasks()
            .Select(t => new BackgroundTaskSummary(
                TaskId: t.TaskId,
                Description: t.Description,
                TaskType: t.TaskType,
                ElapsedSeconds: t.ElapsedSeconds,
                Summary: t.Summary))
            .ToArray();

        var message = new AgentHeartbeat(
            AgentName: shortName,
            Status: status,
            Timestamp: DateTimeOffset.UtcNow,
            CurrentTask: currentTask,
            CurrentTaskId: currentTaskId,
            Version: buildCommit,
            ContainerName: containerName,
            Role: _agentConfig.Role,
            Model: _agentConfig.Model,
            Projects: _agentConfig.Projects,
            UptimeSeconds: (long)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds,
            QueuedCount: queueSnapshot.Count,
            QueuedMessages: queuedMessages,
            BackgroundTasks: backgroundTasks.Length > 0 ? backgroundTasks : null,
            TelegramConnected: _connectionState.TelegramConnected,
            Journal: JournalFrom(_journal?.Snapshot(), _turnBindings?.BindingFailed == true),
            PriorityQueuedCount: queueSnapshot.Count(q => q.Priority == Models.TaskPriority.PrimaryHuman),
            PlanSha256: _harness?.Plan?.PlanSha256,
            Capabilities: [SignIn.ChatReplyCapability],
            Quota: _taskManager.ProviderQuota,
            CredentialProfile: _agentConfig.CredentialProfile,
            CredentialProvider: _agentConfig.CredentialProfile is null ? null : AgentProviders.Normalize(_agentConfig.Provider));

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        var props = new BasicProperties
        {
            DeliveryMode = DeliveryModes.Persistent,
            Expiration = OrchestratorBroker.HeartbeatExpirationMilliseconds,
        };

        var routingKey = OrchestratorBroker.AgentKey(messageType, shortName);
        await PublishRowAsync(_channel, routingKey, props, body, ct);

        _logger.LogDebug("Published {Type} to {Exchange}/{RoutingKey} (status={Status})",
            messageType, OrchestratorExchange, routingKey, status);
    }

    private async Task PublishRowAsync(IChannel? channel, string key, BasicProperties properties,
        ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (_bus is not null)
            await _bus.PublishAsync(OrchestratorExchange, key, body, expirationMs: long.Parse(properties.Expiration!), ct: ct);
        else
            await channel!.BasicPublishAsync(OrchestratorExchange, key, false, properties, body, ct);
    }

    /// <summary>
    /// Derives current agent status from TaskManager.
    /// Returns ("idle", null) when no tasks are running, ("busy", taskSummary) otherwise.
    /// </summary>
    private (string Status, string? CurrentTask, string? CurrentTaskId) GetAgentStatus()
        => _taskManager.GetOrchestratorStatus();

    public async ValueTask DisposeAsync()
    {
        if (_activityChannel is not null)
            await _activityChannel.CloseAsync();
        if (_usageChannel is not null)
            await _usageChannel.CloseAsync();
        if (_channel is not null)
            await _channel.CloseAsync();
        if (_connection is not null)
            await _connection.CloseAsync();
    }

    /// <summary>The journal block of a heartbeat, or null when the journal is off.</summary>
    private static JournalHeartbeat? JournalFrom(JournalHeartbeatSnapshot? s, bool bindingFailed) => s is null
        ? null
        : new(s.Enabled, s.SpoolDepth, s.OldestAgeSeconds, s.Dropped, s.Dead, s.AuthFailed ? 1 : 0, bindingFailed ? 1 : 0);
}
