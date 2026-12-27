using System.Text.Json.Nodes;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;

namespace Fleet.Conversations.Tests;

/// <summary>Rooms (#877) in the store, against a real MySQL.</summary>
[Collection("mysql")]
public sealed class RoomStoreTests(MySqlFixture fixture) : IAsyncLifetime
{
    private const string Owner = "p_owner";
    private const string Ann = "p_ann";
    private const string Bob = "p_bob";

    private readonly MySqlConversationStore _store = fixture.CreateStore();

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// Nothing here is published, and other classes drain one batch of the same outboxes and expect
    /// their own rows in it.
    /// </summary>
    public async Task DisposeAsync()
    {
        foreach (var outbox in new[] { "event_outbox", "command_outbox" })
            await fixture.ExecuteAsync(
                $"UPDATE {outbox} o JOIN conversations c ON c.id = o.conversation_id SET o.state = 'published' WHERE c.kind = 'room'");
    }

    /// <summary>What each command carried, by the id the service gave it.</summary>
    private readonly List<RoomDispatch> _sent = [];
    private readonly List<RoomCancel> _cancels = [];

    private Task<string> CreateAsync(string[]? agents = null, string[]? members = null) =>
        _store.CreateRoomAsync(new CreateRoomRequest
        {
            ChannelId = "client", Title = "Release",
            Members = members ?? [Owner, Ann, Bob], Agents = agents ?? ["agent1", "agent2"],
        });

    private Task<AcceptSubmissionResult> SayAsync(
        string room, string text, string by = Ann, string? id = null, string? key = null, string? replyTo = null,
        IReadOnlyList<string>? attachments = null) =>
        _store.AcceptRoomMessageAsync(new AcceptRoomMessageRequest
        {
            RoomId = room, Author = new EventActor(EventActor.User, by, "Name of " + by),
            ExternalSubmissionId = id ?? Guid.NewGuid().ToString("n"), IdempotencyKey = key,
            PayloadFingerprint = PayloadFingerprint.Compute(text, replyTo, room),
            Text = text, ReplyToEventId = replyTo, AttachmentIds = attachments,
            CommandKind = ConversationEventKind.SubmissionCreate,
            CommandPayloadJson = dispatch =>
            {
                _sent.Add(dispatch);
                return """{"kind":"submission.create"}""";
            },
        });

    private Task<int> CancelAsync(string room, string by, bool owner = false, string? agent = null, string? target = null) =>
        _store.CancelRoomTurnsAsync(new CancelRoomTurnsRequest
        {
            RoomId = room, PrincipalId = by, IsOwner = owner, AgentName = agent, TargetSubmissionId = target,
            PayloadFingerprint = PayloadFingerprint.Compute("current", null, room),
            CommandPayloadJson = cancel =>
            {
                _cancels.Add(cancel);
                return """{"kind":"submission.cancel"}""";
            },
        });

    private async Task<IReadOnlyList<StoredEvent>> EventsAsync(string room, string as_ = Owner) =>
        (await _store.ReadAsync(new ReadConversationRequest
        {
            ConversationId = room, PrincipalId = as_, AfterSeq = 0, Limit = 200,
        })).Events;

    private Task<string> CountAsync(string table, string room) =>
        fixture.ScalarRowAsync($"SELECT COUNT(*) FROM {table} WHERE conversation_id = '{room}'");

    /// <summary>The command last sent to an agent in a room.</summary>
    private Task<string> MessageIdAsync(string room, string agent) => fixture.ScalarRowAsync(
        $"SELECT message_id FROM command_outbox WHERE conversation_id = '{room}' AND target_agent = '{agent}' ORDER BY id DESC LIMIT 1");

    private sealed record Turn(string Room, string Agent, string MessageId, string SubmissionId, string AttemptId, string Epoch)
    {
        public ulong Ordinal { get; set; }
    }

    private async Task<Turn> ClaimAsync(string room, string agent, string? epoch = null, ulong ordinal = 0)
    {
        var messageId = await MessageIdAsync(room, agent);
        var claim = await _store.ClaimDeliveryAsync(new ClaimDeliveryRequest { MessageId = messageId, Owner = agent });
        Assert.Equal(ClaimOutcome.Claimed, claim.Outcome);
        return new Turn(room, agent, messageId, claim.SubmissionId!, claim.AttemptId!, epoch ?? Ulid.NewUlid()) { Ordinal = ordinal };
    }

    private async Task DisposeAsync(Turn turn, SubmissionDisposition disposition) =>
        await _store.RecordDispositionAsync(new RecordDispositionRequest
        {
            MessageId = turn.MessageId, SubmissionId = turn.SubmissionId, AttemptId = turn.AttemptId,
            Disposition = disposition, Epoch = turn.Epoch, Ordinal = ++turn.Ordinal, Owner = turn.Agent,
        });

