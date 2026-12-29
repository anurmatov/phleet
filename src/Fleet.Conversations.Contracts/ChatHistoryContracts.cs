using Fleet.Protocol;

namespace Fleet.Conversations.Contracts;

/// <summary>
/// Reading back what was said in an agent's own first-party chat: the conversations people hold
/// with it from the dashboard and the phone app.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope is the agent, and it is applied inside every query.</b> The reader is named by the
/// caller's verified token, never by an argument, and sees only its direct conversations on the
/// client channel and the open rooms it currently belongs to. A message outside that scope and one
/// that does not exist come back as the same nothing.
/// </para>
/// <para>
/// A null agent is every conversation of the channel, closed rooms included (#986). The caller asks
/// for that, or for another agent's chat, only once the orchestrator has said this reader may.
/// </para>
/// <para>
/// A message here is one of the four kinds that are something someone said: the person's
/// <c>submission.text</c>, and the agent's <c>turn.final</c>, <c>turn.message</c> and
/// <c>turn.recovered_answer</c> (the same set a reply may point at). Progress, notices and
/// acknowledgements are not messages and are never returned.
/// </para>
/// <para>
/// What can be read is what the event store still holds: durable events, for the retention the
/// deployment set (30 days by default). This is a read of the transcript, not a second copy of it.
/// </para>
/// </remarks>
public interface IChatHistoryReadStore
{
    /// <summary>
    /// Messages of <paramref name="agentName"/>'s chat, newest first, optionally filtered. One more
    /// row than asked for is never returned; <see cref="ChatHistoryPage.Next"/> says where the next
    /// page starts, or is null at the end.
    /// </summary>
    Task<ChatHistoryPage> SearchAsync(string? agentName, ChatHistoryQuery query, CancellationToken ct = default);

    /// <summary>One message in full, or null when it is not a message of this agent's chat.</summary>
    Task<ChatHistoryMessage?> GetAsync(string? agentName, string eventId, CancellationToken ct = default);
}

/// <summary>A search, already validated by the caller.</summary>
public sealed record ChatHistoryQuery
{
    /// <summary>
    /// Words the message must contain, every one of them and in any order, each compared as a
    /// literal substring without regard to case. Empty for any message.
    /// </summary>
    public IReadOnlyList<string> Terms { get; init; } = [];

    /// <summary>Only messages of this conversation. One the agent may not read has none. Null for all.</summary>
    public string? ConversationId { get; init; }

    /// <summary>
    /// Only what this author wrote, by name or id, compared without regard to case. In a direct
    /// conversation the author is its agent or its person. Null for anyone.
    /// </summary>
    public string? Sender { get; init; }

    /// <summary>Only what the person wrote (true) or only what the agent wrote (false). Null for both.</summary>
    public bool? FromUser { get; init; }

    public DateTimeOffset? Since { get; init; }
    public DateTimeOffset? Until { get; init; }
    public required int Limit { get; init; }

    /// <summary>Only messages strictly older than this position: the previous page's <c>Next</c>.</summary>
    public ChatHistoryPosition? Before { get; init; }
}

/// <summary>A place in the newest-first order: when a message was written, then its id.</summary>
public sealed record ChatHistoryPosition(DateTimeOffset At, string EventId);

public sealed record ChatHistoryMessage
{
    public required string EventId { get; init; }
    public required string ConversationId { get; init; }
    public required string Kind { get; init; }
    public required DateTimeOffset At { get; init; }
    public required string Text { get; init; }

    /// <summary>Room title when the message belongs to a group room; null for a direct 1:1 conversation.</summary>
    public string? RoomTitle { get; init; }

    /// <summary>Room sender kind (<c>user</c> or <c>agent</c>) when the message belongs to a room; null for a DM.</summary>
    public string? SenderKind { get; init; }

    /// <summary>Room sender display name or agent name when the message belongs to a room; null for a DM.</summary>
    public string? SenderName { get; init; }

    /// <summary>The agent a direct conversation is with; null for a room.</summary>
    public string? DirectAgent { get; init; }

    /// <summary>The id of the person a direct conversation is with; null for a room.</summary>
    public string? DirectUserId { get; init; }

    public bool FromUser => string.Equals(Kind, ConversationEventKind.SubmissionText, StringComparison.Ordinal);
}

public sealed record ChatHistoryPage(IReadOnlyList<ChatHistoryMessage> Items, ChatHistoryPosition? Next);

/// <summary>Bounds of the chat history tools, in one place.</summary>
public static class ChatHistoryLimits
{
    public const int SearchDefault = 20;
    public const int SearchMax = 50;

    /// <summary>Longest <c>query</c>, in characters, and the shortest that is a search at all.</summary>
    public const int QueryMaxChars = 256;
    public const int QueryMinChars = 2;

    /// <summary>Most distinct words in one <c>query</c>.</summary>
    public const int QueryMaxTerms = 16;

    /// <summary>Longest <c>sender</c>: the width of the stored actor name and id.</summary>
    public const int SenderMaxChars = 128;

    /// <summary>How much of a message a search result shows. The whole of it is one more call away.</summary>
    public const int PreviewChars = 600;
}
