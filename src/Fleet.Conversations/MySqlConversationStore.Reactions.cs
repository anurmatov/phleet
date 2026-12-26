using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using MySqlConnector;

namespace Fleet.Conversations;

/// <summary>Emoji reactions (#878).</summary>
public sealed partial class MySqlConversationStore
{
    // Internal external refs start with a control character, which north client IDs cannot contain.
    // The marker lives with the submission, even after the command outbox is pruned.
    internal const string ReactionRefPrefix = "\u001freaction:";
    /// <inheritdoc/>
    public async Task<SetReactionResult> SetReactionAsync(SetReactionRequest request, CancellationToken ct = default)
    {
        if (ReactionEmoji.Normalize(request.Emoji) is not { } emoji)
            return SetReactionResult.Refused(ReactionOutcome.InvalidEmoji);

        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var actor = request.Actor;
        var agent = actor.Kind == EventActor.Agent ? actor.Id : null;
        if (await LockConversationAsync(connection, transaction, request.ConversationId, ct, agent) is not { } conversation
            || !await IsInAsync(connection, transaction, conversation, actor, ct))
            return SetReactionResult.Refused(ReactionOutcome.ConversationNotFound);

        if (conversation.Room is { IsOpen: false })
            return SetReactionResult.Refused(ReactionOutcome.ConversationClosed);

        if (await ReadReplyTargetAsync(connection, transaction, conversation.Id, request.EventId, ct) is not { } target)
            return SetReactionResult.Refused(ReactionOutcome.TargetNotFound);

        var before = await ReadReactionsAsync(connection, transaction, conversation.Id, [request.EventId], ct);
        var now = before.GetValueOrDefault(request.EventId) ?? [];
        bool IsActor(EventActor other) => other.Kind == actor.Kind && other.Id == actor.Id;

        var add = request.Action == ReactionAction.Add;
        if (now.Any(r => r.Emoji == emoji && r.Actors.Any(IsActor)) == add)
            return new SetReactionResult(ReactionOutcome.Done, now, conversation.NextSeq - 1);

        if (add && (now.Count(r => r.Actors.Any(IsActor)) >= ProtocolLimits.MaxReactionsPerActor
                    || (now.Count >= ProtocolLimits.MaxReactionsPerMessage && now.All(r => r.Emoji != emoji))))
            return SetReactionResult.Refused(ReactionOutcome.LimitReached);

        await using (var change = Command(
            add
                ? """
                  INSERT INTO conversation_reactions
                    (conversation_id, target_event_id, actor_kind, actor_id, actor_name, emoji)
                  VALUES (@conv, @target, @kind, @id, @name, @emoji)
                  """
                : """
                  DELETE FROM conversation_reactions
                   WHERE conversation_id = @conv AND target_event_id = @target
                     AND actor_kind = @kind AND actor_id = @id AND emoji = @emoji
                  """, connection, transaction))
        {
            change.Parameters.AddWithValue("@conv", conversation.Id);
            change.Parameters.AddWithValue("@target", request.EventId);
            change.Parameters.AddWithValue("@kind", actor.Kind);
            change.Parameters.AddWithValue("@id", actor.Id);
            change.Parameters.AddWithValue("@name", actor.Name);
            change.Parameters.AddWithValue("@emoji", emoji);
            await change.ExecuteNonQueryAsync(ct);
        }

        // Unfenced, like submission.text: an agent reacts through its tool, beside the turn it is
        // appending. Durable, or a client that was away longer than a day would miss a change.
        var seq = await WriteEventAsync(
            connection, transaction, conversation,
            eventId: Ulid.NewUlid(),
            kind: ConversationEventKind.ReactionUpdated,
            payloadJson: FleetProtocolJson.Serialize(new ReactionUpdatedPayload
            {
                TargetEventId = request.EventId, Emoji = emoji, Action = request.Action, Actor = actor,
            }),
            submissionId: null,
            attemptId: null,
            retentionClass: EventRetentionClass.Durable,
            isTerminal: false,
            ordinal: null,
            actor: conversation.Room is null ? null : actor,
            ct,
            isActivity: false);

        if (add && actor.Kind == EventActor.User && request.HumanRole is "owner" or "member")
            await EnqueueReactionAsync(connection, transaction, conversation, request, target, emoji, seq, ct);

        var after = await ReadReactionsAsync(connection, transaction, conversation.Id, [request.EventId], ct);
        await transaction.CommitAsync(ct);
        return new SetReactionResult(ReactionOutcome.Done, after.GetValueOrDefault(request.EventId) ?? [], seq);
    }

