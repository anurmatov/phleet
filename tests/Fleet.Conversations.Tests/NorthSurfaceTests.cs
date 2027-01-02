using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Fleet.Comms;
using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleet.Conversations.Tests;

/// <summary>
/// The north surface against the REAL store, for the two things a substitute cannot answer.
/// </summary>
/// <remarks>
/// <para>
/// <c>Fleet.Comms.Tests</c> drives these routes against a fake, which is right for questions about
/// statuses and bodies. It is wrong for anything where the database is the authority — the width of
/// a column, or the value of a conversation's head — because a fake returns whatever it was told to
/// and agrees with itself.
/// </para>
/// <para>
/// So this class is small on purpose: only the cases where the store is the thing being asked.
/// </para>
/// </remarks>
[Collection("mysql")]
public sealed class NorthSurfaceTests(MySqlFixture fixture)
{
    /// <summary>
    /// <c>hello</c> carries the conversation's REAL head, on a conversation with several events and
    /// a floor that is not 1.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The values were derived rather than read: <c>nextSeq</c> was the probe page's last seq plus
    /// one, and <c>retainedFloorSeq</c> was whatever the gap payload carried — which is <c>null</c>
    /// whenever no gap was produced, so the frame reported a floor of <b>0</b>, a position that does
    /// not exist.
    /// </para>
    /// <para>
    /// Both defaults are invisible on a fresh conversation, where the floor really is 1 and the
    /// probe page really is the tail. This test seeds several events and then advances the floor by
    /// collecting some, so a derived value and a read value are different numbers.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Hello_carries_the_conversations_real_next_seq_and_retained_floor()
    {
        var store = fixture.CreateStore();

        var conversation = await store.OpenConversationAsync(new OpenConversationRequest
        {
            ChannelId = "client",
            ExternalRef = "conv-" + Ulid.NewUlid(),
            PrincipalId = OwnerPrincipal, AgentName = SouthTestHost.Agent,
        });

        var epoch = Ulid.NewUlid();

        for (ulong ordinal = 1; ordinal <= 6; ordinal++)
        {
            await store.AppendBatchAsync(new AppendBatchRequest
            {
                ConversationId = conversation.ConversationId,
                Epoch = epoch,
                Events =
                [
                    new StagedEvent
                    {
                        Event = new EventDescriptor
                        {
                            Kind = ConversationEventKind.TurnNotice,
                            EventId = Ulid.NewUlid(),
                            PayloadJson = """{"text":"x"}""",
                        },
                        Ordinal = ordinal,
                        RetentionClass = EventRetentionClass.Durable,
                    },
                ],
            });
        }

        // Age the first three past the durable horizon and collect them, so the floor moves off 1.
        await fixture.ExecuteAsync($"""
            UPDATE conversation_events
               SET emitted_at = DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 400 DAY)
             WHERE conversation_id = '{conversation.ConversationId}' AND seq <= 3
            """);

        await new GarbageCollector(fixture.ConnectionString, fixture.Options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GarbageCollector>.Instance)
            .SweepOnceAsync();

        var expectedNextSeq = ulong.Parse(await fixture.ScalarRowAsync(
            $"SELECT next_seq FROM conversations WHERE id = '{conversation.ConversationId}'"));
        var expectedFloor = ulong.Parse(await fixture.ScalarRowAsync(
            $"SELECT retained_floor_seq FROM conversations WHERE id = '{conversation.ConversationId}'"));

        // The staging is only meaningful if the two are not the values a derived implementation
        // would have produced. Asserted, so this test cannot quietly stop testing anything.
        Assert.True(expectedNextSeq > 1, "the conversation should have advanced past its first seq");
        Assert.True(expectedFloor > 1, "the floor should have moved off its default");

        await using var host = await NorthHost.StartAsync(store);
        var token = await host.EnrolledTokenAsync();

        using var socket = await host.StreamAsync(conversation.ConversationId, token);

        var buffer = new byte[16 * 1024];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = await socket.ReceiveAsync(buffer, deadline.Token);

        var hello = FleetProtocolJson.Deserialize<StreamHello>(
            Encoding.UTF8.GetString(buffer, 0, received.Count));

        Assert.NotNull(hello);
        Assert.Equal(expectedNextSeq, hello!.NextSeq);
        Assert.Equal(expectedFloor, hello.RetainedFloorSeq);
    }

