using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using MySqlConnector;

namespace Fleet.Conversations;

/// <summary>
/// The room half of the store (#877): who is in a room, and what they say in it.
/// </summary>
/// <remarks>
/// Everything here takes the room's <c>conversations</c> row lock first, as every append does, so a
/// message, a cancel and a change of who is in the room happen in some order and never at once.
/// </remarks>
public sealed partial class MySqlConversationStore
{
    /// <summary><c>conversations.kind</c> of a room.</summary>
    private const string RoomKind = "room";

    /// <summary>One recent message is cut to this, so a single long answer does not take the whole budget.</summary>
    private const int RecentMessageChars = 2000;

    /// <param name="Agent">The agent the row was locked for, when it was locked for one.</param>
    /// <param name="AgentIsIn">Whether that agent is in the room now.</param>
    private sealed record RoomRow(string Title, bool IsOpen, string? Agent = null, bool AgentIsIn = false);

    // ────────────────────────────────────────────────────────────── who is in it

    /// <summary>
    /// Throws unless <paramref name="principalId"/> may read this conversation: a direct one's
    /// owner, or anyone in an open room.
    /// </summary>
    private static async Task RequireParticipantAsync(
        MySqlConnection connection, MySqlTransaction transaction, ConversationRow conversation,
        string principalId, CancellationToken ct)
    {
        var allowed = conversation.Room is { } room
            ? room.IsOpen && await IsMemberAsync(connection, transaction, conversation.Id, principalId, ct)
            : string.Equals(conversation.PrincipalId, principalId, StringComparison.Ordinal);

        if (!allowed) throw new ConversationNotFoundException();
    }

    /// <summary>The room's row, locked, or null when the id names no open room.</summary>
    private static async Task<ConversationRow?> LockOpenRoomAsync(
        MySqlConnection connection, MySqlTransaction transaction, string roomId, CancellationToken ct,
        string? agent = null) =>
        await LockConversationAsync(connection, transaction, roomId, ct, agent) is { Room.IsOpen: true } room
            ? room
            : null;

