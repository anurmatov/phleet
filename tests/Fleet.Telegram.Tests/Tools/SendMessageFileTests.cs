using System.Net;
using System.Text.Json;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Services;
using Fleet.Telegram.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Fleet.Telegram.Tests.Tools;

public sealed class SendMessageFileTests
{
    private static MinioFileFetcher CreateFetcher(
        Func<HttpRequestMessage, HttpResponseMessage> handler,
        string endpoint = "http://fleet-minio:9000",
        string? publicUrl = "https://share.anvarlab.com",
        string defaultBucket = "share")
    {
        var http = new HttpClient(new StubHttpHandler(handler));
        return new MinioFileFetcher(http, endpoint, publicUrl, defaultBucket, NullLogger<MinioFileFetcher>.Instance);
    }

    private static SendMessageTool CreateTool(
        FakeBotClient bot,
        MinioFileFetcher minio,
        FakeBotClient? fallbackBot = null)
    {
        const string agentToken = "tok:agent";
        var factory = new BotClientFactory(
            NullLogger<BotClientFactory>.Instance,
            _ => bot);
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["testagent"] = agentToken });

        if (fallbackBot is not null)
        {
            typeof(BotClientFactory)
                .GetField("_notifierClient", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(factory, fallbackBot);
        }

        var httpContext = new DefaultHttpContext();
        AgentCallerHttp.Set(httpContext, new AgentCaller("testagent", AgentCallerKind.Agent));
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));
        return new SendMessageTool(factory, accessor, sender, NullLogger<SendMessageTool>.Instance, minio);
    }

    // ── URL resolution & SSRF / path-traversal guards ────────────────────────

    [Theory]
    [InlineData("share/acto/chart.png", "http://fleet-minio:9000/share/acto/chart.png", "chart.png")]
    [InlineData("fleet/share/acto/chart.png", "http://fleet-minio:9000/share/acto/chart.png", "chart.png")]
    [InlineData("/share/acto/chart.png", "http://fleet-minio:9000/share/acto/chart.png", "chart.png")]
    [InlineData("http://fleet-minio:9000/share/acto/chart.png", "http://fleet-minio:9000/share/acto/chart.png", "chart.png")]
    [InlineData("https://share.anvarlab.com/acto/chart.png", "http://fleet-minio:9000/share/acto/chart.png", "chart.png")]
    [InlineData("https://share.anvarlab.com/share/acto/chart.png", "http://fleet-minio:9000/share/acto/chart.png", "chart.png")]
    public void TryResolve_AcceptsInternalMinioForms(string input, string expectedUri, string expectedFileName)
    {
        var fetcher = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.True(fetcher.TryResolve(input, out var uri, out var fileName, out var error), error);
        Assert.Equal(expectedUri, uri!.AbsoluteUri);
        Assert.Equal(expectedFileName, fileName);
    }

    [Theory]
    [InlineData("https://evil.example/share/a.png")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://fleet-minio:9001/share/a.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("share/../private-artifacts/secret.txt")]
    [InlineData("http://fleet-minio:9000/share/../private-artifacts/secret.txt")]
    [InlineData("https://share.anvarlab.com/../private-artifacts/secret.txt")]
    [InlineData("share/%2e%2e/private-artifacts/secret.txt")]
    [InlineData("share/acto/a\\b.png")]
    [InlineData("share/acto/chart.png?X-Amz-Signature=abc")]
    [InlineData("share/acto/chart.png#frag")]
    [InlineData("share")]
    [InlineData("http://fleet-minio:9000/share")]
    [InlineData("http://user:pass@fleet-minio:9000/share/a.png")]
    public void TryResolve_RejectsExternalHostsAndTraversal(string input)
    {
        var fetcher = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.False(fetcher.TryResolve(input, out _, out _, out var error));
        Assert.NotEmpty(error);
    }

    // ── End-to-end send_message attachment behavior ──────────────────────────

    [Fact]
    public async Task PhotoAutoDetected_SendsPhotoWithFormattedHtmlCaption()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new Message { Id = 42, Chat = new Chat { Id = 123 } };
        });

        Uri? fetchedUri = null;
        var minio = CreateFetcher(req =>
        {
            fetchedUri = req.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
            };
        });

        var tool = CreateTool(bot, minio);
        var json = await tool.SendAsync("123", "**Metrics** ready", reply_to_message_id: 7, file_url: "fleet/share/acto/chart.png");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(42, doc.GetProperty("message_id").GetInt32());
        Assert.Equal("http://fleet-minio:9000/share/acto/chart.png", fetchedUri!.AbsoluteUri);

        var photoReq = Assert.IsType<SendPhotoRequest>(Assert.Single(requests));
        Assert.Equal("<b>Metrics</b> ready", photoReq.Caption);
        Assert.Equal(ParseMode.Html, photoReq.ParseMode);
        Assert.Equal(7, photoReq.ReplyParameters?.MessageId);
    }

    [Fact]
    public async Task DocumentAutoDetected_AndFileOnlyCall_SendsDocumentWithoutCaption()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new Message { Id = 43, Chat = new Chat { Id = 123 } };
        });

        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent("%PDF-1.4"u8.ToArray()),
        });

        var tool = CreateTool(bot, minio);
        var json = await tool.SendAsync("123", text: null, file_url: "share/acto/report.pdf");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(43, doc.GetProperty("message_id").GetInt32());

        var docReq = Assert.IsType<SendDocumentRequest>(Assert.Single(requests));
        Assert.Null(docReq.Caption);
    }

    [Fact]
    public async Task ExplicitDocumentType_OverridesImageExtension()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new Message { Id = 44, Chat = new Chat { Id = 123 } };
        });

        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3, 4]),
        });

        var tool = CreateTool(bot, minio);
        var json = await tool.SendAsync("123", "uncompressed", file_url: "share/acto/shot.png", file_type: "document");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.IsType<SendDocumentRequest>(Assert.Single(requests));
    }

    [Fact]
    public async Task LongTextExceedingCaptionLimit_SendsPhotoFirstThenTextFollowUp()
    {
        var requests = new List<object>();
        var nextId = 100;
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new Message { Id = ++nextId, Chat = new Chat { Id = 123 } };
        });

        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0xFF, 0xD8, 0xFF]),
        });

        var longText = new string('x', 1500);
        var tool = CreateTool(bot, minio);
        var json = await tool.SendAsync("123", longText, reply_to_message_id: 9, file_url: "share/acto/img.jpg");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(102, doc.GetProperty("message_id").GetInt32());
        Assert.Equal(2, requests.Count);

        var photoReq = Assert.IsType<SendPhotoRequest>(requests[0]);
        Assert.Null(photoReq.Caption);
        Assert.Equal(9, photoReq.ReplyParameters?.MessageId);

        var textReq = Assert.IsType<SendMessageRequest>(requests[1]);
        Assert.Contains(longText, textReq.Text);
        Assert.Null(textReq.ReplyParameters);
    }

    [Fact]
    public async Task MinioNotFound_OrExternalUrl_NeverCallsTelegram()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new Message { Id = 1, Chat = new Chat { Id = 123 } };
        });

        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var tool = CreateTool(bot, minio);

        var notFound = JsonDocument.Parse(await tool.SendAsync("123", "hi", file_url: "share/acto/missing.png")).RootElement;
        Assert.False(notFound.GetProperty("ok").GetBoolean());
        Assert.Contains("404", notFound.GetProperty("error").GetString());

        var external = JsonDocument.Parse(await tool.SendAsync("123", "hi", file_url: "https://example.com/a.png")).RootElement;
        Assert.False(external.GetProperty("ok").GetBoolean());

        Assert.Empty(requests);
    }

    [Fact]
    public async Task PhotoExceedingPhotoLimit_RejectedForExplicitPhoto_AutoFallsBackToDocument()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new Message { Id = 55, Chat = new Chat { Id = 123 } };
        });

        var oversizedPhotoBytes = new byte[MinioFileFetcher.MaxPhotoBytes + 1];
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(oversizedPhotoBytes),
        });
        var tool = CreateTool(bot, minio);

        var rejected = JsonDocument.Parse(await tool.SendAsync("123", file_url: "share/acto/big.png", file_type: "photo")).RootElement;
        Assert.False(rejected.GetProperty("ok").GetBoolean());
        Assert.Contains("10 MiB", rejected.GetProperty("error").GetString());
        Assert.Empty(requests);

        var autoSent = JsonDocument.Parse(await tool.SendAsync("123", file_url: "share/acto/big.png")).RootElement;
        Assert.True(autoSent.GetProperty("ok").GetBoolean());
        Assert.IsType<SendDocumentRequest>(Assert.Single(requests));
    }

    [Fact]
    public async Task CaptionParseEntitiesError_FallsBackToPlainCaption()
    {
        var requests = new List<SendPhotoRequest>();
        var bot = new FakeBotClient(req =>
        {
            var pr = (SendPhotoRequest)req;
            requests.Add(pr);
            if (pr.ParseMode == ParseMode.Html)
                throw new ApiRequestException("Bad Request: can't parse entities");
            return new Message { Id = 77, Chat = new Chat { Id = 123 } };
        });

        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3]),
        });

        var tool = CreateTool(bot, minio);
        var json = await tool.SendAsync("123", "**bold** caption", file_url: "share/acto/a.png");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.True(doc.GetProperty("format_fallback").GetBoolean());
        Assert.Equal(2, requests.Count);
        Assert.Equal(ParseMode.None, requests[1].ParseMode);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
