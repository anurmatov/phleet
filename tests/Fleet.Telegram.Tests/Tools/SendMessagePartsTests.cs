using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Fleet.Shared;
using Fleet.Shared.Journal;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Media;
using Fleet.Telegram.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Telegram.Bot;

namespace Fleet.Telegram.Tests.Tools;

/// <summary>
/// #660: <c>send_message</c> with ordered <c>parts</c>, end to end. The real fleet-telegram server
/// (<see cref="TelegramMcpApp"/>: identity middleware, grant filter, request limits, tools) on loopback
/// Kestrel, called by the real MCP client with a signed agent token; a stub orchestrator serving the
/// grants and the live access route the real <see cref="TelegramToolAccessClient"/> calls; and a fake
/// Bot API behind the real Telegram.Bot client that counts every request and keeps its raw body.
/// All data is synthetic.
/// </summary>
public sealed class SendMessagePartsTests
{
    private const string Agent = "agent-a";
    private const string AgentWithoutBot = "agent-b";
    private const long Chat = 424242;
    private const string TextSentinel = "SYNTHETIC-TEXT-SENTINEL-660";
    private const string PhotoSentinel = "SYNTHETIC-PHOTO-SENTINEL-660";

    private static readonly byte[] Photo = SyntheticPng(4096);
    private static readonly string PhotoB64 = Convert.ToBase64String(Photo);

    // ── (a) text–photo–text: one multipart sendRichMessage ──────────────────

    [Fact]
    public async Task TextPhotoText_IsExactlyOneMultipartSendRichMessage_InOrder_WithOneMessageId()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        var json = await CallAsync(client, "send_message", $$"""
            {"chat_id":"{{Chat}}","parts":[
              {"type":"text","text":"first {{TextSentinel}}"},
              {"type":"file","kind":"photo","file_b64":"{{PhotoB64}}"},
              {"type":"text","text":"second"}]}
            """);

        Assert.Equal("""{"ok":true,"message_id":17}""", json);
        var request = Assert.Single(rig.BotApi.Requests);
        Assert.Equal("sendRichMessage", request.Method);
        Assert.Equal(Rig.AgentBotToken, request.Token);

        var form = await Multipart.ReadAsync(request);
        Assert.Equal(new[] { "chat_id", "rich_message", "0" }, form.Select(p => p.Name));
        Assert.Equal(Chat.ToString(), form[0].Text);

        var blocks = JsonDocument.Parse(form[1].Text).RootElement.GetProperty("blocks").EnumerateArray().ToList();
        Assert.Equal(new[] { "paragraph", "photo", "paragraph" }, blocks.Select(b => b.GetProperty("type").GetString()));
        Assert.Equal($"first {TextSentinel}", blocks[0].GetProperty("text").GetString());
        Assert.Equal("second", blocks[2].GetProperty("text").GetString());
        Assert.False(blocks[1].TryGetProperty("caption", out _));
        Assert.Equal("attach://0", blocks[1].GetProperty("photo").GetProperty("media").GetString());

        Assert.Equal("photo.png", form[2].FileName);
        Assert.Equal(Photo, form[2].Bytes);

