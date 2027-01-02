using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using Fleet.Consultation.Configuration;
using Fleet.Consultation.Services;
using Fleet.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Fleet.Consultation.Tests;

public sealed class TelegramNotifierTests
{
    [Fact]
    public async Task Sends_only_to_the_explicit_opted_in_chat()
    {
        using var telegram = new TelegramStub();
        using var http = new HttpClient(telegram);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(TelegramNotifier.ClientName).Returns(http);
        var notifier = new TelegramNotifier(Options.Create(new TelegramOptions { BotToken = "123456:sample-token" }),
            factory, NullLogger<TelegramNotifier>.Instance);

        await notifier.MirrorAsync(null, "local", null, "private", CancellationToken.None);
        Assert.Empty(telegram.Sent);
        await notifier.MirrorAsync(123, "local", null, "opted-in", CancellationToken.None);
        var payload = Assert.Single(telegram.Sent);
        Assert.Equal(123, long.Parse(payload["chat_id"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("opted-in", payload["text"]!.ToString());
    }

    /// <summary>Mirroring uses the CTO bot (#920); the retired notifier key turns nothing on.</summary>
    [Fact]
    public async Task Peer_config_mirrors_through_the_cto_bot()
    {
        using var telegram = new TelegramStub();
        using var http = new HttpClient(telegram);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(TelegramNotifier.ClientName).Returns(http);
        var notifier = new TelegramNotifier(Options.Create(new TelegramOptions()), factory, NullLogger<TelegramNotifier>.Instance);
        await using var service = new PeerConfigHostedService(
            notifier, new ConsultationAccess(http), NullLogger<PeerConfigHostedService>.Instance, new ConfigurationBuilder().Build());
        var client = (PeerConfigClient)typeof(PeerConfigHostedService)
            .GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;

        await client.OnChanged!(new(new() { ["TELEGRAM_NOTIFIER_BOT_TOKEN"] = "999999:retired-token" }, []));
        await notifier.MirrorAsync(123, "local", null, "message", CancellationToken.None);
        Assert.Empty(telegram.Sent);

        await client.OnChanged!(new(new() { ["TELEGRAM_CTO_BOT_TOKEN"] = "123456:sample-token" }, []));
        await notifier.MirrorAsync(123, "local", null, "message", CancellationToken.None);
        Assert.Single(telegram.Sent);
        Assert.StartsWith("/bot123456:sample-token/", Assert.Single(telegram.Paths));

        // Removing the token stops mirroring.
        await client.OnChanged!(new([], []));
        await notifier.MirrorAsync(123, "local", null, "message", CancellationToken.None);
        Assert.Single(telegram.Sent);
    }

    private sealed class TelegramStub : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<JsonNode> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Sent.Add((await request.Content!.ReadFromJsonAsync<JsonNode>(ct))!);
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { ok = false, description = "synthetic failure" }) };
        }
    }
}
