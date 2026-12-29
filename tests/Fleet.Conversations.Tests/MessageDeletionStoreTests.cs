using System.Text.Json.Nodes;
using Fleet.Comms;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Conversations.Tests;

/// <summary>Deleting one message for good (#986) in the store, against a real MySQL.</summary>
[Collection("mysql")]
public sealed class MessageDeletionStoreTests(MySqlFixture fixture) : IAsyncLifetime
{
    private const string Owner = "p_owner";
    private const string Ann = "p_ann";
    private const string Agent = "agent1";
    private const string Secret = "SYNTHETIC-secret-words";

    private readonly MySqlConversationStore _store = fixture.CreateStore();
    private readonly MySqlChatHistoryReadStore _history = new(fixture.ConnectionString, NullLogger.Instance);
    private readonly List<string> _conversations = [];

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Other classes drain these outboxes and expect their own rows in them.</summary>
    public async Task DisposeAsync()
    {
        foreach (var outbox in new[] { "event_outbox", "command_outbox" })
            foreach (var id in _conversations)
                await fixture.ExecuteAsync($"UPDATE {outbox} SET state = 'published' WHERE conversation_id = '{id}'");
    }

    // ───────────────────────────────────────────────────────── helpers

    private static EventActor Person(string id) => new(EventActor.User, id, "Name of " + id);

    /// <summary>The owner's direct conversation with the agent, or a room both are in with Ann.</summary>
    private async Task<string> OpenAsync(bool room, string channel = "client", string principal = Owner)
    {
        var id = room
            ? await _store.CreateRoomAsync(new CreateRoomRequest
            {
                ChannelId = channel, Title = "Release", Members = [Owner, Ann], Agents = [Agent],
            })
            : (await _store.OpenConversationAsync(new OpenConversationRequest
            {
                ChannelId = channel, ExternalRef = Guid.NewGuid().ToString("n"), PrincipalId = principal, AgentName = Agent,
            })).ConversationId;
        _conversations.Add(id);
        return id;
    }

    /// <summary>One message from a person; its event id.</summary>
    private async Task<string> SayAsync(
        string conversation, bool room, string text, string by = Owner, string? id = null, (string EventId, string Text)? quotes = null,
        params string[] files)
    {
        id ??= Guid.NewGuid().ToString("n");
        object payload = quotes is { } quoted
            ? new { text, replyToEventId = quoted.EventId, replyTo = new { text = quoted.Text } }
            : new { text };
        string command = FleetProtocolJson.Serialize(new
        {
            kind = "submission.create", payload, recentMessages = new[] { new { text = Secret } },
        });
        if (room)
            await _store.AcceptRoomMessageAsync(new AcceptRoomMessageRequest
            {
                RoomId = conversation, Author = Person(by), ExternalSubmissionId = id, Text = text, AttachmentIds = files,
                PayloadFingerprint = PayloadFingerprint.Compute(text, null, conversation, files),
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = _ => command,
            });
        else
            await _store.AcceptSubmissionAsync(new AcceptSubmissionRequest
            {
                ConversationId = conversation, ExternalSubmissionId = id, IdempotencyKey = id, TranscriptText = text, AttachmentIds = files,
                PayloadFingerprint = PayloadFingerprint.Compute(text, null, conversation, files),
                CommandKind = ConversationEventKind.SubmissionCreate, CommandPayloadJson = command,
            });

        return (await EventsAsync(conversation, by)).Last(e => e.Kind == ConversationEventKind.SubmissionText).EventId;
    }

    private async Task<string> FileAsync(string conversation, string by = Owner)
    {
        var id = (await _store.ReserveAttachmentAsync(new ReserveAttachmentRequest
        {
            ConversationId = conversation, PrincipalId = by, Kind = AttachmentKind.Image, ContentType = "image/png",
            ByteSize = 16, Sha256 = new string('a', 64), UploadTokenSha256 = new string('b', 64),
        })).AttachmentId!;
        Assert.True(await _store.SealAttachmentAsync(new SealAttachmentRequest
        {
            AttachmentId = id, ByteSize = 16, Sha256 = new string('a', 64), SniffedContentType = "image/png",
        }));
        return id;
    }

