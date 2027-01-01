using Fleet.Conversations.Contracts;

namespace Fleet.Conversations;

/// <summary>Forwarding a message into a conversation (#996).</summary>
public sealed partial class MySqlConversationStore
{
    /// <inheritdoc/>
    public async Task<AcceptSubmissionResult?> FindReplayAsync(
        string conversationId, string? roomAuthor, string submissionId, string payloadFingerprint,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        if (roomAuthor is not null)
            return await ReadRoomReplayAsync(
                connection, transaction: null, conversationId, roomAuthor, submissionId,
                idempotencyKey: submissionId, payloadFingerprint, ct);

        return await ReadSubmissionByKeyAsync(connection, transaction: null, conversationId, submissionId, ct) is { } sent
            ? ResolveReplay(sent, payloadFingerprint)
            : null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The read locks the rows, so it waits for an accept that is still binding them and then sees
    /// what that left. An accept that committed and only failed to say so keeps its files.
    /// </remarks>
    public async Task<IReadOnlyList<string>> DiscardAttachmentsAsync(
        IReadOnlyList<string> attachmentIds, CancellationToken ct = default)
    {
        if (attachmentIds.Count == 0) return [];

        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var unbound = new List<string>();
        var (asked, askedParameters) = InClause(attachmentIds);
        await using (var select = Command(
            $"SELECT id FROM conversation_attachments WHERE id IN ({asked}) AND state <> 'bound' FOR UPDATE",
            connection, transaction))
        {
            foreach (var (name, value) in askedParameters) select.Parameters.AddWithValue(name, value);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) unbound.Add(reader.GetString(0));
        }
        if (unbound.Count == 0) return [];

        var (gone, goneParameters) = InClause(unbound);
        await using (var delete = Command(
            $"DELETE FROM conversation_attachments WHERE id IN ({gone})", connection, transaction))
        {
            foreach (var (name, value) in goneParameters) delete.Parameters.AddWithValue(name, value);
            await delete.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return unbound;
    }

    /// <summary>
    /// The files of a forwarded message in the order they were asked for, which is the original's.
    /// Binding returns them by id, and ids made within one millisecond have no order.
    /// </summary>
    private static List<AttachmentMetadata> InOrder(
        IReadOnlyList<AttachmentMetadata> bound, IReadOnlyList<string> attachmentIds) =>
        [.. bound.OrderBy(row => attachmentIds.TakeWhile(id => id != row.AttachmentId).Count())];
}
