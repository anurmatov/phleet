using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace Fleet.Conversations;

/// <summary>
/// <see cref="IChatHistoryReadStore"/> over the conversation event store.
/// </summary>
/// <remarks>
/// <para>
/// No schema change and no second copy: the transcript is read where it lives. The scan is bounded
/// by construction — an agent's own conversations (normally one per person, and there is one
/// person), the four message kinds, and the durable retention the deployment set — so a substring
/// match over the JSON text is adequate, and a full-text index is not worth a migration yet.
/// </para>
/// <para>
/// ⚠️ No text, query or id in any log line. A failure is logged by its exception type alone.
/// </para>
/// </remarks>
public sealed class MySqlChatHistoryReadStore : IChatHistoryReadStore
{
    /// <summary>The channel first-party clients open conversations on.</summary>
    public const string ClientChannelId = "client";

    internal const string TextExpression = "JSON_UNQUOTE(JSON_EXTRACT(e.payload_json, '$.text'))";

    private readonly string _connectionString;
    private readonly ILogger _logger;

    public MySqlChatHistoryReadStore(string connectionString, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A conversation connection string is required.", nameof(connectionString));

        _connectionString = connectionString;
        _logger = logger;
    }

    internal static string KindList { get; } =
        string.Join(", ", ReplyTarget.Kinds.Order(StringComparer.Ordinal).Select(kind => $"'{kind}'"));

    /// <summary>
    /// Scope applied inside every query: direct conversations owned by <c>@agent</c>, plus open
    /// group rooms where <c>@agent</c> is currently a participant in <c>conversation_agents</c>. A
    /// NULL <c>@agent</c> is every conversation of the channel (#986).
    /// </summary>
    internal const string ScopePredicate =
        """
        c.channel_id = @channel
        AND (
          @agent IS NULL
          OR (c.kind = 'direct' AND c.agent_name = @agent)
          OR (c.kind = 'room' AND c.state = 'open'
              AND EXISTS (
                SELECT 1 FROM conversation_agents ca
                 WHERE ca.conversation_id = c.id AND ca.agent_name = @agent
              ))
        )
        """;

    /// <summary>
    /// A message: one of the four kinds, unless it is the end of a turn that said nothing, which is
    /// also what a deleted answer leaves behind (#986).
    /// </summary>
    private static readonly string MessagePredicate =
        $"e.kind IN ({KindList}) AND JSON_EXTRACT(e.payload_json, '$.reactionOnly') IS NULL";

    /// <summary>What <see cref="Read"/> reads, in its order.</summary>
    private const string Columns =
        $"""
         e.event_id, e.conversation_id, e.kind, e.emitted_at, {TextExpression},
         c.kind, c.title, e.actor_kind, e.actor_name, e.actor_id, c.agent_name, c.principal_id
         """;

    /// <summary>
    /// Who wrote a message. A room's events carry their author; a direct conversation's do not
    /// (<c>actor_*</c> is NULL there), so its author is the conversation's own agent or person.
    /// </summary>
    /// <remarks>
    /// A person's name is stored only with what they said in rooms. The last branch finds the ids a
    /// name goes with, in the rooms this agent reads (<see cref="ScopePredicate"/> again), so a name
    /// finds that person's direct messages too and not their room messages alone. <c>agent_name</c>
    /// is an ascii column, which MySQL refuses to compare with a name in another script unconverted.
    /// </remarks>
    private const string SenderPredicate =
        $"""
         (
           LOWER(e.actor_name) = @sender
           OR LOWER(e.actor_id) = @sender
           OR (c.kind = 'direct' AND e.kind <> @userKind AND LOWER(CONVERT(c.agent_name USING utf8mb4)) = @sender)
           OR (c.kind = 'direct' AND e.kind = @userKind AND (
                LOWER(c.principal_id) = @sender
                OR c.principal_id IN (
                  SELECT e.actor_id
                    FROM conversation_events e
                    JOIN conversations c ON c.id = e.conversation_id
                   WHERE {ScopePredicate}
                     AND e.actor_kind = 'user' AND LOWER(e.actor_name) = @sender
                )
              ))
         )
         """;

