using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fleet.Consultation.Configuration;
using Fleet.Consultation.Services;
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

    private sealed class TelegramStub : HttpMessageHandler
    {
        public List<JsonNode> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add((await request.Content!.ReadFromJsonAsync<JsonNode>(ct))!);
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { ok = false, description = "synthetic failure" }) };
        }
    }
}
