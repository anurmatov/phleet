using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Models;
using Fleet.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Hosted service that consumes heartbeat and registration messages
/// from the fleet.orchestrator topic exchange on RabbitMQ.
/// </summary>
public sealed class HeartbeatConsumerService : IHostedService, IAsyncDisposable, IRabbitMqStatus
{
    internal static readonly JsonSerializerOptions HeartbeatJsonOptions =
        new() { PropertyNameCaseInsensitive = true };

    private readonly RabbitMqOptions _rabbitConfig;
    private readonly AgentRegistry _registry;
    private readonly AgentConfigPublisherService _publisher;
    private readonly IConfiguration _configuration;
    private readonly ILogger<HeartbeatConsumerService> _logger;
    private readonly UsageRelay? _usageRelay;
    private readonly ActivityFeedService? _activity;

    private IConnection? _connection;
    private IChannel? _channel;

    /// <inheritdoc />
    public bool IsConnected { get; private set; }

    public HeartbeatConsumerService(
        IOptions<RabbitMqOptions> rabbitConfig,
        AgentRegistry registry,
        AgentConfigPublisherService publisher,
        IConfiguration configuration,
        ILogger<HeartbeatConsumerService> logger,
        UsageRelay? usageRelay = null,
        ActivityFeedService? activity = null)
    {
        _usageRelay = usageRelay;
        _activity = activity;
        _rabbitConfig = rabbitConfig.Value;
        _registry = registry;
        _publisher = publisher;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_rabbitConfig.Host))
        {
            _logger.LogWarning("RabbitMQ host not configured — heartbeat consumer disabled");
            return;
        }

        var factory = new ConnectionFactory
        {
            HostName = _rabbitConfig.Host,
            ClientProvidedName = "fleet-orchestrator",
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            RequestedHeartbeat = TimeSpan.FromSeconds(30),
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
        };

        _connection = await RabbitMqConnectionHelper.ConnectWithRetryAsync(factory, _logger, ct);
        IsConnected = true;
        _connection.ConnectionShutdownAsync += (_, args) =>
        {
            IsConnected = false;
            _logger.LogWarning("RabbitMQ connection lost (reason: {Reason}) — auto-recovery in progress", args.ReplyText);
            return Task.CompletedTask;
        };
        _connection.RecoverySucceededAsync += (_, _) =>
        {
            IsConnected = true;
            _logger.LogInformation("RabbitMQ connection recovered");
            return Task.CompletedTask;
        };

        _channel = await _connection.CreateChannelAsync(cancellationToken: ct);

        await _channel.ExchangeDeclareAsync(
            _rabbitConfig.Exchange,
            ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            cancellationToken: ct);

        const string queueName = OrchestratorBroker.HeartbeatQueue;
        await _channel.QueueDeclareAsync(
            queue: queueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: ct);

        // Bind to all routing keys on this exchange (heartbeat.*, registration.*)
        await _channel.QueueBindAsync(queueName, _rabbitConfig.Exchange, routingKey: "#", cancellationToken: ct);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += OnMessageReceived;

        await _channel.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer, cancellationToken: ct);

        _logger.LogInformation("HeartbeatConsumerService started, listening on exchange {Exchange}", _rabbitConfig.Exchange);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await DisposeAsync();
    }

    private Task OnMessageReceived(object sender, BasicDeliverEventArgs ea)
    {
        // Route by routing key prefix before attempting deserialization.
        if (ea.RoutingKey.StartsWith(OrchestratorBroker.AccessRequest + ".", StringComparison.OrdinalIgnoreCase))
            return HandleAccessRequestAsync(ea);

        // A usage row is never a heartbeat: hand it to the relay as it is, and return at once.
        // It must not reach the registry, whatever it contains.
        if (IsUsageKey(ea.RoutingKey))
        {
            _usageRelay?.TryEnqueue(ea.RoutingKey, ea.Body);
            return Task.CompletedTask;
        }

        // The same for an activity event (#876). Without a database there is no feed to give it to.
        if (IsActivityKey(ea.RoutingKey))
        {
            _activity?.TryEnqueue(ea.RoutingKey, ea.Body);
            return Task.CompletedTask;
        }

        try
        {
            var json = Encoding.UTF8.GetString(ea.Body.Span);
            var heartbeat = DeserializeHeartbeat(json);

            if (heartbeat is null)
            {
                _logger.LogWarning("Received null or unparseable heartbeat message");
                return Task.CompletedTask;
            }

            _logger.LogDebug("Heartbeat from {Agent} via key={RoutingKey}", heartbeat.AgentName, ea.RoutingKey);
            _registry.UpdateAgent(heartbeat);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing heartbeat message (routingKey={RoutingKey})", ea.RoutingKey);
        }

        return Task.CompletedTask;
    }

    internal static bool IsUsageKey(string routingKey) =>
        routingKey.StartsWith(OrchestratorBroker.Usage + ".", StringComparison.Ordinal);

    internal static bool IsActivityKey(string routingKey) =>
        routingKey.StartsWith(OrchestratorBroker.Activity + ".", StringComparison.Ordinal);

    internal static AgentHeartbeat? DeserializeHeartbeat(string json) =>
        JsonSerializer.Deserialize<AgentHeartbeat>(json, HeartbeatJsonOptions);

    private async Task HandleAccessRequestAsync(BasicDeliverEventArgs ea)
    {
        try
        {
            var json = Encoding.UTF8.GetString(ea.Body.Span);
            var payload = JsonSerializer.Deserialize<AccessRequestPayload>(json);

            if (payload is null)
            {
                _logger.LogWarning("Received null or unparseable access-request payload (routingKey={RoutingKey})", ea.RoutingKey);
                return;
            }

            var ctoAgent = CtoAgentSetting.Resolve(_configuration);
            if (string.IsNullOrWhiteSpace(ctoAgent))
            {
                _logger.LogError(
                    "Received access request for bot '{TargetAgent}' from user {UserId} " +
                    "but FLEET_CTO_AGENT is not configured — request dropped",
                    payload.TargetAgent, payload.UserId);
                return;
            }

            var userDisplay = payload.Username is not null
                ? "@" + payload.Username
                : payload.FirstName ?? "unknown";

            var directive =
                $"An access request has arrived for bot '{payload.TargetAgent}'.\n\n" +
                $"User: {userDisplay} (id={payload.UserId})\n" +
                $"Message: {payload.MessageText}\n" +
                $"Request ID: {payload.RequestId}\n\n" +
                $"Analyze this request and DM the CEO via send_to_ceo with a recommendation (approve / reject) and reasoning. " +
                $"Wait for the CEO's reply. ONLY after the CEO explicitly approves, call manage_agent_telegram_users with action=add to grant access. " +
                $"Never auto-approve.";

            await _publisher.PublishDirectiveToAgentAsync(ctoAgent, directive, type: RelayMessageType.AccessRequest);

            _logger.LogInformation(
                "Access request from user {UserId} for bot '{TargetAgent}' forwarded to CTO agent '{CtoAgent}' (request_id={RequestId})",
                payload.UserId, payload.TargetAgent, ctoAgent, payload.RequestId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing access-request message (routingKey={RoutingKey})", ea.RoutingKey);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // The connection is closed even when closing the channel throws, and the status then says so.
        try
        {
            if (_channel is not null) await _channel.CloseAsync();
        }
        finally
        {
            if (_connection is not null) await _connection.CloseAsync();
            IsConnected = false;
        }
    }
}
