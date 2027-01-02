using System.Text;
using Fleet.Consultation.Configuration;
using Fleet.Consultation.Services;
using Fleet.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;

namespace Fleet.Consultation.Tests;

public sealed class LocalConsultationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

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
