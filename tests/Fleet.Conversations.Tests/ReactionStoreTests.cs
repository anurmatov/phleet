using Fleet.Comms;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Conversations.Tests;

/// <summary>Emoji reactions (#878) in the store, against a real MySQL.</summary>
[Collection("mysql")]
public sealed class ReactionStoreTests(MySqlFixture fixture) : IAsyncLifetime
{
    private const string Ann = "p_ann";
    private const string Bob = "p_bob";
    private const string Agent = "agent1";
    private const string Thumb = "👍";

    private readonly MySqlConversationStore _store = fixture.CreateStore();
    private readonly List<string> _conversations = [];

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Other classes drain these outboxes and expect their own rows in them.</summary>
    public async Task DisposeAsync()
    {
        foreach (var outbox in new[] { "event_outbox", "command_outbox" })
            foreach (var id in _conversations)
                await fixture.ExecuteAsync($"UPDATE {outbox} SET state = 'published' WHERE conversation_id = '{id}'");
    }

    private static EventActor Person(string id) => new(EventActor.User, id, "Name of " + id);

    /// <summary>A direct conversation between Ann and the agent, or a room both are in with Bob.</summary>
    private async Task<string> OpenAsync(bool room)
    {
        var id = room
            ? await _store.CreateRoomAsync(new CreateRoomRequest
            {
                ChannelId = "client", Title = "Release", Members = [Ann, Bob], Agents = [Agent],
            })
            : (await _store.OpenConversationAsync(new OpenConversationRequest
            {
                ChannelId = "client", ExternalRef = Guid.NewGuid().ToString("n"), PrincipalId = Ann, AgentName = Agent,
            })).ConversationId;
        _conversations.Add(id);
        return id;
    }

    /// <summary>One message from Ann; its event id.</summary>
    private async Task<string> SayAsync(string conversation, bool room, string text = "hello")
    {
        if (room)
        {
            await _store.AcceptRoomMessageAsync(new AcceptRoomMessageRequest
            {
                RoomId = conversation, Author = Person(Ann), ExternalSubmissionId = Guid.NewGuid().ToString("n"),
                PayloadFingerprint = PayloadFingerprint.Compute(text, null, conversation), Text = text,
                CommandKind = ConversationEventKind.SubmissionCreate,
                CommandPayloadJson = _ => """{"kind":"submission.create"}""",
            });
        }
        else
        {
            await _store.AcceptSubmissionAsync(new AcceptSubmissionRequest
            {
                ConversationId = conversation, ExternalSubmissionId = Guid.NewGuid().ToString("n"),
                PayloadFingerprint = PayloadFingerprint.Compute(text, null, conversation), TranscriptText = text,
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = """{"kind":"submission.create"}""",
            });
        }

        return (await PageAsync(conversation)).Events.Last(e => e.Kind == ConversationEventKind.SubmissionText).EventId;
    }

    private Task<ReadConversationResult> PageAsync(
        string conversation, ulong after = 0, ulong? before = null, ulong? around = null, int limit = 200) =>
        _store.ReadAsync(new ReadConversationRequest
        {
            ConversationId = conversation, PrincipalId = Ann, AfterSeq = after, BeforeSeq = before, AroundSeq = around, Limit = limit,
        });

    private Task<SetReactionResult> SetAsync(
        string conversation, string message, string? emoji = Thumb, EventActor? by = null, ReactionAction action = ReactionAction.Add) =>
        _store.SetReactionAsync(new SetReactionRequest
        {
            ConversationId = conversation, EventId = message, Emoji = emoji, Action = action, Actor = by ?? Person(Ann), HumanRole = "member",
        });

    private static string Show(IEnumerable<MessageReaction>? reactions) =>
        string.Join(" ", (reactions ?? []).Select(r => r.Emoji + ":" + string.Join(",", r.Actors.Select(a => a.Id))));

