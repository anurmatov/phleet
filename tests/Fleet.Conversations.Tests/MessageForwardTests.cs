using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Comms;
using Fleet.Comms.Auth;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Conversations.Tests;

/// <summary>
/// Forwarding a message (#996) through the real route, over a real MySQL and real files: who may,
/// what arrives, and what an attempt that fails leaves behind.
/// </summary>
[Collection("mysql")]
public sealed class MessageForwardTests : IAsyncLifetime
{
    private const string Owner = "p_owner", Ann = "p_ann", Bob = "p_bob";
    private const string Secret = "SYNTHETIC-title-of-the-source";

    private static readonly byte[] Png = [0x89, .. "PNG\r\n\x1a\n"u8, .. new byte[40]];
    private static readonly byte[] Pdf = [.. "%PDF-1.7 synthetic"u8];
    private static readonly byte[] Mp3 = [.. "ID3 synthetic audio"u8];

    private readonly MySqlFixture _fixture;
    private readonly MySqlConversationStore _store;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-forward-{Guid.NewGuid():N}");
    private readonly AttachmentStore _files;
    private readonly People _people = new();
    private readonly Phones _phones = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly List<string> _conversations = [];
    /// <summary>This test's own agent: a person has one direct conversation with each.</summary>
    private readonly string _agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();

    private FileStream? _inTheWay;
    private Interceptor _intercept = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public MessageForwardTests(MySqlFixture fixture)
    {
        _fixture = fixture;
        _store = fixture.CreateStore();
        _files = new AttachmentStore(_root, NullLogger.Instance);
        _people.Agents[Ann] = [_agent];
    }

