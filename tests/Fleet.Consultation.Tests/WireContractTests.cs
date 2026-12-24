using System.Reflection;
using System.Text;
using Fleet.Consultation.Configuration;
using Fleet.Consultation.Services;
using Fleet.WireFixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Fleet.Consultation.Tests;

public sealed class WireContractTests
{
    [Fact]
    public async Task Consult_uses_wire_contract_and_only_accepts_the_expected_reply()
    {
        var (relay, sent) = ConnectedRelay();
        await using var owned = relay;
        var asking = relay.ConsultAsync("agent1", "what now?", "reader", "docs", 5, CancellationToken.None);
        var request = Assert.Single(sent);
        Assert.Equal("agent1", request.Key);
        Assert.True(request.Mandatory);

        var payload = RelayWire.Deserialize(Encoding.UTF8.GetString(request.Body))!;
        Assert.Equal(0, payload.ChatId);
        Assert.Equal(RelayMessageType.BridgeRequest, payload.Type);
        WireGolden.AssertMatches("relay.bridge.bridge-request.json",
            RelayWire.Serialize(payload with { ChatId = -100123 }, RelayShape.Bridge));

        var correlation = payload.CorrelationId!;
        var reply = WireGolden.Sample("relay.agent.bridge-response.json").Replace(WireGolden.SampleId, correlation);
        await DeliverAsync(relay, reply.Replace("\"agent1\"", "\"other-agent\""));
        await DeliverAsync(relay, reply.Replace(correlation, Guid.NewGuid().ToString("N")));
        Assert.False(asking.IsCompleted);
        await DeliverAsync(relay, reply.Replace("\"agent1\"", "\"AgEnT1\""));
        Assert.Equal("the text", await asking.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Report_uses_confirmed_publish_without_waiting_for_a_reply()
    {
        var (relay, sent) = ConnectedRelay();
        await using var owned = relay;
        await relay.ReportAsync("agent1", "starting", "reader", null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        var frame = Assert.Single(sent);
        Assert.True(frame.Mandatory);
        var payload = RelayWire.Deserialize(Encoding.UTF8.GetString(frame.Body))!;
        Assert.Null(payload.CorrelationId);
        Assert.Equal(0, payload.ChatId);
    }

    [Fact]
    public async Task Unroutable_report_is_not_accepted()
    {
        var (relay, sent) = ConnectedRelay(reject: true);
        await using var owned = relay;
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            relay.ReportAsync("agent1", "starting", "reader", null, CancellationToken.None));
        Assert.Single(sent);
    }

    [Fact]
    public async Task Timed_out_consult_clears_its_pending_reply()
    {
        var (relay, sent) = ConnectedRelay();
        await using var owned = relay;
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            relay.ConsultAsync("agent1", "question", "reader", null, 1, CancellationToken.None));
        Assert.Single(sent);
        var pending = typeof(ConsultationRelay).GetField("_pendingRequests", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.Empty((System.Collections.IEnumerable)pending!.GetValue(relay)!);
    }

    internal sealed record Sent(string Key, bool Mandatory, byte[] Body);

    internal static (ConsultationRelay Relay, List<Sent> Sent) ConnectedRelay(bool reject = false)
    {
        var channel = Substitute.For<IChannel>();
        var sent = new List<Sent>();
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent.Add(new Sent(call.ArgAt<string>(1), call.ArgAt<bool>(2), call.ArgAt<ReadOnlyMemory<byte>>(4).ToArray()));
                return reject ? ValueTask.FromException(new InvalidOperationException("unroutable")) : ValueTask.CompletedTask;
            });
        var relay = new ConsultationRelay(Options.Create(new RabbitMqOptions { Host = "broker" }),
            NullLogger<ConsultationRelay>.Instance);
        SetField(relay, "_publishChannel", channel);
        SetField(relay, "_initialized", true);
        return (relay, sent);
    }

    private static Task DeliverAsync(ConsultationRelay relay, string json) =>
        (Task)typeof(ConsultationRelay)
            .GetMethod("OnMessageReceived", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(relay, [relay, new BasicDeliverEventArgs(
                consumerTag: "tag", deliveryTag: 1, redelivered: false, exchange: "fleet.group", routingKey: "bridge",
                properties: new BasicProperties(), body: Encoding.UTF8.GetBytes(json))])!;

    private static void SetField(object instance, string name, object value) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
}