    private static async Task<bool> IsMemberAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string roomId, string principalId, CancellationToken ct)
    {
        await using var command = Command(
            "SELECT 1 FROM conversation_members WHERE conversation_id = @id AND principal_id = @principal",
            connection, transaction);
        command.Parameters.AddWithValue("@id", roomId);
        command.Parameters.AddWithValue("@principal", principalId);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<ConversationRow> WithRoomAgentFenceAsync(
        MySqlConnection connection, MySqlTransaction transaction, ConversationRow row, CancellationToken ct)
    {
        await using var command = Command(
            """
            SELECT appender_epoch, last_ordinal FROM conversation_agents
             WHERE conversation_id = @id AND agent_name = @agent FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue("@id", row.Id);
        command.Parameters.AddWithValue("@agent", row.Room!.Agent);

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? row with
            {
                AppenderEpoch = reader.IsDBNull(0) ? null : reader.GetString(0),
                LastOrdinal = reader.GetUInt64(1),
                Room = row.Room with { AgentIsIn = true },
            }
            : row with { AppenderEpoch = null, LastOrdinal = 0 };
    }

    /// <summary>Those of <paramref name="roomIds"/> that are open and that this person is in.</summary>
    private static async Task<Dictionary<string, RoomInfo>> ReadRoomsAsync(
        MySqlConnection connection, string principalId, IReadOnlyList<string> roomIds, CancellationToken ct)
    {
        var titles = new Dictionary<string, (string Title, bool Muted)>(StringComparer.Ordinal);

        await using (var command = Command(
            $"""
            SELECT c.id, COALESCE(c.title, ''), m.muted
              FROM conversations c
              JOIN conversation_members m ON m.conversation_id = c.id AND m.principal_id = @principal
             WHERE c.id IN ({Placeholders(roomIds.Count)}) AND c.kind = 'room' AND c.state = 'open'
            """, connection))
        {
            command.Parameters.AddWithValue("@principal", principalId);
            Bind(command, roomIds);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                titles[reader.GetString(0)] = (reader.GetString(1), reader.GetBoolean(2));
        }

        if (titles.Count == 0) return [];

        var agents = await ReadNamesAsync(connection, null, "conversation_agents", "agent_name", "added_at", roomIds, ct);
        var members = await ReadNamesAsync(connection, null, "conversation_members", "principal_id", "joined_at", roomIds, ct);

        return titles.ToDictionary(
            t => t.Key,
            t => new RoomInfo(t.Value.Title, [.. agents[t.Key]], [.. members[t.Key]], t.Value.Muted),
            StringComparer.Ordinal);
    }

    /// <summary>Who is in each room, by one of the two membership tables, in the order they came.</summary>
    /// <remarks>The table and column names are fixed here, never caller input.</remarks>
    private static async Task<ILookup<string, string>> ReadNamesAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string table, string column, string since,
        IReadOnlyList<string> roomIds, CancellationToken ct)
    {
        await using var command = Command(
            $"""
            SELECT conversation_id, {column} FROM {table}
             WHERE conversation_id IN ({Placeholders(roomIds.Count)})
             ORDER BY {since}, {column}
            """, connection, transaction);
        Bind(command, roomIds);

        var rows = new List<(string Room, string Name)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows.ToLookup(r => r.Room, r => r.Name, StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public async Task<bool> IsRoomMemberAsync(string roomId, string principalId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return (await ReadRoomsAsync(connection, principalId, [roomId], ct)).Count > 0;
    }

    /// <inheritdoc/>
    /// <remarks>One statement, so one snapshot: a change of the room is seen whole or not at all.</remarks>
    public async Task<bool> ShareRoomAsync(
        string roomId, string principalId, string actorKind, string actorId, CancellationToken ct = default)
    {
        var (table, column) = actorKind switch
        {
            EventActor.User => ("conversation_members", "principal_id"),
            EventActor.Agent => ("conversation_agents", "agent_name"),
            _ => (null, null),
        };
        // Both columns are ASCII, and MySQL refuses to compare them with anything else.
        if (table is null || !Ascii.IsValid(roomId) || !Ascii.IsValid(actorId)) return false;

        await using var connection = await OpenAsync(ct);
        await using var command = Command(
            $"""
            SELECT them.{column}
              FROM conversations c
              JOIN conversation_members me ON me.conversation_id = c.id AND me.principal_id = @principal
              JOIN {table} them ON them.conversation_id = c.id AND them.{column} = @actor
             WHERE c.id = @id AND c.kind = 'room' AND c.state = 'open'
            """, connection);
        command.Parameters.AddWithValue("@id", roomId);
        command.Parameters.AddWithValue("@principal", principalId);
        command.Parameters.AddWithValue("@actor", actorId);

        // Compared again here: the database takes a name with spaces after it for the same name.
        return string.Equals(await command.ExecuteScalarAsync(ct) as string, actorId, StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public async Task<RoomAudience?> FindRoomAudienceAsync(string roomId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = Command(
            """
            SELECT COALESCE(c.title, ''), m.principal_id
              FROM conversations c
              LEFT JOIN conversation_members m ON m.conversation_id = c.id AND m.muted = 0
             WHERE c.id = @id AND c.kind = 'room' AND c.state = 'open'
             ORDER BY m.joined_at, m.principal_id
            """, connection);
        command.Parameters.AddWithValue("@id", roomId);

        string? title = null;
        var unmuted = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            title = reader.GetString(0);
            if (!reader.IsDBNull(1)) unmuted.Add(reader.GetString(1));
        }

        return title is null ? null : new RoomAudience(title, unmuted);
    }

    // ────────────────────────────────────────────────────────────── create, change, close, mute

    /// <inheritdoc/>
    public async Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken ct = default)
    {
        var id = Ulid.NewUlid();

        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using (var insert = Command(
            """
            INSERT INTO conversations (id, channel_id, principal_id, agent_name, external_ref, kind, title)
            VALUES (@id, @channel, @principal, '', @id, 'room', @title)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@channel", request.ChannelId);
            insert.Parameters.AddWithValue("@principal", ConversationIdentity.RoomPrincipalId);
            insert.Parameters.AddWithValue("@title", request.Title);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await AddAsync(connection, transaction, id, "conversation_members", "principal_id", request.Members, ct);
        await AddAsync(connection, transaction, id, "conversation_agents", "agent_name", request.Agents, ct);

        await transaction.CommitAsync(ct);
        return id;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>?> UpdateRoomAsync(UpdateRoomRequest request, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        if (await LockOpenRoomAsync(connection, transaction, request.RoomId, ct) is null) return null;

        if (request.Title is { } title)
        {
            await using var rename = Command(
                "UPDATE conversations SET title = @title WHERE id = @id", connection, transaction);
            rename.Parameters.AddWithValue("@title", title);
            rename.Parameters.AddWithValue("@id", request.RoomId);
            await rename.ExecuteNonQueryAsync(ct);
        }

        IReadOnlyList<string> gone = [];
        if (request.Members is { } members)
            gone = await ReplaceAsync(
                connection, transaction, request.RoomId, "conversation_members", "principal_id", "joined_at", members, ct);

        if (request.Agents is { } agents)
        {
            var left = await ReplaceAsync(
                connection, transaction, request.RoomId, "conversation_agents", "agent_name", "added_at", agents, ct);
            if (left.Count > 0) await RetireUnsentAsync(connection, transaction, request.RoomId, left, messageSeq: null, ct);
        }

        await transaction.CommitAsync(ct);
        return gone;
    }

    /// <inheritdoc/>
    public async Task<bool> CloseRoomAsync(string roomId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        if (await LockOpenRoomAsync(connection, transaction, roomId, ct) is null) return false;

        await using (var close = Command(
            "UPDATE conversations SET state = 'closed' WHERE id = @id", connection, transaction))
        {
            close.Parameters.AddWithValue("@id", roomId);
            await close.ExecuteNonQueryAsync(ct);
        }

        await RetireUnsentAsync(connection, transaction, roomId, agents: null, messageSeq: null, ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> MuteRoomAsync(string roomId, string principalId, bool muted, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        if (await LockOpenRoomAsync(connection, transaction, roomId, ct) is null
            || !await IsMemberAsync(connection, transaction, roomId, principalId, ct))
            return false;

        await using (var mute = Command(
            """
            UPDATE conversation_members SET muted = @muted
             WHERE conversation_id = @id AND principal_id = @principal
            """, connection, transaction))
        {
            mute.Parameters.AddWithValue("@muted", muted);
            mute.Parameters.AddWithValue("@id", roomId);
            mute.Parameters.AddWithValue("@principal", principalId);
            await mute.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    private static async Task AddAsync(
        MySqlConnection connection, MySqlTransaction transaction, string roomId,
        string table, string column, IEnumerable<string> names, CancellationToken ct)
    {
        foreach (var name in names)
        {
            await using var add = Command(
                $"INSERT INTO {table} (conversation_id, {column}) VALUES (@id, @name)", connection, transaction);
            add.Parameters.AddWithValue("@id", roomId);
            add.Parameters.AddWithValue("@name", name);
            await add.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// Makes one membership table say exactly <paramref name="wanted"/>. A row that stays is not
    /// touched, so a person keeps their mute and an agent its fence.
    /// </summary>
    /// <returns>Who is no longer in it.</returns>
    private static async Task<IReadOnlyList<string>> ReplaceAsync(
        MySqlConnection connection, MySqlTransaction transaction, string roomId,
        string table, string column, string since, IReadOnlyList<string> wanted, CancellationToken ct)
    {
        var current = (await ReadNamesAsync(connection, transaction, table, column, since, [roomId], ct))[roomId].ToList();
        var gone = current.Except(wanted, StringComparer.Ordinal).ToList();

        foreach (var name in gone)
        {
            await using var remove = Command(
                $"DELETE FROM {table} WHERE conversation_id = @id AND {column} = @name", connection, transaction);
            remove.Parameters.AddWithValue("@id", roomId);
            remove.Parameters.AddWithValue("@name", name);
            await remove.ExecuteNonQueryAsync(ct);
        }

        await AddAsync(connection, transaction, roomId, table, column, wanted.Except(current, StringComparer.Ordinal), ct);
        return gone;
    }

    // ────────────────────────────────────────────────────────────── work nobody will do

    /// <summary>
    /// Ends the conversation's commands that have not been published, for these agents or for all. One
    /// that has been is ended by <see cref="RetireRoomCommandAsync"/> when the agent claims it.
    /// </summary>
    /// <param name="messageSeq">Only those that carry the message at this seq (#986). Null for every command.</param>
    private static async Task RetireUnsentAsync(
        MySqlConnection connection, MySqlTransaction transaction, string roomId,
        IReadOnlyList<string>? agents, ulong? messageSeq, CancellationToken ct)
    {
        var unsent = new List<(ulong Id, string? SubmissionId)>();

        await using (var select = Command(
            "SELECT id, submission_id FROM command_outbox WHERE conversation_id = @id AND state = 'pending'"
            + (agents is null ? "" : $" AND target_agent IN ({Placeholders(agents.Count)})")
            // A cancel stores the seq the next message then takes, and carries no message itself.
            + (messageSeq is null ? "" : """
                 AND kind <> @cancel AND submission_id IN (
                   SELECT s.id FROM submissions s WHERE s.conversation_id = @id AND s.accept_floor_seq = @seq)
                """),
            connection, transaction))
        {
            if (messageSeq is { } seq)
            {
                select.Parameters.AddWithValue("@cancel", ConversationEventKind.SubmissionCancel);
                select.Parameters.AddWithValue("@seq", seq);
            }
            select.Parameters.AddWithValue("@id", roomId);
            if (agents is not null) Bind(select, agents);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                unsent.Add((reader.GetUInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        foreach (var (id, submissionId) in unsent)
        {
            // By id and by state: the publisher may have sent it since, and then it is the claim's.
            await using var fail = Command(
                "UPDATE command_outbox SET state = 'failed' WHERE id = @id AND state = 'pending'", connection, transaction);
            fail.Parameters.AddWithValue("@id", id);
            if (await fail.ExecuteNonQueryAsync(ct) == 1 && submissionId is not null)
                await DropSubmissionAsync(connection, transaction, submissionId, ct);
        }
    }

    /// <summary>
    /// The claim's own question of a room command: is the room still open, and is the agent still in
    /// it? If not, the claim is completed and the work ended here, and the agent only acknowledges.
    /// </summary>
    /// <returns>True when the command was retired. Always false for a direct conversation's.</returns>
    /// <remarks>
    /// Both rows are read with a lock, inside the claim's transaction, so a room that is closed or an
    /// agent that is removed at the same moment is either seen here or happens after a claim that
    /// was valid when it was made.
    /// </remarks>
    private static async Task<bool> RetireRoomCommandAsync(
        MySqlConnection connection, MySqlTransaction transaction, string messageId, string claimKey, CancellationToken ct)
    {
        string? submissionId;
        string roomId, agent;

        await using (var read = Command(
            """
            SELECT submission_id, conversation_id, target_agent FROM command_outbox
             WHERE message_id = @msg AND target_agent IS NOT NULL
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("@msg", messageId);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return false;
            submissionId = reader.IsDBNull(0) ? null : reader.GetString(0);
            roomId = reader.GetString(1);
            agent = reader.GetString(2);
        }

        if (await LockOpenRoomAsync(connection, transaction, roomId, ct, agent) is { Room.AgentIsIn: true })
            return false;

        await using (var done = Command(
            """
            UPDATE delivery_claims SET state = 'done', disposition = 'dropped', result_ref = @sub
             WHERE claim_key = @key
            """, connection, transaction))
        {
            done.Parameters.AddWithValue("@sub", (object?)submissionId ?? DBNull.Value);
            done.Parameters.AddWithValue("@key", claimKey);
            await done.ExecuteNonQueryAsync(ct);
        }

        if (submissionId is not null) await DropSubmissionAsync(connection, transaction, submissionId, ct);
        return true;
    }

    /// <summary>Ends a submission no agent took up. One that already ended keeps its end.</summary>
    private static async Task DropSubmissionAsync(
        MySqlConnection connection, MySqlTransaction transaction, string submissionId, CancellationToken ct)
    {
        await using (var submission = Command(
            "UPDATE submissions SET state = 'terminal', disposition = 'dropped' WHERE id = @id AND state = 'pending_dispatch'",
            connection, transaction))
        {
            submission.Parameters.AddWithValue("@id", submissionId);
            await submission.ExecuteNonQueryAsync(ct);
        }

        await using var attempt = Command(
            """
            UPDATE execution_attempts
               SET state = 'abandoned', committed_at = UTC_TIMESTAMP(6), lease_owner = NULL, lease_expires_at = NULL
             WHERE submission_id = @id AND state = 'pending'
            """, connection, transaction);
        attempt.Parameters.AddWithValue("@id", submissionId);
        await attempt.ExecuteNonQueryAsync(ct);
    }

    // ────────────────────────────────────────────────────────────── a person's message

    /// <inheritdoc/>
    public async Task<AcceptSubmissionResult> AcceptRoomMessageAsync(
        AcceptRoomMessageRequest request, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var room = await LockOpenRoomAsync(connection, transaction, request.RoomId, ct)
            ?? throw new ConversationNotFoundException();
        await RequireParticipantAsync(connection, transaction, room, request.Author.Id, ct);

        // Before anything else is decided: a resend is the message it repeats, whoever is in the
        // room by now and whatever it would be routed to today.
        if (await ReadRoomReplayAsync(
                connection, transaction, room.Id, request.Author.Id, request.ExternalSubmissionId,
                request.IdempotencyKey, request.PayloadFingerprint, ct) is { } replay) return replay;

        ReplyTarget? replyTo = null;
        if (request.ReplyToEventId is { } replyToEventId)
        {
            replyTo = await ReadReplyTargetAsync(connection, transaction, room.Id, replyToEventId, ct);
            if (replyTo is null) return new AcceptSubmissionResult { Outcome = AcceptOutcome.ReplyTargetNotFound };
        }

        var seq = room.NextSeq;

        await using (var insert = Command(
            """
            INSERT INTO room_messages
              (conversation_id, principal_id, external_submission_id, idempotency_key, payload_fingerprint, accepted_seq)
            VALUES (@conv, @principal, @ref, @key, @fingerprint, @seq)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@conv", room.Id);
            insert.Parameters.AddWithValue("@principal", request.Author.Id);
            insert.Parameters.AddWithValue("@ref", request.ExternalSubmissionId);
            insert.Parameters.AddWithValue("@key", (object?)request.IdempotencyKey ?? DBNull.Value);
            insert.Parameters.AddWithValue("@fingerprint", PayloadFingerprint.ForColumn(request.PayloadFingerprint));
            insert.Parameters.AddWithValue("@seq", seq);
            await insert.ExecuteNonQueryAsync(ct);
        }

        // The message's own id. It names no `submissions` row, because it may be for no agent or for
        // several; the pictures are bound to it and to the event, not to anyone's copy.
        var messageId = Ulid.NewUlid();
        var eventId = Ulid.NewUlid();
        IReadOnlyList<AttachmentDescriptor>? attachments = null;
        if (request.AttachmentIds is { Count: > 0 } attachmentIds)
        {
            var bound = await BindAttachmentsAsync(connection, transaction, room.Id, messageId, seq, attachmentIds, ct);
            attachments = Describe(request.Forwarded is null ? bound : InOrder(bound, attachmentIds));
        }

        await WriteEventAsync(
            connection, transaction, room,
            eventId: eventId,
            kind: ConversationEventKind.SubmissionText,
            payloadJson: FleetProtocolJson.Serialize(new SubmissionTextPayload
            {
                Text = request.Text, Attachments = attachments, ReplyToEventId = request.ReplyToEventId,
                Transcribed = request.Transcribed == true ? true : null, Forwarded = request.Forwarded,
            }),
            submissionId: messageId,
            attemptId: null,
            retentionClass: EventRetentionClass.Durable,
            isTerminal: false,
            ordinal: null,
            actor: request.Author,
            ct);

        var agents = await ReadNamesAsync(
            connection, transaction, "conversation_agents", "agent_name", "added_at", [room.Id], ct);
        // What was forwarded was said elsewhere, to others: only the note is addressed to this room.
        var addressed = request.Forwarded is { } forwarded ? forwarded.Note ?? "" : request.Text;
        var targets = RoomRouting.Route(addressed, [.. agents[room.Id]], replyTo?.Actor);

        if (targets.Count > 0)
        {
            var recent = await ReadRecentAsync(connection, transaction, room, ct);
            foreach (var agent in targets)
            {
                await DispatchToRoomAgentAsync(
                    connection, transaction, room.Id, agent, request.Author.Id, seq,
                    request.PayloadFingerprint, request.CommandKind,
                    externalRef => request.CommandPayloadJson(
                        new RoomDispatch(agent, externalRef, eventId, room.Room!.Title, replyTo, recent)), ct);
            }
        }

        await transaction.CommitAsync(ct);
        return Accepted(AcceptOutcome.Accepted, request.ExternalSubmissionId, seq);
    }

    private static AcceptSubmissionResult Accepted(AcceptOutcome outcome, string externalSubmissionId, ulong seq) => new()
    {
        Outcome = outcome,
        ExternalSubmissionId = externalSubmissionId,
        AcceptedSeq = seq,
    };

    /// <summary>What this person already sent under either id, answered; null for a new message.</summary>
    private static async Task<AcceptSubmissionResult?> ReadRoomReplayAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string roomId, string authorId,
        string externalSubmissionId, string? idempotencyKey, string payloadFingerprint, CancellationToken ct)
    {
        await using var command = Command(
            """
            SELECT external_submission_id, payload_fingerprint, accepted_seq FROM room_messages
             WHERE conversation_id = @conv AND principal_id = @principal
               AND (idempotency_key = @key OR external_submission_id = @ref)
             ORDER BY (idempotency_key <=> @key) DESC
             LIMIT 1
            """, connection, transaction);
        command.Parameters.AddWithValue("@conv", roomId);
        command.Parameters.AddWithValue("@principal", authorId);
        command.Parameters.AddWithValue("@key", (object?)idempotencyKey ?? DBNull.Value);
        command.Parameters.AddWithValue("@ref", externalSubmissionId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return string.Equals(reader.GetString(1), payloadFingerprint, StringComparison.Ordinal)
            ? Accepted(AcceptOutcome.Replay, reader.GetString(0), reader.GetUInt64(2))
            : new AcceptSubmissionResult { Outcome = AcceptOutcome.Conflict };
    }

    /// <summary>
    /// One agent's copy of something said or asked in a room: a submission, its attempt and its
    /// command, under ids the service makes. The client's own stay in <c>room_messages</c>, so two
    /// people whose clients chose the same ones never meet here.
    /// </summary>
    private async Task DispatchToRoomAgentAsync(
        MySqlConnection connection, MySqlTransaction transaction, string roomId, string agent,
        string? author, ulong acceptFloorSeq, string fingerprint, string kind,
        Func<string, string> payload, CancellationToken ct)
    {
        var submissionId = Ulid.NewUlid();
        var externalRef = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        await InsertSubmissionAsync(
            connection, transaction, submissionId, attemptId: Ulid.NewUlid(), roomId, externalRef,
            idempotencyKey: null, fingerprint, acceptFloorSeq, agent, author, ct);

        await WriteCommandOutboxAsync(
            connection, transaction, messageId: Ulid.NewUlid(), roomId, submissionId, kind,
            payload(externalRef), agent, ct);
    }

    /// <summary>
    /// What was said before the message about to be sent, oldest first: at most
    /// <see cref="ProtocolLimits.MaxRoomRecentMessages"/>, and never more than
    /// <see cref="ProtocolLimits.MaxRoomRecentBytes"/> of names and text.
    /// </summary>
    private static async Task<IReadOnlyList<RoomRecentMessage>> ReadRecentAsync(
        MySqlConnection connection, MySqlTransaction transaction, ConversationRow room, CancellationToken ct)
    {
        await using var command = Command(
            $"""
            SELECT e.actor_kind, e.actor_name, LEFT({MySqlChatHistoryReadStore.TextExpression}, @chars),
                   JSON_EXTRACT(e.payload_json, '$.forwarded')
              FROM conversation_events e
             WHERE e.conversation_id = @conv AND e.seq < @before AND e.seq >= @floor
               AND e.kind IN ({MySqlChatHistoryReadStore.KindList}) AND e.actor_kind IS NOT NULL
             ORDER BY e.seq DESC
             LIMIT @limit
            """, connection, transaction);
        command.Parameters.AddWithValue("@chars", RecentMessageChars);
        command.Parameters.AddWithValue("@conv", room.Id);
        command.Parameters.AddWithValue("@before", room.NextSeq);
        command.Parameters.AddWithValue("@floor", room.RetainedFloorSeq);
        command.Parameters.AddWithValue("@limit", ProtocolLimits.MaxRoomRecentMessages);

        var budget = ProtocolLimits.MaxRoomRecentBytes;
        var recent = new List<RoomRecentMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            // Pictures only: nothing to read.
            if (reader.IsDBNull(2) || reader.GetString(2) is not { Length: > 0 } text) continue;
            if (!reader.IsDBNull(3) && FleetProtocolJson.Deserialize<ForwardedMessage>(reader.GetString(3)) is { } forwarded)
                text = $"[Forwarded from {forwarded.PlainName()}] {text}";

            // Newest first, so what does not fit is the oldest.
            var message = new RoomRecentMessage(reader.GetString(0), reader.GetString(1), text);
            budget -= Encoding.UTF8.GetByteCount(message.ActorName) + Encoding.UTF8.GetByteCount(message.Text);
            if (budget < 0) break;
            recent.Add(message);
        }

        recent.Reverse();
        return recent;
    }

    // ────────────────────────────────────────────────────────────── cancel

    /// <inheritdoc/>
    public async Task<int> CancelRoomTurnsAsync(CancelRoomTurnsRequest request, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var room = await LockOpenRoomAsync(connection, transaction, request.RoomId, ct)
            ?? throw new ConversationNotFoundException();
        await RequireParticipantAsync(connection, transaction, room, request.PrincipalId, ct);

        var active = await ReadActiveAsync(connection, transaction, request, ct);

        // One per agent, and the rows come best first: what is running, then what waits.
        var perAgent = active.DistinctBy(row => row.Agent, StringComparer.Ordinal).ToList();

        // The owner who named no work means whatever is running. Everyone else's cancel is tied to
        // the exact attempt found here, and the agent checks it again before it stops anything.
        var bound = !request.IsOwner || request.TargetSubmissionId is not null;

        var sent = 0;
        foreach (var row in perAgent)
        {
            // A member stops no turn that also answers someone else (#887). The agent checks it again.
            if (!request.IsOwner
                && (await ReadTurnAuthorsAsync(connection, transaction, room.Id, row.Agent, row.AttemptId, ct))
                    .Any(author => author != request.PrincipalId))
                continue;

            sent++;
            await DispatchToRoomAgentAsync(
                connection, transaction, room.Id, row.Agent, author: null, room.NextSeq,
                request.PayloadFingerprint, ConversationEventKind.SubmissionCancel,
                externalRef => request.CommandPayloadJson(new RoomCancel(
                    row.Agent, externalRef, bound ? row.SubmissionId : null, bound ? row.AttemptId : null)), ct);
        }

        await transaction.CommitAsync(ct);
        return sent;
    }

    private sealed record ActiveRow(string Agent, string SubmissionId, string AttemptId);

    private static async Task<List<ActiveRow>> ReadActiveAsync(
        MySqlConnection connection, MySqlTransaction transaction, CancelRoomTurnsRequest request, CancellationToken ct)
    {
        // A message merged into a turn runs as that turn's attempt. One merged while waiting names
        // its host. One that joined a running turn does not, so its host is the attempt that agent
        // is running here.
        //
        // An author is what makes a row something a person said: a cancel has none.
        await using var command = Command(
            $"""
            SELECT s.target_agent, s.id,
                   COALESCE(a.host_attempt_id, IF(s.state = 'merged', ({RunningAttempt}), NULL), a.id)
              FROM submissions s
              JOIN execution_attempts a ON a.submission_id = s.id
              JOIN conversation_agents g ON g.conversation_id = s.conversation_id AND g.agent_name = s.target_agent
             WHERE s.conversation_id = @conv
               AND s.state IN ('running','merged','queued','pending_dispatch')
               AND s.author_principal_id IS NOT NULL
               AND (@owner OR s.author_principal_id = @principal)
               AND (@agent IS NULL OR s.target_agent = @agent)
               AND (@target IS NULL OR s.id = @target
                    OR s.accept_floor_seq = (SELECT r.accepted_seq FROM room_messages r
                                              WHERE r.conversation_id = @conv AND r.principal_id = @principal
                                                AND r.external_submission_id = @target))
             ORDER BY FIELD(s.state, 'running','merged','queued','pending_dispatch'), s.created_at DESC
            """, connection, transaction);
        command.Parameters.AddWithValue("@conv", request.RoomId);
        command.Parameters.AddWithValue("@owner", request.IsOwner);
        command.Parameters.AddWithValue("@principal", request.PrincipalId);
        command.Parameters.AddWithValue("@agent", (object?)request.AgentName ?? DBNull.Value);
        command.Parameters.AddWithValue("@target", (object?)request.TargetSubmissionId ?? DBNull.Value);

        var rows = new List<ActiveRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new ActiveRow(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return rows;
    }

    /// <summary>
    /// The attempt the agent of <c>s</c> is running in that room. The agent says it ran a message
    /// before it says the turn began, and one not begun yet is the newer of two.
    /// </summary>
    private const string RunningAttempt = """
        SELECT ra.id FROM submissions rs
          JOIN execution_attempts ra ON ra.submission_id = rs.id AND ra.state IN ('pending','running')
         WHERE rs.conversation_id = s.conversation_id AND rs.target_agent = s.target_agent
           AND rs.state IN ('running','merged') AND 'running' IN (rs.state, ra.state)
         ORDER BY ra.started_at IS NULL DESC, ra.started_at DESC LIMIT 1
        """;

    /// <summary>
    /// Everyone who wrote what an attempt of this agent in this room answers: its own message, those
    /// merged into it, and those that joined it and name no host. Null stands for an author who is
    /// not known here: a submission nobody wrote, or one that is another room's or agent's.
    /// </summary>
    /// <remarks>
    /// A message can join a turn that came off the queue before anything says that turn runs. Then
    /// what joined counts for all that waits, and what waits counts for it.
    /// </remarks>
    private static async Task<List<string?>> ReadTurnAuthorsAsync(
        MySqlConnection connection, MySqlTransaction transaction,
        string roomId, string? agent, string attemptId, CancellationToken ct)
    {
        await using var command = Command(
            $"""
            SELECT IF(s.conversation_id = @conv AND s.target_agent = @agent, s.author_principal_id, NULL)
              FROM execution_attempts a
              JOIN submissions s ON s.id = a.submission_id
             WHERE a.id = @attempt OR a.host_attempt_id = @attempt
            UNION
            SELECT s.author_principal_id
              FROM execution_attempts t
              JOIN submissions ts ON ts.id = t.submission_id AND ts.state IN ('running','merged','queued')
              JOIN submissions s ON s.conversation_id = ts.conversation_id AND s.target_agent = ts.target_agent
                                AND s.state IN ('merged','queued')
              JOIN execution_attempts a ON a.submission_id = s.id AND a.host_attempt_id IS NULL
             WHERE t.id = @attempt AND t.state IN ('pending','running')
               AND ts.conversation_id = @conv AND ts.target_agent = @agent
               AND IF('running' IN (ts.state, t.state),
                      s.state = 'merged',
                      'merged' IN (ts.state, s.state) AND NOT EXISTS ({RunningAttempt}))
             ORDER BY 1
            """, connection, transaction);
        command.Parameters.AddWithValue("@conv", roomId);
        command.Parameters.AddWithValue("@agent", agent);
        command.Parameters.AddWithValue("@attempt", attemptId);

        var authors = new List<string?>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) authors.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        return authors;
    }

    /// <summary>
    /// Puts <c>authorPrincipalIds</c> on a room event's payload. Left out unless every author is
    /// known, so a client never takes part of the list for all of it.
    /// </summary>
    private static string? WithAuthors(string? payloadJson, IReadOnlyList<string?> authors)
    {
        if (authors.Count == 0 || authors.Contains(null)) return payloadJson;

        var payload = (payloadJson is null ? null : JsonNode.Parse(payloadJson)) as JsonObject ?? [];
        payload["authorPrincipalIds"] = new JsonArray([.. authors.Select(author => (JsonNode?)author)]);
        return payload.ToJsonString();
    }

    // ────────────────────────────────────────────────────────────── a message an agent sends first

    /// <inheritdoc/>
    public async Task<AppendAgentMessageResult?> AppendRoomAgentMessageAsync(
        string roomId, string agentName, string text, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        if (await LockOpenRoomAsync(connection, transaction, roomId, ct, agentName) is not { Room.AgentIsIn: true } room)
            return null;

        var sent = await WriteAgentMessageAsync(
            connection, transaction, room, text, EventActor.ForAgent(agentName), ct);
        await transaction.CommitAsync(ct);
        return sent;
    }
}
