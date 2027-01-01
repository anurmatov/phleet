namespace Fleet.Conversations.Contracts;

/// <summary>What forwarding a message into a conversation asks of the store besides accepting it (#996).</summary>
public interface IMessageForwardStore
{
    /// <summary>
    /// <b>awaited</b> — what this person already sent to the conversation under this id, answered as
    /// accepting it again would be; null for a new message. Asked before files are copied for it. The
    /// caller has already established that the person may write there.
    /// </summary>
    /// <param name="roomAuthor">Who is asking, when the conversation is a room: ids are per person there.</param>
    Task<AcceptSubmissionResult?> FindReplayAsync(
        string conversationId, string? roomAuthor, string submissionId, string payloadFingerprint,
        CancellationToken ct = default);

    /// <summary>
    /// <b>awaited</b> — removes the rows of these attachments that no message holds, and with them
    /// what they count against both caps.
    /// </summary>
    /// <returns>The ids removed, whose bytes are the caller's to delete. Never one a message holds.</returns>
    Task<IReadOnlyList<string>> DiscardAttachmentsAsync(
        IReadOnlyList<string> attachmentIds, CancellationToken ct = default);
}