    public async Task InitializeAsync()
    {
        var store = DispatchProxy.Create<IConversationStore, Interceptor>();
        _intercept = (Interceptor)(object)store;
        _intercept.Real = _store;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(new LogLines(_log)).SetMinimumLevel(LogLevel.Trace);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Comms:ConversationConnectionString"] = "Server=unused-by-this-test;",
            ["Comms:AttachmentRootPath"] = _root,
        });
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<ISignInCheck>(_people);
        builder.Services.AddSingleton(EveryoneHasAPicture.Client());
        builder.Services.AddSingleton<IChatReplyNotifier>(_phones);
        _app = CommsApp.BuildNorthApp(builder);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    /// <summary>Other classes drain these outboxes and expect their own rows in them.</summary>
    public async Task DisposeAsync()
    {
        _client.Dispose();
        _inTheWay?.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        foreach (var outbox in new[] { "event_outbox", "command_outbox" })
            foreach (var id in _conversations)
                await _fixture.ExecuteAsync($"UPDATE {outbox} SET state = 'published' WHERE conversation_id = '{id}'");
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // ───────────────────────────────────────────────────────── who and where

    private async Task<string> DirectAsync(string person, string? agent = null)
    {
        var id = (await _store.OpenConversationAsync(new OpenConversationRequest
        {
            ChannelId = "client", ExternalRef = Guid.NewGuid().ToString("n"), PrincipalId = person, AgentName = agent ?? _agent,
        })).ConversationId;
        _conversations.Add(id);
        return id;
    }

    private async Task<string> RoomAsync(string[] members, string title = "Release", string[]? agents = null)
    {
        var id = await _store.CreateRoomAsync(new CreateRoomRequest
        {
            ChannelId = "client", Title = title, Members = members, Agents = agents ?? [_agent],
        });
        _conversations.Add(id);
        return id;
    }

    // ───────────────────────────────────────────────────────── what is said there

    private async Task<string> SayAsync(string conversation, string by, string text, bool room = false, params string[] files)
    {
        var id = Guid.NewGuid().ToString("n");
        var fingerprint = PayloadFingerprint.Compute(text, null, conversation, files);
        if (room)
            await _store.AcceptRoomMessageAsync(new AcceptRoomMessageRequest
            {
                RoomId = conversation, Author = new EventActor(EventActor.User, by, People.NameOf(by)), ExternalSubmissionId = id,
                Text = text, AttachmentIds = files, PayloadFingerprint = fingerprint,
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = _ => "{}",
            });
        else
            await _store.AcceptSubmissionAsync(new AcceptSubmissionRequest
            {
                ConversationId = conversation, ExternalSubmissionId = id, IdempotencyKey = id, TranscriptText = text,
                AttachmentIds = files, PayloadFingerprint = fingerprint,
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = "{}",
            });
        return (await MessagesAsync(conversation))[^1].EventId;
    }

    /// <summary>The agent's answer to a message it is sent for this; its event id.</summary>
    private async Task<string> AnswerAsync(
        string conversation, string by, string text, bool room = false, bool reactionOnly = false, params string[] files)
    {
        await SayAsync(conversation, by, "a question", room);
        var messageId = await _fixture.ScalarRowAsync(
            $"SELECT message_id FROM command_outbox WHERE conversation_id = '{conversation}' ORDER BY id DESC LIMIT 1");
        var claim = await _store.ClaimDeliveryAsync(new ClaimDeliveryRequest { MessageId = messageId, Owner = _agent });
        var epoch = Ulid.NewUlid();
        await _store.RecordDispositionAsync(new RecordDispositionRequest
        {
            MessageId = messageId, SubmissionId = claim.SubmissionId!, AttemptId = claim.AttemptId!,
            Disposition = SubmissionDisposition.Ran, Epoch = epoch, Ordinal = 1, Owner = _agent,
        });
        await _store.StartTurnAsync(new StartTurnRequest
        {
            AttemptId = claim.AttemptId!, TurnId = "turn-" + claim.AttemptId, Epoch = epoch, Ordinal = 2,
        });
        var id = Ulid.NewUlid();
        await _store.CommitTerminalAsync(new CommitTerminalRequest
        {
            AttemptId = claim.AttemptId!, Epoch = epoch, Ordinal = 3, AttachmentIds = files,
            TerminalEvent = new EventDescriptor
            {
                EventId = id, Kind = ConversationEventKind.TurnFinal,
                PayloadJson = FleetProtocolJson.Serialize(new TurnFinalPayload
                {
                    Text = text, Completion = TurnCompletion.Completed, IsPartial = false, Truncated = false,
                    MergedSubmissionIds = [], ReactionOnly = reactionOnly ? true : null,
                }),
            },
        });
        return id;
    }

    private async Task<string> FileAsync(string conversation, string? by, byte[] bytes, string type, string name)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var image = type.StartsWith("image/", StringComparison.Ordinal);
        var reserved = by is null
            ? await _store.ReserveAgentAttachmentAsync(new ReserveAgentAttachmentRequest
            {
                ConversationId = conversation, Kind = AttachmentKind.Audio, ContentType = type,
                ByteSize = bytes.Length, Sha256 = sha, FileName = name,
            })
            : await _store.ReserveAttachmentAsync(new ReserveAttachmentRequest
            {
                ConversationId = conversation, PrincipalId = by, Kind = image ? AttachmentKind.Image : AttachmentKind.Other,
                ContentType = image ? type : AttachmentFiles.GenericContentType,
                ByteSize = bytes.Length, Sha256 = sha, FileName = name, UploadTokenSha256 = new string('b', 64),
            });
        var id = reserved.AttachmentId!;
        Assert.True((await _files.WriteAsync(id, new MemoryStream(bytes), bytes.Length, default)).Succeeded);
        Assert.True(await _store.SealAttachmentAsync(new SealAttachmentRequest
        {
            AttachmentId = id, ByteSize = bytes.Length, Sha256 = sha, SniffedContentType = type,
        }));
        return id;
    }

    private Task<string> PngAsync(string conversation, string by = Owner, string name = "a.png") =>
        FileAsync(conversation, by, Png, "image/png", name);

    // ───────────────────────────────────────────────────────── forwarding it

    private sealed record Answer(HttpStatusCode Status, string Body)
    {
        public string? Code => JsonDocument.Parse(Body).RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private async Task<Answer> ForwardAsync(
        string by, string source, string message, string target, string? note = null, string? id = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/conversations/{target}/forwards")
        {
            Content = new StringContent(FleetProtocolJson.Serialize(new
            {
                protocol = ProtocolVersion.Current, submissionId = id ?? Guid.NewGuid().ToString("n"),
                sourceConversationId = source, sourceEventId = message, note,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", by);
        using var response = await _client.SendAsync(request, ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<Answer> SendAsync(HttpMethod method, string path, string by)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", by);
        using var response = await _client.SendAsync(request);
        return new Answer(response.StatusCode, Convert.ToHexString(await response.Content.ReadAsByteArrayAsync()));
    }

    private sealed record Message(string EventId, SubmissionTextPayload Payload);

    /// <summary>The persons' messages of a conversation, oldest first.</summary>
    private async Task<List<Message>> MessagesAsync(string conversation)
    {
        var rows = await _fixture.ScalarRowAsync(
            "SELECT JSON_ARRAYAGG(JSON_OBJECT('id', event_id, 'seq', seq, 'payload', payload_json)) FROM conversation_events "
            + $"WHERE conversation_id = '{conversation}' AND kind = 'submission.text'");
        return rows is "NULL" or "" ? [] : [.. JsonDocument.Parse(rows).RootElement.EnumerateArray()
            .OrderBy(row => row.GetProperty("seq").GetUInt64())
            .Select(row => new Message(row.GetProperty("id").GetString()!,
                FleetProtocolJson.Deserialize<SubmissionTextPayload>(row.GetProperty("payload").GetRawText())!))];
    }

    /// <summary>The commands that wait for the agents of a conversation, oldest first.</summary>
    private async Task<List<(string Agent, JsonElement Command)>> CommandsAsync(string conversation)
    {
        var rows = await _fixture.ScalarRowAsync(
            "SELECT JSON_ARRAYAGG(JSON_OBJECT('id', o.id, 'agent', o.target_agent, 'command', o.payload_json)) FROM command_outbox o "
            + $"WHERE o.conversation_id = '{conversation}'");
        return rows is "NULL" or "" ? [] : [.. JsonDocument.Parse(rows).RootElement.EnumerateArray()
            .OrderBy(row => row.GetProperty("id").GetUInt64())
            .Select(row => (row.GetProperty("agent").GetString() ?? "", row.GetProperty("command")))];
    }

    private static string TextOf(JsonElement command) => command.GetProperty("payload").GetProperty("text").GetString()!;

    /// <summary>Everything an attempt could leave in a conversation, and what all files together count.</summary>
    private async Task<string> StateAsync(string conversation) => string.Join(" ; ", [
        await _fixture.ScalarRowAsync($"SELECT COUNT(*) FROM conversation_events WHERE conversation_id = '{conversation}'"),
        await _fixture.ScalarRowAsync($"SELECT COUNT(*) FROM command_outbox WHERE conversation_id = '{conversation}'"),
        await _fixture.ScalarRowAsync($"SELECT COUNT(*), {LiveBytes} FROM conversation_attachments WHERE conversation_id = '{conversation}' AND state <> 'failed'"),
        await _fixture.ScalarRowAsync($"SELECT COUNT(*), {LiveBytes} FROM conversation_attachments WHERE state <> 'failed'"),
        _files.EnumerateIds().Count.ToString(),
    ]);

    /// <summary>As the caps count them.</summary>
    private const string LiveBytes = "COALESCE(SUM(CASE WHEN state = 'reserved' THEN declared_byte_size ELSE byte_size END), 0)";

    // ───────────────────────────────────────────────────────── who may

    [Theory]
    [InlineData(Owner, false, false)]
    [InlineData(Owner, false, true)]
    [InlineData(Owner, true, false)]
    [InlineData(Owner, true, true)]
    [InlineData(Ann, false, false)]
    [InlineData(Ann, false, true)]
    [InlineData(Ann, true, false)]
    [InlineData(Ann, true, true)]
    public async Task Whoever_may_read_a_message_passes_it_on_to_where_they_may_write(string by, bool fromRoom, bool toRoom)
    {
        var other = "other-" + _agent;
        _people.Agents[Ann] = [_agent, other];
        var source = fromRoom ? await RoomAsync([Owner, Ann]) : await DirectAsync(by);
        var target = toRoom ? await RoomAsync([Owner, Ann]) : await DirectAsync(by, other);
        var message = await AnswerAsync(source, by, "The build is green.", fromRoom);

        // To read a chat its agent need not take part in it any more.
        _people.ChatOff.Add(_agent);
        var answer = await ForwardAsync(by, source, message, target, "  Can you check this? ");

        Assert.Equal(HttpStatusCode.Created, answer.Status);
        var sent = Assert.Single(await MessagesAsync(target)).Payload;
        Assert.Equal("Can you check this?\n\nThe build is green.", sent.Text);
        Assert.Equal(new ForwardedMessage { FromKind = "agent", FromName = _agent, Note = "Can you check this?" }, sent.Forwarded);
        var (agent, command) = Assert.Single(await CommandsAsync(target));
        Assert.Equal($"[Forwarded message from {_agent} (agent):]\n> The build is green.\n\nCan you check this?", TextOf(command));
        Assert.Equal((by, toRoom ? _agent : ""), (command.GetProperty("principalId").GetString(), agent == "NULL" ? "" : agent));
        Assert.Equal((await MessagesAsync(target))[0].EventId, command.GetProperty("eventId").GetString());
        // Told as of any message in a room, and nobody of one to an agent alone.
        Assert.Equal(toRoom ? [$"{target} from {People.NameOf(by)} to {(by == Owner ? Ann : Owner)}"] : [], _phones.Told);
    }

    [Fact]
    public async Task Every_source_the_caller_may_not_forward_gets_the_same_answer_and_writes_nothing()
    {
        var target = await DirectAsync(Ann);
        var lost = await DirectAsync(Ann, "lost-" + _agent);
        var theirs = await DirectAsync(Bob);
        var room = await RoomAsync([Owner, Bob], Secret);
        var closed = await RoomAsync([Owner, Ann]);
        var mine = await DirectAsync(Ann, "mine-" + _agent);
        _people.Agents[Ann] = [_agent, "mine-" + _agent];

        var deleted = await SayAsync(mine, Ann, "gone");
        await _store.DeleteMessageAsync(new DeleteMessageRequest
        {
            ConversationId = mine, EventId = deleted, Actor = new EventActor(EventActor.User, Ann, "Ann"),
        });
        var silent = await AnswerAsync(mine, Ann, "", reactionOnly: true);
        var empty = await AnswerAsync(mine, Ann, " \n ");
        var notSaid = await _fixture.ScalarRowAsync(
            $"SELECT event_id FROM conversation_events WHERE conversation_id = '{mine}' AND kind = 'turn.started' LIMIT 1");
        var inMine = await SayAsync(mine, Ann, "hers");
        var inTheirs = await SayAsync(theirs, Bob, "not hers", files: await PngAsync(theirs, Bob));
        var inClosed = await SayAsync(closed, Ann, "hers once", room: true);
        await _store.CloseRoomAsync(closed);

        (string Conversation, string Message)[] sources =
        [
            (theirs, inTheirs), (room, await SayAsync(room, Bob, "secret", room: true)), (closed, inClosed),
            (lost, await SayAsync(lost, Ann, "hers once")), (Ulid.NewUlid(), inMine), (mine, Ulid.NewUlid()),
            (mine, inTheirs), (mine, deleted), (mine, silent), (mine, empty), (mine, notSaid),
            ("not.an.id", inMine), (mine, "../../etc"), ("", ""),
        ];
        Assert.NotEqual("", notSaid);
        var before = await StateAsync(target);

        var bodies = new HashSet<string>();
        foreach (var (conversation, message) in sources)
        {
            var answer = await ForwardAsync(Ann, conversation, message, target);
            Assert.True(answer.Status == HttpStatusCode.NotFound, $"{conversation}/{message}: {answer.Status} {answer.Body}");
            bodies.Add(answer.Body);
        }

        Assert.Contains("event_not_found", Assert.Single(bodies));
        Assert.Equal(before, await StateAsync(target));
        // And what is hers does go.
        Assert.Equal(HttpStatusCode.Created, (await ForwardAsync(Ann, mine, inMine, target)).Status);
    }

    [Fact]
    public async Task A_target_the_caller_may_not_write_to_is_refused_as_a_message_to_it_is()
    {
        var source = await DirectAsync(Ann);
        var message = await SayAsync(source, Ann, "hers", files: await PngAsync(source, Ann));
        var closed = await RoomAsync([Owner, Ann]);
        await _store.CloseRoomAsync(closed);
        string[] targets =
        [
            await DirectAsync(Bob), await DirectAsync(Ann, "lost-" + _agent), await RoomAsync([Owner, Bob]), closed, Ulid.NewUlid(),
        ];

        foreach (var target in targets)
        {
            var before = await StateAsync(target);
            var answer = await ForwardAsync(Ann, source, message, target);
            Assert.Equal((HttpStatusCode.NotFound, "conversation_not_found"), (answer.Status, answer.Code));
            Assert.Equal(before, await StateAsync(target));
        }

        // An agent that takes no chat now.
        var off = await DirectAsync(Ann, "off-" + _agent);
        _people.Agents[Ann] = [_agent, "off-" + _agent];
        _people.ChatOff.Add("off-" + _agent);
        var refused = await ForwardAsync(Ann, source, message, off);
        Assert.Equal((HttpStatusCode.Conflict, "agent_unavailable"), (refused.Status, refused.Code));
        Assert.Empty(await MessagesAsync(off));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_says_where_a_forwarded_message_came_from(bool refused)
    {
        var source = await RoomAsync([Owner, Ann], Secret);
        var target = await RoomAsync([Owner, Bob], "Elsewhere");
        var file = await PngAsync(source, Ann, "name-of-the-file.png");
        var message = await SayAsync(source, Ann, "words-of-the-message", room: true, files: file);
        if (refused) _files.Delete(file);

        var answer = await ForwardAsync(Owner, source, message, target, "words-of-the-note");

        Assert.Equal(refused ? HttpStatusCode.Gone : HttpStatusCode.Created, answer.Status);
        var written = answer.Body + string.Join("\n", await Task.WhenAll(
            _fixture.ScalarRowAsync($"SELECT COALESCE(JSON_ARRAYAGG(payload_json), '') FROM conversation_events WHERE conversation_id = '{target}'"),
            _fixture.ScalarRowAsync($"SELECT COALESCE(JSON_ARRAYAGG(payload_json), '') FROM command_outbox WHERE conversation_id = '{target}'")));
        var logged = string.Join("\n", _log);
        foreach (var trace in new[] { source, message, Secret, file })
        {
            Assert.DoesNotContain(trace, written, StringComparison.Ordinal);
            Assert.DoesNotContain(trace, logged, StringComparison.Ordinal);
        }
        foreach (var words in new[] { "words-of-the", "name-of-the-file" })
            Assert.DoesNotContain(words, logged, StringComparison.Ordinal);
    }

    // ───────────────────────────────────────────────────────── what arrives

    [Fact]
    public async Task Files_arrive_whole_and_in_order_under_ids_of_their_own_for_everyone_there()
    {
        var source = await DirectAsync(Owner);
        var target = await RoomAsync([Owner, Bob]);
        var uploads = new[] { await PngAsync(source), await FileAsync(source, Owner, Pdf, "application/pdf", "plan.pdf") };
        var said = await SayAsync(source, Owner, "", files: uploads);
        var spoken = await AnswerAsync(source, Owner, "Listen", files: await FileAsync(source, null, Mp3, "audio/mpeg", "voice.mp3"));

        Assert.Equal(HttpStatusCode.Created, (await ForwardAsync(Owner, source, said, target)).Status);
        Assert.Equal(HttpStatusCode.Created, (await ForwardAsync(Owner, source, spoken, target, "hear")).Status);

        var messages = await MessagesAsync(target);
        var arrived = messages.SelectMany(m => m.Payload.Attachments!).ToList();
        Assert.Equal(
            [("a.png", "image/png", Png.Length), ("plan.pdf", "application/pdf", Pdf.Length), ("voice.mp3", "audio/mpeg", Mp3.Length)],
            arrived.Select(a => (a.FileName!, a.ContentType, (int)a.ByteSize)));
        Assert.Empty(arrived.Select(a => a.AttachmentId).Intersect(uploads));
        Assert.Equal(("", "Name of p_owner"), (messages[0].Payload.Text, messages[0].Payload.Forwarded!.FromName));

        // Bob is not in the source, and needs not be.
        foreach (var (file, bytes) in arrived.Zip([Png, Pdf, Mp3]))
            Assert.Equal(new Answer(HttpStatusCode.OK, Convert.ToHexString(bytes)),
                await SendAsync(HttpMethod.Get, $"/v1/attachments/{file.AttachmentId}/content", Bob));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/v1/attachments/{uploads[0]}/content", Bob)).Status);

        Assert.Equal(arrived.Select(a => a.AttachmentId), (await CommandsAsync(target))
            .SelectMany(c => c.Command.GetProperty("payload").GetProperty("attachments").EnumerateArray()).Select(a => a.GetString()!));
    }

    /// <summary>
    /// The ids of copies made within a millisecond sort as they like, so a forward keeps the order it
    /// names. An ordinary message is stored as it always was.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Only_a_forward_keeps_the_order_its_files_are_named_in(bool room, bool forwarded)
    {
        var conversation = room ? await RoomAsync([Owner]) : await DirectAsync(Owner);
        var ids = new[] { await PngAsync(conversation), await PngAsync(conversation), await PngAsync(conversation) };
        Array.Sort(ids, StringComparer.Ordinal);
        string[] named = [ids[1], ids[2], ids[0]];
        var by = forwarded ? new ForwardedMessage { FromKind = "user", FromName = "Ann" } : null;

        if (room)
            await _store.AcceptRoomMessageAsync(new AcceptRoomMessageRequest
            {
                RoomId = conversation, Author = new EventActor(EventActor.User, Owner, "Owner"), ExternalSubmissionId = "s1",
                Text = "x", Forwarded = by, AttachmentIds = named, PayloadFingerprint = new string('0', 64),
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = _ => "{}",
            });
        else
            await _store.AcceptSubmissionAsync(new AcceptSubmissionRequest
            {
                ConversationId = conversation, ExternalSubmissionId = "s1", TranscriptText = "x", Forwarded = by,
                AttachmentIds = named, PayloadFingerprint = new string('0', 64),
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = "{}",
            });

        Assert.Equal(forwarded ? named : ids,
            Assert.Single(await MessagesAsync(conversation)).Payload.Attachments!.Select(a => a.AttachmentId));
    }

    [Fact]
    public async Task A_forwarded_message_is_passed_on_as_its_authors_without_the_note_it_came_with()
    {
        var first = await RoomAsync([Owner, Ann]);
        var second = await RoomAsync([Ann, Bob]);
        var third = await DirectAsync(Ann);
        var message = await SayAsync(first, Owner, "The plan", room: true, files: await PngAsync(first));

        await ForwardAsync(Ann, first, message, second, "only for Bob");
        await ForwardAsync(Ann, second, Assert.Single(await MessagesAsync(second)).EventId, third, "for the agent");

        var sent = Assert.Single(await MessagesAsync(third)).Payload;
        Assert.Equal(("for the agent\n\nThe plan", 1), (sent.Text, sent.Attachments!.Count));
        Assert.Equal(new ForwardedMessage { FromKind = "user", FromName = "Name of p_owner", Note = "for the agent" }, sent.Forwarded);
        Assert.Equal("[Forwarded message from Name of p_owner:]\n> The plan\n\nfor the agent", TextOf(Assert.Single(await CommandsAsync(third)).Command));
    }

    // ───────────────────────────────────────────────────────── on its own afterwards

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_copy_outlives_its_source(bool pruned)
    {
        var source = await DirectAsync(Owner);
        var target = await RoomAsync([Owner, Bob]);
        var original = await PngAsync(source);
        var message = await SayAsync(source, Owner, "keep this", files: original);
        await ForwardAsync(Owner, source, message, target);

        if (pruned)
            await _fixture.ExecuteAsync(
                $"UPDATE conversation_events SET emitted_at = DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 400 DAY) WHERE conversation_id = '{source}'");
        else
            Assert.Equal(HttpStatusCode.NoContent,
                (await SendAsync(HttpMethod.Delete, $"/v1/conversations/{source}/events/{message}", Owner)).Status);
        await new GarbageCollector(_fixture.ConnectionString, _fixture.Options, NullLogger.Instance, _files).SweepOnceAsync();

        Assert.Empty(await MessagesAsync(source));
        Assert.Null(_files.OpenRead(original));
        var sent = Assert.Single(await MessagesAsync(target)).Payload;
        Assert.Equal("keep this", sent.Text);
        Assert.Equal(new Answer(HttpStatusCode.OK, Convert.ToHexString(Png)),
            await SendAsync(HttpMethod.Get, $"/v1/attachments/{Assert.Single(sent.Attachments!).AttachmentId}/content", Bob));
    }

    [Fact]
    public async Task Deleting_the_copy_leaves_the_source_alone()
    {
        var source = await DirectAsync(Owner);
        var target = await RoomAsync([Owner, Bob]);
        var original = await PngAsync(source);
        var message = await SayAsync(source, Owner, "keep this", files: original);
        await ForwardAsync(Owner, source, message, target);
        var copy = Assert.Single(await MessagesAsync(target));

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(HttpMethod.Delete, $"/v1/conversations/{target}/events/{copy.EventId}", Owner)).Status);

        Assert.Equal(original, Assert.Single(_files.EnumerateIds()));
        Assert.Equal("keep this", Assert.Single(await MessagesAsync(source)).Payload.Text);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/v1/attachments/{original}/content", Owner)).Status);
    }

    // ───────────────────────────────────────────────────────── once, or not at all

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_is_the_message_it_repeats_even_when_the_source_is_gone(bool room)
    {
        var source = await DirectAsync(Owner);
        var target = room ? await RoomAsync([Owner]) : await DirectAsync(Owner);
        var message = await SayAsync(source, Owner, "once", files: await PngAsync(source));
        var first = await ForwardAsync(Owner, source, message, target, "note", "s_once");
        await SendAsync(HttpMethod.Delete, $"/v1/conversations/{source}/events/{message}", Owner);
        var state = await StateAsync(target);

        var again = await ForwardAsync(Owner, source, message, target, "note", "s_once");

        // A direct message no agent has taken yet is answered 202 on a retry, as on /submissions.
        Assert.Equal(room ? first : new Answer(HttpStatusCode.Accepted, again.Body), again);
        foreach (var (note, sourceMessage) in new[] { ("another", message), ("note", Ulid.NewUlid()) })
        {
            var other = await ForwardAsync(Owner, source, sourceMessage, target, note, "s_once");
            Assert.Equal((HttpStatusCode.Conflict, "idempotency_conflict"), (other.Status, other.Code));
        }
        Assert.Equal(state, await StateAsync(target));
        Assert.Single(await MessagesAsync(target));
        Assert.Single(await CommandsAsync(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_same_forward_several_times_at_once_is_one_message_with_one_set_of_files(bool room)
    {
        var source = await DirectAsync(Owner);
        var target = room ? await RoomAsync([Owner]) : await DirectAsync(Owner);
        var message = await SayAsync(source, Owner, "once", files: [await PngAsync(source), await PngAsync(source)]);

        // All of them have copied their files before the first is accepted.
        const int Times = 4;
        var ready = 0;
        var all = new TaskCompletionSource();
        _intercept.Before = (method, _) =>
        {
            if (!method.StartsWith("Accept", StringComparison.Ordinal)) return Task.CompletedTask;
            if (Interlocked.Increment(ref ready) == Times) all.SetResult();
            return all.Task;
        };
        var answers = await Task.WhenAll(Enumerable.Range(0, Times)
            .Select(_ => ForwardAsync(Owner, source, message, target, id: "s_once")));

        Assert.All(answers, a => Assert.Contains(a.Status, new[] { HttpStatusCode.Created, HttpStatusCode.Accepted }));
        Assert.Equal(Times, ready);
        Assert.Equal(2, Assert.Single(await MessagesAsync(target)).Payload.Attachments!.Count);
        Assert.Single(await CommandsAsync(target));
        Assert.Equal("2", await _fixture.ScalarRowAsync($"SELECT COUNT(*) FROM conversation_attachments WHERE conversation_id = '{target}'"));
        Assert.Equal(4, _files.EnumerateIds().Count);
    }

    public static TheoryData<string, HttpStatusCode, string> Failures => new()
    {
        { "second file missing", HttpStatusCode.Gone, "attachment_gone" },
        { "second file changed", HttpStatusCode.Gone, "attachment_gone" },
        { "second file longer", HttpStatusCode.Gone, "attachment_gone" },
        { "conversation full", HttpStatusCode.Conflict, "attachment_limit" },
        { "volume full", HttpStatusCode.InsufficientStorage, "internal" },
        { "seal refused", HttpStatusCode.ServiceUnavailable, "internal" },
        { "accept failed", HttpStatusCode.ServiceUnavailable, "internal" },
        { "sent meanwhile with another note", HttpStatusCode.Conflict, "idempotency_conflict" },
    };

    /// <summary>
    /// The first file is copied by the time each of these fails. Nothing of it stays, and what counts
    /// against both caps is what it was, with no sweep in between.
    /// </summary>
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task An_attempt_that_fails_leaves_nothing_and_holds_no_quota(string failure, HttpStatusCode status, string code)
    {
        var source = await DirectAsync(Owner);
        var target = await DirectAsync(Owner);
        var second = await PngAsync(source);
        var message = await SayAsync(source, Owner, "two files", files: [await PngAsync(source), second]);
        var order = Assert.Single(await MessagesAsync(source)).Payload.Attachments!.Select(a => a.AttachmentId).ToArray();
        var last = order[1];
        var spare = ProtocolLimits.MaxConversationAttachmentBytes - Png.Length - Png.Length / 2;

        switch (failure)
        {
            case "second file missing": _files.Delete(last); break;
            case "second file changed": await File.WriteAllBytesAsync(_files.PathFor(last), [.. Png[..^1], 7]); break;
            case "second file longer": await File.WriteAllBytesAsync(_files.PathFor(last), [.. Png, 7]); break;
            case "conversation full":
                // Room for one of the two.
                await _fixture.ExecuteAsync(
                    "INSERT INTO conversation_attachments (id, conversation_id, origin, state, kind, content_type, declared_byte_size, byte_size, sha256, upload_token_sha256) "
                    + $"VALUES ('{Ulid.NewUlid()}', '{target}', 'client', 'bound', 'other', 'application/octet-stream', {spare}, {spare}, '{new string('a', 64)}', '{new string('b', 64)}')");
                break;
            case "volume full":
                // The second copy cannot be written: something else has its file open.
                _intercept.After = (_, _, result) =>
                {
                    if (result is not ReserveAttachmentResult { AttachmentId: { } id } || _files.EnumerateIds().Count != 3) return;
                    Directory.CreateDirectory(Path.GetDirectoryName(_files.PathFor(id))!);
                    _inTheWay = new FileStream(_files.PathFor(id), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                };
                break;
            case "seal refused":
                var seals = 0;
                _intercept.Before = async (method, args) =>
                {
                    if (method == nameof(IConversationStore.SealAttachmentAsync) && ++seals == 2)
                        await _store.FailAttachmentAsync(((SealAttachmentRequest)args[0]!).AttachmentId);
                };
                break;
            case "accept failed":
                _intercept.Before = (method, _) => method == nameof(IConversationStore.AcceptSubmissionAsync)
                    ? throw new InvalidOperationException("the database went away") : Task.CompletedTask;
                break;
            case "sent meanwhile with another note":
                _intercept.Before = async (method, _) =>
                {
                    if (method != nameof(IConversationStore.AcceptSubmissionAsync)) return;
                    _intercept.Before = null;
                    Assert.Equal(HttpStatusCode.Created, (await ForwardAsync(Owner, source, message, target, "first", "s_same")).Status);
                };
                break;
        }

        var before = await StateAsync(target);
        var answer = await ForwardAsync(Owner, source, message, target, id: "s_same");
        Assert.Equal((status, code), (answer.Status, answer.Code));

        if (failure.StartsWith("sent meanwhile", StringComparison.Ordinal))
        {
            Assert.Equal("first", Assert.Single(await MessagesAsync(target)).Payload.Forwarded!.Note);
            Assert.Equal("2", await _fixture.ScalarRowAsync($"SELECT COUNT(*) FROM conversation_attachments WHERE conversation_id = '{target}'"));
            Assert.Equal(4, _files.EnumerateIds().Count);
            return;
        }
        Assert.Equal(before, await StateAsync(target));
        Assert.Equal(failure == "conversation full" ? "1" : "0",
            await _fixture.ScalarRowAsync($"SELECT COUNT(*) FROM conversation_attachments WHERE conversation_id = '{target}'"));
    }

    /// <summary>The accept went through and only its answer was lost: the message keeps its files.</summary>
    [Fact]
    public async Task Copies_a_message_holds_are_never_taken_back()
    {
        var source = await DirectAsync(Owner);
        var target = await DirectAsync(Owner);
        var message = await SayAsync(source, Owner, "sent", files: await PngAsync(source));
        _intercept.After = (method, _, _) =>
        {
            if (method == nameof(IConversationStore.AcceptSubmissionAsync)) throw new IOException("the connection dropped");
        };

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await ForwardAsync(Owner, source, message, target, id: "s_lost")).Status);

        var file = Assert.Single(Assert.Single(await MessagesAsync(target)).Payload.Attachments!);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/v1/attachments/{file.AttachmentId}/content", Owner)).Status);
        _intercept.After = null;
        Assert.Equal(HttpStatusCode.Accepted, (await ForwardAsync(Owner, source, message, target, id: "s_lost")).Status);
        Assert.Single(await MessagesAsync(target));
    }

    [Fact]
    public async Task A_client_that_hangs_up_leaves_no_copies()
    {
        var source = await DirectAsync(Owner);
        var target = await DirectAsync(Owner);
        var message = await SayAsync(source, Owner, "sent", files: await PngAsync(source));
        var before = await StateAsync(target);
        using var client = new CancellationTokenSource();
        var copied = new TaskCompletionSource();
        _intercept.Before = async (method, args) =>
        {
            if (method != nameof(IConversationStore.AcceptSubmissionAsync)) return;
            copied.SetResult();
            await Task.Delay(Timeout.Infinite, (CancellationToken)args[1]!);
        };

        var forward = ForwardAsync(Owner, source, message, target, ct: client.Token);
        await copied.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotEqual(before, await StateAsync(target));
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => forward);

        for (var i = 0; i < 100 && await StateAsync(target) != before; i++) await Task.Delay(50);
        Assert.Equal(before, await StateAsync(target));
    }

    // ───────────────────────────────────────────────────────── in a room

    [Fact]
    public async Task In_a_room_only_the_note_calls_an_agent_and_the_next_one_is_told_what_was_forwarded()
    {
        var source = await DirectAsync(Owner);
        var target = await RoomAsync([Owner, Ann], agents: ["agent1", "agent2"]);
        var message = await SayAsync(source, Owner, "@all and @agent1: look");

        Assert.Equal(HttpStatusCode.Created, (await ForwardAsync(Owner, source, message, target)).Status);
        Assert.Equal(HttpStatusCode.Created, (await ForwardAsync(Owner, source, message, target, "for everyone")).Status);
        Assert.Empty(await CommandsAsync(target));

        await ForwardAsync(Owner, source, message, target, "@agent2 what do you think?");
        var (agent, command) = Assert.Single(await CommandsAsync(target));
        Assert.Equal("agent2", agent);
        Assert.Equal("[Forwarded message from Name of p_owner:]\n> @all and @agent1: look\n\n@agent2 what do you think?", TextOf(command));

        // Those before it, as anyone asked now is given them.
        Assert.Equal(
            ["[Forwarded from Name of p_owner] @all and @agent1: look", "[Forwarded from Name of p_owner] for everyone\n\n@all and @agent1: look"],
            command.GetProperty("recentMessages").EnumerateArray().Select(m => m.GetProperty("text").GetString()));
    }

    // ───────────────────────────────────────────────────────── around the route

    /// <summary>The orchestrator's answers. The bearer is the person.</summary>
    private sealed class People : ISignInCheck
    {
        public ConcurrentDictionary<string, string[]> Agents { get; } = new();
        public HashSet<string> ChatOff { get; } = [];

        public static string NameOf(string person) => "Name of " + person;

        public Task<SignInAnswer> CheckAsync(PresentedCredential credential, string? agent, bool fresh, CancellationToken ct)
        {
            var person = credential.Authorization!["Bearer ".Length..];
            return Task.FromResult(new SignInAnswer(
                SignInOutcome.Signed,
                new AuthenticatedPrincipal(person, "d_" + person, "t_" + person, IsBrowser: false,
                    Role: person == Owner ? "owner" : "member", DisplayName: NameOf(person),
                    AllowedAgents: Agents.GetValueOrDefault(person, []).ToHashSet()),
                agent is null ? null : !ChatOff.Contains(agent)));
        }
    }

    private sealed class Phones : IChatReplyNotifier
    {
        public ConcurrentQueue<string> Told { get; } = new();

        public void Replied(string agent, string conversationId, ulong seq, string? principalId = null) =>
            Told.Enqueue($"{conversationId} from {agent}");

        public void RoomMessage(string roomId, ulong seq, string title, string actorName, IReadOnlyList<string> recipients) =>
            Told.Enqueue($"{roomId} from {actorName} to {string.Join(", ", recipients)}");
    }

    /// <summary>The real store, with a moment before and after each call for a test to act in.</summary>
    public class Interceptor : DispatchProxy
    {
        internal IConversationStore Real { get; set; } = null!;
        internal Func<string, object?[], Task>? Before { get; set; }
        internal Action<string, object?[], object?>? After { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (!typeof(Task).IsAssignableFrom(method!.ReturnType) || !method.ReturnType.IsGenericType)
                return method.Invoke(Real, args);
            return typeof(Interceptor).GetMethod(nameof(CallAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(this, [method, args]);
        }

        private async Task<T> CallAsync<T>(MethodInfo method, object?[] args)
        {
            if (Before is { } before) await before(method.Name, args);
            var result = await (Task<T>)method.Invoke(Real, args)!;
            After?.Invoke(method.Name, args, result);
            return result;
        }
    }

    private sealed class LogLines(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string category) => category.StartsWith("Microsoft.", StringComparison.Ordinal) ? NullLogger.Instance : this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            lines.Enqueue(format(state, error) + error);
        public void Dispose() { }
    }
}
