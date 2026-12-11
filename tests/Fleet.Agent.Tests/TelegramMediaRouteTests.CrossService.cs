using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using BotClientFactory = Fleet.Telegram.Services.BotClientFactory;
using IToolSendReceiptTransport = Fleet.Telegram.Services.IToolSendReceiptTransport;
using TelegramBotClient = Telegram.Bot.TelegramBotClient;
using TelegramBotClientOptions = Telegram.Bot.TelegramBotClientOptions;
using TelegramSender = Fleet.Telegram.Services.TelegramSender;
using ToolSendReceiptPublisher = Fleet.Telegram.Services.ToolSendReceiptPublisher;

namespace Fleet.Agent.Tests;

/// <summary>
/// #648 across both services: a real agent turn (task manager, transport, outbox, media client)
/// posting over loopback to the real <c>fleet-telegram</c> media route (identity middleware, route,
/// real orchestrator destination client, the SDK bot client from <see cref="BotClientFactory"/>),
/// with a fake Bot API and a stub orchestrator behind it, each its own Kestrel host on
/// <c>127.0.0.1:0</c>. Every test also checks the logs of both services (AC17).
/// Synthetic data only. Needs Linux with a separate tmpfs at <c>/dev/shm</c>, as an agent container has.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class TelegramMediaRouteTestsCrossService : IAsyncLifetime
{
    private const string Agent = "fleet-agent1";
    private const string OtherAgent = "fleet-agent2";
    private const long User = GoldenRow.Chat;
    private const long Group = -1001000000001;
    private const long OtherGroup = -1001000000002;

    /// <summary>In the stub orchestrator's allowlist of <see cref="OtherAgent"/> only.</summary>
    private const long ForeignGroup = -1001000000009;

    /// <summary>In nobody's allowlist.</summary>
    private const long UnlistedGroup = -1001000000077;

    private const long UnlistedUser = 7003;

    private const string AgentBotToken = "111111:synthetic-agent-bot-token";
    private const string OtherBotToken = "222222:synthetic-other-bot-token";
    private const string NotifierToken = "999999:synthetic-notifier-token";
    private const string Unknown = AgentTransport.MediaUnknownNotice;

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] OtherKey = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();
    private static readonly string AgentBearer = AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, Agent);
    private static readonly string OtherAgentBearer = AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, OtherAgent);
    private static readonly string ForgedBearer = AgentIdentityTokens.Mint(OtherKey, AgentIdentityTokens.PurposeAgent, Agent);
    private static readonly string ServiceBearer = AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeService, "fleet-telegram");

    /// <summary>Every caption any test here sends. None may reach a log line.</summary>
    private static readonly string[] Captions =
    [
        "look", "synthetic caption", "kind check", "for the team", "synthetic denied caption",
        "synthetic lost caption", "synthetic reset caption", "synthetic old service caption", "the chart",
        "synthetic direct caption", "warm up",
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "media-cross-" + Guid.NewGuid().ToString("N"));
    private readonly List<ReplyRig> _rigs = [];
    private readonly List<HttpMessageHandler> _handlers = [];
    private readonly List<IAsyncDisposable> _hosts = [];
    private readonly LogCollector _logs = new();
    private ILoggerFactory _agentLoggers = null!;

    private FakeBotApi _botApi = null!;
    private StubOrchestrator _orchestrator = null!;
    private RecordingReceipts _receipts = null!;
    private ToolSendReceiptPublisher _publisher = null!;

    public async Task InitializeAsync()
    {
        _agentLoggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        _botApi = await FakeBotApi.StartAsync();
        _orchestrator = await StubOrchestrator.StartAsync();
        _orchestrator.Allowlists[Agent] = [User, Group, OtherGroup];
        _orchestrator.Allowlists[OtherAgent] = [ForeignGroup];
        _receipts = new RecordingReceipts();
        _publisher = new ToolSendReceiptPublisher(_receipts, _agentLoggers.CreateLogger<ToolSendReceiptPublisher>());
    }

    public async Task DisposeAsync()
    {
        foreach (var rig in _rigs) rig.DeleteOutbox();
        foreach (var handler in _handlers) handler.Dispose();
        foreach (var host in _hosts) await host.DisposeAsync();
        await _botApi.DisposeAsync();
        await _orchestrator.DisposeAsync();
        _publisher.Dispose();
        _agentLoggers.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ── AC1: a DM reply ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AC1_A_dm_reply_is_one_sendPhoto_through_the_route_with_the_agents_bot_and_its_caption()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("dm", service.Url);
        var png = Files.Png();
        rig.StageMedia("a.png", png);

        await RunTurnAsync(rig, User, "look [IMAGE:a.png]");

        var sent = Assert.Single(_botApi.Requests);
        Assert.Equal("sendPhoto", sent.Method);
        Assert.Equal(AgentBotToken, sent.Token);
        Assert.Equal(User.ToString(CultureInfo.InvariantCulture), sent.Fields["chat_id"]);
        Assert.Equal("look", sent.Fields["caption"]);
        Assert.Equal(["caption", "chat_id"], sent.Fields.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("photo", "a.png", "image/png"), (sent.FileField, sent.FileName, sent.FileContentType));
        Assert.Equal(png, sent.File);
        Assert.DoesNotContain(_botApi.Requests, r => r.Token == NotifierToken);

        // The agent's own SDK client made no media call: only the adjacent text, and no notice.
        Assert.All(rig.Bot.Calls, c => Assert.Equal("sendMessage", c.Method));
        Assert.Equal(["look"], Texts(rig, User));

        // One request to the service, checked twice against the live allowlist as this agent.
        Assert.Equal(1, service.MediaRequests);
        Assert.Equal(2, _orchestrator.Requests.Count);
        Assert.All(_orchestrator.Requests, check =>
        {
            Assert.Equal(("POST", "/internal/telegram-media/destination"), (check.Method, check.Path));
            Assert.Equal(("fleet-telegram", Agent, User), (check.Subject, check.Agent, check.ChatId));
        });

        // The service's own outcome line was captured: the log check below sees both services.
        Assert.Contains(_logs.Lines, l => l.Contains($"telegram_media: agent={Agent} kind=photo bytes={png.Length} outcome=sent", StringComparison.Ordinal));
        AssertNoLeak();
    }

    // ── AC2: a relay directive for an allowlisted group ─────────────────────────

    [Fact]
    public async Task AC2_A_relay_directive_sends_one_document_and_completes_once_without_caption_marker_name_or_bytes()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("relay", service.Url, journal: false);
        var pdf = Files.Pdf();
        rig.StageMedia("sample.pdf", pdf);

        var completions = await RunTurnAsync(rig, Group, "synthetic caption [FILE:sample.pdf]", TaskSource.Relay);

        var sent = Assert.Single(_botApi.Requests);
        Assert.Equal(("sendDocument", AgentBotToken), (sent.Method, sent.Token));
        Assert.Equal(Group.ToString(CultureInfo.InvariantCulture), sent.Fields["chat_id"]);
        Assert.Equal("synthetic caption", sent.Fields["caption"]);
        Assert.Equal(("document", "sample.pdf", "application/pdf"), (sent.FileField, sent.FileName, sent.FileContentType));
        Assert.Equal(pdf, sent.File);

        var completion = Assert.Single(completions);
        Assert.Equal((TaskSource.Relay, "peer-agent", "wf/step", Group),
            (completion.Source, completion.RelaySender, completion.TaskId, completion.ChatId));
        foreach (var forbidden in new[]
                 {
                     "synthetic caption", "[FILE:", "FILE:", "sample.pdf", rig.OutboxDirectory, "/dev/shm", Files.PdfMarker, "%PDF",
                     Convert.ToBase64String(pdf), Convert.ToBase64String(pdf[..24]),
                 })
            Assert.DoesNotContain(forbidden, completion.Result, StringComparison.Ordinal);
        Assert.Equal("", completion.Result);

        Assert.DoesNotContain(rig.Bot.Calls, c => c.Text is { } t && (t.StartsWith("[media not sent", StringComparison.Ordinal) || t == Unknown));
        AssertNoLeak();
    }

    // ── AC3: kinds and size ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("[IMAGE:a.png]", "a.png", "png", "sendPhoto", "photo", "image/png")]
    [InlineData("[IMAGE:a.jpg]", "a.jpg", "jpeg", "sendPhoto", "photo", "image/jpeg")]
    [InlineData("[FILE:clip.mp4]", "clip.mp4", "mp4", "sendVideo", "video", "video/mp4")]
    [InlineData("[FILE:track.mp3]", "track.mp3", "mp3", "sendAudio", "audio", "audio/mpeg")]
    [InlineData("[FILE:report.pdf]", "report.pdf", "pdf", "sendDocument", "document", "application/pdf")]
    public async Task AC3_Each_kind_ends_sent(string marker, string fileName, string format, string method, string field, string contentType)
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("kind-" + format, service.Url);
        var file = Files.Of(format);
        rig.StageMedia(fileName, file);

        await RunTurnAsync(rig, User, "kind check " + marker);

        var sent = Assert.Single(_botApi.Requests);
        Assert.Equal((method, AgentBotToken, "kind check"), (sent.Method, sent.Token, sent.Fields["caption"]));
        Assert.Equal((field, fileName, contentType), (sent.FileField, sent.FileName, sent.FileContentType));
        Assert.Equal(file, sent.File);
        Assert.Equal(["kind check"], Texts(rig, User));
        Assert.Contains(_logs.Lines, l => l.Contains($"telegram_media: agent={Agent} kind={field} bytes={file.Length} outcome=sent", StringComparison.Ordinal));
        AssertNoLeak(file);
    }

    [Fact]
    public async Task AC3_Exactly_8_MiB_is_sent_and_one_byte_more_is_refused_with_no_Bot_API_request()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("size", service.Url);
        var largest = Files.Png(pixelBytes: MediaUploadEndpoint.MaxFileBytes - 57);
        var tooLarge = Files.Png(pixelBytes: MediaUploadEndpoint.MaxFileBytes - 56);
        Assert.Equal(8 * 1024 * 1024, largest.Length);
        Assert.Equal(8 * 1024 * 1024 + 1, tooLarge.Length);
        rig.StageMedia("largest.png", largest);
        rig.StageMedia("toolarge.png", tooLarge);

        await RunTurnAsync(rig, User, "[IMAGE:largest.png]");
        await RunTurnAsync(rig, User, "[IMAGE:toolarge.png]");

        // Through the agent: the snapshot reader refuses one byte more before any request.
        var sent = Assert.Single(_botApi.Requests);
        Assert.Equal(largest, sent.File);
        Assert.Equal(1, service.MediaRequests);
        Assert.Equal([AgentTransport.MediaRefusedNotice("invalid_media")], Texts(rig, User));

        // Straight at the route with the agent's own bearer: refused there too, with no upload.
        var direct = await DirectPostAsync(service.Url, AgentBearer, User, "photo", "toolarge.png", tooLarge);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, direct.Status);
        Assert.Equal("{\"outcome\":\"invalid_media\"}", direct.Body);
        Assert.Single(_botApi.Requests);
        AssertNoLeak(largest, tooLarge);
    }

    // ── AC5: explicit destination ────────────────────────────────────────────────

    [Fact]
    public async Task AC5_An_explicit_allowlisted_chat_gets_the_photo_without_a_caption()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("explicit", service.Url);
        rig.StageMedia("a.png", Files.Png());

        await RunTurnAsync(rig, User, $"for the team [IMAGE:a.png chat_id={OtherGroup}]");

        var sent = Assert.Single(_botApi.Requests);
        Assert.Equal(("sendPhoto", AgentBotToken), (sent.Method, sent.Token));
        Assert.Equal(["chat_id"], sent.Fields.Keys);
        Assert.Equal(OtherGroup.ToString(CultureInfo.InvariantCulture), sent.Fields["chat_id"]);
        // The text beside it is no caption: it went to the turn's chat as text, and nothing else did.
        Assert.Equal(["for the team"], Texts(rig, User));
        Assert.All(rig.Bot.Calls, c => Assert.Equal(User, c.ChatId));
        Assert.All(_orchestrator.Requests, check => Assert.Equal((Agent, OtherGroup), (check.Agent, check.ChatId)));
        AssertNoLeak();
    }

    [Theory]
    [InlineData(UnlistedGroup)]
    [InlineData(ForeignGroup)]
    [InlineData(UnlistedUser)]
    public async Task AC5_A_chat_outside_the_agents_allowlist_is_chat_denied_with_the_notice_in_the_turn_chat(long chat)
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("denied", service.Url);
        rig.StageMedia("a.png", Files.Png());

        await RunTurnAsync(rig, User, $"synthetic denied caption [IMAGE:a.png chat_id={chat}]");

        Assert.Empty(_botApi.Requests);
        Assert.Equal(["synthetic denied caption", AgentTransport.MediaRefusedNotice("chat_denied")], Texts(rig, User));
        Assert.All(rig.Bot.Calls, c => Assert.Equal(User, c.ChatId));
        var check = Assert.Single(_orchestrator.Requests);
        Assert.Equal(("fleet-telegram", Agent, chat), (check.Subject, check.Agent, check.ChatId));

        // Both services said so, by outcome code only.
        Assert.Contains(_logs.Lines, l => l.Contains("Reply media not sent (chat_denied)", StringComparison.Ordinal));
        Assert.Contains(_logs.Lines, l => l.Contains($"telegram_media: agent={Agent} kind=photo bytes=0 outcome=chat_denied", StringComparison.Ordinal));
        AssertNoLeak();
    }

    [Fact]
    public async Task AC5_A_direct_call_with_the_agents_own_bearer_cannot_post_to_another_agents_chat()
    {
        var service = await StartServiceAsync();
        var png = Files.Png();

        var own = await DirectPostAsync(service.Url, AgentBearer, ForeignGroup, "photo", "a.png", png, "synthetic direct caption");
        // Nothing in the URL or headers makes the call another agent's.
        var hinted = await DirectPostAsync(service.Url, AgentBearer, ForeignGroup, "photo", "a.png", png, "synthetic direct caption",
            query: $"?agent={OtherAgent}&agent_name={OtherAgent}", headers: new() { ["X-Agent-Name"] = OtherAgent });

        Assert.Equal((HttpStatusCode.Forbidden, "{\"outcome\":\"chat_denied\"}"), own);
        Assert.Equal((HttpStatusCode.Forbidden, "{\"outcome\":\"chat_denied\"}"), hinted);
        Assert.Empty(_botApi.Requests);
        Assert.Equal(2, _orchestrator.Requests.Count);
        Assert.All(_orchestrator.Requests, check => Assert.Equal((Agent, ForeignGroup), (check.Agent, check.ChatId)));

        // The control: the agent whose chat it is may post there, with its own bot.
        var owner = await DirectPostAsync(service.Url, OtherAgentBearer, ForeignGroup, "photo", "a.png", png);
        Assert.Equal(HttpStatusCode.OK, owner.Status);
        var sent = Assert.Single(_botApi.Requests);
        Assert.Equal((OtherBotToken, ForeignGroup.ToString(CultureInfo.InvariantCulture)), (sent.Token, sent.Fields["chat_id"]));
        AssertNoLeak();
    }

    // ── AC6: the live allowlist ──────────────────────────────────────────────────

    [Fact]
    public async Task AC6_Removal_between_the_two_checks_is_chat_denied_with_no_upload()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("removed", service.Url);
        rig.StageMedia("a.png", Files.Png());
        _orchestrator.Script = call => call == 0 ? null : new Answer(200, "{\"allowed\":false}");

        await RunTurnAsync(rig, User, "synthetic caption [IMAGE:a.png]");

        Assert.Empty(_botApi.Requests);
        Assert.Equal(2, _orchestrator.Requests.Count);
        Assert.Equal(["synthetic caption", AgentTransport.MediaRefusedNotice("chat_denied")], Texts(rig, User));
        AssertNoLeak();
    }

    // ── AC7: the destination check fails ────────────────────────────────────────

    [Fact]
    public async Task AC7_An_orchestrator_answering_500_is_destination_unverified_with_no_upload()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("unverified", service.Url);
        rig.StageMedia("a.png", Files.Png());
        _orchestrator.Script = _ => new Answer(500, "{\"allowed\":true}");

        await RunTurnAsync(rig, User, "synthetic caption [IMAGE:a.png]");

        Assert.Empty(_botApi.Requests);
        Assert.Single(_orchestrator.Requests);
        Assert.Equal(["synthetic caption", AgentTransport.MediaRefusedNotice("destination_unverified")], Texts(rig, User));
        AssertNoLeak();
    }

    // ── AC8: identity ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AC8_Direct_calls_without_a_verified_agent_bearer_are_refused_with_no_Bot_API_request()
    {
        var service = await StartServiceAsync();
        var png = Files.Png();

        var none = await DirectPostAsync(service.Url, null, User, "photo", "a.png", png, "synthetic direct caption");
        var forged = await DirectPostAsync(service.Url, ForgedBearer, User, "photo", "a.png", png, "synthetic direct caption");
        var legacy = await DirectPostAsync(service.Url, null, User, "photo", "a.png", png, "synthetic direct caption",
            query: $"?agent={Agent}", headers: new() { ["X-Agent-Name"] = Agent });
        var service403 = await DirectPostAsync(service.Url, ServiceBearer, User, "photo", "a.png", png, "synthetic direct caption");

        Assert.Equal((HttpStatusCode.Unauthorized, "{\"error\":\"agent_identity_required\"}"), none);
        Assert.Equal((HttpStatusCode.Unauthorized, "{\"error\":\"agent_identity_invalid\"}"), forged);
        Assert.Equal((HttpStatusCode.Unauthorized, "{\"error\":\"agent_identity_required\"}"), legacy);
        Assert.Equal((HttpStatusCode.Forbidden, "{\"outcome\":\"agent_caller_required\"}"), service403);
        Assert.Empty(_botApi.Requests);
        Assert.Empty(_orchestrator.Requests);
        AssertNoLeak();
    }

    // ── AC10: a lost Telegram response ───────────────────────────────────────────

    [Fact]
    public async Task AC10_A_Bot_API_that_drops_the_accepted_upload_gets_the_unknown_notice_after_exactly_one_request()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("lost", service.Url);
        rig.StageMedia("a.png", Files.Png());

        // A first upload leaves the bot client a pooled connection, so the drop happens on a reused one.
        await RunTurnAsync(rig, User, "warm up [IMAGE:a.png]");
        Assert.Single(_botApi.Requests);
        _botApi.Reply = _ => new Drop();

        await RunTurnAsync(rig, User, "synthetic lost caption [IMAGE:a.png]");

        Assert.Equal(["warm up", "synthetic lost caption", Unknown], Texts(rig, User));
        Assert.Equal("Media delivery could not be confirmed; not retried.", Unknown);
        Assert.Equal(2, service.MediaRequests);
        // Any second attempt at the dropped upload would have arrived by now.
        await Task.Delay(300);
        Assert.Equal(2, _botApi.Requests.Count);
        Assert.Equal("synthetic lost caption", _botApi.Requests.Last().Fields["caption"]);
        Assert.Equal(2, service.MediaRequests);
        Assert.Contains(_logs.Lines, l => l.Contains("outcome=delivery_unknown", StringComparison.Ordinal));
        AssertNoLeak();
    }

    [Fact]
    public async Task AC10_A_429_with_retry_after_is_one_Bot_API_request_and_a_refusal_notice()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("rate-limited", service.Url);
        rig.StageMedia("a.png", Files.Png());
        _botApi.Reply = _ => new Answer(429,
            "{\"ok\":false,\"error_code\":429,\"description\":\"Too Many Requests: retry after 1\",\"parameters\":{\"retry_after\":1}}");

        await RunTurnAsync(rig, User, "synthetic lost caption [IMAGE:a.png]");

        Assert.Equal(["synthetic lost caption", AgentTransport.MediaRefusedNotice("telegram_rejected")], Texts(rig, User));
        // A retry after the 1 s the answer asked for would have arrived by now.
        await Task.Delay(1500);
        Assert.Single(_botApi.Requests);
        Assert.Equal(1, service.MediaRequests);
        AssertNoLeak();
    }

    // ── AC11: a lost service response ────────────────────────────────────────────

    [Fact]
    public async Task AC11_A_service_that_resets_after_reading_the_request_is_delivery_unknown_after_one_service_request()
    {
        using var standIn = new TcpListener(IPAddress.Loopback, 0);
        standIn.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)standIn.LocalEndpoint).Port}";
        var connections = 0;
        var received = new ConcurrentQueue<byte[]>();
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var socket = await standIn.AcceptSocketAsync();
                Interlocked.Increment(ref connections);
                received.Enqueue(await ReadRequestAsync(socket));
                socket.LingerState = new LingerOption(true, 0);
                socket.Close();
            }
        });
        var rig = AgentRig("reset", origin);
        var png = Files.Png();
        rig.StageMedia("a.png", png);

        try
        {
            await RunTurnAsync(rig, User, "synthetic reset caption [IMAGE:a.png]");

            Assert.Equal(["synthetic reset caption", Unknown], Texts(rig, User));
            // Any second request would have arrived by now.
            await Task.Delay(300);
            Assert.Equal(1, Volatile.Read(ref connections));
            var request = Assert.Single(received);
            Assert.StartsWith("POST /v1/media HTTP/1.1\r\n", Encoding.ASCII.GetString(request), StringComparison.Ordinal);
            Assert.Empty(_botApi.Requests);
        }
        finally
        {
            standIn.Stop();
            await Assert.ThrowsAnyAsync<Exception>(() => serving);
        }
        AssertNoLeak();
    }

    // ── AC13: an old service without the route ──────────────────────────────────

    [Fact]
    public async Task AC13_A_service_without_the_route_is_service_unavailable_and_uploads_nothing()
    {
        var service = await StartServiceAsync(mediaRoute: false);
        var rig = AgentRig("old-service", service.Url);
        rig.StageMedia("a.png", Files.Png());

        await RunTurnAsync(rig, User, "synthetic old service caption [IMAGE:a.png]");

        Assert.Equal(["synthetic old service caption", AgentTransport.MediaRefusedNotice("service_unavailable")], Texts(rig, User));
        Assert.Equal(1, service.MediaRequests);
        Assert.Empty(_botApi.Requests);
        Assert.Empty(_orchestrator.Requests);
        AssertNoLeak();
    }

    // ── AC16: the journal ────────────────────────────────────────────────────────

    [Fact]
    public async Task AC16_Only_a_confirmed_send_to_the_turn_chat_is_journaled_and_the_route_publishes_no_receipt()
    {
        var service = await StartServiceAsync();
        var rig = AgentRig("journal", service.Url, journalSend: true);
        var png = Files.Png();
        rig.StageMedia("a.png", png);

        // Sent, in the turn's own chat.
        await RunTurnAsync(rig, User, "the chart [IMAGE:a.png]");
        var sent = Assert.Single(_botApi.Requests);
        var entry = Assert.Single(MediaEntries(rig));
        var record = entry.Record;
        Assert.Equal(User, record["telegram"]!["chatId"]!.GetValue<long>());
        Assert.Equal(sent.MessageId, record["telegram"]!["messageId"]!.GetValue<long>());
        Assert.Equal("outbound", record["direction"]!.GetValue<string>());
        Assert.Equal("the chart", record["text"]!.GetValue<string>());
        var attachment = Assert.Single(record["attachments"]!.AsArray())!;
        Assert.Equal("photo", attachment["kind"]!.GetValue<string>());
        Assert.Equal("photo-large-id", attachment["fileId"]!.GetValue<string>());
        Assert.Equal("photo-large-unique", attachment["fileUniqueId"]!.GetValue<string>());
        Assert.Equal("a.png", attachment["fileName"]!.GetValue<string>());
        Assert.Equal("image/png", attachment["mimeType"]!.GetValue<string>());
        Assert.Equal(png.Length, attachment["byteSize"]!.GetValue<long>());
        Assert.Equal(new[] { 0 }, entry.MediaOrdinals);
        Assert.Equal(png, File.ReadAllBytes(rig.Spool!.MediaPath(entry.Id, 0)));

        // Sent, to another allowlisted chat: never recorded, under that chat or this one.
        await RunTurnAsync(rig, User, $"[IMAGE:a.png chat_id={OtherGroup}]");
        Assert.Equal(2, _botApi.Requests.Count);
        Assert.Equal(OtherGroup.ToString(CultureInfo.InvariantCulture), _botApi.Requests.Last().Fields["chat_id"]);

        // Maybe sent: not recorded either.
        _botApi.Reply = _ => new Drop();
        await RunTurnAsync(rig, User, "the chart [IMAGE:a.png]");
        Assert.Equal(3, _botApi.Requests.Count);
        Assert.Equal(Unknown, Texts(rig, User)[^1]);

        Assert.Equal(entry.Id, Assert.Single(MediaEntries(rig)).Id);
        Assert.DoesNotContain(rig.Spool!.Pending(), e => e.Record["telegram"]!["chatId"]!.GetValue<long>() == OtherGroup);

        // The route is not a tool call: the enabled receipt publisher was never handed one.
        Assert.Equal(0, _publisher.Pending);
        Assert.Equal(0, _publisher.Counters.Published);
        Assert.Equal(0, _receipts.Count);
        AssertNoLeak();
    }

    // ── AC17: no leakage, checked by every test above ───────────────────────────

    /// <summary>
    /// Every line either service logged during the test (formatted message, structured values,
    /// scopes and exceptions) holds no caption, no bearer or bot token, no base64 and no bytes of a file.
    /// </summary>
    private void AssertNoLeak(params byte[][] extraFiles)
    {
        var lines = _logs.Lines.ToArray();
        Assert.NotEmpty(lines);

        var secrets = new List<string>
        {
            AgentBearer, OtherAgentBearer, ForgedBearer, ServiceBearer,
            AgentBearer.Split('.')[3], OtherAgentBearer.Split('.')[3], ServiceBearer.Split('.')[3],
            AgentBotToken, OtherBotToken, NotifierToken, "synthetic-agent-bot-token", "synthetic-notifier-token",
            Files.PdfMarker, "%PDF-",
        };
        foreach (var file in Files.All().Concat(extraFiles))
        {
            secrets.Add(Convert.ToBase64String(file[..Math.Min(24, file.Length)]));
            secrets.Add(Convert.ToHexString(file[..Math.Min(16, file.Length)]));
            secrets.Add(Encoding.Latin1.GetString(file[..Math.Min(8, file.Length)]));
            if (file.Length < 4096) secrets.Add(Convert.ToBase64String(file));
        }

        foreach (var line in lines)
        {
            foreach (var secret in secrets)
                Assert.False(line.Contains(secret, StringComparison.Ordinal), $"a log line carries a secret: {line}");
            foreach (var caption in Captions)
                Assert.False(Regex.IsMatch(line, $@"(?<![A-Za-z]){Regex.Escape(caption)}(?![A-Za-z])", RegexOptions.IgnoreCase),
                    $"a log line carries the caption '{caption}': {line}");
        }
    }

    // ── the agent ────────────────────────────────────────────────────────────────

    /// <summary>
    /// A bot agent provisioned for media against <paramref name="origin"/>: its anchor and URL name
    /// it, its token is its own identity token, and its media client has the production handler's
    /// policy (no redirect, no cookie, no proxy, a new connection per request).
    /// </summary>
    private ReplyRig AgentRig(string name, string origin, bool journal = true, bool journalSend = false)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.Zero,
        };
        _handlers.Add(handler);
        var rig = ReplyRig.Build(Path.Combine(_root, name), journal: journal, extraAllowedGroups: [Group, OtherGroup],
            configureTelegram: t =>
            {
                t.MediaServiceUrl = origin;
                t.MediaServiceToken = AgentBearer;
            },
            mediaHandler: handler, logger: _agentLoggers.CreateLogger<AgentTransport>(), journalSend: journalSend);
        File.WriteAllText(rig.AnchorPath, origin);
        _rigs.Add(rig);
        return rig;
    }

    private sealed record Completion(long ChatId, string Result, string? RelaySender, TaskSource Source, string? TaskId);

    /// <summary>
    /// One turn through a real task manager sending through the rig's transport. A relay turn is a
    /// directive from a peer for a workflow step. Returns every completion raised for it.
    /// </summary>
    private async Task<List<Completion>> RunTurnAsync(ReplyRig rig, long chat, string answer, TaskSource source = TaskSource.UserMessage)
    {
        var executor = Substitute.For<IAgentExecutor>();
        executor
            .ExecuteAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<MessageImage>?>(),
                Arg.Any<IReadOnlyList<MessageDocument>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ReplyRig.Yield([new AgentProgress { Summary = answer, EventType = "result", FinalResult = answer }]));
        var manager = new TaskManager(rig.AgentOptions, executor, new SessionManager(),
            _agentLoggers.CreateLogger<TaskManager>(), sink: rig.Holder);
        var completions = new List<Completion>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OnTaskCompleted += (chatId, result, sender, from, _, _, taskId, _) =>
        {
            lock (completions) completions.Add(new Completion(chatId, result, sender, from, taskId));
            done.TrySetResult();
        };

        var relay = source == TaskSource.Relay;
        await manager.StartTask(chat, "directive", "directive", isSessionTask: false, source: source,
            relaySender: relay ? "peer-agent" : null, taskId: relay ? "wf/step" : null);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        // A second completion, if there were one, would have been raised by now.
        await Task.Delay(100);
        lock (completions) return [.. completions];
    }

    private static IReadOnlyList<string> Texts(ReplyRig rig, long chat) =>
        rig.Bot.Calls.Where(c => c.Ok && c.Method == "sendMessage" && c.ChatId == chat).Select(c => c.Text!).ToList();

    private static List<Fleet.Journal.Client.SpoolEntry> MediaEntries(ReplyRig rig) =>
        rig.Spool!.Pending().Where(e => e.Record["attachments"] is JsonArray { Count: > 0 }).ToList();

    // ── fleet-telegram, as Program.cs wires the route ───────────────────────────

    private sealed class TelegramService(WebApplication app) : IAsyncDisposable
    {
        private int _mediaRequests;

        public string Url => app.Urls.Single();

        /// <summary>Requests that reached the service for <c>/v1/media</c>, before any check.</summary>
        public int MediaRequests => Volatile.Read(ref _mediaRequests);

        public void Count() => Interlocked.Increment(ref _mediaRequests);

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    /// <summary>
    /// The service as <c>src/Fleet.Telegram/Program.cs</c> wires the media route: real identity keys,
    /// the factory's SDK clients (only the Bot API origin moved), the real destination client against
    /// the stub orchestrator. Without <paramref name="mediaRoute"/>: a service from before #648.
    /// </summary>
    private async Task<TelegramService> StartServiceAsync(bool mediaRoute = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = "Fleet.Telegram",
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentIdentity:Key"] = KeyText(Key),
            ["AgentIdentity:OrchestratorUrl"] = _orchestrator.Url,
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(_logs);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddAgentIdentity(builder.Configuration);
        builder.Services.AddSingleton(sp =>
        {
            var bots = new BotClientFactory(sp.GetRequiredService<ILogger<BotClientFactory>>(),
                token => new TelegramBotClient(new TelegramBotClientOptions(token, _botApi.Url)));
            bots.ApplyAgentTokens(new Dictionary<string, string> { [Agent] = AgentBotToken, [OtherAgent] = OtherBotToken });
            bots.ApplyNotifierToken(NotifierToken);
            return bots;
        });
        // Receipts on, into a recorder: a receipt the route published would be seen.
        builder.Services.AddSingleton(_publisher);
        builder.Services.AddSingleton<TelegramSender>();
        if (mediaRoute) builder.Services.AddTelegramMedia(builder.Configuration);

        var app = builder.Build();
        var service = new TelegramService(app);
        _hosts.Add(service);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals("/v1/media", StringComparison.Ordinal)) service.Count();
            await next(context);
        });
        app.UseAgentIdentity(c => !c.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase));
        if (mediaRoute) app.MapTelegramMedia();
        app.MapGet("/health", (HttpContext c) => c.Response.WriteAsync("ok"));
        await app.StartAsync();
        return service;
    }

    private static string KeyText(byte[] key) =>
        Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A request to the route made by hand, as any holder of a bearer could make it.</summary>
    /// <param name="bearer">Null: no Authorization header.</param>
    private static async Task<(HttpStatusCode Status, string Body)> DirectPostAsync(
        string url, string? bearer, long chat, string kind, string fileName, byte[] file, string? caption = null,
        string query = "", Dictionary<string, string>? headers = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        var meta = new JsonObject { ["chat_id"] = chat.ToString(CultureInfo.InvariantCulture), ["kind"] = kind, ["file_name"] = fileName };
        if (caption is not null) meta["caption"] = caption;
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(meta.ToJsonString(), Encoding.UTF8, "application/json"), "meta");
        var part = new ByteArrayContent(file);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "file", fileName);

        using var request = new HttpRequestMessage(HttpMethod.Post, url + MediaUploadEndpoint.Route + query) { Content = form };
        if (bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        foreach (var (name, value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Reads one whole HTTP/1.1 request (headers and a Content-Length body) off a socket.</summary>
    private static async Task<byte[]> ReadRequestAsync(Socket socket)
    {
        var received = new List<byte>();
        var buffer = new byte[64 * 1024];
        var expected = -1;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (expected < 0 || received.Count < expected)
        {
            var read = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
            if (read == 0) break;
            received.AddRange(buffer.AsSpan(0, read).ToArray());
            if (expected >= 0) continue;
            var text = Encoding.ASCII.GetString(received.ToArray());
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var length = text[..end].Split("\r\n").Select(l => l.Split(':', 2))
                .Where(p => p.Length == 2 && p[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(p => int.Parse(p[1].Trim(), CultureInfo.InvariantCulture)).Single();
            expected = end + 4 + length;
        }
        return [.. received];
    }

    private static async Task<WebApplication> StartFakeAsync(RequestDelegate handle)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(handle);
        await app.StartAsync();
        return app;
    }

    // ── stand-ins ────────────────────────────────────────────────────────────────

    private abstract record StubReply;
    private sealed record Answer(int Status, string Body) : StubReply;
    private sealed record Accept : StubReply;
    private sealed record Drop : StubReply;

    private sealed class BotRequest
    {
        public required string Token { get; init; }
        public required string Method { get; init; }
        public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
        public string? FileField { get; set; }
        public string? FileName { get; set; }
        public string? FileContentType { get; set; }
        public byte[]? File { get; set; }

        /// <summary>The message id an accepted upload was given.</summary>
        public long MessageId { get; set; }
    }

    /// <summary>The Bot API on loopback: records every request, answers like Telegram, or drops the connection.</summary>
    private sealed class FakeBotApi : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private readonly ConcurrentQueue<BotRequest> _requests = new();
        private long _nextId = 7000;

        public IReadOnlyList<BotRequest> Requests => [.. _requests];
        public Func<BotRequest, StubReply> Reply { get; set; } = _ => new Accept();
        public string Url => _app.Urls.Single();

        public static async Task<FakeBotApi> StartAsync()
        {
            var fake = new FakeBotApi();
            fake._app = await StartFakeAsync(fake.HandleAsync);
            return fake;
        }

        private async Task HandleAsync(HttpContext context)
        {
            var segments = context.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var request = new BotRequest { Token = segments[0]["bot".Length..], Method = segments[^1] };

            if (Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type)
                && type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                var reader = new MultipartReader(
                    Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(type.Boundary).Value!, context.Request.Body)
                {
                    BodyLengthLimit = 16 * 1024 * 1024,
                };
                while (await reader.ReadNextSectionAsync() is { } section)
                {
                    Microsoft.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition);
                    using var buffer = new MemoryStream();
                    await section.Body.CopyToAsync(buffer);
                    var name = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(disposition!.Name).Value!;
                    if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                    {
                        request.FileField = name;
                        request.FileName = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                        request.FileContentType = section.ContentType;
                        request.File = buffer.ToArray();
                    }
                    else
                    {
                        request.Fields[name] = Encoding.UTF8.GetString(buffer.ToArray());
                    }
                }
            }
            else
            {
                await context.Request.Body.CopyToAsync(Stream.Null);
            }

            _requests.Enqueue(request);
            switch (Reply(request))
            {
                case Accept:
                    request.MessageId = Interlocked.Increment(ref _nextId);
                    await WriteAsync(context, 200, Accepted(request));
                    break;
                case Answer answer:
                    await WriteAsync(context, answer.Status, answer.Body);
                    break;
                default:
                    // The whole upload was read, and the connection goes without an answer.
                    context.Abort();
                    break;
            }
        }

        private static async Task WriteAsync(HttpContext context, int status, string body)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(body);
        }

        /// <summary>The message Telegram returns for an accepted upload of the request's kind.</summary>
        private static string Accepted(BotRequest request)
        {
            var chat = long.Parse(request.Fields["chat_id"], CultureInfo.InvariantCulture);
            static JsonObject File(string prefix) => new() { ["file_id"] = prefix + "-id", ["file_unique_id"] = prefix + "-unique" };
            var message = new JsonObject
            {
                ["message_id"] = request.MessageId,
                ["date"] = 1767225600,
                ["chat"] = new JsonObject { ["id"] = chat, ["type"] = chat > 0 ? "private" : "supergroup" },
            };
            if (request.Fields.TryGetValue("caption", out var caption)) message["caption"] = caption;
            switch (request.Method)
            {
                case "sendPhoto":
                    var small = File("photo-small");
                    small["width"] = 1; small["height"] = 1;
                    var large = File("photo-large");
                    large["width"] = 1; large["height"] = 1;
                    message["photo"] = new JsonArray(small, large);
                    break;
                case "sendVideo":
                    var video = File("video");
                    video["width"] = 1; video["height"] = 1; video["duration"] = 1;
                    message["video"] = video;
                    break;
                case "sendAudio":
                    var audio = File("audio");
                    audio["duration"] = 1;
                    message["audio"] = audio;
                    break;
                case "sendDocument":
                    message["document"] = File("document");
                    break;
            }
            return new JsonObject { ["ok"] = true, ["result"] = message }.ToJsonString();
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private sealed record DestinationCheck(string Method, string Path, string? Subject, string? Agent, long ChatId);

    /// <summary>
    /// The orchestrator's destination check on loopback (contract C2): a verified service bearer whose
    /// subject is <c>fleet-telegram</c>, and each agent's own allowlist. <see cref="Script"/> may
    /// override any call by its number.
    /// </summary>
    private sealed class StubOrchestrator : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private readonly ConcurrentQueue<DestinationCheck> _requests = new();
        private int _calls;

        public IReadOnlyList<DestinationCheck> Requests => [.. _requests];
        public ConcurrentDictionary<string, HashSet<long>> Allowlists { get; } = new(StringComparer.Ordinal);

        /// <summary>The answer to call number n (from 0), or null for the allowlist's.</summary>
        public Func<int, StubReply?>? Script { get; set; }

        public string Url => _app.Urls.Single();

        public static async Task<StubOrchestrator> StartAsync()
        {
            var stub = new StubOrchestrator();
            stub._app = await StartFakeAsync(stub.HandleAsync);
            return stub;
        }

        private async Task HandleAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var verified = AgentIdentityTokens.TryVerify(
                AgentIdentityTokens.BearerOf(context.Request.Headers.Authorization.ToString()), [Key], out var purpose, out var subject)
                && purpose == AgentIdentityTokens.PurposeService;
            string? agent = null;
            long chat = 0;
            try
            {
                using var json = JsonDocument.Parse(body);
                agent = json.RootElement.GetProperty("agent").GetString();
                chat = json.RootElement.GetProperty("chat_id").GetInt64();
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
            }
            _requests.Enqueue(new DestinationCheck(context.Request.Method, context.Request.Path.Value ?? "", verified ? subject : null, agent, chat));

            var reply = Script?.Invoke(Interlocked.Increment(ref _calls) - 1) ?? Decide(context, verified, subject, agent, chat);
            switch (reply)
            {
                case Answer answer:
                    context.Response.StatusCode = answer.Status;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(answer.Body);
                    break;
                default:
                    context.Abort();
                    break;
            }
        }

        private Answer Decide(HttpContext context, bool verified, string subject, string? agent, long chat)
        {
            if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/internal/telegram-media/destination")
                return new Answer(404, "");
            if (!verified) return new Answer(401, "{\"error\":\"agent_identity_required\"}");
            if (subject != "fleet-telegram") return new Answer(403, "{\"error\":\"service_not_permitted\"}");
            if (agent is null || chat == 0) return new Answer(400, "{\"error\":\"invalid_request\"}");
            var allowed = Allowlists.TryGetValue(agent, out var chats) && chats.Contains(chat);
            return new Answer(200, allowed ? "{\"allowed\":true}" : "{\"allowed\":false}");
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private sealed class RecordingReceipts : IToolSendReceiptTransport
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Task PublishAsync(string routingKey, ReadOnlyMemory<byte> body, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Every line any logger of either service wrote: message, structured values, scopes, exception.</summary>
    private sealed class LogCollector : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => [.. _lines];

        public ILogger CreateLogger(string categoryName) => new Collecting(this, categoryName);

        public void Dispose() { }

        private sealed class Collecting(LogCollector owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                var line = new StringBuilder($"scope {category}: {state}");
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                    foreach (var (key, value) in values) line.Append($" | {key}={value}");
                owner._lines.Enqueue(line.ToString());
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var line = new StringBuilder($"{logLevel} {category}: {formatter(state, exception)}");
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                    foreach (var (key, value) in values) line.Append($" | {key}={value}");
                if (exception is not null) line.Append(" | ").Append(exception);
                owner._lines.Enqueue(line.ToString());
            }
        }
    }

    /// <summary>Minimal files that pass the route's format check. No real media.</summary>
    private static class Files
    {
        public const string PdfMarker = "synthetic-pdf-marker-9d4b";

        public static byte[] Of(string format) => format switch
        {
            "png" => Png(),
            "jpeg" => Jpeg(),
            "mp4" => Mp4(),
            "mp3" => Mp3(),
            "pdf" => Pdf(),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };

        public static IEnumerable<byte[]> All() => [Png(), Jpeg(), Mp4(), Mp3(), Pdf()];

        /// <summary>A 1×1 PNG: signature, IHDR, one IDAT of <paramref name="pixelBytes"/>, IEND. 57 bytes plus the pixels.</summary>
        public static byte[] Png(int pixelBytes = 16)
        {
            using var png = new MemoryStream();
            png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            Chunk(png, "IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
            var pixels = new byte[pixelBytes];
            for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 31 + 7);
            Chunk(png, "IDAT", pixels);
            Chunk(png, "IEND", []);
            return png.ToArray();
        }

        /// <summary>SOI, a 1×1 baseline SOF0, SOS with two scan bytes, EOI.</summary>
        public static byte[] Jpeg() =>
        [
            0xFF, 0xD8,
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11, 0x00,
            0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
            0x12, 0x34,
            0xFF, 0xD9,
        ];

        /// <summary>ftyp, moov/trak/mdia/hdlr(vide), mdat.</summary>
        public static byte[] Mp4()
        {
            var handler = new byte[24];
            "vide"u8.CopyTo(handler.AsSpan(8));
            return
            [
                .. Box("ftyp", [.. "isom"u8, 0, 0, 2, 0]),
                .. Box("moov", Box("trak", Box("mdia", Box("hdlr", handler)))),
                .. Box("mdat", [1, 2, 3, 4]),
            ];
        }

        /// <summary>Two MPEG-1 Layer III frames, 128 kbit/s at 44.1 kHz: 417 bytes each.</summary>
        public static byte[] Mp3()
        {
            var frame = new byte[417];
            frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
            for (var i = 4; i < frame.Length; i++) frame[i] = (byte)(i * 13 + 5);
            return [.. frame, .. frame];
        }

        public static byte[] Pdf() =>
            Encoding.ASCII.GetBytes($"%PDF-1.4\n% {PdfMarker}\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");

        private static void Chunk(Stream png, string tag, byte[] body)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)body.Length);
            png.Write(length);
            png.Write(Encoding.ASCII.GetBytes(tag));
            png.Write(body);
            png.Write([0, 0, 0, 0]); // CRC: not checked
        }

        private static byte[] Box(string type, byte[] body)
        {
            var box = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
            Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
            body.CopyTo(box, 8);
            return box;
        }
    }
}