    /// <summary>The agent takes the last message and answers it; the answer's event id.</summary>
    private async Task<string> AnswerAsync(string conversation, string text)
    {
        var messageId = await fixture.ScalarRowAsync(
            $"SELECT message_id FROM command_outbox WHERE conversation_id = '{conversation}' ORDER BY id DESC LIMIT 1");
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
        var id = Ulid.NewUlid();
        await _store.CommitTerminalAsync(new CommitTerminalRequest
        {
            AttemptId = claim.AttemptId!, Epoch = epoch, Ordinal = 3,
            TerminalEvent = new EventDescriptor
            {
                EventId = id, Kind = ConversationEventKind.TurnFinal,
                PayloadJson = FleetProtocolJson.Serialize(new TurnFinalPayload
                {
                    Text = text, Completion = TurnCompletion.Completed, IsPartial = false, Truncated = false,
                    MergedSubmissionIds = ["s_joined"],
                }),
            },
        });
        return id;
    }

    private Task<DeleteMessageResult> DeleteAsync(string? conversation, string message, string by = Owner) =>
        _store.DeleteMessageAsync(new DeleteMessageRequest
        {
            ConversationId = conversation, EventId = message, Actor = Person(by), IsOwner = by == Owner,
        });

    private Task<DeleteMessageResult> DeleteAsAgentAsync(string message, string? conversation = null) =>
        _store.DeleteMessageAsync(new DeleteMessageRequest
        {
            ConversationId = conversation, EventId = message, Actor = EventActor.ForAgent("agent-elsewhere"),
        });

    private Task<ReadConversationResult> PageAsync(
        string conversation, string by = Owner, ulong after = 0, ulong? before = null, string? around = null, int limit = 200) =>
        _store.ReadAsync(new ReadConversationRequest
        {
            ConversationId = conversation, PrincipalId = by, AfterSeq = after, BeforeSeq = before, AroundEventId = around, Limit = limit,
        });

    private async Task<IReadOnlyList<StoredEvent>> EventsAsync(string conversation, string by = Owner) =>
        (await PageAsync(conversation, by)).Events;

    private Task<string> CountAsync(string table, string where) =>
        fixture.ScalarRowAsync($"SELECT COUNT(*) FROM {table} WHERE {where}");

    /// <summary>Every row of the conversation that still holds some words, in any table that can hold them.</summary>
    private async Task<int> TracesAsync(string conversation, string words)
    {
        var traces = 0;
        foreach (var table in new[] { "conversation_events", "command_outbox" })
            traces += int.Parse(await CountAsync(table, $"conversation_id = '{conversation}' AND payload_json LIKE '%{words}%'"));
        return traces;
    }

