using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Conversations.Tests;

/// <summary>
/// Reading an agent's own first-party chat back, against a real MySQL: the scope is the agent and
/// is in the statement, only things someone said are messages, and a page ends where the next begins.
/// </summary>
[Collection("mysql")]
public sealed class ChatHistoryReadStoreTests(MySqlFixture fixture)
{
    private readonly MySqlConversationStore _store = fixture.CreateStore();
    private readonly MySqlChatHistoryReadStore _history = new(fixture.ConnectionString, NullLogger.Instance);

    private const string Owner = "p_owner";

    private async Task<string> OpenAsync(string agent, string channel = "client") =>
        (await _store.OpenConversationAsync(new OpenConversationRequest
        {
            ChannelId = channel, ExternalRef = "conv-" + Ulid.NewUlid(), PrincipalId = Owner, AgentName = agent,
        })).ConversationId;

    /// <summary>
    /// Writes one event straight into the log at the next seq, at a chosen time. The agent's own
    /// append path needs a claimed delivery and a turn; what is read here is the stored row.
    /// </summary>
    private async Task<string> WriteAsync(string conversationId, string kind, string text, int minute)
    {
        var id = Ulid.NewUlid();
        var payload = text.Replace("\\", "\\\\").Replace("'", "''");
        await fixture.ExecuteAsync(
            $"""
             INSERT INTO conversation_events (conversation_id, seq, event_id, kind, payload_json, emitted_at)
             SELECT '{conversationId}', next_seq, '{id}', '{kind}', JSON_OBJECT('text', '{payload}'),
                    TIMESTAMP('2026-11-14 09:{minute:D2}:00')
               FROM conversations WHERE id = '{conversationId}';
             UPDATE conversations SET next_seq = next_seq + 1 WHERE id = '{conversationId}';
             """);
        return id;
    }

    private static ChatHistoryQuery All(int limit = 20) => new() { Limit = limit };

    [Fact]
    public async Task An_agent_reads_its_own_chat_newest_first_and_only_what_was_said()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var other = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var mine = await OpenAsync(agent);
        var theirs = await OpenAsync(other);

        var question = await WriteAsync(mine, ConversationEventKind.SubmissionText, "what is open?", 1);
        await WriteAsync(mine, ConversationEventKind.TurnStarted, "", 2);
        await WriteAsync(mine, ConversationEventKind.TurnProgress, "", 3);
        var said = await WriteAsync(mine, ConversationEventKind.TurnMessage, "Looking at the board.", 4);
        var answer = await WriteAsync(mine, ConversationEventKind.TurnFinal, "Three issues are open.", 5);
        await WriteAsync(theirs, ConversationEventKind.SubmissionText, "something private", 6);

        var page = await _history.SearchAsync(agent, All());

