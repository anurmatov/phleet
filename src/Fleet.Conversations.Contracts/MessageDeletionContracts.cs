using Fleet.Protocol;

namespace Fleet.Conversations.Contracts;

/// <summary>Deleting one message for good (#986), in a direct conversation or a room.</summary>
public interface IMessageDeletionStore
{
    /// <summary>
    /// <b>awaited</b> — removes a message with its reactions and attachment rows, and appends an
    /// <c>event.deleted</c> naming it, in one transaction that also checks who is asking. The bytes of
    /// <see cref="DeleteMessageResult.AttachmentIds"/> are the caller's to delete once this returns.
    /// </summary>
    Task<DeleteMessageResult> DeleteMessageAsync(DeleteMessageRequest request, CancellationToken ct = default);
}

public sealed record DeleteMessageRequest
{
    /// <summary>Where the message is. Null, for an agent only, means wherever it is.</summary>
    public string? ConversationId { get; init; }

    /// <summary>The message: an event of one of <see cref="ReplyTarget.Kinds"/>.</summary>
    public required string EventId { get; init; }

    /// <summary>
    /// Who deletes, from the credential. A person must be the conversation's own or a member of the
    /// room. An agent is not asked to be in either: whoever calls this for one has already checked
    /// that it may delete in any conversation.
    /// </summary>
    public required EventActor Actor { get; init; }

    /// <summary>The person is the owner, who may delete anyone's message. Others delete their own.</summary>
    public bool IsOwner { get; init; }
}

public enum DeleteMessageOutcome
{
    Deleted,

    /// <summary>No such conversation, or not one this person is in.</summary>
    ConversationNotFound,

    /// <summary>No such message there: another kind of event, or one already deleted.</summary>
    MessageNotFound,

    /// <summary>A message someone else wrote.</summary>
    NotYours,
}

/// <param name="ConversationId">Where the message was. Null on every outcome but <see cref="DeleteMessageOutcome.Deleted"/>.</param>
/// <param name="AttachmentIds">The files it carried, whose rows are gone and whose bytes are not yet.</param>
public sealed record DeleteMessageResult(
    DeleteMessageOutcome Outcome, string? ConversationId, IReadOnlyList<string> AttachmentIds)
{
    public static DeleteMessageResult Refused(DeleteMessageOutcome outcome) => new(outcome, null, []);
}
