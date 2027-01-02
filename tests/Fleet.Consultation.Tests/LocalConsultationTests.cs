using System.Text;
using Fleet.Consultation.Configuration;
using Fleet.Consultation.Services;
using Fleet.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using NSubstitute;

namespace Fleet.Consultation.Tests;

public sealed class LocalConsultationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    [Fact]
    public async Task Command_line_only_local_broker_delivers_access_refreshes()
    {
        var path = Path.Combine(_directory.FullName, "broker.db");
        var config = new ConfigurationBuilder().AddCommandLine(
            ["--Broker:Backend=local", $"--Broker:LocalPath={path}"]).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var notifier = new TelegramNotifier(Options.Create(new TelegramOptions()), Substitute.For<IHttpClientFactory>(),
            NullLogger<TelegramNotifier>.Instance);
        using var handler = new RefreshHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://example.test") };
        await using var service = new PeerConfigHostedService(notifier, new ConsultationAccess(http),
            NullLogger<PeerConfigHostedService>.Instance, config);
        await service.StartAsync(timeout.Token);
        await service.ExecuteTask!.WaitAsync(timeout.Token);

        await using var publisher = new SqliteLocalFleetBus(path);
        await publisher.PublishAsync(OrchestratorBroker.Exchange, OrchestratorBroker.ConfigChanged,
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ConfigChangedEvent([ConsultationToken.ChangeKey])),
            mandatory: true);
        await handler.Requested.Task.WaitAsync(timeout.Token);
    }

    private sealed class RefreshHandler : HttpMessageHandler
    {
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested.TrySetResult();
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("[]") });
        }
    }

    [Fact]
    public async Task Local_consultation_requires_a_route_and_matches_the_reply()
    {
        var path = Path.Combine(_directory.FullName, "broker.db");
        await using var bridge = new SqliteLocalFleetBus(path);
        await using var agent = new SqliteLocalFleetBus(path);
        await using var relay = new ConsultationRelay(Options.Create(new RabbitMqOptions { Host = "" }),
            NullLogger<ConsultationRelay>.Instance, bridge);
        await relay.InitializeAsync(default);
        await Assert.ThrowsAsync<McpException>(() => relay.ReportAsync("worker", "sample", "caller", null, default));
        await using var worker = await agent.SubscribeAsync(new(RelayBroker.Exchange, ExchangeKind.Direct,
            RelayBroker.AgentQueue("worker"), "worker"), async delivery =>
        {
            var request = RelayWire.Deserialize(Encoding.UTF8.GetString(delivery.Body.Span))!;
            var reply = new RelayMessage(0, "worker", "answer", DateTimeOffset.UtcNow,
                RelayMessageType.BridgeResponse, CorrelationId: request.CorrelationId);
            await agent.PublishAsync(RelayBroker.Exchange, RelayBroker.BridgeKey, RelayWire.Serialize(reply, RelayShape.Agent));
            return DeliveryDisposition.Ack;
        });
        Assert.Equal("answer", await relay.ConsultAsync("worker", "question", "caller", null, 10, default));
    }

    public void Dispose() => _directory.Delete(true);
}