        Assert.Equal([answer, said, question], page.Items.Select(m => m.EventId));
        Assert.Equal([false, false, true], page.Items.Select(m => m.FromUser));
        Assert.Equal("Three issues are open.", page.Items[0].Text);
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 9, 5, 0, TimeSpan.Zero), page.Items[0].At);
        Assert.Null(page.Next);

        // The other agent's chat is not this one's to read, by search or by id.
        Assert.DoesNotContain(page.Items, m => m.Text.Contains("private", StringComparison.Ordinal));
        var theirMessage = Assert.Single((await _history.SearchAsync(other, All())).Items);
        Assert.Null(await _history.GetAsync(agent, theirMessage.EventId));
        Assert.Equal("something private", (await _history.GetAsync(other, theirMessage.EventId))!.Text);

        // An event that is not a message is not one by id either.
        Assert.Equal("what is open?", (await _history.GetAsync(agent, question))!.Text);
        Assert.Null(await _history.GetAsync(agent, Ulid.NewUlid()));
    }

    /// <summary>A conversation on another channel with the same agent is not first-party chat.</summary>
    [Fact]
    public async Task Only_the_client_channel_is_chat()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var elsewhere = await OpenAsync(agent, channel: "example-adapter");
        await WriteAsync(elsewhere, ConversationEventKind.SubmissionText, "not chat", 1);

        Assert.Empty((await _history.SearchAsync(agent, All())).Items);
    }

    [Fact]
    public async Task Filters_narrow_the_callers_chat_and_text_is_matched_as_written_without_case()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var conversation = await OpenAsync(agent);

        await WriteAsync(conversation, ConversationEventKind.SubmissionText, "Is the Minimum Width fixed?", 1);
        await WriteAsync(conversation, ConversationEventKind.TurnFinal, "The minimum width is 720px.", 2);
        await WriteAsync(conversation, ConversationEventKind.SubmissionText, "100% of rows? what about a_b", 3);
        await WriteAsync(conversation, ConversationEventKind.TurnFinal, "Nothing else matches 100 percent axb", 4);

        async Task<string[]> Texts(ChatHistoryQuery query) =>
            (await _history.SearchAsync(agent, query)).Items.Select(m => m.Text).ToArray();

        Assert.Equal(
            ["The minimum width is 720px.", "Is the Minimum Width fixed?"],
            await Texts(All() with { Terms = ["MINIMUM", "width"] }));

        Assert.Equal(["Is the Minimum Width fixed?"], await Texts(All() with { Terms = ["minimum", "width"], FromUser = true }));
        Assert.Equal(["The minimum width is 720px."], await Texts(All() with { Terms = ["minimum", "width"], FromUser = false }));

        // `%` and `_` are what they look like, not wildcards.
        Assert.Equal(["100% of rows? what about a_b"], await Texts(All() with { Terms = ["100%"] }));
        Assert.Equal(["100% of rows? what about a_b"], await Texts(All() with { Terms = ["a_b"] }));

        var noon = new DateTimeOffset(2026, 11, 14, 9, 2, 0, TimeSpan.Zero);
        Assert.Equal(3, (await Texts(All() with { Since = noon })).Length);
        Assert.Equal(["Is the Minimum Width fixed?"], await Texts(All() with { Until = noon }));
    }

    /// <summary>Every word has to be there, wherever it stands; each is a literal, symbols included.</summary>
    [Fact]
    public async Task Every_word_must_be_in_the_message_in_any_order()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var conversation = await OpenAsync(agent);

        await WriteAsync(conversation, ConversationEventKind.SubmissionText, "The release notes are ready for review", 1);
        await WriteAsync(conversation, ConversationEventKind.TurnFinal, "The release is out", 2);
        await WriteAsync(conversation, ConversationEventKind.SubmissionText, "Привет, Мир! Да, отчёт готов", 3);
        await WriteAsync(conversation, ConversationEventKind.SubmissionText, "+1 from me, @all please look!", 4);
        await WriteAsync(conversation, ConversationEventKind.SubmissionText, "1 from me, all please look", 5);

        async Task<string[]> Texts(params string[] terms) =>
            (await _history.SearchAsync(agent, All() with { Terms = terms })).Items.Select(m => m.Text).ToArray();

        Assert.Equal(["The release notes are ready for review"], await Texts("REVIEW", "release"));
        Assert.Empty(await Texts("review", "out"));
        Assert.Equal(["Привет, Мир! Да, отчёт готов"], await Texts("ОТЧЁТ", "да", "привет"));
        Assert.Equal(["+1 from me, @all please look!"], await Texts("@all", "+1"));
        Assert.Equal(["+1 from me, @all please look!"], await Texts("look!", "me"));
    }

    /// <summary>A dictated message is stored by the real accept path as text, so it is found like a typed one.</summary>
    [Fact]
    public async Task A_dictated_message_is_found_by_its_words()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var conversation = await OpenAsync(agent);
        await _store.AcceptSubmissionAsync(new AcceptSubmissionRequest
        {
            ConversationId = conversation, ExternalSubmissionId = Ulid.NewUlid(), PayloadFingerprint = new string('a', 64),
            CommandKind = ConversationEventKind.SubmissionText, CommandPayloadJson = "{}",
            TranscriptText = "remind me about the dentist tomorrow", Transcribed = true,
        });

        var found = Assert.Single((await _history.SearchAsync(agent, All() with { Terms = ["tomorrow", "dentist"] })).Items);

        Assert.Equal("remind me about the dentist tomorrow", found.Text);
        Assert.Equal("true", await fixture.ScalarRowAsync(
            $"SELECT JSON_EXTRACT(payload_json, '$.transcribed') FROM conversation_events WHERE event_id = '{found.EventId}'"));
    }

    /// <summary>A conversation the agent may not read and one that does not exist are the same nothing.</summary>
    [Fact]
    public async Task A_conversation_id_narrows_the_callers_scope_and_never_leaves_it()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var other = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var first = await OpenAsync(agent);
        var second = await OpenAsync(agent);
        var foreign = await OpenAsync(other);
        var foreignRoom = await RoomAsync(other);

        var wanted = await WriteAsync(first, ConversationEventKind.SubmissionText, "note one", 1);
        await WriteAsync(second, ConversationEventKind.SubmissionText, "note two", 2);
        await WriteAsync(foreign, ConversationEventKind.SubmissionText, "note three", 3);
        await WriteRoomAsync(foreignRoom, ConversationEventKind.SubmissionText, "note four", 4, "user", Owner, "Owner");

        async Task<ChatHistoryPage> In(string conversationId) =>
            await _history.SearchAsync(agent, All() with { ConversationId = conversationId, Terms = ["note"] });

        Assert.Equal([wanted], (await In(first)).Items.Select(m => m.EventId));
        foreach (var hidden in new[] { foreign, foreignRoom, Ulid.NewUlid() })
        {
            var page = await In(hidden);
            Assert.Empty(page.Items);
            Assert.Null(page.Next);
        }
    }

    /// <summary>
    /// A direct conversation's events carry no author, so its author is the conversation's agent or
    /// person; a person's name, stored only in rooms, finds their direct messages as well.
    /// </summary>
    [Fact]
    public async Task A_sender_is_found_by_name_or_id_in_rooms_and_direct_chats()
    {
        var agentA = "agent-a-" + Ulid.NewUlid().ToLowerInvariant();
        var agentB = "agent-b-" + Ulid.NewUlid().ToLowerInvariant();
        var direct = await OpenAsync(agentA);
        var room = await RoomAsync(agentA, agentB);

        var dmUser = await WriteAsync(direct, ConversationEventKind.SubmissionText, "direct question", 1);
        var dmAgent = await WriteAsync(direct, ConversationEventKind.TurnFinal, "direct answer", 2);
        var roomUser = await WriteRoomAsync(room, ConversationEventKind.SubmissionText, "room question", 3, "user", Owner, "Анна Example");
        var roomMember = await WriteRoomAsync(room, ConversationEventKind.SubmissionText, "me too", 4, "user", "p_member", "Member");
        var roomA = await WriteRoomAsync(room, ConversationEventKind.TurnFinal, "room answer", 5, "agent", agentA, agentA);
        var roomB = await WriteRoomAsync(room, ConversationEventKind.TurnMessage, "another answer", 6, "agent", agentB, agentB);

        async Task<string[]> By(string reader, string sender) =>
            (await _history.SearchAsync(reader, All() with { Sender = sender })).Items.Select(m => m.EventId).ToArray();

        Assert.Equal([roomA, dmAgent], await By(agentA, agentA.ToUpperInvariant()));
        Assert.Equal([roomB], await By(agentA, agentB));
        Assert.Equal([roomUser, dmUser], await By(agentA, "P_OWNER"));
        Assert.Equal([roomUser, dmUser], await By(agentA, "анна example"));
        Assert.Equal([roomMember], await By(agentA, "member"));
        Assert.Empty(await By(agentA, "Анна"));
        Assert.Empty(await By(agentA, "nobody"));

        // The sender narrows what the reader may see: agent B is not in agent A's direct chat.
        Assert.Equal([roomUser], await By(agentB, Owner));
        Assert.Equal([roomA], await By(agentB, agentA));
    }

    /// <summary>A name used only in a room the agent is not in says nothing about the person it talks to.</summary>
    [Fact]
    public async Task A_name_from_a_room_the_agent_cannot_read_finds_nothing()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var other = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var direct = await OpenAsync(agent);
        var hiddenRoom = await RoomAsync(other);
        var message = await WriteAsync(direct, ConversationEventKind.SubmissionText, "hello", 1);
        await WriteRoomAsync(hiddenRoom, ConversationEventKind.SubmissionText, "elsewhere", 2, "user", Owner, "Private Alias");

        Assert.Empty((await _history.SearchAsync(agent, All() with { Sender = "Private Alias" })).Items);
        Assert.Equal([message], (await _history.SearchAsync(agent, All() with { Sender = Owner })).Items.Select(m => m.EventId));
    }

    private Task<string> RoomAsync(params string[] agents) =>
        _store.CreateRoomAsync(new CreateRoomRequest { ChannelId = "client", Title = "Room", Members = [Owner], Agents = agents });

    // ── the list of threads ───────────────────────────────────────────────────

    /// <summary>
    /// A list of threads shows a line of each: the start of its newest message and who wrote it.
    /// A turn's progress is not a message, so a thread whose agent is still working shows what
    /// the person last said; a thread in which nothing was said shows nothing.
    /// </summary>
    [Fact]
    public async Task The_list_carries_the_start_of_each_threads_newest_message()
    {
        var principal = "p-" + Ulid.NewUlid().ToLowerInvariant();
        async Task<string> Open(string agent) =>
            (await _store.OpenConversationAsync(new OpenConversationRequest
            {
                ChannelId = "client", ExternalRef = "conv-" + Ulid.NewUlid(), PrincipalId = principal, AgentName = agent,
            })).ConversationId;

        var answered = await Open("agent-answered");
        await WriteAsync(answered, ConversationEventKind.SubmissionText, "what is open?", 1);
        await WriteAsync(answered, ConversationEventKind.TurnStarted, "", 2);
        await WriteAsync(answered, ConversationEventKind.TurnFinal, new string('x', ConversationLastMessage.MaxChars + 25), 3);

        var working = await Open("agent-working");
        await WriteAsync(working, ConversationEventKind.SubmissionText, "and closed?", 4);
        await WriteAsync(working, ConversationEventKind.TurnStarted, "", 5);
        await WriteAsync(working, ConversationEventKind.TurnProgress, "", 6);

        var silent = await Open("agent-silent");

        var listed = (await _store.ListConversationsAsync("client", principal, 50)).ToDictionary(c => c.ConversationId);

        Assert.Equal(3, listed.Count);
        Assert.False(listed[answered].LastMessage!.FromUser);
        Assert.Equal(new string('x', ConversationLastMessage.MaxChars), listed[answered].LastMessage!.Text);
        Assert.True(listed[answered].LastMessage!.Truncated);

        Assert.True(listed[working].LastMessage!.FromUser);
        Assert.Equal("and closed?", listed[working].LastMessage!.Text);
        Assert.False(listed[working].LastMessage!.Truncated);

        Assert.Null(listed[silent].LastMessage);

        // Reading one conversation by id does not carry it: only a list asks for it.
        Assert.Null((await _store.FindConversationAsync(answered, principal))!.LastMessage);
    }

    [Fact]
    public async Task Pages_do_not_overlap_and_end_with_no_next()
    {
        var agent = "agent-" + Ulid.NewUlid().ToLowerInvariant();
        var conversation = await OpenAsync(agent);
        var ids = new List<string>();
        // Two at the same instant, so the id has to break the tie.
        foreach (var minute in new[] { 1, 2, 2, 3, 4 })
            ids.Add(await WriteAsync(conversation, ConversationEventKind.SubmissionText, $"message at {minute}", minute));

        var seen = new List<string>();
        ChatHistoryPosition? before = null;
        for (var pages = 0; pages < 10; pages++)
        {
            var page = await _history.SearchAsync(agent, All(limit: 2) with { Before = before });
            seen.AddRange(page.Items.Select(m => m.EventId));
            Assert.True(page.Items.Count <= 2);
            before = page.Next;
            if (before is null) break;
        }

        Assert.Equal(5, seen.Count);
        Assert.Equal(ids.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(seen.Distinct(StringComparer.Ordinal).Count(), seen.Count);
    }

    /// <summary>
    /// Issue #902: an agent reads open rooms it currently belongs to alongside its direct chats,
    /// with room title and sender metadata, and loses access when not in, removed from, or after
    /// closing the room.
    /// </summary>
    [Fact]
    public async Task An_agent_reads_its_open_rooms_with_sender_context_and_never_rooms_it_is_out_of()
    {
        var agentA = "agent-a-" + Ulid.NewUlid().ToLowerInvariant();
        var agentB = "agent-b-" + Ulid.NewUlid().ToLowerInvariant();
        var outsider = "agent-c-" + Ulid.NewUlid().ToLowerInvariant();

        var dmA = await OpenAsync(agentA);
        var roomId = await _store.CreateRoomAsync(new CreateRoomRequest
        {
            ChannelId = "client",
            Title = "Release",
            Members = [Owner],
            Agents = [agentA, agentB],
        });
        var closedRoomId = await _store.CreateRoomAsync(new CreateRoomRequest
        {
            ChannelId = "client",
            Title = "Archived",
            Members = [Owner],
            Agents = [agentA],
        });

        var dmMsg = await WriteAsync(dmA, ConversationEventKind.SubmissionText, "dm note", 1);
        var roomUserMsg = await WriteRoomAsync(roomId, ConversationEventKind.SubmissionText, "deploy ready?", 2, "user", Owner, "Owner");
        var roomOtherAgentMsg = await WriteRoomAsync(roomId, ConversationEventKind.TurnFinal, "checks are green", 3, "agent", agentB, agentB);
        var closedRoomMsg = await WriteRoomAsync(closedRoomId, ConversationEventKind.SubmissionText, "closed note", 4, "user", Owner, "Owner");
        Assert.True(await _store.CloseRoomAsync(closedRoomId));

        // Agent A sees its DM and the open room's messages (from both human and co-agent), not the closed room.
        var page = await _history.SearchAsync(agentA, All());
        Assert.Equal([roomOtherAgentMsg, roomUserMsg, dmMsg], page.Items.Select(m => m.EventId));

        var otherAgentItem = page.Items[0];
        Assert.Equal("Release", otherAgentItem.RoomTitle);
        Assert.Equal("agent", otherAgentItem.SenderKind);
        Assert.Equal(agentB, otherAgentItem.SenderName);
        Assert.False(otherAgentItem.FromUser);

        var userItem = page.Items[1];
        Assert.Equal("Release", userItem.RoomTitle);
        Assert.Equal("user", userItem.SenderKind);
        Assert.Equal("Owner", userItem.SenderName);
        Assert.True(userItem.FromUser);

        var dmItem = page.Items[2];
        Assert.Null(dmItem.RoomTitle);
        Assert.Null(dmItem.SenderKind);
        Assert.Null(dmItem.SenderName);

        // FromUser filter applies across both DMs and rooms.
        Assert.Equal([roomUserMsg, dmMsg],
            (await _history.SearchAsync(agentA, All() with { FromUser = true })).Items.Select(m => m.EventId));
        Assert.Equal([roomOtherAgentMsg],
            (await _history.SearchAsync(agentA, All() with { FromUser = false })).Items.Select(m => m.EventId));

        // GetAsync returns full room message with metadata for a member, and null for closed rooms or outsiders.
        var fetched = await _history.GetAsync(agentA, roomUserMsg);
        Assert.NotNull(fetched);
        Assert.Equal("Release", fetched.RoomTitle);
        Assert.Equal("Owner", fetched.SenderName);
        Assert.Null(await _history.GetAsync(agentA, closedRoomMsg));
        Assert.Empty((await _history.SearchAsync(outsider, All())).Items);
        Assert.Null(await _history.GetAsync(outsider, roomUserMsg));

        // Removing agent A from the room revokes both search and get immediately.
        Assert.NotNull(await _store.UpdateRoomAsync(new UpdateRoomRequest { RoomId = roomId, Agents = [agentB] }));
        Assert.Equal([dmMsg], (await _history.SearchAsync(agentA, All())).Items.Select(m => m.EventId));
        Assert.Null(await _history.GetAsync(agentA, roomUserMsg));
        Assert.Null(await _history.GetAsync(agentA, roomOtherAgentMsg));
        Assert.Equal([roomOtherAgentMsg, roomUserMsg],
            (await _history.SearchAsync(agentB, All())).Items.Select(m => m.EventId));
    }

    private async Task<string> WriteRoomAsync(
        string roomId, string kind, string text, int minute, string actorKind, string actorId, string actorName)
    {
        var id = Ulid.NewUlid();
        var payload = text.Replace("\\", "\\\\").Replace("'", "''");
        await fixture.ExecuteAsync(
            $"""
             INSERT INTO conversation_events
               (conversation_id, seq, event_id, kind, payload_json, emitted_at, actor_kind, actor_id, actor_name)
             SELECT '{roomId}', next_seq, '{id}', '{kind}', JSON_OBJECT('text', '{payload}'),
                    TIMESTAMP('2026-11-14 09:{minute:D2}:00'), '{actorKind}', '{actorId}', '{actorName}'
               FROM conversations WHERE id = '{roomId}';
             UPDATE conversations SET next_seq = next_seq + 1 WHERE id = '{roomId}';
             """);
        return id;
    }
}
