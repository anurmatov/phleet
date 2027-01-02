using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Fleet.Consultation.Configuration;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Fleet.Consultation.Services;

/// <summary>
/// Manages RabbitMQ connection for bridge request-response communication with fleet agents.
/// Publishes BridgeRequest messages and awaits BridgeResponse via correlation-keyed TaskCompletionSources.
/// </summary>
public sealed class ConsultationRelay : IAsyncDisposable
{
    private readonly RabbitMqOptions _rabbitConfig;
    private readonly ILogger<ConsultationRelay> _logger;

    private readonly IFleetBus? _bus;
    private IAsyncDisposable? _subscription;
    private IConnection? _connection;
    private IChannel? _publishChannel;
    private IChannel? _consumeChannel;
    private bool _initialized;

    private readonly ConcurrentDictionary<string, PendingReply> _pendingRequests = new();

    public ConsultationRelay(
        IOptions<RabbitMqOptions> rabbitConfig,
        ILogger<ConsultationRelay> logger, IFleetBus? bus = null)
    {
        _rabbitConfig = rabbitConfig.Value;
        _logger = logger;
        _bus = bus;
    }

    public bool IsEnabled => _bus is not null || _rabbitConfig.Host.Length > 0;

    public async Task InitializeAsync(CancellationToken ct)
    {
        if (!IsEnabled || _initialized)
            return;

        try
        {
            if (_bus is not null)
            {
                await _bus.DeclareExchangeAsync(_rabbitConfig.Exchange, ExchangeKind.Direct, true, ct);
                _subscription = await _bus.SubscribeAsync(new(_rabbitConfig.Exchange, ExchangeKind.Direct,
                    RelayBroker.BridgeQueue, RelayBroker.BridgeKey, AutoAck: true), async delivery =>
                {
                    await HandleReplyAsync(delivery.Body);
                    return DeliveryDisposition.Ack;
                }, ct);
                _initialized = true;
                return;
            }
            var factory = new ConnectionFactory
            {
                HostName = _rabbitConfig.Host,
                ClientProvidedName = "fleet-consultation",
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true,
                RequestedHeartbeat = TimeSpan.FromSeconds(30),
                NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            };

            _connection = await RabbitMqConnectionHelper.ConnectWithRetryAsync(factory, _logger, ct);
            _connection.ConnectionShutdownAsync += (_, args) =>
            {
                _logger.LogWarning("RabbitMQ connection lost (reason: {Reason}) — auto-recovery in progress", args.ReplyText);
                return Task.CompletedTask;
            };

            _publishChannel = await _connection.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
            _consumeChannel = await _connection.CreateChannelAsync(cancellationToken: ct);

            await _publishChannel.ExchangeDeclareAsync(
                _rabbitConfig.Exchange, ExchangeType.Direct, durable: true, autoDelete: false,
                cancellationToken: ct);

            // Declare bridge queue for receiving responses
            const string queueName = RelayBroker.BridgeQueue;
            await _consumeChannel.QueueDeclareAsync(
                queue: queueName, durable: true, exclusive: false, autoDelete: false,
                cancellationToken: ct);
            await _consumeChannel.QueueBindAsync(queueName, _rabbitConfig.Exchange, routingKey: RelayBroker.BridgeKey,
                cancellationToken: ct);

            var consumer = new AsyncEventingBasicConsumer(_consumeChannel);
            consumer.ReceivedAsync += OnMessageReceived;
            await _consumeChannel.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer,
                cancellationToken: ct);

            _initialized = true;
            _logger.LogInformation("ConsultationRelay initialized on exchange {Exchange}", _rabbitConfig.Exchange);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize ConsultationRelay");
        }
    }

    private readonly SemaphoreSlim _publishing = new(1);
    internal sealed record PendingReply(string Target, TaskCompletionSource<string> Completion);

    public async Task<string> ConsultAsync(string target, string question, string caller, string? project,
        int? timeoutSeconds, CancellationToken ct, Func<CancellationToken, Task>? afterPublish = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var pending = new PendingReply(target, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _pendingRequests[id] = pending;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? 300, 1, 300));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            await PublishAsync(target, question, caller, project, id, deadline.Token);
            if (afterPublish is not null) await afterPublish(deadline.Token);
            return await pending.Completion.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ModelContextProtocol.McpException("The consultation timed out.");
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
        }
    }

    public async Task ReportAsync(string target, string text, string caller, string? project, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { await PublishAsync(target, text, caller, project, correlationId: null, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ModelContextProtocol.McpException("The consultation relay did not confirm delivery.");
        }
    }

    private async Task PublishAsync(string target, string text, string caller, string? project, string? correlationId, CancellationToken ct)
    {
        var channel = _publishChannel;
        if (!_initialized || (_bus is null && channel is null))
            throw new ModelContextProtocol.McpException("The consultation relay is unavailable.");
        var sender = string.IsNullOrEmpty(project) ? $"bridge:{caller}" : $"bridge:{caller}:{project}";
        // Zero is already excluded by the agent Telegram transport. Never send a real chat ID.
        var message = new RelayMessage(0, sender, text, DateTimeOffset.UtcNow,
            RelayMessageType.BridgeRequest, correlationId);
        var body = RelayWire.Serialize(message, RelayShape.Bridge);
        await _publishing.WaitAsync(ct);
        try
        {
            if (_bus is not null)
                await _bus.PublishAsync(_rabbitConfig.Exchange, target, body, ct: ct, mandatory: true);
            else
                await channel!.BasicPublishAsync(_rabbitConfig.Exchange, target, mandatory: true,
                    new BasicProperties { DeliveryMode = DeliveryModes.Persistent }, body, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new ModelContextProtocol.McpException("The consultation relay did not confirm delivery.");
        }
        finally
        {
            _publishing.Release();
        }
    }

    internal static bool MatchesReply(string correlationId, string expectedTarget, RelayMessage message) =>
        message.Type == RelayMessageType.BridgeResponse && message.CorrelationId == correlationId &&
        string.Equals(expectedTarget, message.Sender, StringComparison.OrdinalIgnoreCase);

    private Task OnMessageReceived(object sender, BasicDeliverEventArgs ea) => HandleReplyAsync(ea.Body);

    private Task HandleReplyAsync(ReadOnlyMemory<byte> body)
    {
        try
        {
            var message = RelayWire.Deserialize(Encoding.UTF8.GetString(body.Span));
            if (message?.CorrelationId is { } id && _pendingRequests.TryGetValue(id, out var pending) &&
                MatchesReply(id, pending.Target, message))
                pending.Completion.TrySetResult(message.Text);
        }
        catch (JsonException)
        {
            _logger.LogWarning("Ignored a malformed consultation reply.");
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        // Cancel all pending requests
        foreach (var (_, pending) in _pendingRequests)
            pending.Completion.TrySetCanceled();
        _pendingRequests.Clear();

        if (_subscription is not null) await _subscription.DisposeAsync();
        if (_consumeChannel is not null)
            await _consumeChannel.CloseAsync();
        if (_publishChannel is not null)
            await _publishChannel.CloseAsync();
        if (_connection is not null)
            await _connection.CloseAsync();
    }
}