    private Task<string> CountAsync(string table, string conversation) =>
        fixture.ScalarRowAsync($"SELECT COUNT(*) FROM {table} WHERE conversation_id = '{conversation}'");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reaction_is_put_on_and_taken_off_once_however_often_it_is_asked_for(bool room)
    {
        var conversation = await OpenAsync(room);
        var message = await SayAsync(conversation, room);
        var start = (await PageAsync(conversation)).NextSeq;

        var added = await SetAsync(conversation, message, $" {Thumb} ");
        Assert.Equal((ReactionOutcome.Done, start), (added.Outcome, added.AsOfSeq));
        Assert.Equal("👍:p_ann", Show(added.Reactions));

        var again = await SetAsync(conversation, message);
        Assert.Equal((ReactionOutcome.Done, start), (again.Outcome, again.AsOfSeq));
        Assert.Equal("👍:p_ann", Show(again.Reactions));

        // The agent beside her, in a room and in their own conversation alike.
        Assert.Equal("👍:p_ann,agent1", Show((await SetAsync(conversation, message, by: EventActor.ForAgent(Agent))).Reactions));

        for (var i = 0; i < 2; i++)
            Assert.Equal("👍:agent1", Show((await SetAsync(conversation, message, action: ReactionAction.Remove)).Reactions));

        // Three real changes, three events: who did what to which message.
        var events = (await PageAsync(conversation, after: start - 1)).Events;
        Assert.All(events, e =>
        {
            Assert.Equal(ConversationEventKind.ReactionUpdated, e.Kind);
            Assert.Equal(EventRetentionClass.Durable, e.RetentionClass);
            Assert.Null(e.SubmissionId);
            Assert.Equal(message, FleetProtocolJson.Deserialize<ReactionUpdatedPayload>(e.PayloadJson!)!.TargetEventId);
            Assert.Equal(room, e.Actor is not null);
        });
        Assert.Equal(
            [(ReactionAction.Add, Person(Ann)), (ReactionAction.Add, EventActor.ForAgent(Agent)), (ReactionAction.Remove, Person(Ann))],
            events.Select(e => FleetProtocolJson.Deserialize<ReactionUpdatedPayload>(e.PayloadJson!)!).Select(p => (p.Action, p.Actor)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reaction_on_human_text_only_dispatches_in_direct_chat_and_is_not_activity(bool room)
    {
        var conversation = await OpenAsync(room);
        var message = await SayAsync(conversation, room);
        await fixture.ExecuteAsync(
            $"UPDATE conversations SET last_activity_at = '2026-01-01 00:00:00' WHERE id = '{conversation}'");
        var commands = await CountAsync("command_outbox", conversation);

        await SetAsync(conversation, message);
        await SetAsync(conversation, message, action: ReactionAction.Remove);

        Assert.Equal(int.Parse(commands) + (room ? 0 : 1), int.Parse(await CountAsync("command_outbox", conversation)));
        Assert.Equal("1", await fixture.ScalarRowAsync(
            $"SELECT last_activity_at = '2026-01-01 00:00:00' FROM conversations WHERE id = '{conversation}'"));
        Assert.Equal("hello", (await _store.ListConversationsAsync("client", Ann, 200))
            .Single(c => c.ConversationId == conversation).LastMessage!.Text);
    }

    /// <summary>
    /// Every page says how its messages stand at one seq. After the last reaction is gone the message
    /// is on the page and not among the reactions, which is what tells a client that was away.
    /// </summary>
    [Fact]
    public async Task Every_page_carries_its_messages_reactions_as_of_its_own_end()
    {
        var conversation = await OpenAsync(room: false);
        var first = await SayAsync(conversation, room: false, "one");
        var second = await SayAsync(conversation, room: false, "two");
        await SetAsync(conversation, first);
        await SetAsync(conversation, second, "🎉");

        var all = await PageAsync(conversation);
        Assert.Equal([first, second], all.Reactions!.Keys.Order(StringComparer.Ordinal).Intersect([first, second]));
        Assert.Equal(all.Events[^1].Seq, all.NextSeq - 1);

        // Only the page's own messages: the one that did not fit is not among them.
        Assert.Equal([first], (await PageAsync(conversation, limit: 1)).Reactions!.Keys);
        Assert.Equal([first], (await PageAsync(conversation, before: 2, limit: 1)).Reactions!.Keys);
        Assert.Equal([second], (await PageAsync(conversation, before: 3, limit: 1)).Reactions!.Keys);
        Assert.Equal([first, second], (await PageAsync(conversation, around: 2, limit: 2)).Reactions!.Keys);
        Assert.Empty((await PageAsync(conversation, after: 2)).Reactions!);

        await SetAsync(conversation, first, action: ReactionAction.Remove);
        var after = await PageAsync(conversation, before: 2);
        Assert.Equal(first, Assert.Single(after.Events).EventId);
        Assert.Empty(after.Reactions!);
        Assert.Equal(all.NextSeq + 1, after.NextSeq);
    }

    [Fact]
    public async Task Only_a_message_of_a_conversation_the_actor_is_in_takes_a_reaction()
    {
        var direct = await OpenAsync(room: false);
        var message = await SayAsync(direct, room: false);
        var room = await OpenAsync(room: true);
        var said = await SayAsync(room, room: true);

        async Task<ReactionOutcome> Try(string conversation, string target, EventActor by, string? emoji = Thumb) =>
            (await SetAsync(conversation, target, emoji, by)).Outcome;

        Assert.Equal(ReactionOutcome.ConversationNotFound, await Try(direct, message, Person(Bob)));
        Assert.Equal(ReactionOutcome.ConversationNotFound, await Try(direct, message, EventActor.ForAgent("agent2")));
        Assert.Equal(ReactionOutcome.ConversationNotFound, await Try(room, said, Person("p_carol")));
        Assert.Equal(ReactionOutcome.ConversationNotFound, await Try(room, said, EventActor.ForAgent("agent2")));
        Assert.Equal(ReactionOutcome.ConversationNotFound, await Try(room, said, Person(ConversationIdentity.RoomPrincipalId)));
        Assert.Equal(ReactionOutcome.ConversationNotFound, await Try(Ulid.NewUlid(), message, Person(Ann)));

        Assert.Equal(ReactionOutcome.TargetNotFound, await Try(direct, Ulid.NewUlid(), Person(Ann)));
        Assert.Equal(ReactionOutcome.TargetNotFound, await Try(direct, said, Person(Ann)));
        Assert.Equal(ReactionOutcome.InvalidEmoji, await Try(direct, message, Person(Ann), "ok"));

        // A reaction is an event, and not a message.
        await SetAsync(direct, message);
        Assert.Equal(ReactionOutcome.TargetNotFound,
            await Try(direct, (await PageAsync(direct)).Events[^1].EventId, Person(Ann)));

        await _store.CloseRoomAsync(room);
        Assert.Equal(ReactionOutcome.ConversationClosed, await Try(room, said, Person(Bob)));
        Assert.Equal(ReactionOutcome.ConversationClosed, await Try(room, said, EventActor.ForAgent(Agent)));
        Assert.Equal(ReactionOutcome.ConversationNotFound, await Try(room, said, Person("p_carol")));
        Assert.Equal("0", await CountAsync("conversation_reactions", room));

        Assert.Equal(Ann, await _store.FindDirectPrincipalAsync(direct, Agent));
        Assert.Null(await _store.FindDirectPrincipalAsync(direct, "agent2"));
        Assert.Null(await _store.FindDirectPrincipalAsync(room, Agent));
    }

    /// <summary>Emojis that differ by code point only are different ones, a skin tone included.</summary>
    [Fact]
    public async Task One_actor_and_one_message_take_so_many_different_emojis_and_no_more()
    {
        var conversation = await OpenAsync(room: true);
        var message = await SayAsync(conversation, room: true);
        // 🌍 and on: consecutive code points, all of them pictures.
        static string Emoji(int i) => char.ConvertFromUtf32(0x1F30D + i);

        Assert.Equal("👍:p_ann 👍🏽:p_ann", Show((await SetAsync(conversation, message)).Reactions
            .Concat((await SetAsync(conversation, message, "👍🏽")).Reactions.Skip(1))));

        for (var i = 0; i < ProtocolLimits.MaxReactionsPerActor - 2; i++)
            Assert.Equal(ReactionOutcome.Done, (await SetAsync(conversation, message, Emoji(i))).Outcome);
        var before = (await PageAsync(conversation)).NextSeq;
        Assert.Equal(ReactionOutcome.LimitReached, (await SetAsync(conversation, message, Emoji(40))).Outcome);
        Assert.Equal(before, (await PageAsync(conversation)).NextSeq);
        Assert.Equal(ReactionOutcome.Done, (await SetAsync(conversation, message)).Outcome); // held already

        // Twelve so far. Bob brings twelve more, and the agent the eight that fill the message.
        for (var i = 0; i < 20; i++)
            Assert.Equal(ReactionOutcome.Done,
                (await SetAsync(conversation, message, Emoji(12 + i), i < 12 ? Person(Bob) : EventActor.ForAgent(Agent))).Outcome);
        Assert.Equal(ReactionOutcome.LimitReached,
            (await SetAsync(conversation, message, Emoji(41), EventActor.ForAgent(Agent))).Outcome);

        // One that is there already takes another person, and one taken off makes room.
        Assert.Equal(ReactionOutcome.Done, (await SetAsync(conversation, message, Thumb, EventActor.ForAgent(Agent))).Outcome);
        await SetAsync(conversation, message, "👍🏽", action: ReactionAction.Remove);
        Assert.Equal(ReactionOutcome.Done, (await SetAsync(conversation, message, Emoji(41), EventActor.ForAgent(Agent))).Outcome);
    }

    [Fact]
    public async Task Two_people_reacting_at_once_are_both_kept_in_one_order()
    {
        var conversation = await OpenAsync(room: true);
        var message = await SayAsync(conversation, room: true);

        await Task.WhenAll(new[] { Person(Ann), Person(Bob), EventActor.ForAgent(Agent), Person(Ann) }
            .Select(by => Task.Run(() => SetAsync(conversation, message, by: by))));

        var page = await PageAsync(conversation);
        Assert.Equal(3, Assert.Single(page.Reactions![message]).Actors.Count);
        Assert.Equal(3, page.Events.Count(e => e.Kind == ConversationEventKind.ReactionUpdated));
    }

    [Fact]
    public async Task Reactions_go_with_the_message_they_are_on()
    {
        var conversation = await OpenAsync(room: false);
        var old = await SayAsync(conversation, room: false, "old");
        var kept = await SayAsync(conversation, room: false, "kept");
        await SetAsync(conversation, old);
        await SetAsync(conversation, old, by: EventActor.ForAgent(Agent));
        await SetAsync(conversation, kept);
        await fixture.ExecuteAsync($"""
            UPDATE conversation_events SET emitted_at = DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 400 DAY)
             WHERE conversation_id = '{conversation}' AND seq = 1
            """);

        await new GarbageCollector(fixture.ConnectionString, fixture.Options, NullLogger<GarbageCollector>.Instance)
            .SweepOnceAsync();

        Assert.Equal(kept, await fixture.ScalarRowAsync(
            $"SELECT GROUP_CONCAT(target_event_id) FROM conversation_reactions WHERE conversation_id = '{conversation}'"));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task Human_add_dispatches_once_to_the_target_agent_and_only_a_reply_counts_as_activity(
        bool room, bool realReply, bool late)
    {
        AppendAgentMessageResult message;
        if (room)
        {
            var id = await OpenAsync(room: true);
            await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = id, Agents = [Agent, "agent2"] });
            message = (await _store.AppendRoomAgentMessageAsync(id, "agent2", "An earlier answer"))!;
        }
        else
        {
            message = await _store.AppendAgentMessageAsync(new AppendAgentMessageRequest(
                new OpenConversationRequest
                {
                    ChannelId = "client", AgentName = Agent, PrincipalId = Ann,
                    ExternalRef = Guid.NewGuid().ToString("n"),
                }, "An earlier answer"));
            _conversations.Add(message.ConversationId);
        }

        var conversation = message.ConversationId;
        await fixture.ExecuteAsync($"UPDATE conversations SET last_activity_at = '2026-01-01 00:00:00' WHERE id = '{conversation}'");
        await SetAsync(conversation, message.EventId);
        await SetAsync(conversation, message.EventId); // no-op
        await SetAsync(conversation, message.EventId, action: ReactionAction.Remove);
        await SetAsync(conversation, message.EventId, by: EventActor.ForAgent(room ? "agent2" : Agent));

        Assert.Equal("1", await CountAsync("command_outbox", conversation));
        var delivery = await fixture.ScalarRowAsync($"""
            SELECT message_id, COALESCE(o.target_agent, c.agent_name), o.kind, o.payload_json
              FROM command_outbox o JOIN conversations c ON c.id = o.conversation_id
             WHERE o.conversation_id = '{conversation}'
            """);
        var fields = delivery.Split('|', 4);
        Assert.Equal(room ? "agent2" : Agent, fields[1]);
        Assert.Equal(ConversationEventKind.SubmissionReaction, fields[2]);
        using var envelope = System.Text.Json.JsonDocument.Parse(fields[3]);
        Assert.Equal("member", envelope.RootElement.GetProperty("principalRole").GetString());
        Assert.Equal(Ann, envelope.RootElement.GetProperty("principalId").GetString());
        Assert.Equal(new InboundReactionPayload(message.EventId, Thumb, "An earlier answer"),
            FleetProtocolJson.Deserialize<InboundReactionPayload>(envelope.RootElement.GetProperty("reaction").GetRawText()));
        Assert.DoesNotContain((await PageAsync(conversation)).Events, e => e.Kind == ConversationEventKind.SubmissionText);

        var claim = await _store.ClaimDeliveryAsync(new ClaimDeliveryRequest { MessageId = fields[0], Owner = fields[1] });
        var epoch = Ulid.NewUlid();
        await _store.RecordDispositionAsync(new RecordDispositionRequest
        {
            MessageId = fields[0], SubmissionId = claim.SubmissionId!, AttemptId = claim.AttemptId!,
            Disposition = SubmissionDisposition.Ran, Epoch = epoch, Ordinal = 1, Owner = fields[1],
        });
        await _store.StartTurnAsync(new StartTurnRequest
        {
            AttemptId = claim.AttemptId!, TurnId = "turn-" + claim.AttemptId, Epoch = epoch, Ordinal = 2,
        });
        Task<string> Inactive() => fixture.ScalarRowAsync(
            $"SELECT last_activity_at = '2026-01-01 00:00:00' FROM conversations WHERE id = '{conversation}'");
        Assert.Equal("1", await Inactive());
        if (late)
        {
            var reconciler = new Reconciler(fixture.ConnectionString, fixture.Options, NullLogger<Reconciler>.Instance);
            await reconciler.RecordHealthyAsync();
            await fixture.ExecuteAsync($"UPDATE execution_attempts SET lease_expires_at = DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 1 DAY) WHERE id = '{claim.AttemptId}'");
            await reconciler.ScanOnceAsync();
            Assert.Equal(ConversationEventKind.TurnOutcomeUnknown, (await PageAsync(conversation)).Events[^1].Kind);
        }
        var replies = new ReactionReplies();
        await using var host = await SouthTestHost.StartAsync(_store, replies);
        using var response = await host.PostAsAsync("/turns:commit", new CommitTerminalRequest
        {
            AttemptId = claim.AttemptId!, Epoch = epoch, Ordinal = 3,
            TerminalEvent = new EventDescriptor
            {
                EventId = Ulid.NewUlid(), Kind = ConversationEventKind.TurnFinal,
                PayloadJson = FleetProtocolJson.Serialize(new TurnFinalPayload
                {
                    Text = realReply ? "A real reply" : "", Completion = realReply ? TurnCompletion.Completed : TurnCompletion.Idle,
                    IsPartial = false, Truncated = false, MergedSubmissionIds = [],
                    ReactionOnly = realReply ? null : true,
                }),
            },
        }, SouthTestHost.TokenFor(fields[1]));
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(realReply ? 1 : 0, replies.Calls);
        Assert.Equal(realReply ? "0" : "1", await Inactive());
        if (late)
            Assert.Equal(ConversationEventKind.TurnOutcomeUnknown, (await PageAsync(conversation)).Events[^1].Kind);
        Assert.Equal(realReply ? "A real reply" : "An earlier answer",
            (await _store.ListConversationsAsync("client", Ann, 200))
            .Single(c => c.ConversationId == conversation).LastMessage!.Text);

        if (!room) return;
        await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = conversation, Agents = [Agent] });
        await SetAsync(conversation, message.EventId, "❓");
        Assert.Equal("1", await CountAsync("command_outbox", conversation));
    }

