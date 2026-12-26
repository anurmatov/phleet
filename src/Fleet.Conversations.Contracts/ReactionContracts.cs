using Fleet.Protocol;

namespace Fleet.Conversations.Contracts;

/// <summary>
/// Emoji reactions on the messages of a conversation (#878), direct or a room. A reaction reaches
/// clients as a <c>reaction.updated</c> event. A new human add may also enqueue a command for the
/// target agent. A reaction does not notify humans or count as activity by itself.
/// </summary>
public interface IReactionStore
{
    /// <summary>
    /// <b>awaited</b> — puts one emoji on a message or takes it off, in one transaction that checks
    /// who is asking, what the message is and how many reactions it has. Asking for what is already
    /// so changes nothing and appends nothing.
    /// </summary>
    Task<SetReactionResult> SetReactionAsync(SetReactionRequest request, CancellationToken ct = default);

    /// <summary>
    /// The person a direct conversation with this agent is with. Null for a room, and for a
    /// conversation that is not this agent's.
    /// </summary>
    Task<string?> FindDirectPrincipalAsync(string conversationId, string agentName, CancellationToken ct = default);
}

public sealed record SetReactionRequest
{
    public required string ConversationId { get; init; }

    /// <summary>The message: an event of one of <see cref="ReplyTarget.Kinds"/>.</summary>
    public required string EventId { get; init; }

    /// <summary>As the caller sent it. The store decides whether it is an emoji.</summary>
    public required string? Emoji { get; init; }

    public required ReactionAction Action { get; init; }

    /// <summary>
    /// Who reacts, from the credential. A person must be the conversation's own or a member of the
    /// room; an agent the one the conversation is with, or one in the room.
    /// </summary>
    public required EventActor Actor { get; init; }

    /// <summary>The human's verified role from north authentication; absent on agent calls.</summary>
    public string? HumanRole { get; init; }
}

public enum ReactionOutcome
{
    /// <summary>The message's reactions are as asked, whether that changed anything or not.</summary>
    Done,

    /// <summary>No such conversation, or not one this actor is in.</summary>
    ConversationNotFound,

    /// <summary>A room this actor is in that has been closed.</summary>
    ConversationClosed,

    TargetNotFound,
    InvalidEmoji,
    LimitReached,
}

/// <param name="Reactions">The message's reactions now. Empty on every outcome but <see cref="ReactionOutcome.Done"/>.</param>
/// <param name="AsOfSeq">The last seq those reactions include.</param>
public sealed record SetReactionResult(
    ReactionOutcome Outcome, IReadOnlyList<MessageReaction> Reactions, ulong AsOfSeq)
{
    public static SetReactionResult Refused(ReactionOutcome outcome) => new(outcome, [], 0);
}

/// <summary>One emoji on one message, and everyone who put it there, first one first.</summary>
public sealed record MessageReaction(string Emoji, IReadOnlyList<EventActor> Actors);
