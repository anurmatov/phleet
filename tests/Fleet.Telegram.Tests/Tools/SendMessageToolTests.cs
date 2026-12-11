using System.Text.Json;
using Fleet.Telegram.Services;
using Fleet.Telegram.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Telegram.Bot;
using Telegram.Bot.Args;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Fleet.Shared;
using Fleet.Shared.Mcp;

namespace Fleet.Telegram.Tests.Tools;

/// <summary>
/// Integration-style tests for SendMessageTool — covers fallback flags,
/// parse-mode behavior, and backward compat (reply threading, 403 path).
///
/// SendMessage is a Telegram.Bot extension method (not on ITelegramBotClient itself),
/// so we use FakeBotClient instead of NSubstitute.
/// </summary>
public class SendMessageToolTests
{
    private static SendMessageTool CreateTool(
        FakeBotClient agentBot,
        FakeBotClient? fallbackBot = null,
        StubToolAccess? access = null,
        AgentCaller? caller = null,
        string? formattingMode = null)
    {
        const string agentToken = "tok:agent";
        var factory = new BotClientFactory(
            NullLogger<BotClientFactory>.Instance,
            token => token == agentToken ? agentBot : agentBot);

        factory.ApplyAgentTokens(new Dictionary<string, string>
            { ["testagent"] = agentToken });

        if (fallbackBot is not null)
        {
            var field = typeof(BotClientFactory)
                .GetField("_notifierClient",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            field.SetValue(factory, fallbackBot);
        }

        var httpContext = new DefaultHttpContext();
        // The identity middleware does this in the service; a tool test stands in for it.
        AgentCallerHttp.Set(httpContext, caller ?? new AgentCaller("testagent", AgentCallerKind.Agent));
        if (formattingMode is not null)
            httpContext.Request.QueryString = new QueryString($"?formatting_mode={formattingMode}");
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        // Receipts off: these tests cover the Bot API calls, ToolSendReceiptTests the receipts.
        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));