    private async Task<Turn> RunAsync(string room, string agent)
    {
        var turn = await ClaimAsync(room, agent);
        await DisposeAsync(turn, SubmissionDisposition.Ran);
        await StartAsync(turn);
        return turn;
    }

    private Task<StartTurnResult> StartAsync(Turn turn, params string[] merged) =>
        _store.StartTurnAsync(new StartTurnRequest
        {
            AttemptId = turn.AttemptId, TurnId = "turn-" + turn.AttemptId, Epoch = turn.Epoch, Ordinal = ++turn.Ordinal,
            MergedSubmissionIds = merged,
        });

    /// <summary>A message to agent1 that it takes while it runs <paramref name="host"/>.</summary>
    private async Task<Turn> JoinAsync(Turn host, string by, SubmissionDisposition disposition)
    {
        await SayAsync(host.Room, "@agent1 and this", by: by);
        var joined = await ClaimAsync(host.Room, "agent1", host.Epoch, host.Ordinal);
        await DisposeAsync(joined, disposition);
        host.Ordinal = joined.Ordinal;
        return joined;
    }

    /// <summary>Each event of a room as its kind and the authors it names, if any.</summary>
    private async Task<string[]> AuthorsAsync(string room) =>
        [.. (await EventsAsync(room)).Select(e =>
            $"{e.Kind}:{(e.PayloadJson is null ? null : JsonNode.Parse(e.PayloadJson)?["authorPrincipalIds"])?.ToJsonString()}")];

    private Task<AppendBatchResult> AppendAsync(Turn turn, string kind = ConversationEventKind.TurnProgress) =>
        _store.AppendBatchAsync(new AppendBatchRequest
        {
            ConversationId = turn.Room, AgentName = turn.Agent, Epoch = turn.Epoch,
            Events =
            [
                new StagedEvent
                {
                    Event = new EventDescriptor
                    {
                        EventId = Ulid.NewUlid(), Kind = kind, PayloadJson = "{}",
                    },
                    Ordinal = ++turn.Ordinal, SubmissionId = turn.SubmissionId, AttemptId = turn.AttemptId,
                    RetentionClass = EventRetentionClass.Ephemeral,
                },
            ],
        });

    private Task<CommitTerminalResult> CommitAsync(Turn turn, string text, string? replyTo = null) =>
        _store.CommitTerminalAsync(new CommitTerminalRequest
        {
            AttemptId = turn.AttemptId, Epoch = turn.Epoch, Ordinal = ++turn.Ordinal,
            TerminalEvent = new EventDescriptor
            {
                EventId = Ulid.NewUlid(), Kind = ConversationEventKind.TurnFinal,
                PayloadJson = FleetProtocolJson.Serialize(new TurnFinalPayload
                {
                    Text = text, Completion = TurnCompletion.Completed, IsPartial = false, Truncated = false,
                    MergedSubmissionIds = [], ReplyToEventId = replyTo,
                }),
            },
        });

    // ───────────────────────────────────────────────────────── who is in it

    [Fact]
    public async Task A_room_is_listed_and_readable_for_the_people_in_it_and_nobody_else()
    {
        var room = await CreateAsync(members: [Owner, Ann]);
        await SayAsync(room, "hello");

        foreach (var member in new[] { Owner, Ann })
        {
            var listed = (await _store.ListConversationsAsync("client", member, 200)).Single(c => c.ConversationId == room);
            Assert.Equal("Release", listed.Room!.Title);
            Assert.Equal(["agent1", "agent2"], listed.Room.Agents.Order());
            Assert.Equal([Ann, Owner], listed.Room.Members.Order());
            Assert.Equal("hello", listed.LastMessage!.Text);
            Assert.True(await _store.IsRoomMemberAsync(room, member));
            Assert.Single(await EventsAsync(room, member));
        }

        Assert.DoesNotContain(await _store.ListConversationsAsync("client", Bob, 200), c => c.ConversationId == room);
        Assert.Null(await _store.FindConversationAsync(room, Bob));
        // The room's own placeholder principal is not a way in.
        Assert.Null(await _store.FindConversationAsync(room, ConversationIdentity.RoomPrincipalId));
        foreach (var stranger in new[] { Bob, ConversationIdentity.RoomPrincipalId, "P_ANN" })
        {
            Assert.False(await _store.IsRoomMemberAsync(room, stranger));
            await Assert.ThrowsAsync<ConversationNotFoundException>(() => EventsAsync(room, stranger));
            await Assert.ThrowsAsync<ConversationNotFoundException>(() => SayAsync(room, "let me in", by: stranger));
            await Assert.ThrowsAsync<ConversationNotFoundException>(() => CancelAsync(room, stranger));
            await Assert.ThrowsAsync<ConversationNotFoundException>(() => _store.SearchAsync(new SearchConversationRequest
            {
                ConversationId = room, PrincipalId = stranger, Query = "hello", Limit = 10,
            }));
        }
    }

