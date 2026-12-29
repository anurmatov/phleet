using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using MySqlConnector;

namespace Fleet.Conversations;

/// <summary>Deleting one message for good (#986).</summary>
public sealed partial class MySqlConversationStore
{
    /// <inheritdoc/>
    /// <remarks>
    /// The message leaves a hole at its seq, as an expired progress event does, and every reader
    /// already takes those. The one row that cannot simply go is the end of a turn, or its turn would
    /// read as still running: its text and files go, and an end without either stays in its place
    /// under a new id, in the shape a turn answered with a reaction alone has.
    /// </remarks>
    public async Task<DeleteMessageResult> DeleteMessageAsync(DeleteMessageRequest request, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var isAgent = request.Actor.Kind == EventActor.Agent;

        // Before the transaction: its first plain read fixes what it sees, and that has to come after
        // the lock. A message never moves to another conversation.
        var conversationId = isAgent
            ? await FindClientConversationOfAsync(connection, request.EventId, ct)
            : request.ConversationId;
        if (conversationId is null || (request.ConversationId ?? conversationId) != conversationId)
            return DeleteMessageResult.Refused(isAgent
                ? DeleteMessageOutcome.MessageNotFound : DeleteMessageOutcome.ConversationNotFound);

        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (await LockConversationAsync(connection, transaction, conversationId, ct) is not { } conversation)
            return DeleteMessageResult.Refused(DeleteMessageOutcome.ConversationNotFound);
        if (!isAgent)
            await RequireParticipantAsync(connection, transaction, conversation, request.Actor.Id, ct);

        if (await ReadReplyTargetAsync(connection, transaction, conversation.Id, request.EventId, ct) is not { } message
            || await FindSeqAsync(connection, transaction, conversation, request.EventId, ct) is not { } seq)
            return DeleteMessageResult.Refused(DeleteMessageOutcome.MessageNotFound);

        // In a direct conversation the one person in it wrote every message that is not the agent's.
        var isTheirs = message.FromUser && (conversation.Room is null || message.Actor?.Id == request.Actor.Id);
        if (!isAgent && !request.IsOwner && !isTheirs)
            return DeleteMessageResult.Refused(DeleteMessageOutcome.NotYours);

        // An agent it was not sent to yet never gets it.
        await RetireUnsentAsync(connection, transaction, conversation.Id, agents: null, messageSeq: seq, ct);

        // Commands to agents copy the text: the message's own, and later ones that quote it. A command
        // that is not waiting to be sent is never read again. One that is loses only the copy.
        await using (var scrub = Command(
            """
            UPDATE command_outbox SET payload_json = JSON_OBJECT()
             WHERE conversation_id = @conv AND state <> 'pending';
            UPDATE command_outbox SET payload_json = JSON_REMOVE(payload_json, '$.recentMessages')
             WHERE conversation_id = @conv AND state = 'pending';
            UPDATE command_outbox SET payload_json = JSON_REMOVE(payload_json, '$.payload.replyTo')
             WHERE conversation_id = @conv AND state = 'pending'
               AND JSON_UNQUOTE(JSON_EXTRACT(payload_json, '$.payload.replyToEventId')) = @event;
            UPDATE command_outbox SET payload_json = JSON_REPLACE(payload_json, '$.reaction.excerpt', '')
             WHERE conversation_id = @conv AND state = 'pending'
               AND JSON_UNQUOTE(JSON_EXTRACT(payload_json, '$.reaction.targetEventId')) = @event;
            """, connection, transaction))
        {
            scrub.Parameters.AddWithValue("@conv", conversation.Id);
            scrub.Parameters.AddWithValue("@event", request.EventId);
            await scrub.ExecuteNonQueryAsync(ct);
        }

        var attachments = await DeleteAttachmentRowsAsync(connection, transaction, conversation.Id, seq, ct);

        await using (var remove = Command(
            """
            DELETE FROM conversation_reactions WHERE conversation_id = @conv AND target_event_id = @event;
            DELETE FROM conversation_events
             WHERE conversation_id = @conv AND kind = @reaction
               AND JSON_UNQUOTE(JSON_EXTRACT(payload_json, '$.targetEventId')) = @event;
            UPDATE conversation_events
               SET event_id = @end, payload_json = JSON_OBJECT(
                     'text', '', 'completion', 'idle', 'isPartial', FALSE, 'truncated', FALSE, 'reactionOnly', TRUE,
                     'mergedSubmissionIds', COALESCE(JSON_EXTRACT(payload_json, '$.mergedSubmissionIds'), JSON_ARRAY()))
             WHERE conversation_id = @conv AND seq = @seq AND is_terminal = 1;
            DELETE FROM conversation_events WHERE conversation_id = @conv AND event_id = @event;
            """, connection, transaction))
        {
            remove.Parameters.AddWithValue("@conv", conversation.Id);
            remove.Parameters.AddWithValue("@event", request.EventId);
            remove.Parameters.AddWithValue("@reaction", ConversationEventKind.ReactionUpdated);
            remove.Parameters.AddWithValue("@end", Ulid.NewUlid());
            remove.Parameters.AddWithValue("@seq", seq);
            await remove.ExecuteNonQueryAsync(ct);
        }

        // Durable, like a reaction: a client that was away longer than a day still holds the message.
        await WriteEventAsync(
            connection, transaction, conversation,
            eventId: Ulid.NewUlid(),
            kind: ConversationEventKind.EventDeleted,
            payloadJson: FleetProtocolJson.Serialize(new EventDeletedPayload
            {
                ConversationId = conversation.Id, EventId = request.EventId, Seq = seq,
            }),
            submissionId: null,
            attemptId: null,
            retentionClass: EventRetentionClass.Durable,
            isTerminal: false,
            ordinal: null,
            actor: conversation.Room is null ? null : request.Actor,
            ct,
            isActivity: false);

        await transaction.CommitAsync(ct);
        return new DeleteMessageResult(DeleteMessageOutcome.Deleted, conversation.Id, attachments);
    }

    /// <summary>The first-party conversation an event is in, or null when it is in none.</summary>
    private static async Task<string?> FindClientConversationOfAsync(
        MySqlConnection connection, string eventId, CancellationToken ct)
    {
        await using var command = Command(
            """
            SELECT c.id FROM conversation_events e
              JOIN conversations c ON c.id = e.conversation_id
             WHERE e.event_id = @event AND c.channel_id = @channel
            """, connection);
        command.Parameters.AddWithValue("@event", eventId);
        command.Parameters.AddWithValue("@channel", MySqlChatHistoryReadStore.ClientChannelId);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>Removes the rows of the files the message at <paramref name="seq"/> carried; their ids.</summary>
    private static async Task<IReadOnlyList<string>> DeleteAttachmentRowsAsync(
        MySqlConnection connection, MySqlTransaction transaction, string conversationId, ulong seq, CancellationToken ct)
    {
        const string Theirs = "FROM conversation_attachments WHERE conversation_id = @conv AND event_seq = @seq";
        var ids = new List<string>();

        await using (var select = Command($"SELECT id {Theirs}", connection, transaction))
        {
            select.Parameters.AddWithValue("@conv", conversationId);
            select.Parameters.AddWithValue("@seq", seq);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        }

        await using var delete = Command($"DELETE {Theirs}", connection, transaction);
        delete.Parameters.AddWithValue("@conv", conversationId);
        delete.Parameters.AddWithValue("@seq", seq);
        await delete.ExecuteNonQueryAsync(ct);
        return ids;
    }
}