    private async Task EnqueueReactionAsync(
        MySqlConnection connection, MySqlTransaction transaction, ConversationRow conversation,
        SetReactionRequest request, ReplyTarget target, string emoji, ulong seq, CancellationToken ct)
    {
        string? targetAgent = null;
        if (conversation.Room is not null)
        {
            if (target.Actor is not { Kind: EventActor.Agent } author) return;
            await using var member = Command(
                "SELECT agent_name FROM conversation_agents WHERE conversation_id = @id AND agent_name = @agent",
                connection, transaction);
            member.Parameters.AddWithValue("@id", conversation.Id);
            member.Parameters.AddWithValue("@agent", author.Id);
            if (await member.ExecuteScalarAsync(ct) is not string name
                || !string.Equals(name, author.Id, StringComparison.Ordinal)) return;
            targetAgent = name;
        }

        // The reaction change and its delivery are committed together. There is no submission.text.
        var submission = Ulid.NewUlid();
        var kind = ConversationEventKind.SubmissionReaction;
        var excerpt = target.Text[..Fleet.Shared.TextTruncation.SafeCutIndex(
            target.Text, Math.Min(target.Text.Length, ProtocolLimits.MaxReplyQuoteChars))];
        var payload = FleetProtocolJson.Serialize(new
        {
            kind,
            principalId = request.Actor.Id,
            principalDisplayName = request.Actor.Name,
            principalRole = request.HumanRole,
            reaction = new InboundReactionPayload(request.EventId, emoji, excerpt),
            room = conversation.Room is { } room ? new { title = room.Title } : null,
        });

        await InsertSubmissionAsync(
            connection, transaction, submission, Ulid.NewUlid(), conversation.Id,
            ReactionRefPrefix + submission, idempotencyKey: null,
            PayloadFingerprint.Compute(emoji, request.EventId, conversation.Id), seq,
            targetAgent ?? string.Empty, targetAgent is null ? null : request.Actor.Id, ct);
        await WriteCommandOutboxAsync(
            connection, transaction, Ulid.NewUlid(), conversation.Id, submission, kind, payload, targetAgent, ct);
    }

    /// <inheritdoc/>
    public async Task<string?> FindDirectPrincipalAsync(
        string conversationId, string agentName, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadDirectPrincipalAsync(connection, transaction: null, conversationId, agentName, ct);
    }

    /// <summary>Whether the actor is one of the conversation's own, in a room open or closed.</summary>
    private static async Task<bool> IsInAsync(
        MySqlConnection connection, MySqlTransaction transaction, ConversationRow conversation,
        EventActor actor, CancellationToken ct) => (conversation.Room, actor.Kind) switch
        {
            (null, EventActor.User) => string.Equals(conversation.PrincipalId, actor.Id, StringComparison.Ordinal),
            (null, EventActor.Agent) =>
                await ReadDirectPrincipalAsync(connection, transaction, conversation.Id, actor.Id, ct) is not null,
            ({ } _, EventActor.User) => await IsMemberAsync(connection, transaction, conversation.Id, actor.Id, ct),
            ({ } room, EventActor.Agent) => room.AgentIsIn,
            _ => false,
        };

    private static async Task<string?> ReadDirectPrincipalAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string conversationId, string agentName,
        CancellationToken ct)
    {
        await using var command = Command(
            "SELECT principal_id FROM conversations WHERE id = @id AND kind = 'direct' AND agent_name = @agent",
            connection, transaction);
        command.Parameters.AddWithValue("@id", conversationId);
        command.Parameters.AddWithValue("@agent", agentName);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>
    /// The reactions on a page of events, read inside the page's own transaction so they are the
    /// ones at its <c>next_seq</c>. A message without any is not in the answer.
    /// </summary>
    private static Task<IReadOnlyDictionary<string, IReadOnlyList<MessageReaction>>> ReadReactionsAsync(
        MySqlConnection connection, MySqlTransaction transaction, string conversationId,
        IEnumerable<StoredEvent> page, CancellationToken ct) =>
        ReadReactionsAsync(
            connection, transaction, conversationId,
            page.Where(e => ReplyTarget.Kinds.Contains(e.Kind)).Select(e => e.EventId).ToList(), ct);

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<MessageReaction>>> ReadReactionsAsync(
        MySqlConnection connection, MySqlTransaction transaction, string conversationId,
        IReadOnlyList<string> eventIds, CancellationToken ct)
    {
        var rows = new List<(string EventId, string Emoji, EventActor Actor)>();
        if (eventIds.Count > 0)
        {
            await using var command = Command(
                $"""
                SELECT target_event_id, emoji, actor_kind, actor_id, actor_name
                  FROM conversation_reactions
                 WHERE conversation_id = @conv AND target_event_id IN ({Placeholders(eventIds.Count)})
                 ORDER BY created_at, emoji, actor_kind, actor_id
                """, connection, transaction);
            command.Parameters.AddWithValue("@conv", conversationId);
            Bind(command, eventIds);

            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetString(0), reader.GetString(1), ReadActor(reader, 2)!));
        }

        // GroupBy keeps the order things first appear in, so both lists stay oldest first.
        return rows.GroupBy(row => row.EventId, StringComparer.Ordinal).ToDictionary(
            message => message.Key,
            IReadOnlyList<MessageReaction> (message) => message
                .GroupBy(row => row.Emoji, StringComparer.Ordinal)
                .Select(emoji => new MessageReaction(emoji.Key, emoji.Select(row => row.Actor).ToList()))
                .ToList(),
            StringComparer.Ordinal);
    }
}