    [Fact]
    public async Task Changing_a_room_says_who_left_and_keeps_everyone_elses_mute()
    {
        var room = await CreateAsync();
        Assert.True(await _store.MuteRoomAsync(room, Ann, muted: true));
        Assert.False(await _store.MuteRoomAsync(room, "p_nobody", muted: true));

        var gone = await _store.UpdateRoomAsync(new UpdateRoomRequest
        {
            RoomId = room, Title = "Release 2", Members = [Owner, Ann],
        });

        Assert.Equal([Bob], gone);
        var now = (await _store.FindConversationAsync(room, Ann))!.Room!;
        Assert.Equal(("Release 2", true), (now.Title, now.Muted));
        Assert.Equal(["agent1", "agent2"], now.Agents.Order());
        Assert.False((await _store.FindConversationAsync(room, Owner))!.Room!.Muted);
        Assert.Equal([Owner], (await _store.FindRoomAudienceAsync(room))!.Unmuted);
        await Assert.ThrowsAsync<ConversationNotFoundException>(() => EventsAsync(room, Bob));
    }

    [Fact]
    public async Task A_closed_room_is_gone_for_everyone()
    {
        var room = await CreateAsync();
        await SayAsync(room, "hello");

        Assert.True(await _store.CloseRoomAsync(room));

        Assert.False(await _store.CloseRoomAsync(room));
        Assert.Null(await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = room, Title = "again" }));
        Assert.Null(await _store.FindRoomAudienceAsync(room));
        Assert.Null(await _store.FindConversationAsync(room, Owner));
        Assert.Null(await _store.AppendRoomAgentMessageAsync(room, "agent1", "anyone?"));
        await Assert.ThrowsAsync<ConversationNotFoundException>(() => EventsAsync(room));
        await Assert.ThrowsAsync<ConversationNotFoundException>(() => SayAsync(room, "hello?"));
    }

    [Fact]
    public async Task A_rooms_picture_is_readable_by_the_people_in_it_while_they_are()
    {
        var room = await CreateAsync(members: [Owner, Ann]);
        var reserved = await _store.ReserveAttachmentAsync(new ReserveAttachmentRequest
        {
            ConversationId = room, PrincipalId = Ann, Kind = AttachmentKind.Image, ContentType = "image/png", ByteSize = 4,
            Sha256 = new string('a', 64), UploadTokenSha256 = Guid.NewGuid().ToString("n") + new string('0', 32),
        });
        var id = reserved.AttachmentId!;
        Assert.True(await _store.SealAttachmentAsync(new SealAttachmentRequest
        {
            AttachmentId = id, SniffedContentType = "image/png", ByteSize = 4, Sha256 = new string('a', 64),
        }));
        await SayAsync(room, "@agent1 @agent2 see this", attachments: [id]);

        Assert.True((await _store.GetAttachmentForPrincipalAsync(id, Owner))!.InRoom);
        Assert.Null(await _store.GetAttachmentForPrincipalAsync(id, Bob));
        foreach (var agent in new[] { "agent1", "agent2" })
            Assert.True(await _store.BelongsToAgentAsync(AgentTargetKind.Attachment, id, agent));
        Assert.False(await _store.BelongsToAgentAsync(AgentTargetKind.Attachment, id, "agent3"));

        await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = room, Members = [Owner], Agents = ["agent1"] });

        Assert.Null(await _store.GetAttachmentForPrincipalAsync(id, Ann));
        Assert.False(await _store.BelongsToAgentAsync(AgentTargetKind.Attachment, id, "agent2"));
    }

    // ───────────────────────────────────────────────────────── a message, once

    /// <summary>
    /// A resend answers what the first send answered, with nothing new written, whoever has joined
    /// or left meanwhile. That holds for a message no agent was meant by as well.
    /// </summary>
    [Theory]
    [InlineData("just for the people here", 0)]
    [InlineData("@agent1 @agent2 go", 2)]
    public async Task A_resend_is_the_message_it_repeats_whatever_the_room_is_now(string text, int agents)
    {
        var room = await CreateAsync();
        var first = await SayAsync(room, text, id: "s-1", key: "k-1");
        Assert.Equal(AcceptOutcome.Accepted, first.Outcome);
        Assert.Equal(agents, _sent.Count);

        await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = room, Members = [Owner, Ann], Agents = ["agent3"] });

        foreach (var (id, key) in new[] { ("s-1", "k-1"), ("s-1", null), ("s-other", "k-1") })
        {
            var again = await SayAsync(room, text, id: id, key: key);
            Assert.Equal((AcceptOutcome.Replay, "s-1", first.AcceptedSeq),
                (again.Outcome, again.ExternalSubmissionId, again.AcceptedSeq));
        }

        Assert.Equal(AcceptOutcome.Conflict, (await SayAsync(room, "something else", id: "s-1", key: "k-1")).Outcome);
        Assert.Single(await EventsAsync(room));
        Assert.Equal(agents, _sent.Count);
        Assert.Equal(agents.ToString(), await CountAsync("command_outbox", room));
    }

    [Fact]
    public async Task Two_people_whose_clients_chose_the_same_ids_both_reach_the_same_agent()
    {
        var room = await CreateAsync();

        var ann = await SayAsync(room, "@agent1 same words", by: Ann, id: "s-1", key: "k-1");
        var bob = await SayAsync(room, "@agent1 same words", by: Bob, id: "s-1", key: "k-1");

        Assert.Equal((AcceptOutcome.Accepted, AcceptOutcome.Accepted), (ann.Outcome, bob.Outcome));
        Assert.NotEqual(ann.AcceptedSeq, bob.AcceptedSeq);
        Assert.Equal(["agent1", "agent1"], _sent.Select(s => s.AgentName));
        Assert.Equal(2, _sent.Select(s => s.SubmissionId).Distinct().Count());
        // Never the client's, and never something a client could have chosen first.
        Assert.All(_sent, s => Assert.Matches("^[0-9a-f]{32}$", s.SubmissionId));
        Assert.Equal("2|0", await fixture.ScalarRowAsync(
            $"SELECT COUNT(*), COUNT(idempotency_key) FROM submissions WHERE conversation_id = '{room}'"));
    }

    // ───────────────────────────────────────────────────────── who it reaches

    [Fact]
    public async Task Every_message_names_its_author_and_an_agents_words_start_nothing()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 hello");
        var turn = await RunAsync(room, "agent1");
        await CommitAsync(turn, "ask @agent2 about it");
        await _store.AppendRoomAgentMessageAsync(room, "agent1", "@agent2 are you there?");
        await SayAsync(room, "nobody in particular");

        var events = await EventsAsync(room);
        Assert.All(events, e => Assert.NotNull(e.Actor));
        Assert.Equal(new EventActor("user", Ann, "Name of " + Ann), events[0].Actor);
        Assert.All(events.Where(e => e.Kind.StartsWith("turn.", StringComparison.Ordinal)),
            e => Assert.Equal(new EventActor("agent", "agent1", "agent1"), e.Actor));
        Assert.Equal(["agent1"], _sent.Select(s => s.AgentName));
        Assert.Equal("1", await CountAsync("command_outbox", room));

        var match = Assert.Single((await _store.SearchAsync(new SearchConversationRequest
        {
            ConversationId = room, PrincipalId = Bob, Query = "about it", Limit = 10,
        })).Matches);
        Assert.Equal("agent1", match.Actor!.Id);
    }

    [Fact]
    public async Task A_direct_conversation_names_no_actor()
    {
        var direct = await _store.AppendAgentMessageAsync(new AppendAgentMessageRequest(
            new OpenConversationRequest
            {
                ChannelId = "client", ExternalRef = "main", PrincipalId = "p_" + Ulid.NewUlid(), AgentName = "agent1",
            }, "hello"));

        Assert.Equal("NULL|NULL|NULL", await fixture.ScalarRowAsync(
            $"SELECT actor_kind, actor_id, actor_name FROM conversation_events WHERE conversation_id = '{direct.ConversationId}'"));
    }

    [Fact]
    public async Task A_reply_reaches_the_agent_it_answers_and_quotes_who_said_it()
    {
        var room = await CreateAsync();
        var said = await _store.AppendRoomAgentMessageAsync(room, "agent2", "the build is green");

        await SayAsync(room, "since when?", replyTo: said!.EventId);

        var sent = Assert.Single(_sent);
        Assert.Equal("agent2", sent.AgentName);
        Assert.Equal(("the build is green", "agent2"), (sent.ReplyTo!.Text, sent.ReplyTo.Actor!.Name));

        Assert.Equal(AcceptOutcome.ReplyTargetNotFound,
            (await SayAsync(room, "and this?", replyTo: Ulid.NewUlid())).Outcome);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task An_agent_is_given_what_was_said_before_within_its_bounds()
    {
        var room = await CreateAsync();
        for (var i = 0; i < 20; i++) await SayAsync(room, $"message {i}", by: i % 2 == 0 ? Ann : Bob);
        await _store.AppendRoomAgentMessageAsync(room, "agent2", "noted");

        await SayAsync(room, "@agent1 sum it up");

        var recent = Assert.Single(_sent).Recent;
        Assert.Equal(ProtocolLimits.MaxRoomRecentMessages, recent.Count);
        Assert.Equal(new RoomRecentMessage("agent", "agent2", "noted"), recent[^1]);
        Assert.Equal(new RoomRecentMessage("user", "Name of " + Bob, "message 19"), recent[^2]);
        Assert.DoesNotContain(recent, m => m.Text.Contains("sum it up", StringComparison.Ordinal));

        // Four bytes a character, so the byte budget ends it long before the message count does.
        for (var i = 0; i < 6; i++) await SayAsync(room, string.Concat(Enumerable.Repeat("😀", 400)));
        await SayAsync(room, "@agent1 and now");
        Assert.InRange(_sent[^1].Recent.Sum(m =>
                System.Text.Encoding.UTF8.GetByteCount(m.ActorName) + System.Text.Encoding.UTF8.GetByteCount(m.Text)),
            1600, ProtocolLimits.MaxRoomRecentBytes);
    }

    // ───────────────────────────────────────────────────────── two agents at once

    [Fact]
    public async Task Two_agents_work_in_one_room_at_once_and_neither_trips_the_others_fence()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 @agent2 go");

        var one = await RunAsync(room, "agent1");
        var two = await RunAsync(room, "agent2");
        await Task.WhenAll(new[] { one, two }.Select(async turn =>
        {
            for (var i = 0; i < 20; i++) Assert.NotNull((await AppendAsync(turn)).Seqs.Single());
            await CommitAsync(turn, "done");
        }));

        var events = await EventsAsync(room);
        Assert.Equal(["agent1", "agent2"],
            events.Where(e => e.Kind == ConversationEventKind.TurnFinal).Select(e => e.Actor!.Id).Order());
        Assert.Equal(events.Count, events.Select(e => e.Seq).Distinct().Count());
        // The room itself has no fence to share.
        Assert.Equal("NULL|0", await fixture.ScalarRowAsync(
            $"SELECT appender_epoch, last_ordinal FROM conversations WHERE id = '{room}'"));

        // And each agent's own is still a fence.
        one.Ordinal = 1;
        await Assert.ThrowsAnyAsync<Exception>(() => AppendAsync(one));
    }

    [Fact]
    public async Task A_message_an_agent_sends_first_ends_no_turn_and_moves_no_fence()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 go");
        var turn = await RunAsync(room, "agent1");
        await AppendAsync(turn);

        var sent = await _store.AppendRoomAgentMessageAsync(room, "agent1", "halfway");
        Assert.Null(await _store.AppendRoomAgentMessageAsync(room, "agent3", "hello"));

        Assert.NotNull((await AppendAsync(turn)).Seqs.Single());
        await CommitAsync(turn, "done");
        var events = await EventsAsync(room);
        var first = events.Single(e => e.EventId == sent!.EventId);
        Assert.Equal((ConversationEventKind.TurnRecoveredAnswer, false), (first.Kind, first.IsTerminal));
        Assert.Contains("proactive", first.PayloadJson);
        Assert.Equal(new EventActor("agent", "agent1", "agent1"), first.Actor);
        Assert.Equal(ConversationEventKind.TurnFinal, Assert.Single(events, e => e.IsTerminal).Kind);
        Assert.True(events[^1].IsTerminal);
    }

    // ───────────────────────────────────────────────────────── what an answer quotes (#934)

    /// <summary>
    /// An answer keeps its reference to a message of its own conversation, by anyone in it. A reference
    /// to anything else is dropped and the answer is stored, on time or after its turn was given up on.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task An_answer_quotes_only_a_message_of_its_own_conversation(bool inRoom, bool late)
    {
        const string Agent = "agent1";
        var elsewhere = await CreateAsync();
        await SayAsync(elsewhere, "said in another room");
        var foreign = Assert.Single(await EventsAsync(elsewhere)).EventId;

        var conversation = inRoom
            ? await CreateAsync()
            : (await _store.OpenConversationAsync(new OpenConversationRequest
            {
                ChannelId = "client", ExternalRef = "conv-" + Ulid.NewUlid(), PrincipalId = Owner, AgentName = Agent,
            })).ConversationId;

        async Task<StoredEvent> AnswerAsync(string text, string? replyTo)
        {
            var turn = inRoom ? await RoomTurnAsync() : await DirectTurnAsync();
            if (late) await fixture.ExecuteAsync($"UPDATE execution_attempts SET state = 'abandoned' WHERE id = '{turn.AttemptId}'");
            var committed = await CommitAsync(turn, text, replyTo);
            Assert.Equal(late, committed.RecoveredAnswer);
            var stored = (await EventsAsync(conversation)).Single(e => e.Seq == committed.Seq);
            Assert.Equal(late ? ConversationEventKind.TurnRecoveredAnswer : ConversationEventKind.TurnFinal, stored.Kind);
            Assert.Equal(text, JsonNode.Parse(stored.PayloadJson!)!["text"]!.GetValue<string>());
            return stored;
        }

        async Task<Turn> RoomTurnAsync()
        {
            await SayAsync(conversation, "@agent1 and?");
            return await RunAsync(conversation, Agent);
        }

        async Task<Turn> DirectTurnAsync()
        {
            var accepted = await _store.AcceptSubmissionAsync(new AcceptSubmissionRequest
            {
                ConversationId = conversation, ExternalSubmissionId = Ulid.NewUlid(), PayloadFingerprint = new string('a', 64),
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = "{}", TranscriptText = "and?",
            });
            var messageId = await fixture.ScalarRowAsync($"SELECT message_id FROM command_outbox WHERE submission_id = '{accepted.SubmissionId}'");
            await fixture.ExecuteAsync($"UPDATE command_outbox SET state = 'published' WHERE message_id = '{messageId}'");
            var claim = await _store.ClaimDeliveryAsync(new ClaimDeliveryRequest { MessageId = messageId, Owner = Agent });
            var turn = new Turn(conversation, Agent, messageId, claim.SubmissionId!, claim.AttemptId!, Ulid.NewUlid());
            await DisposeAsync(turn, SubmissionDisposition.Ran);
            await StartAsync(turn);
            return turn;
        }

        static string? Quoted(StoredEvent stored) => JsonNode.Parse(stored.PayloadJson!)!["replyToEventId"]?.GetValue<string>();

        var first = await AnswerAsync("quotes nothing", null);
        Assert.Null(Quoted(first));

        var events = await EventsAsync(conversation);
        var question = events.First(e => e.Kind == ConversationEventKind.SubmissionText).EventId;
        var started = events.First(e => e.Kind == ConversationEventKind.TurnStarted).EventId;
        Assert.Equal(question, Quoted(await AnswerAsync("quotes the person", question)));
        Assert.Equal(first.EventId, Quoted(await AnswerAsync("quotes an answer", first.EventId)));

        // Another conversation's, nobody's, not a message, and not an id: the last would fail the comparison itself.
        foreach (var wrong in new[] { foreign, Ulid.NewUlid(), started, "", "сообщение, которого здесь нет" })
        {
            var stored = await AnswerAsync($"kept without {wrong}", wrong);
            Assert.DoesNotContain("replyToEventId", stored.PayloadJson!, StringComparison.Ordinal);
        }

        if (!inRoom) await fixture.ExecuteAsync($"UPDATE event_outbox SET state = 'published' WHERE conversation_id = '{conversation}'");
    }

    // ───────────────────────────────────────────────────────── work nobody will do

    /// <summary>
    /// The command is already at the broker when the room closes or the agent leaves: the claim ends
    /// it, and says the delivery is done, so the agent acknowledges it and starts nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_command_for_a_closed_room_or_a_removed_agent_is_retired_when_it_is_claimed(bool close)
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 @agent2 go");
        await fixture.ExecuteAsync($"UPDATE command_outbox SET state = 'published' WHERE conversation_id = '{room}'");
        var messageId = await MessageIdAsync(room, "agent1");

        if (close) await _store.CloseRoomAsync(room);
        else await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = room, Agents = ["agent2"] });

        for (var delivery = 0; delivery < 2; delivery++)
        {
            var claim = await _store.ClaimDeliveryAsync(new ClaimDeliveryRequest { MessageId = messageId, Owner = "agent1" });
            Assert.Equal(ClaimOutcome.DuplicateDone, claim.Outcome);
            Assert.Null(claim.SubmissionId);
        }

        Assert.Equal("done|dropped|terminal|dropped|abandoned", await fixture.ScalarRowAsync(
            $"""
            SELECT d.state, d.disposition, s.state, s.disposition, a.state
              FROM command_outbox o
              JOIN delivery_claims d ON d.result_ref = o.submission_id
              JOIN submissions s ON s.id = o.submission_id
              JOIN execution_attempts a ON a.submission_id = s.id
             WHERE o.message_id = '{messageId}'
            """));

        if (!close) await ClaimAsync(room, "agent2");
    }

    [Fact]
    public async Task Commands_not_sent_yet_fail_with_the_room_or_the_agent()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 @agent2 go");

        await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = room, Agents = ["agent2"] });
        Assert.Equal("agent1:failed,agent2:pending", await StatesAsync(room));

        await _store.CloseRoomAsync(room);
        Assert.Equal("agent1:failed,agent2:failed", await StatesAsync(room));
        Assert.Equal("0", await fixture.ScalarRowAsync(
            $"""
            SELECT COUNT(*) FROM submissions s JOIN execution_attempts a ON a.submission_id = s.id
             WHERE s.conversation_id = '{room}' AND (s.state <> 'terminal' OR a.state <> 'abandoned')
            """));
    }

    private Task<string> StatesAsync(string room) => fixture.ScalarRowAsync(
        $"SELECT GROUP_CONCAT(target_agent, ':', state ORDER BY target_agent) FROM command_outbox WHERE conversation_id = '{room}'");

    // ───────────────────────────────────────────────────────── cancel

    [Fact]
    public async Task A_member_cancels_only_their_own_work_and_the_cancel_names_its_exact_attempt()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 go", by: Ann, id: "ann-1");
        var turn = await RunAsync(room, "agent1");

        Assert.Equal(0, await CancelAsync(room, Bob));
        Assert.Equal(0, await CancelAsync(room, Bob, target: turn.SubmissionId));
        Assert.Equal(0, await CancelAsync(room, Ann, agent: "agent2"));
        Assert.Empty(_cancels);

        // By the client's own id, by the service's, and by neither.
        foreach (var target in new[] { null, "ann-1", turn.SubmissionId })
        {
            Assert.Equal(1, await CancelAsync(room, Ann, target: target));
            Assert.Equal(("agent1", turn.SubmissionId, turn.AttemptId),
                (_cancels[^1].AgentName, _cancels[^1].TargetSubmissionId, _cancels[^1].TargetAttemptId));
        }

        await CommitAsync(turn, "done");
        Assert.Equal(0, await CancelAsync(room, Ann));
    }

    [Fact]
    public async Task The_owner_cancels_whatever_runs_and_only_names_an_attempt_when_they_named_the_work()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 @agent2 go", by: Ann);
        var one = await RunAsync(room, "agent1");
        await RunAsync(room, "agent2");

        Assert.Equal(2, await CancelAsync(room, Owner, owner: true));
        Assert.Equal(["agent1", "agent2"], _cancels.Select(c => c.AgentName).Order());
        Assert.All(_cancels, c => Assert.Null(c.TargetAttemptId));

        Assert.Equal(1, await CancelAsync(room, Owner, owner: true, agent: "agent1", target: one.SubmissionId));
        Assert.Equal(one.AttemptId, _cancels[^1].TargetAttemptId);
    }

    /// <summary>A message that joined a running turn runs as that turn's attempt, its start stored or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Work_merged_into_a_running_turn_is_cancelled_as_that_turn(bool started)
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 go", by: Ann);
        var host = await ClaimAsync(room, "agent1");
        await DisposeAsync(host, SubmissionDisposition.Ran);
        if (started) await StartAsync(host);
        var joined = await JoinAsync(host, Ann, SubmissionDisposition.Injected);

        Assert.Equal(1, await CancelAsync(room, Ann, target: joined.SubmissionId));

        Assert.Equal((joined.SubmissionId, host.AttemptId), (_cancels[^1].TargetSubmissionId, _cancels[^1].TargetAttemptId));
    }

    /// <summary>
    /// #887: a turn says whose messages it answers, and once they are several people's no member's
    /// cancel is sent to the agent, whichever of the messages it names. The owner's still is.
    /// </summary>
    [Fact]
    public async Task A_turn_someone_else_joined_names_both_and_is_the_owners_alone_to_stop()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 go", by: Ann);
        var host = await RunAsync(room, "agent1");
        await AppendAsync(host);
        Assert.Equal(1, await CancelAsync(room, Ann));

        var joined = await JoinAsync(host, Bob, SubmissionDisposition.Injected);
        await AppendAsync(host);

        _cancels.Clear();
        foreach (var member in new[] { Ann, Bob })
            foreach (var target in new[] { null, host.SubmissionId, joined.SubmissionId })
                Assert.Equal(0, await CancelAsync(room, member, target: target));
        Assert.Empty(_cancels);
        Assert.Equal(1, await CancelAsync(room, Owner, owner: true, target: host.SubmissionId));

        await CommitAsync(host, "done");
        Assert.Equal(
            [
                "submission.text:", $"submission.accepted:[\"{Ann}\"]", $"turn.started:[\"{Ann}\"]", $"turn.progress:[\"{Ann}\"]",
                "submission.text:", $"submission.accepted:[\"{Bob}\"]", $"turn.progress:[\"{Ann}\",\"{Bob}\"]",
                $"turn.final:[\"{Ann}\",\"{Bob}\"]",
            ],
            await AuthorsAsync(room));
    }

    /// <summary>
    /// A message can join a turn before that turn's start is stored, whether the turn ran at once or
    /// came off the queue. It is as shared then as it is afterwards.
    /// </summary>
    [Theory]
    [InlineData(SubmissionDisposition.Ran)]
    [InlineData(SubmissionDisposition.Queued)]
    public async Task A_turn_someone_else_joined_before_its_start_is_stored_is_no_members_to_stop(SubmissionDisposition disposition)
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 go", by: Ann);
        var host = await ClaimAsync(room, "agent1");
        await DisposeAsync(host, disposition);
        var joined = await JoinAsync(host, Bob, SubmissionDisposition.Injected);

        foreach (var member in new[] { Ann, Bob })
            foreach (var target in new[] { null, host.SubmissionId, joined.SubmissionId })
                Assert.Equal(0, await CancelAsync(room, member, target: target));
        Assert.Empty(_cancels);
        Assert.Equal(1, await CancelAsync(room, Owner, owner: true));

        await StartAsync(host, joined.SubmissionId);
        Assert.Equal($"turn.started:[\"{Ann}\",\"{Bob}\"]", (await AuthorsAsync(room))[^1]);

        // What waits behind it is still its author's own.
        var waiting = await JoinAsync(host, Ann, SubmissionDisposition.Queued);
        Assert.Equal(1, await CancelAsync(room, Ann, target: waiting.SubmissionId));
        Assert.Equal(waiting.AttemptId, _cancels[^1].TargetAttemptId);
    }

    /// <summary>
    /// One agent in two rooms may name either's work. What it says in one never carries who is in the
    /// other, and a turn that took something from elsewhere is not known to be anyone's alone.
    /// </summary>
    [Fact]
    public async Task An_event_never_names_the_people_of_another_room_the_agent_is_in()
    {
        var here = await CreateAsync(members: [Owner, Ann]);
        var there = await CreateAsync(members: [Owner, Bob]);
        await SayAsync(here, "@agent1 go", by: Ann);
        await SayAsync(there, "@agent1 go", by: Bob);
        var mine = await ClaimAsync(here, "agent1");
        await DisposeAsync(mine, SubmissionDisposition.Ran);
        var foreign = await RunAsync(there, "agent1");
        var waiting = await JoinAsync(foreign, Bob, SubmissionDisposition.Queued);

        var naming = mine with { SubmissionId = foreign.SubmissionId, AttemptId = foreign.AttemptId };
        await AppendAsync(naming);
        Assert.Equal("turn.progress:", (await AuthorsAsync(here))[^1]);

        mine.Ordinal = naming.Ordinal;
        await StartAsync(mine, waiting.SubmissionId);
        Assert.Equal("turn.started:", (await AuthorsAsync(here))[^1]);
        Assert.Equal(0, await CancelAsync(here, Ann));
        Assert.DoesNotContain(await EventsAsync(here), e => e.PayloadJson?.Contains(Bob, StringComparison.Ordinal) is true);
    }

    [Fact]
    public async Task A_turn_made_of_messages_that_waited_together_names_all_their_authors()
    {
        var room = await CreateAsync();
        await SayAsync(room, "@agent1 go", by: Owner);
        var first = await RunAsync(room, "agent1");
        var next = await JoinAsync(first, Bob, SubmissionDisposition.Queued);
        var with = await JoinAsync(first, Ann, SubmissionDisposition.Queued);

        // While they wait, each is its author's own.
        Assert.Equal(1, await CancelAsync(room, Ann));
        Assert.Equal(with.AttemptId, _cancels[^1].TargetAttemptId);

        await CommitAsync(first, "done");
        next.Ordinal = first.Ordinal;
        await StartAsync(next, with.SubmissionId);

        Assert.Equal($"turn.started:[\"{Ann}\",\"{Bob}\"]", (await AuthorsAsync(room))[^1]);
        Assert.Equal(0, await CancelAsync(room, Ann));
        Assert.Equal(0, await CancelAsync(room, Bob));
        Assert.Equal(1, await CancelAsync(room, Owner, owner: true));
    }
}