    private sealed class ReactionReplies : IChatReplyNotifier
    {
        public int Calls { get; private set; }
        public void Replied(string agent, string conversationId, ulong seq, string? principalId = null) => Calls++;
        public void RoomMessage(string roomId, ulong seq, string title, string actorName, IReadOnlyList<string> recipients) => Calls++;
    }

    /// <summary>A turn that only reacted ends, and is not the last thing said.</summary>
    [Fact]
    public async Task A_reaction_only_answer_is_not_the_newest_message()
    {
        var conversation = await OpenAsync(room: false);
        await SayAsync(conversation, room: false, "thanks!");
        var messageId = await fixture.ScalarRowAsync($"SELECT message_id FROM command_outbox WHERE conversation_id = '{conversation}'");
        var claim = await _store.ClaimDeliveryAsync(new ClaimDeliveryRequest { MessageId = messageId, Owner = Agent });
        var epoch = Ulid.NewUlid();
        await _store.RecordDispositionAsync(new RecordDispositionRequest
        {
            MessageId = messageId, SubmissionId = claim.SubmissionId!, AttemptId = claim.AttemptId!,
            Disposition = SubmissionDisposition.Ran, Epoch = epoch, Ordinal = 1, Owner = Agent,
        });
        await _store.StartTurnAsync(new StartTurnRequest
        {
            AttemptId = claim.AttemptId!, TurnId = "turn-" + claim.AttemptId, Epoch = epoch, Ordinal = 2,
        });

        await _store.CommitTerminalAsync(new CommitTerminalRequest
        {
            AttemptId = claim.AttemptId!, Epoch = epoch, Ordinal = 3,
            TerminalEvent = new EventDescriptor
            {
                EventId = Ulid.NewUlid(), Kind = ConversationEventKind.TurnFinal,
                PayloadJson = FleetProtocolJson.Serialize(new TurnFinalPayload
                {
                    Text = "", Completion = TurnCompletion.Idle, IsPartial = false, Truncated = false,
                    MergedSubmissionIds = [], ReactionOnly = true,
                }),
            },
        });

        Assert.Equal("terminal", await fixture.ScalarRowAsync($"SELECT state FROM submissions WHERE id = '{claim.SubmissionId}'"));
        Assert.Equal("thanks!", (await _store.ListConversationsAsync("client", Ann, 200))
            .Single(c => c.ConversationId == conversation).LastMessage!.Text);
    }
}