        Assert.Equal(new[] { (Agent, Chat) }, rig.Orchestrator.Checks);
    }

    // ── (b) file only ────────────────────────────────────────────────────────

    [Fact]
    public async Task FileOnly_IsOneRequest_WithOnlyThePhotoBlock()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        var json = await CallAsync(client, "send_message", FileOnly(Chat, PhotoB64));

        Assert.Equal("""{"ok":true,"message_id":17}""", json);
        var request = Assert.Single(rig.BotApi.Requests);
        Assert.Equal("sendRichMessage", request.Method);
        var form = await Multipart.ReadAsync(request);
        var blocks = JsonDocument.Parse(form[1].Text).RootElement.GetProperty("blocks").EnumerateArray().ToList();
        Assert.Equal("photo", Assert.Single(blocks).GetProperty("type").GetString());
        Assert.Equal(Photo, form[2].Bytes);
    }

    [Fact]
    public async Task AJpeg_IsSentAsAJpeg()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":true,"message_id":17}""",
            await CallAsync(client, "send_message", FileOnly(Chat, Convert.ToBase64String(SyntheticJpeg))));
        var form = await Multipart.ReadAsync(Assert.Single(rig.BotApi.Requests));
        Assert.Equal("photo.jpg", form[2].FileName);
        Assert.Equal(SyntheticJpeg, form[2].Bytes);
    }

    // ── (c) rejection, response loss, 429: nothing else is sent ──────────────

    [Fact]
    public async Task ARejection_IsTelegramRejected_AndNothingElseIsSent()
    {
        await using var rig = await Rig.StartAsync();
        rig.BotApi.Respond = (_, _) => BotApi.Error(HttpStatusCode.BadRequest, 400, "Bad Request: synthetic rejection");
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":false,"error":"telegram_rejected"}""", await CallAsync(client, "send_message", Mixed(Chat)));
        Assert.Single(rig.BotApi.Requests);
    }

    [Fact]
    public async Task A429_IsOneRequest_TheSdkDoesNotResendIt()
    {
        await using var rig = await Rig.StartAsync();
        rig.BotApi.Respond = (_, _) => BotApi.TooManyRequests(retryAfter: 1);
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":false,"error":"telegram_rejected"}""", await CallAsync(client, "send_message", Mixed(Chat)));
        await Task.Delay(TimeSpan.FromSeconds(1.5)); // past retry_after: an SDK resend would have happened
        Assert.Single(rig.BotApi.Requests);
    }

    /// <summary>
    /// A verified agent's text send is single-attempt too (#660): the SDK would resend a 429 after
    /// retry_after without the live check in between, so it must not.
    /// </summary>
    [Fact]
    public async Task A429_ToAVerifiedTextSend_IsNotResentByTheSdk()
    {
        Assert.Equal(3, new TelegramBotClientOptions(Rig.AgentBotToken).RetryCount);
        Assert.Equal(60, new TelegramBotClientOptions(Rig.AgentBotToken).RetryThreshold);

        await using var rig = await Rig.StartAsync();
        rig.BotApi.Respond = (request, n) => n == 1 ? BotApi.TooManyRequests(retryAfter: 1) : BotApi.Accept(request, n);
        await using var client = await rig.ConnectAsync(Agent);

        var json = await CallAsync(client, "send_message", $$"""{"chat_id":"{{Chat}}","text":"hello"}""");
        await Task.Delay(TimeSpan.FromSeconds(1.5)); // past retry_after: an SDK resend would have happened

        Assert.Contains("\"ok\":false", json);
        Assert.Single(rig.BotApi.Requests);
        Assert.Single(rig.Orchestrator.Checks);
    }

    /// <summary>
    /// After a 429 the rich text path may fall back, but only through a new live check: revoked access
    /// there means no second request (#660).
    /// </summary>
    [Fact]
    public async Task RevocationAfterA429_PreventsAnyFurtherRequest()
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Answer = (_, _, n) => Results.Json(new { allowed = n == 1 });
        rig.BotApi.Respond = (_, _) => BotApi.TooManyRequests(retryAfter: 1);
        await using var client = await rig.ConnectAsync(Agent, formattingMode: 2);

        var json = await CallAsync(client, "send_message", $$"""{"chat_id":"{{Chat}}","text":"hello **there**"}""");
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        Assert.Equal("""{"ok":false,"error":"access_denied"}""", json);
        var only = Assert.Single(rig.BotApi.Requests);
        Assert.Equal("sendRichMessage", only.Method);
        Assert.Equal(2, rig.Orchestrator.Checks.Count);
    }

    /// <summary>
    /// The production single-attempt client follows no redirect (#660): a Bot API answer that points
    /// elsewhere ends the call, and nothing reaches the other address.
    /// </summary>
    [Fact]
    public async Task TheSingleAttemptClient_FollowsNoRedirect()
    {
        await using var target = await LoopbackServer.StartAsync(_ => Results.Json(new { ok = true, result = true }));
        await using var botApi = await LoopbackServer.StartAsync(context =>
            Results.Redirect(target.Url.TrimEnd('/') + context.Request.Path + context.Request.QueryString, permanent: false, preserveMethod: true));
        var factory = new BotClientFactory(NullLogger<BotClientFactory>.Instance, botApi.Url);
        factory.ApplyAgentTokens(new Dictionary<string, string> { [Agent] = Rig.AgentBotToken });

        var bot = factory.GetOwnSingleAttemptClient(Agent)!;
        await Assert.ThrowsAnyAsync<Exception>(() => bot.SendMessage(Chat, "hello"));

        Assert.Equal(1, botApi.Requests);
        Assert.Equal(0, target.Requests);
    }

    /// <summary>A loopback HTTP server that answers every request with <c>answer</c> and counts them.</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _requests;

        private LoopbackServer(WebApplication app) => _app = app;

        public int Requests => Volatile.Read(ref _requests);

        public string Url => _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        public static async Task<LoopbackServer> StartAsync(Func<HttpContext, IResult> answer)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.GetTempPath() });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var server = new LoopbackServer(app);
            app.Run(async context =>
            {
                Interlocked.Increment(ref server._requests);
                await answer(context).ExecuteAsync(context);
            });
            await app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ResponseLoss_IsDeliveryUnknown_AndNothingElseIsSent()
    {
        await using var rig = await Rig.StartAsync();
        rig.BotApi.Respond = (_, _) => throw new HttpRequestException("synthetic connection reset");
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":false,"error":"delivery_unknown"}""", await CallAsync(client, "send_message", Mixed(Chat)));
        Assert.Single(rig.BotApi.Requests);
    }

    [Theory]
    [InlineData("other_chat")]
    [InlineData("missing_blocks")]
    [InlineData("wrong_order")]
    [InlineData("zero_id")]
    [InlineData("not_json")]
    [InlineData("ok_false_200")]
    [InlineData("changed_text")]
    [InlineData("swapped_text")]
    public async Task AnUnusableResponse_IsDeliveryUnknown(string kind)
    {
        await using var rig = await Rig.StartAsync();
        rig.BotApi.Respond = (_, _) => kind switch
        {
            "other_chat" => BotApi.Json(HttpStatusCode.OK, BotApi.RichResult(17, Chat + 1, "paragraph", "photo", "paragraph")),
            "missing_blocks" => BotApi.Json(HttpStatusCode.OK, BotApi.RichResult(17, Chat)),
            "wrong_order" => BotApi.Json(HttpStatusCode.OK, BotApi.RichResult(17, Chat, "photo", "paragraph", "paragraph")),
            "zero_id" => BotApi.Json(HttpStatusCode.OK, BotApi.RichResult(0, Chat, "paragraph", "photo", "paragraph")),
            "not_json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>gateway</html>") },
            // The right blocks in the right order, but not the requested paragraphs: not proof of this message.
            "changed_text" => BotApi.Json(HttpStatusCode.OK, BotApi.RichResult(17, Chat, ["paragraph", "photo", "paragraph"], ["synthetic", null, "synthetic"])),
            "swapped_text" => BotApi.Json(HttpStatusCode.OK, BotApi.RichResult(17, Chat, ["paragraph", "photo", "paragraph"], ["second", null, $"first {TextSentinel}"])),
            _ => BotApi.Json(HttpStatusCode.OK, """{"ok":false,"error_code":400,"description":"Bad Request: odd"}"""),
        };
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":false,"error":"delivery_unknown"}""", await CallAsync(client, "send_message", Mixed(Chat)));
        Assert.Single(rig.BotApi.Requests);
    }

    // ── (d) sizes and request limits ─────────────────────────────────────────

    [Fact]
    public async Task ExactlyTheLimit_Passes_OneByteMore_IsInvalid()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        var atLimit = SyntheticPng(RichMessageParts.MaxPhotoBytes);
        var overLimit = SyntheticPng(RichMessageParts.MaxPhotoBytes + 1);
        Assert.Equal(349_528, Convert.ToBase64String(atLimit).Length);

        Assert.Equal("""{"ok":false,"error":"invalid_parts"}""",
            await CallAsync(client, "send_message", FileOnly(Chat, Convert.ToBase64String(overLimit))));
        Assert.Empty(rig.BotApi.Requests);

        Assert.Equal("""{"ok":true,"message_id":17}""",
            await CallAsync(client, "send_message", FileOnly(Chat, Convert.ToBase64String(atLimit))));
        var form = await Multipart.ReadAsync(Assert.Single(rig.BotApi.Requests));
        Assert.Equal(atLimit, form[2].Bytes);
    }

    [Fact]
    public async Task AnOversizedBody_IsRefused_413_WhetherDeclaredOrChunked()
    {
        await using var rig = await Rig.StartAsync();
        using var http = new HttpClient();

        using (var declared = await rig.PostAsync(http, new ByteArrayContent(new byte[McpRequestLimits.MaxBodyBytes + 1])))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);

        // An MCP envelope of unknown length (chunked) growing past the cap.
        var envelope = Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"send_message","arguments":{"chat_id":""" + $"\"{Chat}\""
            + ""","parts":[{"type":"file","kind":"photo","file_b64":""" + $"\"{new string('A', 600_000)}\"" + "}]}}}");
        try
        {
            using var chunked = await rig.PostAsync(http, new StreamContent(new UnknownLengthStream(envelope)));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        }
        catch (HttpRequestException)
        {
            // The server answered and closed while the client was still sending: refused either way.
        }

        Assert.Empty(rig.BotApi.Requests);
        Assert.Empty(rig.Orchestrator.Checks);
    }

    [Fact]
    public async Task WithFourLargeSlotsHeld_SmallTextAndAReactionProceed_AFifthLargeIsRefused()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);
        using var http = new HttpClient();

        using var release = new CancellationTokenSource();
        var holders = Enumerable.Range(0, McpRequestLimits.LargeSlots)
            .Select(_ => rig.HoldAsync(http, release.Token))
            .ToList();
        for (var i = 0; i < McpRequestLimits.LargeSlots; i++)
            Assert.True(await rig.HeldBodyReads.WaitAsync(TimeSpan.FromSeconds(10)), "a large body was not being read");

        // A fifth large body, declared or of unknown length, is refused at once: no queue.
        using (var fifth = await rig.PostAsync(http, new ByteArrayContent(new byte[McpRequestLimits.SmallBodyBytes + 1])))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, fifth.StatusCode);
        using (var smallChunked = await rig.PostAsync(http, new StreamContent(new UnknownLengthStream("{}"u8.ToArray()))))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, smallChunked.StatusCode);

        // Fixed-length small calls never take a slot.
        Assert.Equal("""{"ok":true,"message_id":101}""",
            await CallAsync(client, "send_message", $$"""{"chat_id":"{{Chat}}","text":"still flowing"}"""));
        Assert.Equal("""{"ok":true}""",
            await CallAsync(client, "set_reaction", $$"""{"chat_id":"{{Chat}}","message_id":101,"emoji":"👍"}"""));
        Assert.Equal(new[] { "sendMessage", "setMessageReaction" }, rig.BotApi.Requests.Select(r => r.Method));

        // Slots come back when the large requests end, and a large call goes through again.
        release.Cancel();
        await Task.WhenAll(holders);
        for (var i = 0; i < McpRequestLimits.LargeSlots; i++)
            Assert.True(await rig.HeldRequestsEnded.WaitAsync(TimeSpan.FromSeconds(10)), "a held request did not end");

        Assert.Equal("""{"ok":true,"message_id":17}""",
            await CallAsync(client, "send_message", FileOnly(Chat, Convert.ToBase64String(SyntheticPng(40_000)))));
    }

    // ── (e) access and the agent's own bot ───────────────────────────────────

    public static TheoryData<string> CallShapes => new() { "parts", "mixed", "text" };

    [Theory]
    [MemberData(nameof(CallShapes))]
    public async Task ADeniedChat_SendsNothing(string shape)
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Answer = (_, _, _) => Results.Json(new { allowed = false });
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":false,"error":"access_denied"}""", await CallAsync(client, "send_message", Shape(shape)));
        Assert.Empty(rig.BotApi.Requests);
        Assert.Single(rig.Orchestrator.Checks);
    }

    public static TheoryData<string, string> FailedLookups => new()
    {
        { "parts", "503" }, { "mixed", "503" }, { "text", "503" },
        { "mixed", "string_allowed" }, { "mixed", "extra_key" }, { "mixed", "duplicate_key" },
        { "mixed", "redirect" }, { "text", "not_json" }, { "text", "too_large" },
    };

    [Theory]
    [MemberData(nameof(FailedLookups))]
    public async Task AFailedLookup_SendsNothing(string shape, string failure)
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Answer = (_, _, _) => failure switch
        {
            "503" => Results.Json(new { error = "database_unavailable" }, statusCode: 503),
            "string_allowed" => Results.Text("""{"allowed":"true"}""", "application/json"),
            "extra_key" => Results.Text("""{"allowed":true,"agent":"agent-a"}""", "application/json"),
            "duplicate_key" => Results.Text("""{"allowed":false,"allowed":true}""", "application/json"),
            "redirect" => Results.Redirect("/internal/telegram-tool-access-elsewhere"),
            "not_json" => Results.Text("allowed", "text/plain"),
            _ => Results.Text("""{"allowed":true}""" + new string(' ', 2048), "application/json"),
        };
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":false,"error":"access_unverified"}""", await CallAsync(client, "send_message", Shape(shape)));
        Assert.Empty(rig.BotApi.Requests);
        Assert.Single(rig.Orchestrator.Checks);
    }

    [Theory]
    [MemberData(nameof(CallShapes))]
    public async Task AnAgentWithoutItsOwnBot_SendsNothing_NotEvenThroughTheNotifier(string shape)
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(AgentWithoutBot);

        Assert.Equal("""{"ok":false,"error":"bot_unavailable"}""", await CallAsync(client, "send_message", Shape(shape)));
        Assert.Empty(rig.BotApi.Requests);
        Assert.Empty(rig.Orchestrator.Checks);
    }

    [Fact]
    public async Task AServiceCaller_CannotSendParts()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(service: "fleet-operator");

        Assert.Equal("""{"ok":false,"error":"bot_unavailable"}""", await CallAsync(client, "send_message", Mixed(Chat)));
        Assert.Empty(rig.BotApi.Requests);
    }

    [Fact]
    public async Task TheAccessClient_AsksAsFleetTelegram_WithExactlyAgentAndChat()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        await CallAsync(client, "send_message", Mixed(-1009990001));

        var seen = Assert.Single(rig.Orchestrator.AccessRequests);
        Assert.Equal("""{"agent":"agent-a","chat_id":-1009990001}""", seen.Body);
        Assert.Equal(new AgentCaller(TelegramToolAccessClient.ServiceSubject, AgentCallerKind.Service), seen.Caller);
    }

    // ── (f) text calls: same shapes, live checks, no replay ──────────────────

    [Fact]
    public async Task AnAuthorizedTextCall_KeepsItsRequestAndResultShape()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        var json = await CallAsync(client, "send_message", $$"""{"chat_id":"{{Chat}}","text":"**hello** <world>","reply_to_message_id":5}""");

        Assert.Equal("""{"ok":true,"message_id":101}""", json);
        var request = Assert.Single(rig.BotApi.Requests);
        Assert.Equal("sendMessage", request.Method);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(Chat, body.GetProperty("chat_id").GetInt64());
        Assert.Equal("<b>hello</b> &lt;world&gt;", body.GetProperty("text").GetString());
        Assert.Equal("Html", body.GetProperty("parse_mode").GetString());
        Assert.Equal(5, body.GetProperty("reply_parameters").GetProperty("message_id").GetInt32());
        Assert.Equal(new[] { (Agent, Chat) }, rig.Orchestrator.Checks);
    }

    [Fact]
    public async Task RevocationAfterChunkOne_ReturnsItsConfirmedId_WithoutChunkTwoOrReplay()
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Answer = (_, _, n) => Results.Json(new { allowed = n == 1 });
        await using var client = await rig.ConnectAsync(Agent);

        var json = await CallAsync(client, "send_message",
            $$"""{"chat_id":"{{Chat}}","text":"{{new string('a', 4000)}}\n{{new string('b', 4000)}}"}""");

        Assert.Equal("""{"ok":false,"error":"access_denied","confirmed_message_ids":[101]}""", json);
        var only = Assert.Single(rig.BotApi.Requests);
        Assert.StartsWith("aaaa", JsonDocument.Parse(only.Body).RootElement.GetProperty("text").GetString());
        Assert.Equal(2, rig.Orchestrator.Checks.Count);
    }

    // ── (g) invalid parts: refused before anything is asked or sent ──────────

    public static TheoryData<string, string> InvalidCalls()
    {
        var png = PhotoB64;
        var file = $$"""{"type":"file","kind":"photo","file_b64":"{{png}}"}""";
        var text = """{"type":"text","text":"hello"}""";
        var data = new TheoryData<string, string>
        {
            { "extra key on text", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"text","text":"a","caption":"b"},{{file}}]}""" },
            { "extra key on file", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{png}}","file_name":"a.png"}]}""" },
            { "url", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"https://example.test/a.png"}]}""" },
            { "url key", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","url":"https://example.test/a.png"}]}""" },
            { "path", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"/tmp/a.png"}]}""" },
            { "path key", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","path":"/tmp/a.png"}]}""" },
            { "file id", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"AgACAgIAAxkBAAIBY2Zsynthetic"}]}""" },
            { "file id key", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_id":"AgACAgIAAxkBAAIB"}]}""" },
            { "two files", $$"""{"chat_id":"{{Chat}}","parts":[{{file}},{{file}}]}""" },
            { "no file", $$"""{"chat_id":"{{Chat}}","parts":[{{text}}]}""" },
            { "text with parts", $$"""{"chat_id":"{{Chat}}","text":"hello","parts":[{{file}}]}""" },
            { "parse_mode with parts", $$"""{"chat_id":"{{Chat}}","parse_mode":"PLAIN","parts":[{{file}}]}""" },
            { "reply with parts", $$"""{"chat_id":"{{Chat}}","reply_to_message_id":5,"parts":[{{file}}]}""" },
            { "missing padding", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{png.TrimEnd('=')}}"}]}""" },
            { "url-safe alphabet", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{UrlSafe(png)}}"}]}""" },
            { "whitespace", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{png[..8]}}\n{{png[8..]}}"}]}""" },
            { "stray low bits", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{StrayBits(png)}}"}]}""" },
            { "wrong magic", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{Convert.ToBase64String(Encoding.ASCII.GetBytes("GIF89a synthetic not an image"))}}"}]}""" },
            { "png magic only", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{Convert.ToBase64String(Photo[..40])}}"}]}""" },
            { "empty file", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","file_b64":""}]}""" },
            { "document kind", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"document","file_b64":"{{png}}"}]}""" },
            { "image type", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"image","kind":"photo","file_b64":"{{png}}"}]}""" },
            { "empty text", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"text","text":""},{{file}}]}""" },
            { "text not a string", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"text","text":5},{{file}}]}""" },
            { "text null", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"text","text":null},{{file}}]}""" },
            { "too much text", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"text","text":"{{new string('x', 4000)}}"},{"type":"text","text":"{{new string('y', 97)}}"},{{file}}]}""" },
            { "nine parts", $$"""{"chat_id":"{{Chat}}","parts":[{{string.Join(",", Enumerable.Repeat(text, 8))}},{{file}}]}""" },
            { "empty parts", $$"""{"chat_id":"{{Chat}}","parts":[]}""" },
            { "parts an object", $$"""{"chat_id":"{{Chat}}","parts":{{file}}}""" },
            { "part not an object", $$"""{"chat_id":"{{Chat}}","parts":["hello",{{file}}]}""" },
            { "duplicate key", $$"""{"chat_id":"{{Chat}}","parts":[{"type":"file","kind":"photo","kind":"photo","file_b64":"{{png}}"}]}""" },
            { "chat_id plus sign", $$"""{"chat_id":"+{{Chat}}","parts":[{{file}}]}""" },
            { "chat_id spaces", $$"""{"chat_id":" {{Chat}}","parts":[{{file}}]}""" },
            { "chat_id zero", """{"chat_id":"0","parts":[""" + file + "]}" },
            { "chat_id not a number", """{"chat_id":"@channel","parts":[""" + file + "]}" },
        };
        return data;
    }

    /// <summary>
    /// A text that is not valid UTF-16 (a lone surrogate escape) cannot even be serialized by the MCP client,
    /// so the parser is held to it directly: refused, not thrown.
    /// </summary>
    [Fact]
    public void ALoneSurrogate_IsNotAValidPart()
    {
        using var parts = JsonDocument.Parse(
            $$"""[{"type":"text","text":"a\ud800b"},{"type":"file","kind":"photo","file_b64":"{{PhotoB64}}"}]""");
        Assert.False(RichMessageParts.TryParse(parts.RootElement, out _));
    }

    [Theory]
    [MemberData(nameof(InvalidCalls))]
    public async Task AnInvalidPartsCall_IsInvalidParts_WithNothingAskedOrSent(string why, string arguments)
    {
        _ = why;
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":false,"error":"invalid_parts"}""", await CallAsync(client, "send_message", arguments));
        Assert.Empty(rig.BotApi.Requests);
        Assert.Empty(rig.Orchestrator.Checks);
    }

    /// <summary>A numeric chat_id is refused by the tool's argument binding, before the tool runs: nothing is sent.</summary>
    [Fact]
    public async Task ANumericChatId_SendsNothing()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        var json = await CallAsync(client, "send_message", $$"""{"chat_id":{{Chat}},"parts":[{"type":"file","kind":"photo","file_b64":"{{PhotoB64}}"}]}""");

        Assert.StartsWith("ERROR ", json);
        Assert.Empty(rig.BotApi.Requests);
        Assert.Empty(rig.Orchestrator.Checks);
    }

    /// <summary>Some clients fill omitted optional arguments with null: parts null is no parts.</summary>
    [Fact]
    public async Task PartsNull_IsAnOrdinaryTextCall()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":true,"message_id":101}""",
            await CallAsync(client, "send_message", $$"""{"chat_id":"{{Chat}}","text":"hello","parse_mode":null,"reply_to_message_id":null,"parts":null}"""));
        Assert.Equal("sendMessage", Assert.Single(rig.BotApi.Requests).Method);
    }

    [Fact]
    public async Task SevenTextsAndOnePhoto_AtTheTextLimit_AreAccepted()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);
        var texts = Enumerable.Range(0, 7).Select(i => $$"""{"type":"text","text":"{{new string((char)('a' + i), i == 6 ? 4096 - 6 * 585 : 585)}}"}""");

        var json = await CallAsync(client, "send_message",
            $$"""{"chat_id":"{{Chat}}","parts":[{{string.Join(",", texts)}},{"type":"file","kind":"photo","file_b64":"{{PhotoB64}}"}]}""");

        Assert.Equal("""{"ok":true,"message_id":17}""", json);
        Assert.Single(rig.BotApi.Requests);
    }

    // ── (h) no receipt, nothing in the logs ──────────────────────────────────

    [Fact]
    public async Task APartsCall_PublishesNoReceipt_AndLogsNoneOfItsContent()
    {
        await using var rig = await Rig.StartAsync(receipts: true);
        await using var client = await rig.ConnectAsync(Agent);

        Assert.Equal("""{"ok":true,"message_id":17}""", await CallAsync(client, "send_message", Mixed(Chat)));
        // A text call afterwards: its receipt is the first and only one published.
        Assert.Equal("""{"ok":true,"message_id":102}""",
            await CallAsync(client, "send_message", $$"""{"chat_id":"{{Chat}}","text":"receipt control"}"""));

        var receipt = await rig.Receipts.NextAsync();
        Assert.Equal("receipt control", Assert.Single(receipt.Messages).Text);
        await Task.Delay(200);
        Assert.False(rig.Receipts.HasMore);

        var logs = rig.Logs.ToArray();
        Assert.NotEmpty(logs);
        Assert.Contains(logs, l => l.Contains("send_message parts:") && l.Contains("outcome=sent"));
        foreach (var forbidden in new[] { PhotoB64, PhotoB64[100..160], TextSentinel, PhotoSentinel,
                     Convert.ToHexString(Encoding.ASCII.GetBytes(PhotoSentinel)) })
            Assert.DoesNotContain(logs, l => l.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheToolSchema_KeepsChatIdRequired_AndMakesTextAndPartsOptional()
    {
        await using var rig = await Rig.StartAsync();
        await using var client = await rig.ConnectAsync(Agent);

        var tool = Assert.Single(await client.ListToolsAsync(), t => t.Name == "send_message");
        var schema = tool.ProtocolTool.InputSchema;
        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "chat_id" }, required);
        Assert.True(schema.GetProperty("properties").TryGetProperty("parts", out _));
        Assert.True(schema.GetProperty("properties").TryGetProperty("text", out _));
    }

    // ── call shapes ──────────────────────────────────────────────────────────

    private static string Mixed(long chat) => $$"""
        {"chat_id":"{{chat}}","parts":[{"type":"text","text":"first {{TextSentinel}}"},{"type":"file","kind":"photo","file_b64":"{{PhotoB64}}"},{"type":"text","text":"second"}]}
        """;

    private static string FileOnly(long chat, string b64) =>
        $$"""{"chat_id":"{{chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{b64}}"}]}""";

    private static string Shape(string shape) => shape switch
    {
        "parts" => FileOnly(Chat, PhotoB64),
        "mixed" => Mixed(Chat),
        _ => $$"""{"chat_id":"{{Chat}}","text":"hello {{TextSentinel}}"}""",
    };

    private static async Task<string> CallAsync(McpClient client, string tool, string argumentsJson)
    {
        using var document = JsonDocument.Parse(argumentsJson);
        var arguments = document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        var result = await client.CallToolAsync(tool, arguments);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        return result.IsError == true ? "ERROR " + text : text;
    }

    private static string UrlSafe(string b64)
    {
        // Force at least one URL-safe character so the alphabet, not luck, decides.
        var safe = b64.Replace('+', '-').Replace('/', '_');
        return safe == b64 ? "-" + b64[1..] : safe;
    }

    /// <summary>The same bytes with a nonzero unused low bit before the padding: decodable, not canonical.</summary>
    private static string StrayBits(string b64)
    {
        var pad = b64.EndsWith("==") ? 2 : b64.EndsWith('=') ? 1 : 0;
        Assert.True(pad > 0, "the synthetic photo's length must leave padding");
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var last = b64.Length - pad - 1;
        var bumped = alphabet[alphabet.IndexOf(b64[last]) | 1];
        return b64[..last] + bumped + b64[(last + 1)..];
    }

    // ── synthetic images ─────────────────────────────────────────────────────

    /// <summary>
    /// A 1x1 PNG padded to exactly <paramref name="totalBytes"/> by a private ancillary chunk that carries
    /// <see cref="PhotoSentinel"/> and deterministic filler, so its base64 is distinctive.
    /// </summary>
    internal static byte[] SyntheticPng(int totalBytes)
    {
        var tiny = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        var head = tiny[..^12];
        var iend = tiny[^12..];
        var dataLength = totalBytes - tiny.Length - 12;
        Assert.True(dataLength >= PhotoSentinel.Length, "too small for the sentinel chunk");

        var data = new byte[dataLength];
        Encoding.ASCII.GetBytes(PhotoSentinel).CopyTo(data, 0);
        var seed = 660u;
        for (var i = PhotoSentinel.Length; i < data.Length; i++)
        {
            seed = seed * 1664525 + 1013904223;
            data[i] = (byte)(seed >> 24);
        }

        var chunk = new byte[12 + dataLength];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)dataLength);
        "prVt"u8.CopyTo(chunk.AsSpan(4));
        data.CopyTo(chunk, 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + dataLength), Crc32(chunk.AsSpan(4, 4 + dataLength)));

        var png = head.Concat(chunk).Concat(iend).ToArray();
        Assert.Equal(totalBytes, png.Length);
        return png;
    }

    /// <summary>A minimal baseline JPEG structure: SOI, a 1x1 SOF0, SOS, entropy bytes, EOI.</summary>
    internal static readonly byte[] SyntheticJpeg =
    [
        0xFF, 0xD8,
        0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11, 0x00,
        0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
        0x12, 0x34, 0x56,
        0xFF, 0xD9,
    ];

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    // ── the rig ──────────────────────────────────────────────────────────────

    /// <summary>The fleet-telegram server under test, its stub orchestrator and its fake Bot API.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public const string AgentBotToken = "123456:SYNTHETIC-agent-a-bot-token";
        public const string NotifierBotToken = "654321:SYNTHETIC-notifier-bot-token";
        private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray();

        private readonly WebApplication _app;
        private readonly List<HttpClient> _clients = [];

        private Rig(WebApplication app, StubOrchestrator orchestrator, BotApi botApi, ReceiptChannel receipts, ConcurrentQueue<string> logs)
        {
            _app = app;
            Orchestrator = orchestrator;
            BotApi = botApi;
            Receipts = receipts;
            Logs = logs;
        }

        public StubOrchestrator Orchestrator { get; }
        public BotApi BotApi { get; }
        public ReceiptChannel Receipts { get; }
        public ConcurrentQueue<string> Logs { get; }
        public Uri Url => new(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/");

        /// <summary>Released once for each held large request whose body the server has started to read.</summary>
        public SemaphoreSlim HeldBodyReads { get; } = new(0);

        /// <summary>Released once for each held large request once the server is done with it.</summary>
        public SemaphoreSlim HeldRequestsEnded { get; } = new(0);

        public static async Task<Rig> StartAsync(bool receipts = false)
        {
            var orchestrator = await StubOrchestrator.StartAsync(Key);
            var botApi = new BotApi();
            var receiptChannel = new ReceiptChannel();
            var logs = new ConcurrentQueue<string>();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = "Fleet.Telegram",
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                ["AgentIdentity:Key"] = Base64Url(Key),
                ["AgentIdentity:OrchestratorUrl"] = orchestrator.Url,
                ["Journal:ToolSendReceipts"] = receipts ? "true" : "false",
                ["Logging:LogLevel:Default"] = "Trace",
                ["Logging:LogLevel:Microsoft"] = "Trace",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
                ["Logging:LogLevel:System"] = "Trace",
            });
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddProvider(new CapturingLoggerProvider(logs));

            builder.AddFleetTelegram();

            // What the test fakes: no peer-config broker, the Bot API, and the receipt broker.
            foreach (var peer in builder.Services.Where(d => d.ImplementationType == typeof(PeerConfigHostedService)).ToList())
                builder.Services.Remove(peer);
            builder.Services.AddSingleton(sp =>
            {
                var factory = new BotClientFactory(sp.GetRequiredService<ILogger<BotClientFactory>>(),
                    "http://bot-api.test", new HttpClient(botApi));
                factory.ApplyAgentTokens(new Dictionary<string, string> { [Agent] = AgentBotToken });
                factory.ApplyNotifierToken(NotifierBotToken);
                return factory;
            });
            if (receipts) builder.Services.AddSingleton<IToolSendReceiptTransport>(receiptChannel);

            var app = builder.Build();
            var rig = new Rig(app, orchestrator, botApi, receiptChannel, logs);

            // Test-only, outside the real pipeline: see when a held request's body is first read (the
            // request limits have taken its slot by then) and when the server is done with it.
            app.Use(async (context, next) =>
            {
                var held = context.Request.Headers.ContainsKey("x-test-hold");
                if (held) context.Request.Body = new FirstReadSignal(context.Request.Body, () => rig.HeldBodyReads.Release());
                try { await next(context); }
                finally { if (held) rig.HeldRequestsEnded.Release(); }
            });
            app.UseFleetTelegram();

            await app.StartAsync();
            // The grants are read once in the background at start; a call racing that first read would
            // be refused (tool_grants_unavailable). Wait for a completed read instead.
            await app.Services.GetRequiredService<OrchestratorGrantCache>().RefreshAsync(force: true, CancellationToken.None);
            return rig;
        }

        public Task<McpClient> ConnectAsync(string? agent = null, string? service = null, int? formattingMode = null)
        {
            var token = agent is not null
                ? AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, agent)
                : AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeService, service!);
            var http = new HttpClient(new FixedLength(new SocketsHttpHandler()));
            _clients.Add(http);
            return McpClient.CreateAsync(new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = formattingMode is { } mode ? new Uri($"{Url}?formatting_mode={mode}") : Url,
                    TransportMode = HttpTransportMode.StreamableHttp,
                    AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
                },
                http, NullLoggerFactory.Instance, ownsHttpClient: false));
        }

        /// <summary>A raw POST to the MCP endpoint as <see cref="Agent"/>.</summary>
        public Task<HttpResponseMessage> PostAsync(HttpClient http, HttpContent content, CancellationToken ct = default)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, Agent));
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            return http.SendAsync(request, ct);
        }

        /// <summary>A large request whose body stops after its first bytes until <paramref name="release"/>.</summary>
        public async Task HoldAsync(HttpClient http, CancellationToken release)
        {
            var content = new HeldContent(300_000, release);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, Agent));
            request.Headers.Add("x-test-hold", "1");
            try { using var _ = await http.SendAsync(request, release); }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException) { }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients) client.Dispose();
            await _app.DisposeAsync();
            await Orchestrator.DisposeAsync();
        }

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// The orchestrator's two routes fleet-telegram reads: the grants (both agents hold the exact
    /// send_message grant) and the live access check, which verifies the caller is the fleet-telegram
    /// service and the body is exactly agent and chat_id.
    /// </summary>
    private sealed class StubOrchestrator : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _accessCalls;

        private StubOrchestrator(WebApplication app) => _app = app;

        public string Url => _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        /// <summary>The answer to the n-th (1-based) access check. Default: allowed.</summary>
        public Func<string, long, int, IResult> Answer { get; set; } = (_, _, _) => Results.Json(new { allowed = true });

        public ConcurrentQueue<(AgentCaller Caller, string Body)> AccessRequestQueue { get; } = new();
        public List<(AgentCaller Caller, string Body)> AccessRequests => AccessRequestQueue.ToList();
        public List<(string Agent, long ChatId)> Checks => AccessRequestQueue
            .Select(r => JsonDocument.Parse(r.Body).RootElement)
            .Select(b => (b.GetProperty("agent").GetString()!, b.GetProperty("chat_id").GetInt64()))
            .ToList();

        public static async Task<StubOrchestrator> StartAsync(byte[] key)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.GetTempPath() });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var stub = new StubOrchestrator(app);

            app.MapGet("/internal/agent-mcp-grants", () => Results.Json(new
            {
                agents = new Dictionary<string, string[]>
                {
                    [Agent] = ["mcp__fleet-telegram__send_message", "mcp__fleet-telegram__set_reaction"],
                    [AgentWithoutBot] = ["mcp__fleet-telegram__send_message"],
                },
            }));

            app.MapPost("/internal/telegram-tool-access", async (HttpContext context) =>
            {
                var (outcome, caller) = AgentIdentityRules.Resolve(context.Request.Headers.Authorization.ToString(), [key]);
                if (outcome != AgentIdentityOutcome.Accepted) return Results.Json(new { error = "agent_identity_required" }, statusCode: 401);
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync();
                stub.AccessRequestQueue.Enqueue((caller, body));
                if (caller != new AgentCaller(TelegramToolAccessClient.ServiceSubject, AgentCallerKind.Service))
                    return Results.Json(new { error = "service_not_permitted" }, statusCode: 403);
                var json = JsonDocument.Parse(body).RootElement;
                if (json.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "agent", "chat_id" }) is false)
                    return Results.Json(new { error = "invalid_request" }, statusCode: 400);
                return stub.Answer(json.GetProperty("agent").GetString()!, json.GetProperty("chat_id").GetInt64(),
                    Interlocked.Increment(ref stub._accessCalls));
            });
            app.MapPost("/internal/telegram-tool-access-elsewhere", () => Results.Json(new { allowed = true }));

            await app.StartAsync();
            return stub;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    /// <summary>Counts every Bot API request, keeps its raw body, and answers as scripted.</summary>
    internal sealed class BotApi : HttpMessageHandler
    {
        private readonly ConcurrentQueue<BotApiRequest> _requests = new();

        public IReadOnlyList<BotApiRequest> Requests => _requests.ToList();

        /// <summary>The answer to a request and its 1-based number. Default: accepted.</summary>
        public Func<BotApiRequest, int, HttpResponseMessage> Respond { get; set; } = Accept;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var segments = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var captured = new BotApiRequest(segments[0]["bot".Length..], segments[^1],
                request.Content?.Headers.ContentType?.ToString(), body);
            _requests.Enqueue(captured);
            return Respond(captured, _requests.Count);
        }

        public static HttpResponseMessage Accept(BotApiRequest request, int n) => request.Method switch
        {
            "sendRichMessage" => AcceptRich(request),
            "setMessageReaction" => Json(HttpStatusCode.OK, """{"ok":true,"result":true}"""),
            _ => Json(HttpStatusCode.OK, $$$"""
                {"ok":true,"result":{"message_id":{{{100 + n}}},"date":1767225600,"chat":{"id":{{{JsonDocument.Parse(request.Body).RootElement.GetProperty("chat_id").GetInt64()}}},"type":"private"},"text":"ok"}}
                """),
        };

        /// <summary>Echoes the blocks the request asked for, paragraph text included, as Telegram describes a sent rich message.</summary>
        private static HttpResponseMessage AcceptRich(BotApiRequest request)
        {
            var form = Multipart.ReadAsync(request).GetAwaiter().GetResult();
            var chat = long.Parse(form.Single(p => p.Name == "chat_id").Text);
            var blocks = JsonDocument.Parse(form.Single(p => p.Name == "rich_message").Text).RootElement
                .GetProperty("blocks").EnumerateArray().ToList();
            var types = blocks.Select(b => b.GetProperty("type").GetString()!).ToArray();
            var texts = blocks.Select(b => b.TryGetProperty("text", out var t)
                ? t.ValueKind == JsonValueKind.String ? t.GetString() : t.GetProperty("text").GetString()
                : null).ToArray();
            return Json(HttpStatusCode.OK, RichResult(17, chat, types, texts));
        }

        public static string RichResult(int messageId, long chat, params string[] blockTypes) =>
            RichResult(messageId, chat, blockTypes, blockTypes.Select(_ => (string?)"synthetic").ToArray());

        /// <param name="texts">Each paragraph's returned text, by block position.</param>
        public static string RichResult(int messageId, long chat, string[] blockTypes, string?[] texts)
        {
            var blocks = blockTypes.Select((t, i) => t == "photo"
                ? """{"type":"photo","photo":[{"file_id":"AgAD-synthetic","file_unique_id":"u-synthetic","width":1,"height":1}]}"""
                : $$"""{"type":"paragraph","text":{{JsonSerializer.Serialize(texts[i] ?? "")}}}""");
            var rich = blockTypes.Length == 0 ? "" : $$""","rich_message":{"blocks":[{{string.Join(",", blocks)}}]}""";
            return $$$"""{"ok":true,"result":{"message_id":{{{messageId}}},"date":1767225600,"chat":{"id":{{{chat}}},"type":"private"}{{{rich}}}}}""";
        }

        public static HttpResponseMessage Error(HttpStatusCode status, int code, string description) =>
            Json(status, JsonSerializer.Serialize(new { ok = false, error_code = code, description }));

        public static HttpResponseMessage TooManyRequests(int retryAfter) => Json(HttpStatusCode.TooManyRequests,
            $$$"""{"ok":false,"error_code":429,"description":"Too Many Requests: retry after {{{retryAfter}}}","parameters":{"retry_after":{{{retryAfter}}}}}""");

        public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    internal sealed record BotApiRequest(string Token, string Method, string? ContentType, byte[] Body);

    /// <summary>The captured multipart body, part by part, as the Bot API would read it.</summary>
    internal static class Multipart
    {
        public sealed record Part(string Name, string? FileName, byte[] Bytes)
        {
            public string Text => Encoding.UTF8.GetString(Bytes);
        }

        public static async Task<List<Part>> ReadAsync(BotApiRequest request)
        {
            var type = MediaTypeHeaderValue.Parse(request.ContentType!);
            Assert.Equal("multipart/form-data", type.MediaType);
            var boundary = type.Parameters.Single(p => p.Name == "boundary").Value!.Trim('"');
            var reader = new MultipartReader(boundary, new MemoryStream(request.Body));
            var parts = new List<Part>();
            while (await reader.ReadNextSectionAsync() is { } section)
            {
                var disposition = ContentDispositionHeaderValue.Parse(section.ContentDisposition!);
                using var bytes = new MemoryStream();
                await section.Body.CopyToAsync(bytes);
                parts.Add(new Part(disposition.Name!.Trim('"'), disposition.FileName?.Trim('"'), bytes.ToArray()));
            }
            return parts;
        }
    }

    /// <summary>The receipt broker: what the publisher hands over, read back through the agent's parser.</summary>
    private sealed class ReceiptChannel : IToolSendReceiptTransport
    {
        private readonly Channel<byte[]> _published = Channel.CreateUnbounded<byte[]>();

        public bool HasMore => _published.Reader.Count > 0;

        public Task PublishAsync(string routingKey, ReadOnlyMemory<byte> body, CancellationToken ct)
        {
            _published.Writer.TryWrite(body.ToArray());
            return Task.CompletedTask;
        }

        public async Task<ToolSendReceipt> NextAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var body = await _published.Reader.ReadAsync(timeout.Token);
            Assert.True(ToolSendReceipts.TryParse(body, out var receipt, out var reason), reason);
            return receipt!;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, lines);
        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join(";", pairs.Select(p => $"{p.Key}={p.Value}"))
                    : "";
                lines.Enqueue($"{logLevel}|{category}|{formatter(state, exception)}|{values}|{exception}");
            }
        }
    }

    /// <summary>
    /// Sends every MCP POST with a Content-Length, as the agents' CLIs do (they post a serialized string).
    /// The .NET MCP client streams its JSON without one, which the request limits count as unknown length.
    /// </summary>
    private sealed class FixedLength(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is { } content)
            {
                var bytes = await content.ReadAsByteArrayAsync(ct);
                var fixedLength = new ByteArrayContent(bytes);
                foreach (var header in content.Headers)
                    fixedLength.Headers.TryAddWithoutValidation(header.Key, header.Value);
                fixedLength.Headers.ContentLength = bytes.Length;
                request.Content = fixedLength;
            }
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>A body that is sent without a length (chunked).</summary>
    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    /// <summary>Declares a large length, sends its first bytes, then waits for the test to let go.</summary>
    private sealed class HeldContent(long length, CancellationToken release) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[1024], release);
            await stream.FlushAsync(release);
            await Task.Delay(Timeout.Infinite, release);
        }

        protected override bool TryComputeLength(out long size)
        {
            size = length;
            return true;
        }
    }

    /// <summary>Calls back once, on the first read of the request body.</summary>
    private sealed class FirstReadSignal(Stream inner, Action onFirstRead) : Stream
    {
        private int _read;

        private void Signal()
        {
            if (Interlocked.Exchange(ref _read, 1) == 0) onFirstRead();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Signal();
            return inner.ReadAsync(buffer, ct);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Signal();
            return inner.ReadAsync(buffer, offset, count, ct);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Signal();
            return inner.Read(buffer, offset, count);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
