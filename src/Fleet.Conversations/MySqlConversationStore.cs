using Fleet.Protocol;
using System.Data;
using Fleet.Conversations.Contracts;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Fleet.Conversations;

/// <summary>
/// The MySQL-backed durable conversation store.
/// </summary>
/// <remarks>
/// <para>
/// <b>Lock order is fixed</b>: <c>conversations</c> → <c>submissions</c> →
/// <c>execution_attempts</c> → <c>conversation_events</c> → <c>event_outbox</c>. Any other order is
/// a deadlock waiting for load. A room's <c>conversation_agents</c> row is taken straight after its
/// <c>conversations</c> row.
/// </para>
/// <para>
/// Isolation is MySQL's default <c>REPEATABLE READ</c>, but correctness does not rest on it: every
/// state transition is a conditional <c>UPDATE … WHERE state = &lt;expected&gt;</c> whose
/// affected-row count is checked.
/// </para>
/// <para>
/// The append serialization point is the <c>conversations</c> row lock rather than an in-process
/// actor. One deployable is not one instance, and an actor would break silently the first time this
/// scaled to two.
/// </para>
/// </remarks>
public sealed partial class MySqlConversationStore : IConversationStore
{
    private readonly string _connectionString;
    private readonly ConversationStoreOptions _options;
    private readonly ILogger<MySqlConversationStore> _logger;
    private readonly string _serviceOwner;

    /// <summary>MySQL's duplicate-key error. Caught by number, never by message.</summary>
    private const int DuplicateKeyError = 1062;

    public MySqlConversationStore(
        string connectionString,
        ConversationStoreOptions options,
        ILogger<MySqlConversationStore> logger,
        string? serviceOwner = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A conversation connection string is required.", nameof(connectionString));

        _connectionString = connectionString;
        _options = options;
        _logger = logger;

        // Identifies this process as a lease holder. It is bookkeeping, not a credential.
        _serviceOwner = serviceOwner ?? $"fleet-comms:{Environment.MachineName}:{Environment.ProcessId}";
    }

    internal string ServiceOwner => _serviceOwner;

    private async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static MySqlCommand Command(
        string sql, MySqlConnection connection, MySqlTransaction? transaction = null)
        => new(sql, connection, transaction);

    /// <summary>
    /// Runs a real, bounded transaction against the store.
    /// </summary>
    /// <remarks>
    /// Used by readiness. It is a genuine transaction rather than a ping, because a wrong credential
    /// or a missing schema has to make the container unhealthy rather than quietly 503 every
    /// request — and only a transaction exercises both.
    /// </remarks>
    public async Task<bool> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = Command("SELECT last_healthy_at FROM service_health WHERE id = 1", connection, transaction);

            var result = await command.ExecuteScalarAsync(ct);
            await transaction.CommitAsync(ct);