        // The orchestrator allows every check unless a test says otherwise (#660).
        return new SendMessageTool(factory, accessor, sender, access ?? new StubToolAccess(),
            NullLogger<SendMessageTool>.Instance);
    }

    // ── Empty message ─────────────────────────────────────────────────────────

    [Fact]
    public async Task EmptyMessageReturnsError()
    {
        var tool = CreateTool(new FakeBotClient());
        var json = await tool.SendAsync("123", "   ");
        var doc = JsonDocument.Parse(json).RootElement;
        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Contains("empty", doc.GetProperty("error").GetString());
    }

    // ── Test 8: Plain-text fallback, single chunk ─────────────────────────────

    [Fact]
    public async Task SingleChunkFormattingRejection_FallsBackToPlainText()
    {
        var bot = new FakeBotClient(req =>
        {
            if (req is SendMessageRequest smr && smr.ParseMode == ParseMode.Html)
                throw new ApiRequestException("Bad Request: can't parse entities in the message");
            return new Message { Id = 99, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        var json = await tool.SendAsync("123", "**verdict**: success");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.True(doc.GetProperty("format_fallback").GetBoolean());
        Assert.False(doc.TryGetProperty("error", out _));
    }

    // ── Test 9: Multi-chunk partial failure ───────────────────────────────────

    [Fact]
    public async Task MultiChunkPartialFailure_RemainingChunksSentAsPlain()
    {
        int callCount = 0;
        var bot = new FakeBotClient(req =>
        {
            callCount++;
            if (req is SendMessageRequest smr && smr.ParseMode == ParseMode.Html && callCount == 2)
                throw new ApiRequestException("Bad Request: can't parse entities in the message");
            return new Message { Id = callCount * 10, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        var longText = "**important**: " + new string('a', 4000) + "\n**more**: " + new string('b', 4000);
        var json = await tool.SendAsync("123", longText);
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.True(doc.GetProperty("format_fallback").GetBoolean());
    }

    // ── Test 10: parse_mode = PLAIN disables formatting ──────────────────────

    [Fact]
    public async Task ParseModePLAIN_SendsWithHtmlModeAndPreservesMarkers()
    {
        // PLAIN escapes HTML-special chars and sends with ParseMode.Html so the
        // escaping renders correctly. Markdown markers must survive as literal chars.
        SendMessageRequest? captured = null;
        var bot = new FakeBotClient(req =>
        {
            captured = req as SendMessageRequest;
            return new Message { Id = 1, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        await tool.SendAsync("123", "**bold** text", parse_mode: "PLAIN");

        Assert.NotNull(captured);
        // PLAIN now uses ParseMode.Html to honor HTML-entity escaping
        Assert.Equal(ParseMode.Html, captured!.ParseMode);
        // No HTML conversion: ** must survive as literal asterisks
        Assert.DoesNotContain("<b>", captured.Text);
        Assert.Contains("**", captured.Text);
    }

    [Fact]
    public async Task ParseModePLAIN_AngleBracketsAreEscaped()
    {
        // PLAIN sends with ParseMode.Html. Angle brackets must be HTML-escaped so
        // Telegram renders them as the < > characters, not as unknown tags.
        SendMessageRequest? captured = null;
        var bot = new FakeBotClient(req =>
        {
            captured = req as SendMessageRequest;
            return new Message { Id = 1, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        await tool.SendAsync("123", "text with <angle>", parse_mode: "PLAIN");

        Assert.NotNull(captured);
        Assert.Equal(ParseMode.Html, captured!.ParseMode);
        // Raw < must be escaped so Telegram's HTML parser sees &lt;angle&gt;
        Assert.Contains("&lt;angle&gt;", captured.Text);
        Assert.DoesNotContain("<angle>", captured.Text);
    }

    // ── Finding 1 regression: plain prose with angle brackets uses Html mode ──

    [Fact]
    public async Task PlainProseWithAngleBrackets_SentWithHtmlModeAndEscaped()
    {
        // Before fix: usingHtml was false for prose with no formatting tokens,
        // so text got escaped but sent with pm=null → &lt; rendered literally.
        // After fix: always use ParseMode.Html so escaping is correct.
        SendMessageRequest? captured = null;
        var bot = new FakeBotClient(req =>
        {
            captured = req as SendMessageRequest;
            return new Message { Id = 1, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        await tool.SendAsync("123", "Result is List<string> and a < b");

        Assert.NotNull(captured);
        Assert.Equal(ParseMode.Html, captured!.ParseMode);
        Assert.Contains("&lt;string&gt;", captured.Text);
        Assert.DoesNotContain("List<string>", captured.Text); // raw < must not appear
    }

    // ── Finding 2 regression: reply thread preserved when format fallback fires ─

    [Fact]
    public async Task FormatFallback_PreservesReplyThread()
    {
        // Before fix: replyConsumed was set unconditionally before checking result.ok,
        // so the plain-text retry got pr=null and the reply thread was silently dropped.
        int callCount = 0;
        SendMessageRequest? firstPlainRequest = null;
        var bot = new FakeBotClient(req =>
        {
            callCount++;
            var smr = (SendMessageRequest)req;
            if (smr.ParseMode == ParseMode.Html)
                throw new ApiRequestException("Bad Request: can't parse entities in the message");
            firstPlainRequest ??= smr;
            return new Message { Id = callCount * 10, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        var json = await tool.SendAsync("123", "**verdict**: success", reply_to_message_id: 42);
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.True(doc.GetProperty("format_fallback").GetBoolean());
        // Reply must be carried to the first plain-text chunk, not dropped
        Assert.NotNull(firstPlainRequest?.ReplyParameters);
        Assert.Equal(42, firstPlainRequest!.ReplyParameters!.MessageId);
    }

    // ── Test 11a: Reply threading preserved for formatted message ─────────────

    [Fact]
    public async Task ReplyThreading_PreservedForFormattedMessage()
    {
        SendMessageRequest? captured = null;
        var bot = new FakeBotClient(req =>
        {
            captured = req as SendMessageRequest;
            return new Message { Id = 42, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        var json = await tool.SendAsync("123", "**hello**", reply_to_message_id: 77);
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.NotNull(captured?.ReplyParameters);
        Assert.Equal(77, captured!.ReplyParameters!.MessageId);
    }

    // ── Test 11b: a verified agent's 403 is a definite rejection (#660) ───────
    //
    // Was FallbackBot_UsedOn403_FlagPresent, asserting ok:true and fallback:true: the notifier resent what
    // the agent's own bot was refused. A verified agent's call never uses the notifier now, so the same
    // 403 is the call's answer and the notifier receives nothing.

    [Fact]
    public async Task AgentBot403_IsADefiniteRejection_TheNotifierIsNotUsed()
    {
        var agent = new FakeBotClient(_ =>
            throw new ApiRequestException("Forbidden: bot was blocked by the user", 403));
        var notifierRequests = 0;
        var fallback = new FakeBotClient(_ =>
        {
            notifierRequests++;
            return new Message { Id = 55, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(agent, fallback);
        var json = await tool.SendAsync("123", "plain message");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Contains("Forbidden", doc.GetProperty("error").GetString());
        Assert.False(doc.TryGetProperty("fallback", out _));
        Assert.False(doc.TryGetProperty("confirmed_message_ids", out _));
        Assert.Equal(0, notifierRequests);
    }

    [Fact]
    public async Task AnAgentWithoutItsOwnBot_SendsNothing_NotEvenThroughTheNotifier()
    {
        var notifierRequests = 0;
        var notifier = new FakeBotClient(_ => { notifierRequests++; return new Message { Id = 55, Chat = new Chat { Id = 1 } }; });
        var access = new StubToolAccess();

        var tool = CreateTool(new FakeBotClient(), notifier, access, new AgentCaller("agent-without-bot", AgentCallerKind.Agent));
        var json = await tool.SendAsync("123", "hello");

        Assert.Equal("""{"ok":false,"error":"bot_unavailable"}""", json);
        Assert.Equal(0, notifierRequests);
        Assert.Empty(access.Checks);
    }

    // ── #660: the live check before every attempt ─────────────────────────────

    [Fact]
    public async Task EveryChunk_IsCheckedLive_ImmediatelyBeforeItIsSent()
    {
        var order = new List<string>();
        var access = new StubToolAccess { OnCheck = (_, _) => order.Add("check") };
        var bot = new FakeBotClient(req =>
        {
            order.Add("send");
            return new Message { Id = 100 + order.Count(o => o == "send"), Chat = new Chat { Id = 123 } };
        });

        var tool = CreateTool(bot, access: access);
        var json = await tool.SendAsync("123", new string('a', 4000) + "\n" + new string('b', 4000));

        Assert.True(JsonDocument.Parse(json).RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(new[] { "check", "send", "check", "send" }, order);
        Assert.All(access.Checks, c => Assert.Equal(("testagent", 123L), c));
    }

    [Theory]
    [InlineData(TelegramToolAccessVerdict.Denied, "access_denied")]
    [InlineData(TelegramToolAccessVerdict.Failed, "access_unverified")]
    public async Task ARefusedFirstCheck_SendsNothing(TelegramToolAccessVerdict verdict, string code)
    {
        var sends = 0;
        var bot = new FakeBotClient(_ => { sends++; return new Message { Id = 1, Chat = new Chat { Id = 123 } }; });

        var tool = CreateTool(bot, access: new StubToolAccess(verdict));
        var json = await tool.SendAsync("123", "hello");

        Assert.Equal($$"""{"ok":false,"error":"{{code}}"}""", json);
        Assert.Equal(0, sends);
    }

    [Theory]
    [InlineData(TelegramToolAccessVerdict.Denied, "access_denied")]
    [InlineData(TelegramToolAccessVerdict.Failed, "access_unverified")]
    public async Task RevocationAfterChunkOne_ReturnsItsId_SendsNoChunkTwo_ReplaysNothing(
        TelegramToolAccessVerdict later, string code)
    {
        var sent = new List<string>();
        var bot = new FakeBotClient(req =>
        {
            sent.Add(((SendMessageRequest)req).Text);
            return new Message { Id = 700 + sent.Count, Chat = new Chat { Id = 123 } };
        });

        var tool = CreateTool(bot, access: new StubToolAccess(TelegramToolAccessVerdict.Allowed, later));
        var json = await tool.SendAsync("123", new string('a', 4000) + "\n" + new string('b', 4000));

        Assert.Equal($$"""{"ok":false,"error":"{{code}}","confirmed_message_ids":[701]}""", json);
        Assert.Single(sent);
    }

    [Fact]
    public async Task ALaterChunkRejected_ReturnsTheConfirmedIds_InOrder()
    {
        var sends = 0;
        var bot = new FakeBotClient(req =>
        {
            if (++sends == 3) throw new ApiRequestException("Bad Request: synthetic failure", 400);
            return new Message { Id = 800 + sends, Chat = new Chat { Id = 123 } };
        });

        var tool = CreateTool(bot);
        var json = await tool.SendAsync("123",
            new string('a', 4000) + "\n" + new string('b', 4000) + "\n" + new string('c', 4000));

        Assert.Equal("""{"ok":false,"error":"Bad Request: synthetic failure","confirmed_message_ids":[801,802]}""", json);
        Assert.Equal(3, sends);
    }

    [Fact]
    public async Task TheReplyNotFoundResend_IsCheckedLiveToo()
    {
        var sends = 0;
        var bot = new FakeBotClient(req =>
        {
            sends++;
            if (((SendMessageRequest)req).ReplyParameters is not null)
                throw new ApiRequestException("Bad Request: message to be replied not found", 400);
            return new Message { Id = 9, Chat = new Chat { Id = 123 } };
        });

        // Allowed for the first attempt, refused for the standalone resend.
        var tool = CreateTool(bot, access: new StubToolAccess(TelegramToolAccessVerdict.Allowed, TelegramToolAccessVerdict.Denied));
        var json = await tool.SendAsync("123", "hello", reply_to_message_id: 5);

        Assert.Equal("""{"ok":false,"error":"access_denied"}""", json);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task TheFormatFallback_IsCheckedLiveToo()
    {
        var sends = 0;
        var bot = new FakeBotClient(req =>
        {
            sends++;
            if (((SendMessageRequest)req).ParseMode == ParseMode.Html)
                throw new ApiRequestException("Bad Request: can't parse entities in the message", 400);
            return new Message { Id = 9, Chat = new Chat { Id = 123 } };
        });

        var tool = CreateTool(bot, access: new StubToolAccess(TelegramToolAccessVerdict.Allowed, TelegramToolAccessVerdict.Failed));
        var json = await tool.SendAsync("123", "**verdict**: success");

        Assert.Equal("""{"ok":false,"error":"access_unverified"}""", json);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task RichMode_ARejectedRichSend_FallsBackToHtml_AfterAnotherCheck()
    {
        var access = new StubToolAccess();
        var bot = new FakeBotClient(req => req is SendRichMessageRequest
            ? throw new ApiRequestException("Bad Request: rich messages are not available", 400)
            : new Message { Id = 31, Chat = new Chat { Id = 123 } });

        var tool = CreateTool(bot, access: access, formattingMode: "2");
        var json = await tool.SendAsync("123", "**bold** move");

        Assert.Equal("""{"ok":true,"message_id":31,"rich_fallback":true}""", json);
        Assert.Equal(2, access.Checks.Count);
    }

    [Fact]
    public async Task RichMode_AnAmbiguousRichFailure_IsNotResentInAnotherFormat()
    {
        var requests = new List<object>();
        var bot = new FakeBotClient(req =>
        {
            requests.Add(req);
            return new RequestException("Bot API Request timed out", new TaskCanceledException());
        });

        var tool = CreateTool(bot, formattingMode: "2");
        var json = await tool.SendAsync("123", "**bold** move");

        Assert.Equal("""{"ok":false,"error":"delivery_unknown"}""", json);
        Assert.IsType<SendRichMessageRequest>(Assert.Single(requests));
    }

    [Fact]
    public async Task AServiceCaller_KeepsTheNotifier_AndIsNotChecked()
    {
        var access = new StubToolAccess(TelegramToolAccessVerdict.Denied);
        SendMessageRequest? captured = null;
        var notifier = new FakeBotClient(req =>
        {
            captured = (SendMessageRequest)req;
            return new Message { Id = 12, Chat = new Chat { Id = 123 } };
        });

        var tool = CreateTool(new FakeBotClient(), notifier, access, new AgentCaller("operator", AgentCallerKind.Service));
        var json = await tool.SendAsync("123", "hello world");

        Assert.Equal("""{"ok":true,"message_id":12}""", json);
        Assert.Equal("hello world", captured!.Text);
        Assert.Empty(access.Checks);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task WithoutParts_AMissingOrEmptyText_KeepsTodaysError(string? text)
    {
        var access = new StubToolAccess();
        var tool = CreateTool(new FakeBotClient(), access: access);

        Assert.Equal("""{"ok":false,"error":"empty message"}""", await tool.SendAsync("123", text));
        Assert.Empty(access.Checks);
    }

    // ── Test 11c: format_fallback distinct from fallback/reply_fallback ────────

    [Fact]
    public void FlagNamesDontCollide()
    {
        const string f1 = "fallback";
        const string f2 = "reply_fallback";
        const string f3 = "format_fallback";
        Assert.NotEqual(f1, f2);
        Assert.NotEqual(f1, f3);
        Assert.NotEqual(f2, f3);
    }

    // ── Backward compat: plain-text caller unchanged ──────────────────────────

    [Fact]
    public async Task PlainTextCaller_BehaviorUnchanged()
    {
        SendMessageRequest? captured = null;
        var bot = new FakeBotClient(req =>
        {
            captured = req as SendMessageRequest;
            return new Message { Id = 1, Chat = new Chat { Id = 1 } };
        });

        var tool = CreateTool(bot);
        var json = await tool.SendAsync("123", "hello world");
        var doc = JsonDocument.Parse(json).RootElement;

        Assert.True(doc.GetProperty("ok").GetBoolean());
        Assert.False(doc.TryGetProperty("format_fallback", out _));
        Assert.False(doc.TryGetProperty("fallback", out _));
        Assert.False(doc.TryGetProperty("reply_fallback", out _));
        Assert.NotNull(captured);
        Assert.Equal("hello world", captured!.Text);
        // Formatter always uses Html parse_mode; "hello world" has no special chars so it's safe
        Assert.Equal(ParseMode.Html, captured.ParseMode);
    }
}

/// <summary>
/// Minimal ITelegramBotClient implementation for testing. Routes all requests through
/// a configurable handler. Needed because SendMessage is an extension method and
/// NSubstitute cannot intercept extension method calls.
/// </summary>
internal sealed class FakeBotClient : ITelegramBotClient
{
    private readonly Func<object, object>? _handler;

    public FakeBotClient(Func<object, object>? handler = null) => _handler = handler;

    public bool LocalBotServer => false;
    public long BotId => 1;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public IExceptionParser ExceptionsParser { get; set; } = new DefaultExceptionParser();

#pragma warning disable CS0067
    public event AsyncEventHandler<ApiRequestEventArgs>? OnMakingApiRequest;
    public event AsyncEventHandler<ApiResponseEventArgs>? OnApiResponseReceived;
#pragma warning restore CS0067

    public Task<TResponse> MakeRequestAsync<TResponse>(
        IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        if (_handler is null) throw new InvalidOperationException("No handler configured");
        var result = _handler(request);
        if (result is Exception ex) throw ex;
        return Task.FromResult((TResponse)result);
    }

    public Task<TResponse> SendRequest<TResponse>(
        IRequest<TResponse> request, CancellationToken cancellationToken = default)
        => MakeRequestAsync(request, cancellationToken);

    public Task<TResponse> MakeRequest<TResponse>(
        IRequest<TResponse> request, CancellationToken cancellationToken = default)
        => MakeRequestAsync(request, cancellationToken);

    public Task<bool> TestApi(CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    public Task DownloadFile(string filePath, Stream destination,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task DownloadFile(global::Telegram.Bot.Types.TGFile file, Stream destination,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// The orchestrator's live answer (#660), scripted: the given verdicts in order, the last one repeating;
/// none at all means every check is allowed. Records every check.
/// </summary>
internal sealed class StubToolAccess(params TelegramToolAccessVerdict[] verdicts) : ITelegramToolAccess
{
    private readonly List<(string Agent, long ChatId)> _checks = [];

    public Action<string, long>? OnCheck { get; init; }

    public IReadOnlyList<(string Agent, long ChatId)> Checks
    {
        get { lock (_checks) return _checks.ToList(); }
    }

    public Task<TelegramToolAccessVerdict> CheckAsync(string agent, long chatId, CancellationToken ct)
    {
        int index;
        lock (_checks)
        {
            _checks.Add((agent, chatId));
            index = _checks.Count - 1;
        }
        OnCheck?.Invoke(agent, chatId);
        return Task.FromResult(verdicts.Length == 0
            ? TelegramToolAccessVerdict.Allowed
            : verdicts[Math.Min(index, verdicts.Length - 1)]);
    }
}
