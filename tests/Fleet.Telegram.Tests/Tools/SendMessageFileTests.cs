using System.Net;
using System.Text;
using System.Text.Json;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Services;
using Fleet.Telegram.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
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
    private static readonly byte[] IdentityKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static MinioFileFetcher CreateFetcher(
        Func<HttpRequestMessage, HttpResponseMessage> handler,
        string endpoint = "http://fleet-minio:9000",
        string? publicUrl = "https://share.example.com",
        string defaultBucket = "share")
    {
        var http = new HttpClient(new StubHttpHandler(handler));
        return new MinioFileFetcher(http, endpoint, publicUrl, defaultBucket, NullLogger<MinioFileFetcher>.Instance);
    }

    private static SendMessageTool CreateTool(
        FakeBotClient bot,
        MinioFileFetcher minio,
        FakeBotClient? fallbackBot = null,
        ITelegramToolAccess? access = null,
        bool passNullAccess = false,
        bool agentHasOwnBot = true,
        AgentCallerKind callerKind = AgentCallerKind.Agent,
        string? formattingMode = null)
    {
        const string agentToken = "tok:agent";
        var factory = new BotClientFactory(
            NullLogger<BotClientFactory>.Instance,
            _ => bot);
        if (agentHasOwnBot)
            factory.ApplyAgentTokens(new Dictionary<string, string> { ["testagent"] = agentToken });

        if (fallbackBot is not null)
        {
            typeof(BotClientFactory)
                .GetField("_notifierClient", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(factory, fallbackBot);
        }

        var httpContext = new DefaultHttpContext();
        AgentCallerHttp.Set(httpContext, new AgentCaller("testagent", callerKind));
        if (formattingMode is not null)
            httpContext.Request.QueryString = new QueryString($"?formatting_mode={formattingMode}");
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));
        var resolvedAccess = passNullAccess ? null : access ?? new ScriptedAccess(_ => TelegramToolAccessVerdict.Allowed);
        return new SendMessageTool(factory, accessor, sender, NullLogger<SendMessageTool>.Instance, minio, resolvedAccess);
    }

    // ── URL resolution & SSRF / path-traversal guards ────────────────────────

    [Theory]
    [InlineData("share/agent1/chart.png", "http://fleet-minio:9000/share/agent1/chart.png", "chart.png")]
    [InlineData("fleet/share/agent1/chart.png", "http://fleet-minio:9000/share/agent1/chart.png", "chart.png")]
    [InlineData("/share/agent1/chart.png", "http://fleet-minio:9000/share/agent1/chart.png", "chart.png")]
    [InlineData("http://fleet-minio:9000/share/agent1/chart.png", "http://fleet-minio:9000/share/agent1/chart.png", "chart.png")]
    [InlineData("https://share.example.com/agent1/chart.png", "http://fleet-minio:9000/share/agent1/chart.png", "chart.png")]
    [InlineData("https://share.example.com/share/agent1/chart.png", "http://fleet-minio:9000/share/agent1/chart.png", "chart.png")]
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
    [InlineData("https://share.example.com/../private-artifacts/secret.txt")]
    [InlineData("share/%2e%2e/private-artifacts/secret.txt")]
    [InlineData("share/agent1/a\\b.png")]
    [InlineData("share/agent1/chart.png?X-Amz-Signature=abc")]
    [InlineData("share/agent1/chart.png#frag")]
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
        var json = await tool.SendAsync("123", "**Metrics** ready", reply_to_message_id: 7, file_url: "fleet/share/agent1/chart.png");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(42, doc.GetProperty("message_id").GetInt32());
        Assert.Equal("http://fleet-minio:9000/share/agent1/chart.png", fetchedUri!.AbsoluteUri);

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
        var json = await tool.SendAsync("123", text: null, file_url: "share/agent1/report.pdf");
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
        var json = await tool.SendAsync("123", "uncompressed", file_url: "share/agent1/shot.png", file_type: "document");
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
        var json = await tool.SendAsync("123", longText, reply_to_message_id: 9, file_url: "share/agent1/img.jpg");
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

        var notFound = JsonDocument.Parse(await tool.SendAsync("123", "hi", file_url: "share/agent1/missing.png")).RootElement;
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

        var rejected = JsonDocument.Parse(await tool.SendAsync("123", file_url: "share/agent1/big.png", file_type: "photo")).RootElement;
        Assert.False(rejected.GetProperty("ok").GetBoolean());
        Assert.Contains("10 MiB", rejected.GetProperty("error").GetString());
        Assert.Empty(requests);

        var autoSent = JsonDocument.Parse(await tool.SendAsync("123", file_url: "share/agent1/big.png")).RootElement;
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
        var json = await tool.SendAsync("123", "**bold** caption", file_url: "share/agent1/a.png");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.True(doc.GetProperty("format_fallback").GetBoolean());
        Assert.Equal(2, requests.Count);
        Assert.Equal(ParseMode.None, requests[1].ParseMode);
    }

    // ── Inline video (#908) ──────────────────────────────────────────────────

    [Theory]
    [InlineData("clip.mp4", null, typeof(SendVideoRequest))]
    [InlineData("clip.MP4", "auto", typeof(SendVideoRequest))]
    [InlineData("clip.mov", null, typeof(SendVideoRequest))]
    [InlineData("clip.m4v", null, typeof(SendVideoRequest))]
    [InlineData("clip.webm", null, typeof(SendVideoRequest))]
    [InlineData("anim.gif", null, typeof(SendDocumentRequest))]
    [InlineData("clip.mp4", "document", typeof(SendDocumentRequest))]
    [InlineData("clip.mkv", "video", typeof(SendVideoRequest))]
    public async Task FileType_SelectsTheBotApiMethod(string file, string? fileType, Type expectedRequest)
    {
        var requests = new List<object>();
        var tool = CreateTool(RecordingBot(requests), SmallFile());

        var doc = JsonDocument.Parse(await tool.SendAsync("123", file_url: $"share/agent1/{file}", file_type: fileType)).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.IsType(expectedRequest, Assert.Single(requests));
    }

    [Fact]
    public async Task Video_IsStreamable_WithFormattedCaptionAndReply()
    {
        var requests = new List<object>();
        var tool = CreateTool(RecordingBot(requests), SmallFile());

        var doc = JsonDocument.Parse(await tool.SendAsync(
            "123", "**Demo** ready", reply_to_message_id: 7, file_url: "share/agent1/clip.mp4", file_type: "video")).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        var video = Assert.IsType<SendVideoRequest>(Assert.Single(requests));
        Assert.True(video.SupportsStreaming);
        Assert.Equal("<b>Demo</b> ready", video.Caption);
        Assert.Equal(ParseMode.Html, video.ParseMode);
        Assert.Equal(7, video.ReplyParameters?.MessageId);
        Assert.Equal("clip.mp4", Assert.IsType<InputFileStream>(video.Video).FileName);
    }

    [Fact]
    public async Task VideoWithLongText_SendsVideoFirstThenTextFollowUp()
    {
        var requests = new List<object>();
        var tool = CreateTool(RecordingBot(requests), SmallFile());

        var doc = JsonDocument.Parse(await tool.SendAsync("123", new string('x', 1500), file_url: "share/agent1/clip.mp4")).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(2, requests.Count);
        Assert.Null(Assert.IsType<SendVideoRequest>(requests[0]).Caption);
        Assert.IsType<SendMessageRequest>(requests[1]);
    }

    [Theory]
    [InlineData("Bad Request: can't parse entities", "format_fallback")]
    [InlineData("Bad Request: message to be replied not found", "reply_fallback")]
    public async Task VideoRefusedOnce_IsResentAsVideo(string apiError, string expectedFlag)
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            if (requests.Count == 1) throw new ApiRequestException(apiError);
            return new Message { Id = 78, Chat = new Chat { Id = 123 } };
        });
        var tool = CreateTool(bot, SmallFile());

        var doc = JsonDocument.Parse(await tool.SendAsync(
            "123", "**bold** caption", reply_to_message_id: 7, file_url: "share/agent1/clip.mp4")).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.True(doc.GetProperty(expectedFlag).GetBoolean());
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.IsType<SendVideoRequest>(r));
    }

    [Theory]
    [InlineData("video")]
    [InlineData(null)]
    public async Task VideoOver50MiB_IsRejectedBeforeTelegram(string? fileType)
    {
        var requests = new List<object>();
        var minio = CreateFetcher(_ =>
        {
            var content = new ByteArrayContent([1]);
            content.Headers.ContentLength = MinioFileFetcher.MaxVideoBytes + 1L;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var tool = CreateTool(RecordingBot(requests), minio);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", file_url: "share/agent1/big.mp4", file_type: fileType)).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Contains("50 MiB", doc.GetProperty("error").GetString());
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData(TelegramToolAccessVerdict.Denied, SendMessageTool.AccessDenied)]
    [InlineData(TelegramToolAccessVerdict.Failed, SendMessageTool.AccessUnverified)]
    public async Task VideoWithoutLiveAuthorization_ProducesNoOutboundRequests(
        TelegramToolAccessVerdict verdict, string expectedError)
    {
        var requests = new List<object>();
        var bot = RecordingBot(requests);
        var tool = CreateTool(bot, SmallFile(), fallbackBot: bot, access: new ScriptedAccess(_ => verdict));

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "caption", file_url: "share/agent1/clip.mp4")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(expectedError, doc.GetProperty("error").GetString());
        Assert.Empty(requests);
    }

    [Fact]
    public async Task FallbackBotVideo_IsStreamable()
    {
        var requests = new List<object>();
        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));

        await sender.SendVideoUnrecordedAsync(RecordingBot(requests), 123,
            InputFile.FromStream(new MemoryStream([1, 2, 3]), "clip.mp4"), "caption", ParseMode.Html, CancellationToken.None);

        var video = Assert.IsType<SendVideoRequest>(Assert.Single(requests));
        Assert.True(video.SupportsStreaming);
        Assert.Equal("caption", video.Caption);
        Assert.Equal(ParseMode.Html, video.ParseMode);
    }

    private static FakeBotClient RecordingBot(List<object> requests) => new(req =>
    {
        requests.Add(req);
        return new Message { Id = requests.Count, Chat = new Chat { Id = 123 } };
    });

    private static MinioFileFetcher SmallFile() => CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]),
    });

    // ── Live authorization & own-bot enforcement (#665) ──────────────────────

    [Fact]
    public async Task AllowedAttachment_RealTelegramClientAgainstStubBotApi_SendsOnceWithOwnBot()
    {
        const string ownToken = "111111:OWN_BOT_TOKEN";
        const string notifierToken = "999999:NOTIFIER_TOKEN";
        var botPaths = new List<string>();
        using var stubBotHttp = new HttpClient(new StubHttpHandler(req =>
        {
            botPaths.Add(req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"ok":true,"result":{"message_id":88,"date":1700000000,"chat":{"id":123,"type":"private"}}}""",
                    Encoding.UTF8, "application/json"),
            };
        }));

        var factory = new BotClientFactory(NullLogger<BotClientFactory>.Instance, "http://stub-telegram.invalid", stubBotHttp);
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["testagent"] = ownToken });
        factory.ApplyNotifierToken(notifierToken);

        var httpContext = new DefaultHttpContext();
        AgentCallerHttp.Set(httpContext, new AgentCaller("testagent", AgentCallerKind.Agent));
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        var access = new ScriptedAccess(_ => TelegramToolAccessVerdict.Allowed);
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });
        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));
        var tool = new SendMessageTool(factory, accessor, sender, NullLogger<SendMessageTool>.Instance, minio, access);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "hello", file_url: "share/testagent/chart.png")).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(88, doc.GetProperty("message_id").GetInt32());
        Assert.Single(access.Calls);
        Assert.Equal(("testagent", 123L), access.Calls[0]);
        Assert.Equal($"/bot{ownToken}/sendPhoto", Assert.Single(botPaths));
    }

    [Fact]
    public async Task AllowedAttachment_StubBotApi429_DoesNotRetryWithoutLiveCheck()
    {
        const string ownToken = "111111:OWN_BOT_TOKEN";
        var requestCount = 0;
        using var stubBotHttp = new HttpClient(new StubHttpHandler(_ =>
        {
            requestCount++;
            return new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent(
                    """{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 1","parameters":{"retry_after":1}}""",
                    Encoding.UTF8, "application/json"),
            };
        }));

        var factory = new BotClientFactory(NullLogger<BotClientFactory>.Instance, "http://stub-telegram.invalid", stubBotHttp);
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["testagent"] = ownToken });

        var httpContext = new DefaultHttpContext();
        AgentCallerHttp.Set(httpContext, new AgentCaller("testagent", AgentCallerKind.Agent));
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        var access = new ScriptedAccess(_ => TelegramToolAccessVerdict.Allowed);
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });
        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));
        var tool = new SendMessageTool(factory, accessor, sender, NullLogger<SendMessageTool>.Instance, minio, access);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "hello", file_url: "share/testagent/chart.png")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(1, requestCount);
        Assert.Single(access.Calls);
    }

    [Theory]
    [InlineData(TelegramToolAccessVerdict.Denied, SendMessageTool.AccessDenied)]
    [InlineData(TelegramToolAccessVerdict.Failed, SendMessageTool.AccessUnverified)]
    public async Task DeniedOrFailedLiveCheck_ProducesNoOutboundRequests(
        TelegramToolAccessVerdict verdict, string expectedError)
    {
        var ownRequests = 0;
        var notifierRequests = 0;
        var ownBot = new FakeBotClient(_ => { ownRequests++; return new Message { Id = 1, Chat = new Chat { Id = 123 } }; });
        var notifier = new FakeBotClient(_ => { notifierRequests++; return new Message { Id = 2, Chat = new Chat { Id = 123 } }; });
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });

        var access = new ScriptedAccess(_ => verdict);
        var tool = CreateTool(ownBot, minio, notifier, access: access);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "caption", file_url: "share/testagent/chart.png")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(expectedError, doc.GetProperty("error").GetString());
        Assert.Equal(0, ownRequests);
        Assert.Equal(0, notifierRequests);
        Assert.Single(access.Calls);
    }

    [Fact]
    public async Task MissingAccessChecker_FailsClosedWithNoOutboundRequests()
    {
        var requests = 0;
        var bot = new FakeBotClient(_ => { requests++; return new Message { Id = 1, Chat = new Chat { Id = 123 } }; });
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });

        var tool = CreateTool(bot, minio, passNullAccess: true);
        var doc = JsonDocument.Parse(await tool.SendAsync("123", "caption", file_url: "share/testagent/chart.png")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.AccessUnverified, doc.GetProperty("error").GetString());
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task UnavailableOwnBot_NeverFallsBackToNotifierAndProducesNoRequests()
    {
        var ownRequests = 0;
        var notifierRequests = 0;
        var minioRequests = 0;
        var ownBot = new FakeBotClient(_ => { ownRequests++; return new Message { Id = 1, Chat = new Chat { Id = 123 } }; });
        var notifier = new FakeBotClient(_ => { notifierRequests++; return new Message { Id = 2, Chat = new Chat { Id = 123 } }; });
        var minio = CreateFetcher(_ =>
        {
            minioRequests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });

        var access = new ScriptedAccess(_ => TelegramToolAccessVerdict.Allowed);
        var tool = CreateTool(ownBot, minio, notifier, access: access, agentHasOwnBot: false);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "caption", file_url: "share/testagent/chart.png")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.BotUnavailable, doc.GetProperty("error").GetString());
        Assert.Equal(0, ownRequests);
        Assert.Equal(0, notifierRequests);
        Assert.Equal(0, minioRequests);
        Assert.Empty(access.Calls);
    }

    [Fact]
    public async Task OwnBot403_OnAttachmentOrFollowUp_NeverFallsBackToNotifier()
    {
        var notifierRequests = 0;
        var notifier = new FakeBotClient(_ => { notifierRequests++; return new Message { Id = 99, Chat = new Chat { Id = 123 } }; });
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });

        // 403 on attachment itself
        var bot403Attachment = new FakeBotClient(_ => throw new ApiRequestException("Forbidden: bot was blocked", 403));
        var tool1 = CreateTool(bot403Attachment, minio, notifier);
        var doc1 = JsonDocument.Parse(await tool1.SendAsync("123", "hi", file_url: "share/testagent/a.png")).RootElement;
        Assert.False(doc1.GetProperty("ok").GetBoolean());
        Assert.Equal(0, notifierRequests);

        // 403 on long-text follow-up after attachment succeeded
        var bot403FollowUp = new FakeBotClient(req =>
        {
            if (req is SendPhotoRequest) return new Message { Id = 10, Chat = new Chat { Id = 123 } };
            throw new ApiRequestException("Forbidden: bot was kicked", 403);
        });
        var tool2 = CreateTool(bot403FollowUp, minio, notifier);
        var doc2 = JsonDocument.Parse(await tool2.SendAsync("123", new string('x', 1500), file_url: "share/testagent/a.png")).RootElement;
        Assert.False(doc2.GetProperty("ok").GetBoolean());
        Assert.Equal(0, notifierRequests);
        Assert.Equal(10, Assert.Single(doc2.GetProperty("confirmed_message_ids").EnumerateArray()).GetInt32());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2")]
    public async Task RevokedBeforeTextFollowUp_SendsAttachmentOnceAndBlocksFollowUp(string? formattingMode)
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new Message { Id = 200 + requests.Count, Chat = new Chat { Id = 123 } };
        });
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0xFF, 0xD8, 0xFF]),
        });

        var access = new ScriptedAccess(callIndex =>
            callIndex == 0 ? TelegramToolAccessVerdict.Allowed : TelegramToolAccessVerdict.Denied);
        var tool = CreateTool(bot, minio, access: access, formattingMode: formattingMode);

        var longText = new string('x', 1500);
        var doc = JsonDocument.Parse(await tool.SendAsync("123", longText, file_url: "share/testagent/img.jpg")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.AccessDenied, doc.GetProperty("error").GetString());
        Assert.Equal(201, Assert.Single(doc.GetProperty("confirmed_message_ids").EnumerateArray()).GetInt32());
        Assert.Equal(2, access.Calls.Count);
        Assert.IsType<SendPhotoRequest>(Assert.Single(requests));
    }

    [Fact]
    public async Task RevokedBeforeReplyNotFoundRetry_ProducesNoSecondOutboundRequest()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            throw new ApiRequestException("Bad Request: message to be replied not found");
        });
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });

        var access = new ScriptedAccess(callIndex =>
            callIndex == 0 ? TelegramToolAccessVerdict.Allowed : TelegramToolAccessVerdict.Denied);
        var tool = CreateTool(bot, minio, access: access);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "hi", reply_to_message_id: 99, file_url: "share/testagent/a.png")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.AccessDenied, doc.GetProperty("error").GetString());
        Assert.Equal(2, access.Calls.Count);
        Assert.Single(requests);
    }

    [Fact]
    public async Task RevokedBeforeCaptionFallbackRetry_ProducesNoSecondOutboundRequest()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            throw new ApiRequestException("Bad Request: can't parse entities");
        });
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });

        var access = new ScriptedAccess(callIndex =>
            callIndex == 0 ? TelegramToolAccessVerdict.Allowed : TelegramToolAccessVerdict.Denied);
        var tool = CreateTool(bot, minio, access: access);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "**bold** caption", file_url: "share/testagent/a.png")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.AccessDenied, doc.GetProperty("error").GetString());
        Assert.Equal(2, access.Calls.Count);
        Assert.Single(requests);
    }

    [Fact]
    public async Task NonApiException_WithRetryLikeMessage_DoesNotRetryVerifiedAttachment()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            throw new HttpRequestException("transport fault mentioning message to be replied not found and parse_mode");
        });
        var minio = CreateFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
        });

        var access = new ScriptedAccess(_ => TelegramToolAccessVerdict.Allowed);
        var tool = CreateTool(bot, minio, access: access);

        var doc = JsonDocument.Parse(await tool.SendAsync("123", "**bold** caption", reply_to_message_id: 99, file_url: "share/testagent/a.png")).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Single(access.Calls);
        Assert.Single(requests);
    }

    // ── TelegramToolAccessClient fail-closed parsing & wire contract ─────────

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"allowed":true}""", TelegramToolAccessVerdict.Allowed)]
    [InlineData(HttpStatusCode.OK, """{"allowed":false}""", TelegramToolAccessVerdict.Denied)]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"error":"database_unavailable"}""", TelegramToolAccessVerdict.Failed)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":"service_not_permitted"}""", TelegramToolAccessVerdict.Failed)]
    [InlineData(HttpStatusCode.OK, """{"allowed":true,"extra":1}""", TelegramToolAccessVerdict.Failed)]
    [InlineData(HttpStatusCode.OK, """{"allowed":"true"}""", TelegramToolAccessVerdict.Failed)]
    [InlineData(HttpStatusCode.OK, """{}""", TelegramToolAccessVerdict.Failed)]
    [InlineData(HttpStatusCode.OK, "not json", TelegramToolAccessVerdict.Failed)]
    public async Task AccessClient_ParsesStrictVerdictsAndFailsClosed(
        HttpStatusCode status, string responseBody, TelegramToolAccessVerdict expected)
    {
        string? seenAuth = null;
        string? seenBody = null;
        string? seenPath = null;
        var handler = new StubHttpHandler(req =>
        {
            seenPath = req.RequestUri!.AbsolutePath;
            seenAuth = req.Headers.Authorization?.ToString();
            seenBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        });
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(TelegramToolAccessClient.HttpClientName)
            .Returns(_ => new HttpClient(handler, disposeHandler: false));

        var settings = new AgentIdentitySettings([IdentityKey]);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentIdentity:OrchestratorUrl"] = "http://orchestrator.local:3600" })
            .Build();
        var client = new TelegramToolAccessClient(httpFactory, settings, config, NullLogger<TelegramToolAccessClient>.Instance);

        var verdict = await client.CheckAsync("agent-a", -100123L, CancellationToken.None);

        Assert.Equal(expected, verdict);
        Assert.Equal(TelegramToolAccessClient.PathAndQuery, seenPath);
        Assert.Equal($"Bearer {settings.ServiceToken(TelegramToolAccessClient.ServiceSubject)}", seenAuth);
        Assert.Equal("""{"agent":"agent-a","chat_id":-100123}""", seenBody);
    }

    private sealed class ScriptedAccess(Func<int, TelegramToolAccessVerdict> decide) : ITelegramToolAccess
    {
        public List<(string Agent, long ChatId)> Calls { get; } = [];

        public Task<TelegramToolAccessVerdict> CheckAsync(string agent, long chatId, CancellationToken ct)
        {
            var idx = Calls.Count;
            Calls.Add((agent, chatId));
            return Task.FromResult(decide(idx));
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