    // ───────────────────────────────────────────────────────── what goes

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_message_leaves_nothing_but_the_event_that_says_so(bool room)
    {
        var conversation = await OpenAsync(room);
        var before = await SayAsync(conversation, room, "before");
        var file = await FileAsync(conversation);
        var target = await SayAsync(conversation, room, Secret, files: file);
        var kept = await FileAsync(conversation);
        var after = await SayAsync(conversation, room, "after", files: kept);
        foreach (var message in new[] { target, after })
            await _store.SetReactionAsync(new SetReactionRequest
            {
                ConversationId = conversation, EventId = message, Emoji = "👍", Action = ReactionAction.Add,
                Actor = Person(Owner), HumanRole = "owner",
            });
        var seq = (await EventsAsync(conversation)).Single(e => e.EventId == target).Seq;
        var next = (await PageAsync(conversation)).NextSeq;
        await fixture.ExecuteAsync(
            $"UPDATE conversations SET last_activity_at = '2026-01-01 00:00:00' WHERE id = '{conversation}'");

        var result = await DeleteAsync(conversation, target);

        Assert.Equal((DeleteMessageOutcome.Deleted, conversation), (result.Outcome, result.ConversationId));
        Assert.Equal([file], result.AttachmentIds);
        Assert.Equal(0, await TracesAsync(conversation, Secret));
        Assert.Equal("0", await CountAsync("conversation_attachments", $"id = '{file}'"));
        Assert.Equal("1", await CountAsync("conversation_attachments", $"id = '{kept}'"));
        Assert.Equal(after, await fixture.ScalarRowAsync(
            $"SELECT GROUP_CONCAT(target_event_id) FROM conversation_reactions WHERE conversation_id = '{conversation}'"));
        var reaction = Assert.Single(await EventsAsync(conversation), e => e.Kind == ConversationEventKind.ReactionUpdated);
        Assert.Contains(after, reaction.PayloadJson, StringComparison.Ordinal);
        // Taking something away is no activity: the chat keeps its place in the list.
        Assert.Equal("1", await fixture.ScalarRowAsync(
            $"SELECT last_activity_at = '2026-01-01 00:00:00' FROM conversations WHERE id = '{conversation}'"));

        // The stream carries it to whoever is watching: the next seq, and nothing in it but ids.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        StoredEvent? streamed = null;
        await foreach (var e in _store.TailAsync(conversation, next - 1, stop.Token)) { streamed = e; break; }
        Assert.Equal((next, ConversationEventKind.EventDeleted), (streamed!.Seq, streamed.Kind));
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse($$"""{"conversationId":"{{conversation}}","eventId":"{{target}}","seq":{{seq}}}"""), JsonNode.Parse(streamed.PayloadJson!)));
        Assert.Equal(room ? Person(Owner) : null, streamed.Actor);

        // No way of asking finds it: a link, the page around it, either search, or by id.
        await Assert.ThrowsAsync<EventNotFoundException>(() => PageAsync(conversation, around: target));
        Assert.Empty((await _store.SearchAsync(new SearchConversationRequest
        {
            ConversationId = conversation, PrincipalId = Owner, Query = Secret, Limit = 10,
        })).Matches);
        Assert.Null(await _store.FindReplyTargetAsync(conversation, target));
        Assert.DoesNotContain((await _history.SearchAsync(Agent, new ChatHistoryQuery { ConversationId = conversation, Limit = 20 })).Items,
            m => m.EventId == target);
        Assert.Null(await _history.GetAsync(null, target));

        // Pages step over the hole in both directions, and lose and repeat nothing.
        foreach (var backwards in new[] { false, true })
        {
            var seen = new List<ulong>();
            ulong? cursor = backwards ? next + 1 : 0;
            for (var more = true; more;)
            {
                var page = await PageAsync(conversation, after: backwards ? 0 : cursor.Value, before: backwards ? cursor : null, limit: 1);
                seen.AddRange(page.Events.Select(e => e.Seq));
                more = page.HasMore;
                cursor = backwards ? page.Events.Min(e => e.Seq) : page.NextAfterSeq;
            }
            Assert.Equal((await EventsAsync(conversation)).Select(e => e.Seq), seen.Order());
            Assert.DoesNotContain(seq, seen);
        }
        Assert.Equal([before, after],
            (await EventsAsync(conversation)).Where(e => e.Kind == ConversationEventKind.SubmissionText).Select(e => e.EventId));

        // It is gone once.
        Assert.Equal(DeleteMessageOutcome.MessageNotFound, (await DeleteAsync(conversation, target)).Outcome);
        Assert.Equal(next + 1, (await PageAsync(conversation)).NextSeq);
    }

    /// <summary>
    /// An answer is also the end of its turn. The answer goes; an end that says nothing stays, so the
    /// turn does not read as one that is still running, and is not a message anyone can find.
    /// </summary>
    [Fact]
    public async Task A_deleted_answer_leaves_a_turn_that_ended_and_said_nothing()
    {
        var conversation = await OpenAsync(room: false);
        await SayAsync(conversation, room: false, "the question");
        var answer = await AnswerAsync(conversation, Secret);
        var seq = (await EventsAsync(conversation)).Single(e => e.EventId == answer).Seq;

        Assert.Equal(DeleteMessageOutcome.Deleted, (await DeleteAsync(conversation, answer)).Outcome);

        Assert.Equal(0, await TracesAsync(conversation, Secret));
        var end = (await EventsAsync(conversation)).Single(e => e.IsTerminal);
        Assert.Equal((seq, ConversationEventKind.TurnFinal), (end.Seq, end.Kind));
        Assert.NotEqual(answer, end.EventId);
        var payload = FleetProtocolJson.Deserialize<TurnFinalPayload>(end.PayloadJson!)!;
        Assert.Equal(("", true, TurnCompletion.Idle), (payload.Text, payload.ReactionOnly, payload.Completion));
        Assert.Equal(["s_joined"], payload.MergedSubmissionIds);

        await Assert.ThrowsAsync<EventNotFoundException>(() => PageAsync(conversation, around: answer));
        Assert.Null(await _history.GetAsync(Agent, end.EventId));
        Assert.Equal(["the question"], (await _history.SearchAsync(Agent, new ChatHistoryQuery { ConversationId = conversation, Limit = 20 }))
            .Items.Select(m => m.Text));
        Assert.Equal("the question", (await _store.ListConversationsAsync("client", Owner, 200))
            .Single(c => c.ConversationId == conversation).LastMessage!.Text);
        // What is left is no message, so it cannot be deleted, and the turn stays ended.
        Assert.Equal(DeleteMessageOutcome.MessageNotFound, (await DeleteAsync(conversation, end.EventId)).Outcome);
    }

    /// <summary>
    /// A message the agent was not sent yet never reaches it. One waiting for something else goes out,
    /// without the copy of the deleted words it carried.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_message_is_not_sent_to_an_agent_that_has_not_got_it(bool room)
    {
        var conversation = await OpenAsync(room);
        var target = await SayAsync(conversation, room, room ? "@agent1 " + Secret : Secret);
        await SayAsync(conversation, room, room ? "@agent1 the next one" : "the next one");
        Assert.True(await TracesAsync(conversation, Secret) > 1);

        Assert.Equal(DeleteMessageOutcome.Deleted, (await DeleteAsync(conversation, target)).Outcome);

        Assert.Equal(0, await TracesAsync(conversation, Secret));
        Assert.Equal("failed,pending", await fixture.ScalarRowAsync(
            $"SELECT GROUP_CONCAT(state ORDER BY id) FROM command_outbox WHERE conversation_id = '{conversation}'"));
        Assert.Equal("terminal,pending_dispatch", await fixture.ScalarRowAsync(
            $"SELECT GROUP_CONCAT(state ORDER BY accept_floor_seq) FROM submissions WHERE conversation_id = '{conversation}'"));
        Assert.Contains("the next one", await fixture.ScalarRowAsync(
            $"SELECT payload_json FROM command_outbox WHERE conversation_id = '{conversation}' AND state = 'pending'"), StringComparison.Ordinal);
    }

    /// <summary>A message or a reaction waiting for the agent goes out without the deleted words it copied, and with any others.</summary>
    [Fact]
    public async Task What_waits_for_the_agent_loses_only_its_copy_of_a_deleted_message()
    {
        var conversation = await OpenAsync(room: false);
        var kept = await SayAsync(conversation, room: false, "the question");
        var answer = await AnswerAsync(conversation, Secret);
        await _store.SetReactionAsync(new SetReactionRequest
        {
            ConversationId = conversation, EventId = answer, Emoji = "👍", Action = ReactionAction.Add,
            Actor = Person(Owner), HumanRole = "owner",
        });
        await SayAsync(conversation, room: false, "why?", quotes: (answer, Secret));
        await SayAsync(conversation, room: false, "and this?", quotes: (kept, "words that stay"));

        Assert.Equal(DeleteMessageOutcome.Deleted, (await DeleteAsync(conversation, answer)).Outcome);

        Assert.Equal(0, await TracesAsync(conversation, Secret));
        Assert.Equal("4", await CountAsync("command_outbox", $"conversation_id = '{conversation}' AND state = 'pending'"));
        foreach (var words in new[] { "👍", "why?", "and this?", "words that stay" })
            Assert.Equal("1", await CountAsync("command_outbox",
                $"conversation_id = '{conversation}' AND state = 'pending' AND payload_json LIKE '%{words}%'"));
    }

    /// <summary>A client that did not hear back sends the same message again. It stays deleted.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_resend_does_not_bring_a_deleted_message_back(bool room)
    {
        var conversation = await OpenAsync(room);
        var id = Guid.NewGuid().ToString("n");
        await SayAsync(conversation, room, "something else");
        var target = await SayAsync(conversation, room, Secret, id: id);
        await DeleteAsync(conversation, target);

        await SayAsync(conversation, room, Secret, id: id);

        Assert.DoesNotContain(await EventsAsync(conversation), e => e.PayloadJson?.Contains(Secret, StringComparison.Ordinal) == true);
    }

    // ───────────────────────────────────────────────────────── who may

    [Fact]
    public async Task The_owner_deletes_anyones_message_and_a_member_only_their_own()
    {
        var room = await OpenAsync(room: true);
        var owners = await SayAsync(room, room: true, "the owner's");
        var anns = await SayAsync(room, room: true, "Ann's", by: Ann);
        var again = await SayAsync(room, room: true, "Ann's second", by: Ann);
        var agents = (await _store.AppendRoomAgentMessageAsync(room, Agent, "the agent's"))!.EventId;

        foreach (var message in new[] { owners, agents })
            Assert.Equal(DeleteMessageOutcome.NotYours, (await DeleteAsync(room, message, by: Ann)).Outcome);
        await Assert.ThrowsAsync<ConversationNotFoundException>(() => DeleteAsync(room, anns, by: "p_stranger"));
        Assert.Equal(4, (await EventsAsync(room)).Count);

        Assert.Equal(DeleteMessageOutcome.Deleted, (await DeleteAsync(room, anns, by: Ann)).Outcome);
        foreach (var message in new[] { owners, again, agents })
            Assert.Equal(DeleteMessageOutcome.Deleted, (await DeleteAsync(room, message)).Outcome);

        // Their own chat with the agent: what they said, and not what it answered.
        var direct = await OpenAsync(room: false, principal: Ann);
        var question = await SayAsync(direct, room: false, "the question", by: Ann);
        var answer = await AnswerAsync(direct, "the answer");
        Assert.Equal(DeleteMessageOutcome.NotYours, (await DeleteAsync(direct, answer, by: Ann)).Outcome);
        Assert.Equal(DeleteMessageOutcome.Deleted, (await DeleteAsync(direct, question, by: Ann)).Outcome);
        // Being the owner opens no conversation they are not in.
        await Assert.ThrowsAsync<ConversationNotFoundException>(() => DeleteAsync(direct, answer));
    }

    [Fact]
    public async Task Only_a_message_of_that_conversation_can_be_deleted()
    {
        var conversation = await OpenAsync(room: false);
        await SayAsync(conversation, room: false, "the question");
        await AnswerAsync(conversation, "the answer");
        var elsewhere = await SayAsync(await OpenAsync(room: false), room: false, "elsewhere");
        var started = (await EventsAsync(conversation)).First(e => e.Kind == ConversationEventKind.TurnStarted).EventId;
        var before = (await EventsAsync(conversation)).Count;

        foreach (var wrong in new[] { started, elsewhere, Ulid.NewUlid() })
            Assert.Equal(DeleteMessageOutcome.MessageNotFound, (await DeleteAsync(conversation, wrong)).Outcome);

        Assert.Equal(before, (await EventsAsync(conversation)).Count);
        Assert.NotNull(await _history.GetAsync(null, elsewhere));
    }

    /// <summary>The caller has asked whether the agent may; here it is in neither conversation.</summary>
    [Fact]
    public async Task An_agent_deletes_by_id_in_any_first_party_conversation_and_nowhere_else()
    {
        var room = await OpenAsync(room: true);
        var direct = await OpenAsync(room: false);
        var telegram = await OpenAsync(room: false, channel: "example-adapter");
        var inRoom = await SayAsync(room, room: true, "in the room");
        var inDirect = await SayAsync(direct, room: false, "in the chat");
        var outside = await SayAsync(telegram, room: false, "on another channel");

        Assert.Equal(DeleteMessageOutcome.MessageNotFound, (await DeleteAsAgentAsync(outside)).Outcome);
        Assert.Equal(DeleteMessageOutcome.MessageNotFound, (await DeleteAsAgentAsync(Ulid.NewUlid())).Outcome);
        Assert.Equal(DeleteMessageOutcome.MessageNotFound, (await DeleteAsAgentAsync(inDirect, conversation: room)).Outcome);
        Assert.Equal(room, (await DeleteAsAgentAsync(inRoom)).ConversationId);
        Assert.Equal(direct, (await DeleteAsAgentAsync(inDirect, conversation: direct)).ConversationId);

        // A room names who did it; a direct conversation names nobody, as in every event of one.
        Assert.Equal(EventActor.ForAgent("agent-elsewhere"), (await EventsAsync(room)).Last().Actor);
        Assert.Null((await EventsAsync(direct)).Last().Actor);
    }

    /// <summary>
    /// The route looks a reply's target up, and quotes it in the command, before the store has the
    /// conversation. A deletion in between refuses the reply; one accepted before it still replays.
    /// </summary>
    [Fact]
    public async Task A_direct_reply_looked_up_before_the_deletion_does_not_bring_the_text_back()
    {
        var conversation = await OpenAsync(room: false);
        await SayAsync(conversation, room: false, "question");
        var target = await AnswerAsync(conversation, Secret);
        var quoted = (await _store.FindReplyTargetAsync(conversation, target))!.Text;
        Assert.Equal(Secret, quoted);

        Task<AcceptSubmissionResult> ReplyAsync(string id) => _store.AcceptSubmissionAsync(new AcceptSubmissionRequest
        {
            ConversationId = conversation, ExternalSubmissionId = id, IdempotencyKey = id, TranscriptText = "reply",
            ReplyToEventId = target, PayloadFingerprint = PayloadFingerprint.Compute("reply", target, conversation),
            CommandKind = ConversationEventKind.SubmissionCreate,
            CommandPayloadJson = FleetProtocolJson.Serialize(new
            {
                kind = "submission.create", payload = new { text = "reply", replyToEventId = target, replyTo = new { text = quoted } },
            }),
        });
        Assert.Equal(AcceptOutcome.Accepted, (await ReplyAsync("earlier")).Outcome);
        Assert.Equal(DeleteMessageOutcome.Deleted, (await DeleteAsync(conversation, target)).Outcome);
        var events = (await EventsAsync(conversation)).Count;

        Assert.Equal(AcceptOutcome.ReplyTargetNotFound, (await ReplyAsync("late")).Outcome);
        Assert.Equal(AcceptOutcome.ReplayPending, (await ReplyAsync("earlier")).Outcome);

        Assert.Equal(0, await TracesAsync(conversation, Secret));
        Assert.Equal("2", await CountAsync("command_outbox", $"conversation_id = '{conversation}'"));
        Assert.Equal("2", await CountAsync("submissions", $"conversation_id = '{conversation}'"));
        Assert.Equal(events, (await EventsAsync(conversation)).Count);
    }

    [Fact]
    public async Task Two_deletions_at_once_delete_once()
    {
        var room = await OpenAsync(room: true);
        var target = await SayAsync(room, room: true, "once", by: Ann);

        var outcomes = await Task.WhenAll(
            Task.Run(() => DeleteAsync(room, target)), Task.Run(() => DeleteAsync(room, target, by: Ann)),
            Task.Run(() => DeleteAsAgentAsync(target)));

        Assert.Equal(1, outcomes.Count(o => o.Outcome == DeleteMessageOutcome.Deleted));
        Assert.Equal(2, outcomes.Count(o => o.Outcome == DeleteMessageOutcome.MessageNotFound));
        Assert.Single(await EventsAsync(room), e => e.Kind == ConversationEventKind.EventDeleted);
    }

    /// <summary>With no agent named, every first-party conversation is read; with one, only its own (#986).</summary>
    [Fact]
    public async Task Chat_history_without_an_agent_reads_every_first_party_conversation()
    {
        var words = "marker-" + Ulid.NewUlid();
        var direct = await OpenAsync(room: false, principal: Ann);
        var room = await OpenAsync(room: true);
        var telegram = await OpenAsync(room: false, channel: "example-adapter");
        var inDirect = await SayAsync(direct, room: false, words, by: Ann);
        var inRoom = await SayAsync(room, room: true, words);
        await SayAsync(telegram, room: false, words);
        await _store.CloseRoomAsync(room);

        Task<ChatHistoryPage> SearchAsync(string? agent) =>
            _history.SearchAsync(agent, new ChatHistoryQuery { Terms = [words], Limit = 20 });

        var all = (await SearchAsync(null)).Items;
        Assert.Equal(new[] { inDirect, inRoom }.Order(), all.Select(m => m.EventId).Order());
        Assert.Equal((Agent, Ann), (all.Single(m => m.EventId == inDirect).DirectAgent, all.Single(m => m.EventId == inDirect).DirectUserId));
        Assert.Equal((null, null), (all.Single(m => m.EventId == inRoom).DirectAgent, all.Single(m => m.EventId == inRoom).DirectUserId));
        Assert.Equal([inDirect], (await SearchAsync(Agent)).Items.Select(m => m.EventId));
        Assert.Empty((await SearchAsync("agent-elsewhere")).Items);
        Assert.Equal(words, (await _history.GetAsync(null, inRoom))!.Text);
        Assert.Null(await _history.GetAsync("agent-elsewhere", inRoom));
    }
}