    public async Task<ChatHistoryPage> SearchAsync(string? agentName, ChatHistoryQuery query, CancellationToken ct = default)
    {
        // The scope is in the statement: the agent's own direct conversations and open rooms on
        // the client channel. Every optional filter is an extra AND; none can widen it.
        var sql = new System.Text.StringBuilder(
            $"""
             SELECT {Columns}
               FROM conversation_events e
               JOIN conversations c ON c.id = e.conversation_id
              WHERE {ScopePredicate}
                AND {MessagePredicate}
             """);

        if (query.FromUser is true) sql.Append(" AND e.kind = @userKind");
        if (query.FromUser is false) sql.Append(" AND e.kind <> @userKind");
        if (query.Since is not null) sql.Append(" AND e.emitted_at >= @since");
        if (query.Until is not null) sql.Append(" AND e.emitted_at < @until");
        if (query.Before is not null)
            sql.Append(" AND (e.emitted_at < @beforeAt OR (e.emitted_at = @beforeAt AND e.event_id < @beforeId))");
        if (query.ConversationId is not null) sql.Append(" AND e.conversation_id = @conversationId");
        if (query.Sender is not null) sql.Append(" AND ").Append(SenderPredicate);
        for (var i = 0; i < query.Terms.Count; i++)
            sql.Append($" AND LOWER({TextExpression}) LIKE @term_{i} ESCAPE '!'");

        sql.Append(" ORDER BY e.emitted_at DESC, e.event_id DESC LIMIT @take");

        try
        {
            await using var connection = new MySqlConnection(_connectionString);
            await connection.OpenAsync(ct);
            await using var command = new MySqlCommand(sql.ToString(), connection);

            command.Parameters.AddWithValue("@agent", agentName);
            command.Parameters.AddWithValue("@channel", ClientChannelId);
            command.Parameters.AddWithValue("@userKind", ConversationEventKind.SubmissionText);
            if (query.Since is { } since) command.Parameters.AddWithValue("@since", since.UtcDateTime);
            if (query.Until is { } until) command.Parameters.AddWithValue("@until", until.UtcDateTime);
            if (query.Before is { } before)
            {
                command.Parameters.AddWithValue("@beforeAt", before.At.UtcDateTime);
                command.Parameters.AddWithValue("@beforeId", before.EventId);
            }
            if (query.ConversationId is { } conversationId)
                command.Parameters.AddWithValue("@conversationId", conversationId);
            if (query.Sender is { } sender)
                command.Parameters.AddWithValue("@sender", sender.ToLowerInvariant());
            for (var i = 0; i < query.Terms.Count; i++)
                command.Parameters.AddWithValue($"@term_{i}", "%" + EscapeLike(query.Terms[i].ToLowerInvariant()) + "%");

            // One more than asked for, to know whether there is a next page without counting.
            command.Parameters.AddWithValue("@take", query.Limit + 1);

            var items = new List<ChatHistoryMessage>(query.Limit + 1);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) items.Add(Read(reader));

            if (items.Count <= query.Limit) return new ChatHistoryPage(items, null);

            items.RemoveAt(items.Count - 1);
            var last = items[^1];
            return new ChatHistoryPage(items, new ChatHistoryPosition(last.At, last.EventId));
        }
        catch (MySqlException e)
        {
            _logger.LogWarning("chat history search could not be read: {Error}", e.GetType().Name);
            throw new JournalStoreUnavailableException(null, e);
        }
    }

    public async Task<ChatHistoryMessage?> GetAsync(string? agentName, string eventId, CancellationToken ct = default)
    {
        try
        {
            await using var connection = new MySqlConnection(_connectionString);
            await connection.OpenAsync(ct);
            await using var command = new MySqlCommand(
                $"""
                 SELECT {Columns}
                   FROM conversation_events e
                   JOIN conversations c ON c.id = e.conversation_id
                  WHERE e.event_id = @event
                    AND {ScopePredicate}
                    AND {MessagePredicate}
                 """, connection);

            command.Parameters.AddWithValue("@event", eventId);
            command.Parameters.AddWithValue("@agent", agentName);
            command.Parameters.AddWithValue("@channel", ClientChannelId);

            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? Read(reader) : null;
        }
        catch (MySqlException e)
        {
            _logger.LogWarning("chat history message could not be read: {Error}", e.GetType().Name);
            throw new JournalStoreUnavailableException(null, e);
        }
    }

    private static ChatHistoryMessage Read(MySqlDataReader reader)
    {
        var isRoom = string.Equals(reader.GetString(5), "room", StringComparison.Ordinal);
        string? senderKind = null;
        string? senderName = null;
        if (isRoom)
        {
            senderKind = reader.IsDBNull(7) ? null : reader.GetString(7);
            var name = reader.IsDBNull(8) ? null : reader.GetString(8);
            var id = reader.IsDBNull(9) ? null : reader.GetString(9);
            senderName = !string.IsNullOrEmpty(name) ? name : !string.IsNullOrEmpty(id) ? id : null;
        }

        return new()
        {
            EventId = reader.GetString(0),
            ConversationId = reader.GetString(1),
            Kind = reader.GetString(2),
            At = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)),
            Text = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
            RoomTitle = isRoom ? (reader.IsDBNull(6) ? string.Empty : reader.GetString(6)) : null,
            SenderKind = senderKind,
            SenderName = senderName,
            DirectAgent = isRoom ? null : reader.GetString(10),
            DirectUserId = isRoom ? null : reader.GetString(11),
        };
    }

    /// <summary>The query as a literal: `%`, `_` and the escape character itself match only themselves.</summary>
    internal static string EscapeLike(string value) =>
        value.Replace("!", "!!", StringComparison.Ordinal)
             .Replace("%", "!%", StringComparison.Ordinal)
             .Replace("_", "!_", StringComparison.Ordinal);
}