    /// <summary>
    /// A message the agent sends first (#868), over HTTP on both sides: it reaches the stream that is
    /// already open, it is the thread's preview in the list, and the phone is told all the same.
    /// </summary>
    [Fact]
    public async Task A_message_the_agent_sends_first_reaches_an_open_stream_the_list_and_the_phone()
    {
        var store = fixture.CreateStore();
        var agent = "agent-" + Ulid.NewUlid();
        var conversation = await store.OpenConversationAsync(new OpenConversationRequest
        {
            ChannelId = "client", ExternalRef = "main", PrincipalId = OwnerPrincipal, AgentName = agent,
        });

        await using var north = await NorthHost.StartAsync(store);
        var token = await north.EnrolledTokenAsync();
        using var socket = await north.StreamAsync(conversation.ConversationId, token);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[16 * 1024];
        await socket.ReceiveAsync(buffer, deadline.Token); // hello

        var phone = new RecordingPhone();
        await using var south = await SouthTestHost.StartAsync(store, phone, new OwnerOnly());
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "send_to_owner", arguments = new { text = "the build is green" } },
            }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", JournalTokens.Mint(
            JournalTokens.ParseKeys(SouthTestHost.Key)[0], Fleet.Shared.SignIn.SendTokenPurpose, agent));
        var answered = await south.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);

        ConversationEvent received;
        do
        {
            var frame = await socket.ReceiveAsync(buffer, deadline.Token);
            received = FleetProtocolJson.Deserialize<ConversationEvent>(Encoding.UTF8.GetString(buffer, 0, frame.Count))!;
        }
        while (received.Kind != ConversationEventKind.TurnRecoveredAnswer);

        var payload = received.PayloadAs<TurnRecoveredAnswerPayload>()!;
        Assert.Equal("the build is green", payload.Text);
        Assert.True(payload.Proactive);
        Assert.Contains(received.EventId, await answered.Content.ReadAsStringAsync());

        var list = await (await north.GetAsync("/v1/conversations", token)).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var listed = Assert.Single(list.GetProperty("conversations").EnumerateArray(),
            c => c.GetProperty("conversationId").GetString() == conversation.ConversationId);
        Assert.Contains("the build is green", listed.GetProperty("lastMessage").GetRawText());

        Assert.Equal((agent, conversation.ConversationId, OwnerPrincipal), Assert.Single(phone.Told));
    }

    private sealed class OwnerOnly : ISendTargetCheck
    {
        public Task<SendTarget> CheckAsync(string agent, string tool, string? userId, CancellationToken ct) =>
            Task.FromResult(new SendTarget(OwnerPrincipal, null));
    }

    private sealed class RecordingPhone : IChatReplyNotifier
    {
        public List<(string Agent, string ConversationId, string? PrincipalId)> Told { get; } = [];

        public void Replied(string agent, string conversationId, ulong seq, string? principalId = null) =>
            Told.Add((agent, conversationId, principalId));

        public List<(string RoomId, ulong Seq, string Title, string ActorName, IReadOnlyList<string> Recipients)> Rooms { get; } = [];

        public void RoomMessage(string roomId, ulong seq, string title, string actorName, IReadOnlyList<string> recipients) =>
            Rooms.Add((roomId, seq, title, actorName, recipients));
    }

    /// <summary>
    /// A 128-character <c>submissionId</c> — the maximum the server publishes — is accepted and
    /// stored whole.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The validator has always allowed 128, and <c>GET /v1/session</c> advertises exactly that, but
    /// <c>submissions.external_ref</c> was <c>CHAR(32)</c>. Every identifier between 33 and 128
    /// characters therefore passed validation and then failed at the database — as a <c>503</c>
    /// under a strict SQL mode, telling the client to retry something that could never succeed, or
    /// as a silent truncation under a non-strict one, which collides two submissions that differ
    /// only after the 32nd character.
    /// </para>
    /// <para>
    /// Against the real store, because a fake stores whatever it is handed and the column is the
    /// whole question. The stored value is read back and compared in full: a length assertion alone
    /// would pass against a column that padded it.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task A_submission_id_at_the_published_maximum_is_accepted_and_stored_whole()
    {
        var store = fixture.CreateStore();

        var conversation = await store.OpenConversationAsync(new OpenConversationRequest
        {
            ChannelId = "client",
            ExternalRef = "conv-" + Ulid.NewUlid(),
            PrincipalId = OwnerPrincipal, AgentName = SouthTestHost.Agent,
        });

        // Exactly the bound `GET /v1/session` publishes, and deliberately distinct after the 32nd
        // character — the prefix alone would collide under the old column.
        var submissionId = new string('a', 32) + new string('b', CommsLimits.IdentifierMaxLength - 32);
        Assert.Equal(CommsLimits.IdentifierMaxLength, submissionId.Length);

        await using var host = await NorthHost.StartAsync(store);
        var token = await host.EnrolledTokenAsync();

        var response = await host.PostAsync(
            $"/v1/conversations/{conversation.ConversationId}/submissions", token,
            new
            {
                protocol = ProtocolVersion.Current,
                type = "create",
                submissionId,
                text = "hello",
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var stored = await fixture.ScalarRowAsync(
            $"SELECT external_ref FROM submissions WHERE conversation_id = '{conversation.ConversationId}'");

        Assert.Equal(submissionId, stored);

        // And a second submission sharing the first 32 characters is a DIFFERENT submission rather
        // than a unique-key collision — which is what truncation would have made it.
        var sibling = new string('a', 32) + new string('c', CommsLimits.IdentifierMaxLength - 32);

        var second = await host.PostAsync(
            $"/v1/conversations/{conversation.ConversationId}/submissions", token,
            new
            {
                protocol = ProtocolVersion.Current,
                type = "create",
                submissionId = sibling,
                text = "hello again",
            });

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        Assert.Equal("2", await fixture.ScalarRowAsync(
            $"SELECT COUNT(*) FROM submissions WHERE conversation_id = '{conversation.ConversationId}'"));
    }

    /// <summary>
    /// #305. A client that kept nothing locally and catches up from its cursor gets its OWN
    /// messages back, in the server's order, through the real routes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the reported defect, end to end: the owner relaunched the client and every reply was
    /// still there while everything he had sent was gone. Nothing here persists a sent message —
    /// the text is POSTed and then only ever read back out of <c>GET …/events</c>, which is what
    /// makes the assertion about the server's transcript rather than about a local echo.
    /// </para>
    /// <para>
    /// Over HTTP and against the real store, because the two halves that could each be wrong alone
    /// are the route (does it forward the text at all?) and the store (does the entry land where
    /// the response said it would?). A fake answers the first and agrees with itself on the second.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Catching_up_from_a_cursor_returns_the_clients_own_messages_in_order()
    {
        var store = fixture.CreateStore();

        var conversation = await store.OpenConversationAsync(new OpenConversationRequest
        {
            ChannelId = "client",
            ExternalRef = "conv-" + Ulid.NewUlid(),
            PrincipalId = OwnerPrincipal, AgentName = SouthTestHost.Agent,
        });

        await using var host = await NorthHost.StartAsync(store);
        var token = await host.EnrolledTokenAsync();

        async Task<ulong> SubmitAsync(string text)
        {
            var response = await host.PostAsync(
                $"/v1/conversations/{conversation.ConversationId}/submissions", token,
                new
                {
                    protocol = ProtocolVersion.Current,
                    type = "create",
                    submissionId = Guid.NewGuid().ToString("n"),
                    text,
                });

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            var accepted = await response.Content.ReadFromJsonAsync<AcceptedSubmission>(
                FleetProtocolJson.Options);

            return accepted!.AcceptedSeq;
        }

        var firstSeq = await SubmitAsync("what is open?");
        await SubmitAsync("and what closed yesterday?");

        // The relaunch. The whole conversation is replayed from the floor the FIRST submission
        // reported, using the documented `afterSeq = acceptedSeq - 1` arithmetic and nothing else.
        var page = await host.GetAsync(
            $"/v1/conversations/{conversation.ConversationId}/events?afterSeq={firstSeq - 1}", token);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        var body = await page.Content.ReadFromJsonAsync<CatchUpPage>(FleetProtocolJson.Options);

        Assert.NotNull(body);

        var sent = body!.Events
            .Where(e => e.Kind == ConversationEventKind.SubmissionText)
            .Select(e => e.PayloadAs<SubmissionTextPayload>()!.Text)
            .ToArray();

        Assert.Equal(["what is open?", "and what closed yesterday?"], sent);

        // Ordered by the SERVER's sequence, not by arrival or by a client clock — which is the
        // reason this is one log rather than a client-side merge of two sources.
        var seqs = body.Events
            .Where(e => e.Kind == ConversationEventKind.SubmissionText)
            .Select(e => e.Seq)
            .ToArray();

        Assert.Equal((long)firstSeq, seqs[0]);
        Assert.True(seqs[1] > seqs[0]);
    }

    /// <summary>
    /// Whose picture a room shows (#878), by the real membership tables. The service behind the route
    /// has one for everybody, so every <c>404</c> here is the room's own answer.
    /// </summary>
    [Fact]
    public async Task A_room_shows_the_pictures_of_those_in_it_now_and_nobody_elses()
    {
        var store = fixture.CreateStore();
        Task<string> RoomAsync(string[] members, params string[] agents) => store.CreateRoomAsync(
            new CreateRoomRequest { ChannelId = "client", Title = "Release", Members = members, Agents = agents });
        var room = await RoomAsync([OwnerPrincipal, "p_ann"], "agent1");
        var other = await RoomAsync(["p_ann", "p_bob"], "agent2");

        await using var host = await NorthHost.StartAsync(store);
        var token = await host.EnrolledTokenAsync();
        async Task AssertAsync(HttpStatusCode expected, string id, params string[] actors)
        {
            foreach (var actor in actors)
                Assert.Equal((actor, expected),
                    (actor, (await host.GetAsync($"/v1/conversations/{id}/avatars/{actor}", token)).StatusCode));
        }

        await AssertAsync(HttpStatusCode.OK, room, $"user/{OwnerPrincipal}", "user/p_ann", "agent/agent1");
        await AssertAsync(HttpStatusCode.NotFound, room, "user/p_bob", "agent/agent2", "user/P_ANN", "user/agent1", "agent/p_ann",
            "user/p_ann%20", "user/p_%C3%A4nn", "room/p_ann");
        await AssertAsync(HttpStatusCode.NotFound, "%C3%A4", "user/p_ann");
        await AssertAsync(HttpStatusCode.NotFound, other, "user/p_ann", "user/p_bob", "agent/agent2");

        await store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = room, Members = [OwnerPrincipal], Agents = [] });
        await AssertAsync(HttpStatusCode.NotFound, room, "user/p_ann", "agent/agent1");
        await AssertAsync(HttpStatusCode.OK, room, $"user/{OwnerPrincipal}");

        await store.CloseRoomAsync(room);
        await AssertAsync(HttpStatusCode.NotFound, room, $"user/{OwnerPrincipal}");
    }

    /// <summary>
    /// The owner and agent1 are out in the same change that brings Bob and agent2 in, over and over,
    /// while the owner asks for those two. They are never in the room together, so no moment allows it:
    /// only an answer put together from before a change and after it would.
    /// </summary>
    [Fact]
    public async Task Whoever_left_is_not_shown_who_took_their_place_while_the_room_changes()
    {
        var store = fixture.CreateStore();
        var room = await store.CreateRoomAsync(new CreateRoomRequest
        {
            ChannelId = "client", Title = "Release", Members = [OwnerPrincipal, "p_ann"], Agents = ["agent1"],
        });
        var fetched = new ConcurrentQueue<string>();
        await using var host = await NorthHost.StartAsync(store, EveryoneHasAPicture.Client(fetched));
        var token = await host.EnrolledTokenAsync();

        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var enoughChanges = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = 0;
        var changing = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await store.UpdateRoomAsync(changes % 2 == 0
                    ? new UpdateRoomRequest { RoomId = room, Members = ["p_ann", "p_bob"], Agents = ["agent2"] }
                    : new UpdateRoomRequest { RoomId = room, Members = [OwnerPrincipal, "p_ann"], Agents = ["agent1"] }, deadline.Token);
                if (++changes == 11) enoughChanges.SetResult();
            }
        });

        var answers = new List<HttpStatusCode>();
        try
        {
            // Keep requests on both sides of the change threshold without exceeding the route limit.
            for (var i = 0; i < 140; i++)
            {
                if (i == 70) await enoughChanges.Task.WaitAsync(deadline.Token);
                foreach (var actor in new[] { "user/p_bob", "agent/agent2" })
                    answers.Add((await host.GetAsync($"/v1/conversations/{room}/avatars/{actor}", token)).StatusCode);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await changing;
        }

        Assert.True(changes > 10, $"the room changed only {changes} times");
        Assert.All(answers, status => Assert.Equal(HttpStatusCode.NotFound, status));
        Assert.Empty(fetched);
    }

    private sealed record AcceptedSubmission(string SubmissionId, ulong AcceptedSeq);

    private sealed record CatchUpPage(IReadOnlyList<ConversationEvent> Events);

    private const string OwnerPrincipal = "p_owner";

    /// <summary>
    /// The north application over <see cref="TestServer"/>, wired to a REAL conversation store.
    /// </summary>
    /// <remarks>
    /// Built through <see cref="CommsApp.BuildNorthApp"/>, the composition <c>Program</c> runs. The
    /// sign-in check is a fixed one — these tests are not about sign-in, only about
    /// getting a valid credential in hand.
    /// </remarks>
    private sealed class NorthHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private NorthHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<NorthHost> StartAsync(IConversationStore store, AvatarClient? pictures = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();

            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Enabling is a CONFIGURATION fact; the substitute below is what is actually used.
                ["Comms:ConversationConnectionString"] = "Server=unused-by-this-test;",
            });

            builder.Services.AddSingleton(store);

            // Sign-in is the orchestrator's (#530). These tests are about the conversation store
            // behind the routes, so the question "who is this caller?" gets a fixed answer.
            builder.Services.AddSingleton<ISignInCheck>(new OneDeviceSignIn());
            builder.Services.AddSingleton(pictures ?? EveryoneHasAPicture.Client());

            var app = CommsApp.BuildNorthApp(builder);
            await app.StartAsync();

            return new NorthHost(app, app.GetTestClient());
        }

        public Task<string> EnrolledTokenAsync() => Task.FromResult(OneDeviceSignIn.Token);

        public Task<HttpResponseMessage> PostAsync(string path, string token, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(
                    FleetProtocolJson.Serialize(body), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request);
        }

        public Task<HttpResponseMessage> GetAsync(string path, string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request);
        }

        public Task<System.Net.WebSockets.WebSocket> StreamAsync(string conversationId, string token)
        {
            var client = _app.GetTestServer().CreateWebSocketClient();
            client.ConfigureRequest = request =>
                request.Headers["Authorization"] = $"Bearer {token}";

            return client.ConnectAsync(
                new Uri($"http://localhost/v1/conversations/{conversationId}/stream"
                    + "?clientInstanceId=inst_a1"),
                CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

    }

    /// <summary>One signed-in app for <see cref="OwnerPrincipal"/>; every agent accepts chat.</summary>
    private sealed class OneDeviceSignIn : ISignInCheck
    {
        public const string Token = "north-suite-access-token";

        public Task<SignInAnswer> CheckAsync(
            PresentedCredential credential, string? agent, bool fresh, CancellationToken ct) =>
            Task.FromResult(credential.Authorization == $"Bearer {Token}"
                ? new SignInAnswer(
                    SignInOutcome.Signed,
                    new AuthenticatedPrincipal(OwnerPrincipal, "d_1", "t_1", IsBrowser: false),
                    agent is null ? null : true)
                : SignInAnswer.Refused);
    }
}

/// <summary>An orchestrator that has a picture for whomever it is asked about.</summary>
/// <param name="fetched">Is told which picture was asked for, when somebody wants to know.</param>
internal sealed class EveryoneHasAPicture(ConcurrentQueue<string>? fetched = null) : HttpMessageHandler
{
    public static AvatarClient Client(ConcurrentQueue<string>? fetched = null) => new(
        new HttpClient(new EveryoneHasAPicture(fetched)), "http://localhost", new byte[32],
        Microsoft.Extensions.Logging.Abstractions.NullLogger<AvatarClient>.Instance);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.AbsolutePath == Fleet.Shared.Avatars.InternalPath)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { users = new { }, agents = new { } }) });

        fetched?.Enqueue(request.RequestUri.AbsolutePath);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        response.Headers.ETag = new EntityTagHeaderValue($"\"{new string('a', 64)}\"");
        return Task.FromResult(response);
    }
}
