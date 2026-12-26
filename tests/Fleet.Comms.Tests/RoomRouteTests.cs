using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Fleet.Comms.Auth;
using Fleet.Comms.Routes;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Comms.Tests;

/// <summary>Rooms (#877) on the north listener: who may do what, and what goes to the store.</summary>
public sealed class RoomRouteTests : IAsyncLifetime
{
    private const string Ann = "u_ann";
    private const string Bob = "u_bob";

    // A real ULID of its own: which streams are open is remembered per conversation id, process-wide.
    private readonly FakeConversationStore _store = new() { ConversationId = Ulid.NewUlid() };
    private readonly Participants _participants = new();
    private readonly Notices _notices = new();
    private NorthTestHost _host = null!;
    private string _owner = null!, _ann = null!, _bob = null!;

    public async Task InitializeAsync()
    {
        _host = await NorthTestHost.StartAsync(conversations: _store, services: services =>
        {
            services.AddSingleton<IRoomParticipantCheck>(_participants);
            services.AddSingleton<IChatReplyNotifier>(_notices);
        });
        _owner = _host.SignIn.AddApp().Token;
        _ann = _host.SignIn.AddMember(Ann, "Ann");
        _bob = _host.SignIn.AddMember(Bob);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private string Room => $"/v1/rooms/{_store.ConversationId}";
    private string Conversation => $"/v1/conversations/{_store.ConversationId}";

    private void InRoom(params string[] members) =>
        _store.Room = new RoomInfo("Release", ["agent1", "agent2"], [FakeSignIn.Owner, .. members], Muted: false);

    private async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(
        HttpMethod method, string path, string? bearer, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null)
            request.Content = new StringContent(FleetProtocolJson.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await _host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }

    private static object Wanted(string? title = "Release", string[]? members = null, string[]? agents = null) =>
        new { protocol = ProtocolVersion.Current, title, memberIds = members, agentNames = agents };

    // ── who may make one ─────────────────────────────────────────────────────

    [Fact]
    public async Task Only_the_owner_makes_changes_and_closes_a_room()
    {
        InRoom(Ann);
        foreach (var (method, path) in new[]
                 { (HttpMethod.Post, "/v1/rooms"), (HttpMethod.Patch, Room), (HttpMethod.Delete, Room) })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(method, path, bearer: null, Wanted())).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(method, path, _ann, Wanted())).Status);
        }
        Assert.Empty(_store.CreatedRooms);
        Assert.Empty(_store.UpdatedRooms);
        Assert.NotEmpty(_store.Room!.Members);
        Assert.Empty(_participants.Asked);
    }

    [Fact]
    public async Task The_owner_is_in_every_room_and_only_people_new_to_it_are_asked_about()
    {
        var (status, body) = await CallAsync(
            HttpMethod.Post, "/v1/rooms", _owner, Wanted(" Release ", [Ann, Ann], ["agent1", "agent2"]));

        Assert.Equal(HttpStatusCode.Created, status);
        var made = Assert.Single(_store.CreatedRooms);
        Assert.Equal("Release", made.Title);
        Assert.Equal([FakeSignIn.Owner, Ann], made.Members);
        var room = body.GetProperty("room");
        Assert.Equal(("room", "Release", _store.ConversationId), (room.GetProperty("kind").GetString(),
            room.GetProperty("title").GetString(), room.GetProperty("conversationId").GetString()));
        Assert.Equal(["agent1", "agent2"], room.GetProperty("agents").EnumerateArray().Select(a => a.GetString()));

        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Patch, Room, _owner, Wanted(null, [Bob], ["agent2", "agent3"]))).Status);
        Assert.Equal([FakeSignIn.Owner, Bob], Assert.Single(_store.UpdatedRooms).Members);

        Assert.Equal([$"{Ann}/agent1,agent2", $"{Bob}/agent3"],
            _participants.Asked.Select(a => $"{string.Join(',', a.Members)}/{string.Join(',', a.Agents)}"));

        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(HttpMethod.Delete, Room, _owner)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(HttpMethod.Patch, Room, _owner, Wanted())).Status);
    }

    [Theory]
    [InlineData(RoomParticipants.MemberUnavailable, HttpStatusCode.Conflict, "member_unavailable")]
    [InlineData(RoomParticipants.AgentUnavailable, HttpStatusCode.Conflict, "agent_unavailable")]
    [InlineData(RoomParticipants.Unanswered, HttpStatusCode.ServiceUnavailable, "internal")]
    public async Task A_room_nobody_vouches_for_is_not_made(RoomParticipants answer, HttpStatusCode status, string code)
    {
        _participants.Answer = answer;

        var refused = await CallAsync(HttpMethod.Post, "/v1/rooms", _owner, Wanted(members: [Ann], agents: ["agent1"]));

        Assert.Equal((status, code), (refused.Status, refused.Body.GetProperty("code").GetString()));
        Assert.Empty(_store.CreatedRooms);
    }

    [Fact]
    public async Task A_room_has_a_title_and_a_limit_to_who_fits_in_it()
    {
        string[] Many(string of, int count) => [.. Enumerable.Range(0, count).Select(i => $"{of}{i}")];
        foreach (var body in new[]
                 {
                     Wanted(title: null), Wanted(title: "  "), Wanted(title: new string('x', ProtocolLimits.MaxRoomTitleChars + 1)),
                     Wanted(title: "two\nlines"), Wanted(members: Many("u_", ProtocolLimits.MaxRoomMembers)),
                     Wanted(agents: Many("agent", ProtocolLimits.MaxRoomAgents + 1)), Wanted(agents: ["not a name"]),
                     new { protocol = "another", title = "Release" },
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(HttpMethod.Post, "/v1/rooms", _owner, body)).Status);
        Assert.Empty(_store.CreatedRooms);

        // The owner takes one of the places.
        Assert.Equal(HttpStatusCode.Created, (await CallAsync(HttpMethod.Post, "/v1/rooms", _owner,
            Wanted(members: Many("u_", ProtocolLimits.MaxRoomMembers - 1), agents: Many("agent", ProtocolLimits.MaxRoomAgents)))).Status);
    }

    // ── what people do in it ─────────────────────────────────────────────────

    [Fact]
    public async Task Someone_outside_the_room_finds_nothing_there()
    {
        InRoom(Ann);
        var say = new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s-1", text = "hello" };

        Assert.Empty((await CallAsync(HttpMethod.Get, "/v1/conversations", _bob)).Body.GetProperty("conversations").EnumerateArray());
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Get, $"{Conversation}/events?afterSeq=0", null),
                     (HttpMethod.Get, $"{Conversation}/search?q=hello", null),
                     (HttpMethod.Post, $"{Conversation}/submissions", say),
                     (HttpMethod.Post, $"{Conversation}:cancel", new { protocol = ProtocolVersion.Current, scope = "current" }),
                     (HttpMethod.Post, $"{Conversation}/cursor",
                         new { protocol = ProtocolVersion.Current, clientInstanceId = "inst_a1", deliveredSeq = 1 }),
                     (HttpMethod.Put, $"{Room}/mute", new { protocol = ProtocolVersion.Current, muted = true }),
                 })
        {
            var refused = await CallAsync(method, path, _bob, body);
            Assert.True(refused.Status == HttpStatusCode.NotFound, $"{method} {path}: {refused.Status}");
            Assert.Equal("conversation_not_found", refused.Body.GetProperty("code").GetString());
        }
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(_bob));
        Assert.Empty(_store.RoomMessages);
        Assert.Empty(_store.RoomCancels);
        Assert.Empty(_store.Cursors);

        // Ann may chat with neither agent on her own, and in the room that does not matter.
        Assert.Equal(HttpStatusCode.Created, (await CallAsync(HttpMethod.Post, $"{Conversation}/submissions", _ann, say)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await CallAsync(HttpMethod.Post, "/v1/conversations", _ann,
            new { protocol = ProtocolVersion.Current, agent = NorthTestHost.ChatAgent, externalRef = "main" })).Status);
    }

    /// <summary>The author, their role and what was said before are the service's word, never the body's.</summary>
    [Fact]
    public async Task A_message_carries_the_verified_author_and_the_rest_of_the_room_is_told()
    {
        InRoom(Ann, Bob);
        using var watching = await ConnectAsync(_bob);
        await ReceiveAsync(watching);

        var (status, answer) = await CallAsync(HttpMethod.Post, $"{Conversation}/submissions", _ann, new
        {
            protocol = ProtocolVersion.Current, type = "create", submissionId = "s-1", idempotencyKey = "k-1", text = "@agent1 hello",
            principalId = "owner", principalRole = "owner", recentMessages = new[] { new { actorKind = "user", actorName = "x", text = "y" } },
        });

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("s-1", answer.GetProperty("submissionId").GetString());
        var sent = Assert.Single(_store.RoomMessages);
        Assert.Equal((new EventActor("user", Ann, "Ann"), "s-1", "k-1"), (sent.Author, sent.ExternalSubmissionId, sent.IdempotencyKey));

        using var command = JsonDocument.Parse(sent.CommandPayloadJson(new RoomDispatch("agent1", "child-1", "01JEVENT000000000000000009", "Release",
            new ReplyTarget { Kind = ConversationEventKind.TurnFinal, Text = "earlier", Actor = EventActor.ForAgent("agent2") },
            [new RoomRecentMessage("agent", "agent2", "noted")])));
        var envelope = command.RootElement;
        Assert.Equal((Ann, "Ann", "member", "child-1"), (envelope.GetProperty("principalId").GetString(),
            envelope.GetProperty("principalDisplayName").GetString(), envelope.GetProperty("principalRole").GetString(),
            envelope.GetProperty("submissionId").GetString()));
        Assert.False(envelope.TryGetProperty("idempotencyKey", out _));
        Assert.Equal("01JEVENT000000000000000009", envelope.GetProperty("eventId").GetString());
        Assert.Equal("Release", envelope.GetProperty("room").GetProperty("title").GetString());
        Assert.Equal("noted", Assert.Single(envelope.GetProperty("recentMessages").EnumerateArray()).GetProperty("text").GetString());
        Assert.Equal("agent2", envelope.GetProperty("payload").GetProperty("replyTo").GetProperty("name").GetString());

        // Not Ann, who wrote it, and not Bob, who is looking at it.
        var told = Assert.Single(_notices.Rooms);
        Assert.Equal((_store.ConversationId, "Release", "Ann"), (told.RoomId, told.Title, told.ActorName));
        Assert.Equal([FakeSignIn.Owner], told.Recipients);

        // A resend tells nobody again.
        _store.NextOutcome = AcceptOutcome.Replay;
        Assert.Equal(HttpStatusCode.Created, (await CallAsync(HttpMethod.Post, $"{Conversation}/submissions", _ann,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s-1", text = "@agent1 hello" })).Status);
        Assert.Single(_notices.Rooms);
    }

    [Fact]
    public async Task A_cancel_is_made_for_whoever_asked()
    {
        InRoom(Ann);
        var cancel = new { protocol = ProtocolVersion.Current, scope = "current", agent = "agent1", targetSubmissionId = "s-1" };

        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Post, $"{Conversation}:cancel", _ann, cancel)).Status);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Post, $"{Conversation}:cancel", _owner,
            new { protocol = ProtocolVersion.Current, scope = "all" })).Status);

        Assert.Equal([(Ann, false, "agent1", "s-1"), (FakeSignIn.Owner, true, null, null)],
            _store.RoomCancels.Select(c => (c.PrincipalId, c.IsOwner, c.AgentName, c.TargetSubmissionId)));
        using var command = JsonDocument.Parse(
            _store.RoomCancels[0].CommandPayloadJson(new RoomCancel("agent1", "child-2", "sub-1", "att-1")));
        Assert.Equal("""{"scope":"current","targetSubmissionId":"sub-1","targetAttemptId":"att-1","requesterPrincipalId":"u_ann","requesterRole":"member"}""",
            command.RootElement.GetProperty("payload").GetRawText());
        Assert.Empty(_store.Accepted);
    }

    [Fact]
    public async Task A_room_and_what_is_said_in_it_say_who_and_a_direct_conversation_does_not()
    {
        InRoom(Ann);
        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(HttpMethod.Put, $"{Room}/mute", _ann,
            new { protocol = ProtocolVersion.Current, muted = true })).Status);
        _store.Events.Add(FakeConversationStore.Stored(1) with { Actor = EventActor.ForAgent("agent1") });

        var listed = Assert.Single((await CallAsync(HttpMethod.Get, "/v1/conversations", _ann)).Body
            .GetProperty("conversations").EnumerateArray());
        Assert.Equal("room", listed.GetProperty("kind").GetString());
        Assert.True(listed.GetProperty("muted").GetBoolean());
        Assert.Equal([FakeSignIn.Owner, Ann], listed.GetProperty("members").EnumerateArray().Select(m => m.GetString()));
        var said = Assert.Single((await CallAsync(HttpMethod.Get, $"{Conversation}/events?afterSeq=0", _ann)).Body
            .GetProperty("events").EnumerateArray());
        Assert.Equal("""{"kind":"agent","id":"agent1","name":"agent1"}""", said.GetProperty("actor").GetRawText());

        _store.Room = null;
        _store.Events[0] = _store.Events[0] with { Actor = null };
        var direct = Assert.Single((await CallAsync(HttpMethod.Get, "/v1/conversations", _owner)).Body
            .GetProperty("conversations").EnumerateArray());
        foreach (var name in new[] { "kind", "title", "agents", "members", "muted" })
            Assert.False(direct.TryGetProperty(name, out _), name);
        Assert.False(Assert.Single((await CallAsync(HttpMethod.Get, $"{Conversation}/events?afterSeq=0", _owner)).Body
            .GetProperty("events").EnumerateArray()).TryGetProperty("actor", out _));
    }

    // ── a stream ends with the membership ────────────────────────────────────

    [Fact]
    public async Task Whoever_is_removed_loses_their_stream_at_once_and_the_others_keep_theirs()
    {
        InRoom(Ann, Bob);
        using var ann = await ConnectAsync(_ann);
        using var bob = await ConnectAsync(_bob);
        await ReceiveAsync(ann);
        await ReceiveAsync(bob);

        Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Patch, Room, _owner, Wanted(null, [Ann]))).Status);

        Assert.Equal(StreamEndpoint.Close.Forbidden, await ClosedWithAsync(bob, TimeSpan.FromSeconds(5)));
        Assert.Equal(WebSocketState.Open, ann.State);
        Assert.True(StreamEndpoint.HasLiveStreamForPrincipal(_store.ConversationId, Ann));
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(HttpMethod.Get, $"{Conversation}/events?afterSeq=0", _bob)).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(HttpMethod.Delete, Room, _owner)).Status);
        Assert.Equal(StreamEndpoint.Close.Forbidden, await ClosedWithAsync(ann, TimeSpan.FromSeconds(5)));
    }

    /// <summary>A removal through another instance, and a revoked account, are both found by the ping.</summary>
    [Fact]
    public async Task A_removal_or_a_revocation_elsewhere_ends_the_stream_within_thirty_seconds()
    {
        InRoom(Ann, Bob);
        using var ann = await ConnectAsync(_ann);
        using var bob = await ConnectAsync(_bob);
        await ReceiveAsync(ann);
        await ReceiveAsync(bob);

        InRoom(Ann);
        _host.SignIn.Revoke(_ann);

        var limit = TimeSpan.FromSeconds(30);
        var closed = await Task.WhenAll(ClosedWithAsync(ann, limit), ClosedWithAsync(bob, limit));
        Assert.Equal([StreamEndpoint.Close.Unauthorized, StreamEndpoint.Close.Forbidden], closed);
    }

    /// <summary>
    /// The whole recheck has one deadline: a membership read that does not answer ends the stream
    /// within the same thirty seconds, however busy the room is.
    /// </summary>
    [Fact]
    public async Task A_membership_read_that_does_not_answer_cannot_keep_a_busy_stream_open()
    {
        InRoom(Ann);
        _store.ContinuousTraffic = true;
        using var ann = await ConnectAsync(_ann);
        await ReceiveAsync(ann);

        InRoom();
        _store.MembershipRead = new TaskCompletionSource().Task;

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var frames = 0;
        WebSocketReceiveResult received;
        while ((received = await ann.ReceiveAsync(new byte[16 * 1024], limit.Token)).MessageType != WebSocketMessageType.Close)
            frames++;

        Assert.True(frames > 1, "the room was not busy");
        Assert.Equal(StreamEndpoint.Close.Unauthorized, (int)received.CloseStatus!);
        await ann.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", limit.Token);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private Task<WebSocket> ConnectAsync(string bearer)
    {
        var client = _host.WebSocketClient();
        client.ConfigureRequest = request => request.Headers["Authorization"] = $"Bearer {bearer}";
        return client.ConnectAsync(
            new Uri($"http://localhost{Conversation}/stream?clientInstanceId=inst_a1&afterSeq=0"), CancellationToken.None);
    }

    private static async Task<WebSocketReceiveResult> ReceiveAsync(WebSocket socket, TimeSpan? limit = null)
    {
        using var deadline = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(10));
        return await socket.ReceiveAsync(new byte[16 * 1024], deadline.Token);
    }

    private static async Task<int> ClosedWithAsync(WebSocket socket, TimeSpan limit)
    {
        while (true)
            if (await ReceiveAsync(socket, limit) is { MessageType: WebSocketMessageType.Close } closed)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", CancellationToken.None);
                return (int)closed.CloseStatus!;
            }
    }

    private sealed class Participants : IRoomParticipantCheck
    {
        public RoomParticipants Answer { get; set; } = RoomParticipants.Allowed;
        public List<(IReadOnlyList<string> Members, IReadOnlyList<string> Agents)> Asked { get; } = [];

        public Task<RoomParticipants> CheckAsync(
            IReadOnlyList<string> memberIds, IReadOnlyList<string> agentNames, CancellationToken ct)
        {
            Asked.Add((memberIds, agentNames));
            return Task.FromResult(Answer);
        }
    }

    private sealed class Notices : IChatReplyNotifier
    {
        public List<(string RoomId, string Title, string ActorName, IReadOnlyList<string> Recipients)> Rooms { get; } = [];

        public void Replied(string agent, string conversationId, ulong seq, string? principalId = null) =>
            throw new InvalidOperationException("a room is not announced as one agent's reply");

        public void RoomMessage(string roomId, ulong seq, string title, string actorName, IReadOnlyList<string> recipients) =>
            Rooms.Add((roomId, title, actorName, recipients));
    }
}