            return result is not null;
        }
        catch (Exception e)
        {
            _logger.LogWarning("conversation store probe failed: {Error}", e.GetType().Name);
            return false;
        }
    }

    // ────────────────────────────────────────────────────────────── open

    public Task<OpenConversationResult> OpenConversationAsync(
        OpenConversationRequest request, CancellationToken ct = default) =>
        OpenConversationAsync(request, afterLostRace: false, ct);

    private async Task<OpenConversationResult> OpenConversationAsync(
        OpenConversationRequest request, bool afterLostRace, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);

        // READ COMMITTED, so a lookup that finds nothing locks no gap. Under the default isolation
        // two first openers each hold the gap the other's insert needs, and one of them fails with
        // a deadlock instead of finding the winner's row below.
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);

        // A new conversation always names its agent. An empty name is what rows from before
        // conversations had agents carry, and opening one of those would hand back a conversation
        // nothing can route.
        if (string.IsNullOrEmpty(request.AgentName))
            throw new ArgumentException("A conversation names its agent.", nameof(request));

        var existing = await ReadConversationByIdentityAsync(connection, transaction, request, forUpdate: true, ct);

        if (existing is { } row)
        {
            // Identity is (channel, principal, agent, reference), so a row found here is the
            // caller's own by construction. Someone else's conversation under the same reference is
            // a different row, which this lookup never sees.
            await transaction.CommitAsync(ct);

            return new OpenConversationResult
            {
                ConversationId = row.Id,
                NextSeq = row.NextSeq,
                RetainedFloorSeq = row.RetainedFloorSeq,
            };
        }

        var id = Ulid.NewUlid();

        await using (var insert = Command(
            """
            INSERT INTO conversations (id, channel_id, principal_id, agent_name, external_ref)
            VALUES (@id, @channel, @principal, @agent, @ref)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@channel", request.ChannelId);
            insert.Parameters.AddWithValue("@principal", request.PrincipalId);
            insert.Parameters.AddWithValue("@agent", request.AgentName);
            insert.Parameters.AddWithValue("@ref", request.ExternalRef);

            try
            {
                await insert.ExecuteNonQueryAsync(ct);
            }
            catch (MySqlException e) when (e.Number == DuplicateKeyError)
            {
                // Another opener won the race on ux_conv_identity. Re-read and return the
                // winner's row — the filter is that narrow on purpose, because a broad
                // swallow-and-reread turns a genuine write failure into a fabricated success.
                await transaction.RollbackAsync(ct);

                // Once. The winner's row is found by the re-read; if it is not, the key collided
                // with a row this lookup does not consider the caller's (the index compares the
                // principal without regard to case, the lookup does not), and trying again would
                // collide again, forever.
                if (afterLostRace) throw new ConversationNotFoundException();
                return await OpenConversationAsync(request, afterLostRace: true, ct);
            }
        }

        await transaction.CommitAsync(ct);

        return new OpenConversationResult
        {
            ConversationId = id,
            NextSeq = 1,
            RetainedFloorSeq = 1,
        };
    }

    /// <param name="AppenderEpoch">The fence of <paramref name="Room"/>'s agent in a room, else the conversation's.</param>
    private sealed record ConversationRow(
        string Id, string PrincipalId, ulong NextSeq, ulong RetainedFloorSeq,
        string? AppenderEpoch, ulong LastOrdinal, RoomRow? Room = null);

    private static async Task<ConversationRow?> ReadConversationByIdentityAsync(
        MySqlConnection connection, MySqlTransaction transaction,
        OpenConversationRequest request, bool forUpdate, CancellationToken ct)
    {
        var sql = """
            SELECT id, principal_id, next_seq, retained_floor_seq, appender_epoch, last_ordinal
            FROM conversations
            WHERE channel_id = @channel AND principal_id = @principal
              AND agent_name = @agent AND external_ref = @ref
            """ + (forUpdate ? " FOR UPDATE" : string.Empty);

        await using var command = Command(sql, connection, transaction);
        command.Parameters.AddWithValue("@channel", request.ChannelId);
        command.Parameters.AddWithValue("@principal", request.PrincipalId);
        command.Parameters.AddWithValue("@agent", request.AgentName);
        command.Parameters.AddWithValue("@ref", request.ExternalRef);

        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            // The principal column compares without regard to case and a principal id does not.
            // Believe only the exact one.
            if (!string.Equals(reader.GetString(1), request.PrincipalId, StringComparison.Ordinal))
                continue;

            return new ConversationRow(
                reader.GetString(0), reader.GetString(1),
                reader.GetUInt64(2), reader.GetUInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetUInt64(5));
        }

        return null;
    }

    // ────────────────────────────────────────────────────────────── find, list

    public async Task<ConversationSummary?> FindConversationAsync(
        string conversationId, string principalId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = new MySqlCommand(
            """
            SELECT id, principal_id, agent_name, external_ref, next_seq, retained_floor_seq, last_activity_at, kind
            FROM conversations WHERE id = @id
            """, connection);
        command.Parameters.AddWithValue("@id", conversationId);

        ConversationSummary summary;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            summary = ReadSummary(reader);

            // Someone else's conversation is the same answer as none at all.
            if (reader.GetString(7) != RoomKind)
                return string.Equals(reader.GetString(1), principalId, StringComparison.Ordinal) ? summary : null;
        }

        var rooms = await ReadRoomsAsync(connection, principalId, [conversationId], ct);
        return rooms.TryGetValue(conversationId, out var room) ? summary with { Room = room } : null;
    }

    public async Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(
        string channelId, string principalId, int limit, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);

        var direct = await ListAsync(
            connection, "conversations c", "c.principal_id = @principal AND c.agent_name <> ''",
            channelId, principalId, limit, ct);
        var rooms = await ListAsync(
            connection, "conversation_members cm JOIN conversations c ON c.id = cm.conversation_id",
            "cm.principal_id = @principal AND c.kind = 'room' AND c.state = 'open'",
            channelId, principalId, limit, ct);
        // The principal column compares without regard to case and a principal id does not.
        var summaries = direct
            .Where(row => string.Equals(row.PrincipalId, principalId, StringComparison.Ordinal))
            .Select(row => row.Summary);
        if (rooms.Count == 0) return summaries.ToList();

        var info = await ReadRoomsAsync(
            connection, principalId, rooms.Select(row => row.Summary.ConversationId).ToList(), ct);
        return summaries
            // One they left between the two reads is not theirs to see any more.
            .Concat(rooms.Where(row => info.ContainsKey(row.Summary.ConversationId))
                .Select(row => row.Summary with { Room = info[row.Summary.ConversationId] }))
            .OrderByDescending(row => row.LastActivityAt)
            .ThenByDescending(row => row.ConversationId, StringComparer.Ordinal)
            .Take(Math.Max(1, limit))
            .ToList();
    }

    /// <param name="from">A fixed table expression that names <c>conversations c</c>, never caller input.</param>
    /// <param name="where">A fixed condition on it, never caller input.</param>
    private static async Task<List<(string PrincipalId, ConversationSummary Summary)>> ListAsync(
        MySqlConnection connection, string from, string where,
        string channelId, string principalId, int limit, CancellationToken ct)
    {
        await using var command = new MySqlCommand(
            $"""
            SELECT c.id, c.principal_id, c.agent_name, c.external_ref, c.next_seq, c.retained_floor_seq,
                   c.last_activity_at, m.kind,
                   LEFT(JSON_UNQUOTE(JSON_EXTRACT(m.payload_json, '$.text')), @preview),
                   CHAR_LENGTH(JSON_UNQUOTE(JSON_EXTRACT(m.payload_json, '$.text')))
            FROM {from}
            -- The newest message of each conversation, found by walking its events back from the
            -- end along the primary key and stopping at the first one that is a message. What
            -- lies between the end and a message is a turn's progress, which is pruned after a
            -- day, so the walk is short. A scalar subquery rather than a lateral join, which
            -- older 8.0 servers do not have.
            LEFT JOIN conversation_events m
                   ON m.conversation_id = c.id
                  AND m.seq = (
                        SELECT x.seq
                        FROM conversation_events x
                        WHERE x.conversation_id = c.id AND x.kind IN (@k0, @k1, @k2, @k3)
                          -- A turn answered with a reaction alone said nothing (#878).
                          AND JSON_EXTRACT(x.payload_json, '$.reactionOnly') IS NULL
                        ORDER BY x.seq DESC
                        LIMIT 1)
            WHERE {where} AND c.channel_id = @channel
            ORDER BY c.last_activity_at DESC, c.id DESC
            LIMIT @limit
            """, connection);
        command.Parameters.AddWithValue("@principal", principalId);
        command.Parameters.AddWithValue("@channel", channelId);
        command.Parameters.AddWithValue("@limit", Math.Max(1, limit));
        command.Parameters.AddWithValue("@preview", ConversationLastMessage.MaxChars);

        var kinds = ReplyTarget.Kinds.Order(StringComparer.Ordinal).ToArray();
        for (var i = 0; i < 4; i++)
            command.Parameters.AddWithValue($"@k{i}", kinds[i]);

        var result = new List<(string, ConversationSummary)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var summary = ReadSummary(reader);
            if (!reader.IsDBNull(7))
            {
                var kind = reader.GetString(7);
                var text = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);
                var length = reader.IsDBNull(9) ? 0 : reader.GetInt64(9);
                summary = summary with
                {
                    LastMessage = new ConversationLastMessage
                    {
                        FromUser = string.Equals(kind, ConversationEventKind.SubmissionText, StringComparison.Ordinal),
                        Text = text,
                        Truncated = length > ConversationLastMessage.MaxChars,
                    },
                };
            }

            result.Add((reader.GetString(1), summary));
        }

        return result;
    }

    private static ConversationSummary ReadSummary(MySqlDataReader reader) => new()
    {
        ConversationId = reader.GetString(0),
        AgentName = reader.GetString(2),
        ExternalRef = reader.GetString(3),
        NextSeq = reader.GetUInt64(4),
        RetainedFloorSeq = reader.GetUInt64(5),
        LastActivityAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)),
    };

    // ────────────────────────────────────────────────────────────── whose is it

    public async Task<bool?> BelongsToAgentAsync(
        AgentTargetKind kind, string id, string agent, CancellationToken ct = default)
    {
        // A room (#877) belongs to every agent in it, and so do its attachments. What was sent to
        // one of them belongs to that one, whoever else is in the room, and still does after it has
        // left: the end of a turn it was running can be stored.
        const string Member = """
            IF(c.kind = 'room',
               EXISTS(SELECT 1 FROM conversation_agents x WHERE x.conversation_id = c.id AND x.agent_name = @agent),
               c.agent_name = @agent)
            """;

        var owns = kind switch
        {
            AgentTargetKind.Conversation or AgentTargetKind.Attachment => Member,
            AgentTargetKind.Message => "COALESCE(o.target_agent, c.agent_name) = @agent",
            _ => "IF(s.target_agent <> '', s.target_agent, c.agent_name) = @agent",
        };

        await using var connection = await OpenAsync(ct);
        await using var command = new MySqlCommand($"SELECT {owns} {OwnerSource(kind)}", connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@agent", agent);
        return await command.ExecuteScalarAsync(ct) is { } value and not DBNull ? Convert.ToBoolean(value) : null;
    }

    public async Task<string?> FindConversationIdAsync(AgentTargetKind kind, string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = new MySqlCommand($"SELECT c.id {OwnerSource(kind)}", connection);
        command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>The conversation <c>@id</c> belongs to, by one indexed lookup.</summary>
    /// <remarks>
    /// The relation these read never changes — a command, a submission, an attempt and an attachment
    /// belong to one conversation for life, and a direct conversation to one agent — so answering
    /// before the caller acts is sound, not a race. Who is in a room does change; what is queued for
    /// an agent that left is ended by the claim, inside its transaction.
    /// </remarks>
    private static string OwnerSource(AgentTargetKind kind) => kind switch
    {
        AgentTargetKind.Conversation =>
            "FROM conversations c WHERE c.id = @id",
        AgentTargetKind.Message =>
            """
            FROM command_outbox o
              JOIN conversations c ON c.id = o.conversation_id
             WHERE o.message_id = @id
            """,
        AgentTargetKind.Submission =>
            """
            FROM submissions s
              JOIN conversations c ON c.id = s.conversation_id
             WHERE s.id = @id
            """,
        AgentTargetKind.Attempt =>
            """
            FROM execution_attempts a
              JOIN submissions s ON s.id = a.submission_id
              JOIN conversations c ON c.id = s.conversation_id
             WHERE a.id = @id
            """,
        AgentTargetKind.Attachment =>
            """
            FROM conversation_attachments t
              JOIN conversations c ON c.id = t.conversation_id
             WHERE t.id = @id
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <param name="roomAgent">
    /// Which agent the caller appends for. In a room (#877) the row then carries that agent's own
    /// fence; in a direct conversation, which has one agent and one fence, it changes nothing.
    /// </param>
    private static async Task<ConversationRow?> LockConversationAsync(
        MySqlConnection connection, MySqlTransaction transaction, string conversationId, CancellationToken ct,
        string? roomAgent = null)
    {
        ConversationRow row;

        await using (var command = Command(
            """
            SELECT id, principal_id, next_seq, retained_floor_seq, appender_epoch, last_ordinal,
                   kind, title, state
            FROM conversations WHERE id = @id FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@id", conversationId);

            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;

            row = new ConversationRow(
                reader.GetString(0), reader.GetString(1),
                reader.GetUInt64(2), reader.GetUInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetUInt64(5));

            if (reader.GetString(6) != RoomKind) return row;

            row = row with
            {
                Room = new RoomRow(
                    reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                    IsOpen: reader.GetString(8) == "open", roomAgent),
            };
        }

        return roomAgent is null ? row : await WithRoomAgentFenceAsync(connection, transaction, row, ct);
    }

    // ────────────────────────────────────────────────────────────── accept (TX1a)

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// One transaction writes the submission, its attempt AND the command outbox row. That is not
    /// three writes that happen to be adjacent: a submission row with no command row, or a command
    /// row with no submission row, cannot be produced — including when the process is killed between
    /// them. A durable submission is therefore always dispatched, and one that is not durable is
    /// never dispatched.
    /// </para>
    /// <para>
    /// The conversation row is already locked when <c>next_seq</c> is read, so the accept floor
    /// comes for free and is <b>stored</b> on the submission. Reading it outside the transaction
    /// would let an append land between the read and the insert, and the floor would then point past
    /// the submission's own first event.
    /// </para>
    /// <para>
    /// <b>#305 — the transcript entry is appended HERE</b>, when the submission becomes durable,
    /// and it takes exactly that floor. Two consequences worth stating, because both are easy to
    /// lose in a later refactor:
    /// </para>
    /// <list type="bullet">
    ///   <item>The floor is now a seq that exists rather than one that is predicted, so
    ///   <c>acceptedSeq</c> names a real event on every path.</item>
    ///   <item>Two accepts on one conversation serialize on the row lock and now consume a seq
    ///   each, so an earlier submission's entry always sorts before a later one's. Before, neither
    ///   accept advanced <c>next_seq</c> and both stored the SAME floor.</item>
    /// </list>
    /// </remarks>
    public async Task<AcceptSubmissionResult> AcceptSubmissionAsync(
        AcceptSubmissionRequest request, CancellationToken ct = default)
    {
        // The route enforces this before anything becomes durable, so reaching it here is a
        // programming error rather than a client one. Checked anyway: the transcript's "never
        // truncated" property is what lets a client render a stored message as the whole message,
        // and an unenforced property is a comment.
        if (request.TranscriptText is { } text
            && System.Text.Encoding.UTF8.GetByteCount(text) > ProtocolLimits.MaxInboundTextBytes)
        {
            throw new ArgumentException(
                $"transcript text exceeds {ProtocolLimits.MaxInboundTextBytes} bytes; the caller must "
                + "reject an over-cap submission before it becomes durable, because the transcript "
                + "entry is never truncated.",
                nameof(request));
        }

        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var conversation = await LockConversationAsync(connection, transaction, request.ConversationId, ct)
            ?? throw new ConversationNotFoundException();

        if (request.IdempotencyKey is { } key)
        {
            var existing = await ReadSubmissionByKeyAsync(connection, transaction, request.ConversationId, key, ct);
            if (existing is not null)
            {
                await transaction.CommitAsync(ct);
                return ResolveReplay(existing, request.PayloadFingerprint);
            }
        }

        // Again, under the lock: the command already quotes the message, which may have been
        // deleted since the route looked it up (#986).
        if (request.ReplyToEventId is { } replyTo
            && await ReadReplyTargetAsync(connection, transaction, request.ConversationId, replyTo, ct) is null)
            return new AcceptSubmissionResult { Outcome = AcceptOutcome.ReplyTargetNotFound };

        var submissionId = Ulid.NewUlid();
        var attemptId = Ulid.NewUlid();
        var messageId = Ulid.NewUlid();

        // The wire acceptedSeq: the first seq any event about this submission can occupy.
        var acceptFloorSeq = conversation.NextSeq;

        try
        {
            await InsertSubmissionAsync(
                connection, transaction, submissionId, attemptId, request.ConversationId,
                request.ExternalSubmissionId, request.IdempotencyKey, request.PayloadFingerprint,
                acceptFloorSeq, targetAgent: string.Empty, authorPrincipalId: null, ct);
        }
        catch (MySqlException e) when (e.Number == DuplicateKeyError)
        {
            // Lost the race on ux_sub_idem. Re-read the winner's row and return the winner's result.
            await transaction.RollbackAsync(ct);

            if (request.IdempotencyKey is not { } lostKey)
                throw;

            await using var reread = await OpenAsync(ct);
            await using var rereadTransaction = await reread.BeginTransactionAsync(ct);
            var winner = await ReadSubmissionByKeyAsync(reread, rereadTransaction, request.ConversationId, lostKey, ct);
            await rereadTransaction.CommitAsync(ct);

            return winner is null
                ? throw new InvalidOperationException("duplicate key on ux_sub_idem but no winning row could be read")
                : ResolveReplay(winner, request.PayloadFingerprint);
        }

        // #308. BETWEEN the submissions INSERT and the submission.text append, and both halves of
        // that sentence matter.
        //
        // After the INSERT, because the bind stamps `submission_id`. Before the append, because the
        // descriptors go ON that event and `event_seq` is the floor the event is about to take.
        //
        // And inside this transaction rather than after it: a crash between accept and a later bind
        // would leave a submission.text referencing an unbound row the sweep is entitled to collect
        // as "sealed, never submitted" — a transcript entry whose image a background job deletes
        // minutes later (MUST NOT 4).
        //
        // A shortfall throws, and `await using` rolls the whole transaction back: no submission row,
        // no transcript entry, no command outbox row. Accepting the text without its image is the
        // lie MUST NOT 1 forbids.
        IReadOnlyList<AttachmentDescriptor>? descriptors = null;

        if (request.AttachmentIds is { Count: > 0 } attachmentIds)
        {
            var bound = await BindAttachmentsAsync(
                connection, transaction, request.ConversationId, submissionId,
                eventSeq: acceptFloorSeq, attachmentIds, ct);
            descriptors = Describe(request.Forwarded is null ? bound : InOrder(bound, attachmentIds));
        }

        // #305. Outside the catch above on purpose: that filter exists to recognise a lost race on
        // ux_sub_idem, and a duplicate key from ux_event_id reaching it would be read as one.
        //
        // Null for a cancel, which goes through this transaction but is not something the user said.
        if (request.TranscriptText is { } transcript)
        {
            // Unfenced: this is the accept path, not the agent's append stream. The conversation row
            // is locked, which is what actually serializes next_seq.
            var appended = await WriteEventAsync(
                connection, transaction, conversation,
                eventId: request.TranscriptEventId ?? Ulid.NewUlid(),
                kind: ConversationEventKind.SubmissionText,
                // `descriptors` is null for a text-only submission, and WhenWritingNull then omits
                // the key entirely — so the stored payload is byte-identical to the pre-#308 one and
                // no deployed client sees a shape change (AC-4, AC-26).
                payloadJson: FleetProtocolJson.Serialize(
                    new SubmissionTextPayload
                    {
                        Text = transcript, Attachments = descriptors, ReplyToEventId = request.ReplyToEventId,
                        Transcribed = request.Transcribed == true ? true : null, Forwarded = request.Forwarded,
                    }),
                submissionId: submissionId,
                attemptId: null,
                retentionClass: EventRetentionClass.Durable,
                isTerminal: false,
                ordinal: null,
                actor: null,
                ct);

            // The floor was read from the same locked row a few statements ago, so this cannot
            // disagree unless someone appends between them without the lock — which is the one thing
            // that would silently break `afterSeq = acceptedSeq - 1` for every client.
            if (appended != acceptFloorSeq)
                throw new InvalidOperationException(
                    $"submission.text took seq {appended} but the stored accept floor is "
                    + $"{acceptFloorSeq}; an append landed inside the accept transaction.");
        }

        await WriteCommandOutboxAsync(
            connection, transaction,
            messageId: messageId,
            conversationId: request.ConversationId,
            submissionId: submissionId,
            kind: request.CommandKind,
            payloadJson: request.CommandPayloadJson,
            targetAgent: null,
            ct);

        await transaction.CommitAsync(ct);

        return new AcceptSubmissionResult
        {
            Outcome = AcceptOutcome.Accepted,
            SubmissionId = submissionId,
            ExternalSubmissionId = request.ExternalSubmissionId,
            AcceptedSeq = acceptFloorSeq,
        };
    }

    /// <summary>The submission row and its first attempt.</summary>
    /// <param name="targetAgent">The room's agent it is for (#877). Empty in a direct conversation.</param>
    /// <param name="authorPrincipalId">
    /// Who wrote it, in a room. Null in a direct conversation, and for a room's cancel, which nobody
    /// may cancel in turn.
    /// </param>
    private async Task InsertSubmissionAsync(
        MySqlConnection connection, MySqlTransaction transaction,
        string submissionId, string attemptId, string conversationId, string externalRef,
        string? idempotencyKey, string payloadFingerprint, ulong acceptFloorSeq,
        string targetAgent, string? authorPrincipalId, CancellationToken ct)
    {
        await using (var insert = Command(
            """
            INSERT INTO submissions
              (id, conversation_id, external_ref, idempotency_key, payload_fingerprint, accept_floor_seq,
               target_agent, author_principal_id)
            VALUES (@id, @conv, @ref, @key, @fingerprint, @floor, @agent, @author)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("@id", submissionId);
            insert.Parameters.AddWithValue("@conv", conversationId);
            insert.Parameters.AddWithValue("@ref", externalRef);
            insert.Parameters.AddWithValue("@key", (object?)idempotencyKey ?? DBNull.Value);
            insert.Parameters.AddWithValue("@fingerprint", PayloadFingerprint.ForColumn(payloadFingerprint));
            insert.Parameters.AddWithValue("@floor", acceptFloorSeq);
            insert.Parameters.AddWithValue("@agent", targetAgent);
            insert.Parameters.AddWithValue("@author", (object?)authorPrincipalId ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(ct);
        }

        // The attempt is inserted ALREADY LEASED to this service, so the reconciler's predicate
        // never reads a NULL lease. Ownership transfers to the agent at the disposition — not at
        // turn start, which only starts a turn.
        await using (var attempt = Command(
            """
            INSERT INTO execution_attempts
              (id, submission_id, attempt, lease_owner, lease_expires_at)
            VALUES (@id, @sub, 1, @owner, UTC_TIMESTAMP(6) + INTERVAL @lease SECOND)
            """, connection, transaction))
        {
            attempt.Parameters.AddWithValue("@id", attemptId);
            attempt.Parameters.AddWithValue("@sub", submissionId);
            attempt.Parameters.AddWithValue("@owner", _serviceOwner);
            attempt.Parameters.AddWithValue("@lease", (int)_options.LeaseDuration.TotalSeconds);
            await attempt.ExecuteNonQueryAsync(ct);
        }
    }

    private sealed record SubmissionRow(
        string Id, string ExternalRef, string Fingerprint, string State,
        ulong AcceptFloorSeq, ulong? AcceptedSeq, ulong? TerminalSeq);

    private static async Task<SubmissionRow?> ReadSubmissionByKeyAsync(
        MySqlConnection connection, MySqlTransaction? transaction,
        string conversationId, string key, CancellationToken ct)
    {
        await using var command = Command(
            """
            SELECT id, external_ref, payload_fingerprint, state, accept_floor_seq, accepted_seq, terminal_seq
            FROM submissions
            WHERE conversation_id = @conv AND idempotency_key = @key
            """, connection, transaction);
        command.Parameters.AddWithValue("@conv", conversationId);
        command.Parameters.AddWithValue("@key", key);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return new SubmissionRow(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetUInt64(4),
            reader.IsDBNull(5) ? null : reader.GetUInt64(5),
            reader.IsDBNull(6) ? null : reader.GetUInt64(6));
    }

    /// <summary>
    /// Decides which of #276 §7's outcomes a same-key arrival is.
    /// </summary>
    private static AcceptSubmissionResult ResolveReplay(SubmissionRow existing, string fingerprint)
    {
        if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
            return new AcceptSubmissionResult { Outcome = AcceptOutcome.Conflict };

        // A submission the reconciler abandoned BEFORE any disposition is terminal with a
        // terminal_seq and a NULL accepted_seq — so "replay the original submission.accepted" has
        // nothing to replay. It still gets a 201, carrying its stored floor, because the client has
        // to be able to stop retrying and the terminal is the only durable record it has. Catching
        // up from that floor returns the outcome_unknown that explains it.
        var dispositionKnown = existing.AcceptedSeq is not null || existing.TerminalSeq is not null;

        return new AcceptSubmissionResult
        {
            Outcome = dispositionKnown ? AcceptOutcome.Replay : AcceptOutcome.ReplayPending,
            SubmissionId = existing.Id,
            ExternalSubmissionId = existing.ExternalRef,

            // The SAME value at first accept, on an idempotent replay and on the abandoned replay.
            // Never accepted_seq, which is NULL until the disposition.
            AcceptedSeq = dispositionKnown ? existing.AcceptFloorSeq : null,
        };
    }

    // ────────────────────────────────────────────────────────────── catch-up

    /// <inheritdoc/>
    /// <remarks>
    /// The floor and the events are read in ONE transaction, so garbage collection running between
    /// the two statements cannot produce a short read the client would mistake for the end of
    /// history.
    /// </remarks>
    public async Task<ReplyTarget?> FindReplyTargetAsync(
        string conversationId, string eventId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadReplyTargetAsync(connection, transaction: null, conversationId, eventId, ct);
    }

    private static async Task<ReplyTarget?> ReadReplyTargetAsync(
        MySqlConnection connection, MySqlTransaction? transaction,
        string conversationId, string eventId, CancellationToken ct)
    {
        // By event id (unique), and by conversation in the same statement: an id that exists in
        // another conversation is the same answer as one that exists nowhere.
        await using var command = Command(
            """
            SELECT kind, JSON_UNQUOTE(JSON_EXTRACT(payload_json, '$.text')), actor_kind, actor_id, actor_name,
                   JSON_EXTRACT(payload_json, '$.forwarded'), JSON_EXTRACT(payload_json, '$.attachments[*].attachmentId')
            FROM conversation_events
            WHERE event_id = @event AND conversation_id = @conversation
              AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(payload_json, '$.reactionOnly')), '') <> 'true'
            """, connection, transaction);
        command.Parameters.AddWithValue("@event", eventId);
        command.Parameters.AddWithValue("@conversation", conversationId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        var kind = reader.GetString(0);
        if (!ReplyTarget.Kinds.Contains(kind)) return null;

        return new ReplyTarget
        {
            Kind = kind,
            Text = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
            Actor = ReadActor(reader, 2),
            Forwarded = reader.IsDBNull(5) ? null : FleetProtocolJson.Deserialize<ForwardedMessage>(reader.GetString(5)),
            AttachmentIds = reader.IsDBNull(6) ? [] : FleetProtocolJson.Deserialize<string[]>(reader.GetString(6)) ?? [],
        };
    }

    public Task<ReadConversationResult> ReadAsync(
        ReadConversationRequest request, CancellationToken ct = default) =>
        ReadAsync(request, authorized: false, ct);

    /// <param name="authorized">
    /// True only for <see cref="TailAsync"/>, which reads behind a check the route has made.
    /// </param>
    private async Task<ReadConversationResult> ReadAsync(
        ReadConversationRequest request, bool authorized, CancellationToken ct)
    {
        if (request.Limit < 1 || request.Limit > _options.MaxReadLimit)
            throw new InvalidCursorException($"limit must be between 1 and {_options.MaxReadLimit}");

        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var conversation = await LockConversationAsync(connection, transaction, request.ConversationId, ct)
            ?? throw new ConversationNotFoundException();

        if (!authorized)
            await RequireParticipantAsync(connection, transaction, conversation, request.PrincipalId, ct);

        if (request.BeforeSeq is { } beforeSeq)
            return await ReadBackwardAsync(connection, transaction, request, conversation, beforeSeq, ct);

        var around = request.AroundEventId is { } eventId
            ? await FindSeqAsync(connection, transaction, conversation, eventId, ct) ?? throw new EventNotFoundException()
            : request.AroundSeq;
        if (around is { } aroundSeq)
            return await ReadAroundAsync(connection, transaction, request, conversation, aroundSeq, ct);

        // A cursor at or beyond next_seq means client corruption or a restored backup. Rejected,
        // never clamped — clamping hides exactly the condition worth knowing about.
        if (request.AfterSeq >= conversation.NextSeq)
            throw new InvalidCursorException("cursor is at or beyond the end of this conversation");

        ConversationReplayGapPayload? gap = null;
        var from = request.AfterSeq + 1;

        if (from < conversation.RetainedFloorSeq)
        {
            // Durable history the reader will never receive. Synthetic and unsequenced: sequencing
            // it would give it the newest seq and sort it AFTER the suffix it announces.
            gap = new ConversationReplayGapPayload
            {
                FromSeq = from,
                ToSeq = conversation.RetainedFloorSeq - 1,
                RetainedFloorSeq = conversation.RetainedFloorSeq,
            };
            from = conversation.RetainedFloorSeq;
        }

        var events = new List<StoredEvent>();

        await using (var command = Command(
            """
            SELECT seq, event_id, kind, emitted_at, payload_json, is_terminal, retention_class,
                   submission_id, attempt_id, actor_kind, actor_id, actor_name
            FROM conversation_events
            WHERE conversation_id = @conv AND seq >= @from
            ORDER BY seq
            LIMIT @limit
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@conv", request.ConversationId);
            command.Parameters.AddWithValue("@from", from);

            // One more than asked, so hasMore is observed rather than guessed.
            command.Parameters.AddWithValue("@limit", request.Limit + 1);

            await ReadEventRowsAsync(command, events, ct);
        }

        // Not for the stream, which delivers events and no snapshot.
        var reactions = authorized
            ? null
            : await ReadReactionsAsync(connection, transaction, conversation.Id, events.Take(request.Limit), ct);
        await transaction.CommitAsync(ct);

        var hasMore = events.Count > request.Limit;
        if (hasMore) events.RemoveAt(events.Count - 1);

        return new ReadConversationResult
        {
            Gap = gap,
            Events = events,

            // The cursor the CLIENT should send next. It is the last seq delivered, not next_seq:
            // `afterSeq` means "processed up to and including", so handing back next_seq would skip
            // whatever is appended between this read and the next one.
            NextAfterSeq = events.Count > 0 ? events[^1].Seq : request.AfterSeq,
            HasMore = hasMore,
            Reactions = reactions,

            // Both read from the conversation row inside THIS transaction, so they cannot disagree
            // with the page they arrived with.
            NextSeq = conversation.NextSeq,
            RetainedFloorSeq = conversation.RetainedFloorSeq,
        };
    }

    /// <summary>
    /// The newest retained events below <paramref name="beforeSeq"/>, oldest first (#832): what a
    /// client reads to open a long conversation at its end, and then to page up into it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Served by the primary key <c>(conversation_id, seq)</c> read backwards — a range scan from
    /// <c>beforeSeq</c> down that stops after <c>limit + 1</c> rows — so it needs no new index and
    /// costs the same at the end of a long conversation as at the start of a short one.
    /// </para>
    /// <para>
    /// Bounded below by the retained floor, so <c>hasMore</c> means "there is retained history
    /// further up", never "there was once history further up". There is no gap here: a gap tells a
    /// forward reader its cursor fell beneath the floor, and a backward reader has no cursor there.
    /// </para>
    /// </remarks>
    private static async Task<ReadConversationResult> ReadBackwardAsync(
        MySqlConnection connection, MySqlTransaction transaction, ReadConversationRequest request,
        ConversationRow conversation, ulong beforeSeq, CancellationToken ct)
    {
        // Rejected, never clamped, exactly as a forward cursor beyond the end is: a beforeSeq past
        // next_seq names events that do not exist yet.
        if (beforeSeq < 1 || beforeSeq > conversation.NextSeq)
            throw new InvalidCursorException("beforeSeq is outside this conversation");

        var events = new List<StoredEvent>();
        await using (var command = Command(
            """
            SELECT seq, event_id, kind, emitted_at, payload_json, is_terminal, retention_class,
                   submission_id, attempt_id, actor_kind, actor_id, actor_name
            FROM conversation_events
            WHERE conversation_id = @conv AND seq < @before AND seq >= @floor
            ORDER BY seq DESC
            LIMIT @limit
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@conv", request.ConversationId);
            command.Parameters.AddWithValue("@before", beforeSeq);
            command.Parameters.AddWithValue("@floor", conversation.RetainedFloorSeq);

            // One more than asked, so hasMore is observed rather than guessed.
            command.Parameters.AddWithValue("@limit", request.Limit + 1);
            await ReadEventRowsAsync(command, events, ct);
        }

        var reactions = await ReadReactionsAsync(
            connection, transaction, conversation.Id, events.Take(request.Limit), ct);
        await transaction.CommitAsync(ct);

        var hasMore = events.Count > request.Limit;
        if (hasMore) events.RemoveAt(events.Count - 1);

        // Read newest first to stop at the limit; returned oldest first, as every page is, so a
        // client applies a backward page exactly as it applies a forward one.
        events.Reverse();

        return new ReadConversationResult
        {
            Events = events,
            NextAfterSeq = beforeSeq - 1,
            HasMore = hasMore,
            Reactions = reactions,
            NextSeq = conversation.NextSeq,
            RetainedFloorSeq = conversation.RetainedFloorSeq,
        };
    }

    /// <summary>Where a retained event of this conversation is, or null when the id names none (#978).</summary>
    private static async Task<ulong?> FindSeqAsync(
        MySqlConnection connection, MySqlTransaction transaction, ConversationRow conversation,
        string eventId, CancellationToken ct)
    {
        await using var command = Command(
            """
            SELECT seq FROM conversation_events
            WHERE event_id = @event AND conversation_id = @conv AND seq >= @floor
            """, connection, transaction);
        command.Parameters.AddWithValue("@event", eventId);
        command.Parameters.AddWithValue("@conv", conversation.Id);
        command.Parameters.AddWithValue("@floor", conversation.RetainedFloorSeq);
        return await command.ExecuteScalarAsync(ct) is { } seq ? Convert.ToUInt64(seq) : null;
    }

    /// <summary>
    /// A window centred on <paramref name="aroundSeq"/> (#833): up to half the limit below it, then
    /// it and what follows, oldest first — so a client can jump to an old message and page both ways
    /// from there. Two range scans of the primary key, each bounded by its share of the limit.
    /// </summary>
    private static async Task<ReadConversationResult> ReadAroundAsync(
        MySqlConnection connection, MySqlTransaction transaction, ReadConversationRequest request,
        ConversationRow conversation, ulong aroundSeq, CancellationToken ct)
    {
        // An event's seq is below next_seq; anything else names no event. Rejected, never clamped.
        if (aroundSeq < 1 || aroundSeq >= conversation.NextSeq)
            throw new InvalidCursorException("aroundSeq is outside this conversation");

        var olderShare = request.Limit / 2;
        var newerShare = request.Limit - olderShare;

        var older = new List<StoredEvent>();
        await using (var command = Command(
            """
            SELECT seq, event_id, kind, emitted_at, payload_json, is_terminal, retention_class,
                   submission_id, attempt_id, actor_kind, actor_id, actor_name
            FROM conversation_events
            WHERE conversation_id = @conv AND seq < @around AND seq >= @floor
            ORDER BY seq DESC
            LIMIT @limit
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@conv", request.ConversationId);
            command.Parameters.AddWithValue("@around", aroundSeq);
            command.Parameters.AddWithValue("@floor", conversation.RetainedFloorSeq);
            command.Parameters.AddWithValue("@limit", olderShare + 1);
            await ReadEventRowsAsync(command, older, ct);
        }

        var newer = new List<StoredEvent>();
        await using (var command = Command(
            """
            SELECT seq, event_id, kind, emitted_at, payload_json, is_terminal, retention_class,
                   submission_id, attempt_id, actor_kind, actor_id, actor_name
            FROM conversation_events
            WHERE conversation_id = @conv AND seq >= @around AND seq >= @floor
            ORDER BY seq
            LIMIT @limit
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@conv", request.ConversationId);
            command.Parameters.AddWithValue("@around", aroundSeq);
            command.Parameters.AddWithValue("@floor", conversation.RetainedFloorSeq);
            command.Parameters.AddWithValue("@limit", newerShare + 1);
            await ReadEventRowsAsync(command, newer, ct);
        }

        var reactions = await ReadReactionsAsync(
            connection, transaction, conversation.Id, older.Take(olderShare).Concat(newer.Take(newerShare)), ct);
        await transaction.CommitAsync(ct);

        var hasOlder = older.Count > olderShare;
        if (hasOlder) older.RemoveAt(older.Count - 1);
        older.Reverse();
        var hasNewer = newer.Count > newerShare;
        if (hasNewer) newer.RemoveAt(newer.Count - 1);

        var events = older.Concat(newer).ToList();
        return new ReadConversationResult
        {
            Events = events,
            NextAfterSeq = events.Count > 0 ? events[^1].Seq : aroundSeq - 1,
            HasMore = hasNewer,
            HasOlder = hasOlder,
            HasNewer = hasNewer,
            Reactions = reactions,
            NextSeq = conversation.NextSeq,
            RetainedFloorSeq = conversation.RetainedFloorSeq,
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The whole query as one case-insensitive, literal substring (the agents' chat history tools,
    /// <see cref="MySqlChatHistoryReadStore"/>, match each word) of the text of the four message kinds, with no new
    /// index and no second copy of anything. One conversation and its retained history bound the
    /// scan; newest first by seq, paged by seq.
    /// </para>
    /// <para>
    /// Ownership is checked inside the same transaction, and another principal's conversation is not
    /// found, as for every read.
    /// </para>
    /// </remarks>
    public async Task<SearchConversationResult> SearchAsync(
        SearchConversationRequest request, CancellationToken ct = default)
    {
        if (request.Limit < 1 || request.Limit > _options.MaxReadLimit)
            throw new InvalidCursorException($"limit must be between 1 and {_options.MaxReadLimit}");

        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var conversation = await LockConversationAsync(connection, transaction, request.ConversationId, ct)
            ?? throw new ConversationNotFoundException();
        await RequireParticipantAsync(connection, transaction, conversation, request.PrincipalId, ct);

        if (request.BeforeSeq is { } before && (before < 1 || before > conversation.NextSeq))
            throw new InvalidCursorException("beforeSeq is outside this conversation");

        var matches = new List<SearchMatch>(request.Limit + 1);
        await using (var command = Command(
            $"""
             SELECT e.seq, e.event_id, e.kind, e.emitted_at, {MySqlChatHistoryReadStore.TextExpression},
                    e.actor_kind, e.actor_id, e.actor_name
               FROM conversation_events e
              WHERE e.conversation_id = @conv
                AND e.seq >= @floor
                AND e.seq < @before
                AND e.kind IN ({MySqlChatHistoryReadStore.KindList})
                AND LOWER({MySqlChatHistoryReadStore.TextExpression}) LIKE @pattern ESCAPE '!'
              ORDER BY e.seq DESC
              LIMIT @limit
             """, connection, transaction))
        {
            command.Parameters.AddWithValue("@conv", request.ConversationId);
            command.Parameters.AddWithValue("@floor", conversation.RetainedFloorSeq);
            command.Parameters.AddWithValue("@before", request.BeforeSeq ?? conversation.NextSeq);
            command.Parameters.AddWithValue("@pattern",
                "%" + MySqlChatHistoryReadStore.EscapeLike(request.Query.ToLowerInvariant()) + "%");

            // One more than asked, so hasMore is observed rather than guessed.
            command.Parameters.AddWithValue("@limit", request.Limit + 1);

            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                matches.Add(new SearchMatch
                {
                    Seq = reader.GetUInt64(0),
                    EventId = reader.GetString(1),
                    Kind = reader.GetString(2),
                    EmittedAt = new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero),
                    Text = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    Actor = ReadActor(reader, 5),
                });
            }
        }

        await transaction.CommitAsync(ct);

        var hasMore = matches.Count > request.Limit;
        if (hasMore) matches.RemoveAt(matches.Count - 1);
        return new SearchConversationResult { Matches = matches, HasMore = hasMore };
    }

    private static async Task ReadEventRowsAsync(MySqlCommand command, List<StoredEvent> events, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            events.Add(new StoredEvent
            {
                Seq = reader.GetUInt64(0),
                EventId = reader.GetString(1),
                Kind = reader.GetString(2),
                EmittedAt = new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero),
                PayloadJson = reader.IsDBNull(4) ? null : reader.GetString(4),
                IsTerminal = reader.GetBoolean(5),
                RetentionClass = ParseRetention(reader.GetString(6)),
                SubmissionId = reader.IsDBNull(7) ? null : reader.GetString(7),
                AttemptId = reader.IsDBNull(8) ? null : reader.GetString(8),
                Actor = ReadActor(reader, 9),
            });
        }
    }

    /// <summary>The three actor columns from <paramref name="ordinal"/> on. NULL in a direct conversation.</summary>
    private static EventActor? ReadActor(MySqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : new EventActor(reader.GetString(ordinal), reader.GetString(ordinal + 1), reader.GetString(ordinal + 2));

    private static EventRetentionClass ParseRetention(string value) =>
        value switch
        {
            "ephemeral" => EventRetentionClass.Ephemeral,
            "durable" => EventRetentionClass.Durable,
            _ => throw new InvalidOperationException($"unknown retention class '{value}'"),
        };

    internal static string RetentionColumn(EventRetentionClass value) =>
        value switch
        {
            EventRetentionClass.Ephemeral => "ephemeral",
            EventRetentionClass.Durable => "durable",
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    // ────────────────────────────────────────────────────────────── cursor

    /// <inheritdoc/>
    /// <remarks>
    /// Cursors are monotonic: <c>GREATEST</c> means a lower value is not an error, it is simply not
    /// a move. A cursor that could go backwards would let a restarted client re-request history it
    /// had already acknowledged, and the server would have no way to tell that from real progress.
    /// </remarks>
    public async Task AckCursorAsync(AckCursorRequest request, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var conversation = await LockConversationAsync(connection, transaction, request.ConversationId, ct)
            ?? throw new ConversationNotFoundException();

        var readSeq = request.ReadSeq ?? request.DeliveredSeq;

        if (request.DeliveredSeq >= conversation.NextSeq || readSeq >= conversation.NextSeq)
            throw new InvalidCursorException("cursor is at or beyond the end of this conversation");

        if (readSeq > request.DeliveredSeq)
            throw new InvalidCursorException("readSeq cannot exceed deliveredSeq");

        await using (var command = Command(
            """
            INSERT INTO client_cursors (client_instance_id, conversation_id, delivered_seq, read_seq)
            VALUES (@ci, @conv, @delivered, @read)
            ON DUPLICATE KEY UPDATE
              delivered_seq = GREATEST(delivered_seq, VALUES(delivered_seq)),
              read_seq      = GREATEST(read_seq,      VALUES(read_seq))
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@ci", request.ClientInstanceId);
            command.Parameters.AddWithValue("@conv", request.ConversationId);
            command.Parameters.AddWithValue("@delivered", request.DeliveredSeq);
            command.Parameters.AddWithValue("@read", readSeq);
            await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }
}

/// <summary>The conversation does not exist, or does not belong to the caller.</summary>
/// <remarks>
/// Deliberately one exception for both, so the two are indistinguishable to a caller and there is no
/// existence oracle.
/// </remarks>
public sealed class ConversationNotFoundException() : Exception("The conversation is not open.");

/// <summary>A cursor or limit that is not a valid position. Never clamped.</summary>
public sealed class InvalidCursorException(string message) : Exception(message);

/// <summary>A read around an event (#978) named none this conversation holds.</summary>
public sealed class EventNotFoundException() : Exception("The event is not in this conversation.");
