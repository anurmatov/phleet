using Fleet.Protocol;

namespace Fleet.Conversations.Contracts;

/// <summary>
/// The part of <see cref="IConversationStore"/> that only a room has (#877): a conversation with
/// several people and several agents.
/// </summary>
/// <remarks>
/// A room is read, searched, tailed and appended to through the methods every conversation has.
/// Those ask who is in it; these change who is, and take what people say in it.
/// </remarks>
public interface IRoomStore
{
    /// <summary><b>awaited</b> — a new open room. The caller has checked that everyone may be in it.</summary>
    /// <returns>The room's conversation id.</returns>
    Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken ct = default);

    /// <summary>
    /// <b>awaited</b> — the title and who is in the room, in one transaction. What was queued for an
    /// agent that left is ended with it.
    /// </summary>
    /// <returns>The people who are no longer in it, or null when it is not an open room.</returns>
    Task<IReadOnlyList<string>?> UpdateRoomAsync(UpdateRoomRequest request, CancellationToken ct = default);

    /// <summary><b>awaited</b> — closes the room for good and ends everything queued in it.</summary>
    /// <returns>False when it is not an open room.</returns>
    Task<bool> CloseRoomAsync(string roomId, CancellationToken ct = default);

    /// <summary><b>awaited</b> — one member's own switch: whether the room notifies them.</summary>
    /// <returns>False when they are not in an open room of this id.</returns>
    Task<bool> MuteRoomAsync(string roomId, string principalId, bool muted, CancellationToken ct = default);

    /// <summary>Whether this person is in this room and it is open, now.</summary>
    Task<bool> IsRoomMemberAsync(string roomId, string principalId, CancellationToken ct = default);

    /// <summary>
    /// Whether this person and this actor, an <see cref="EventActor.User"/> or an
    /// <see cref="EventActor.Agent"/>, are in this open room <b>at one and the same moment</b>. Asking
    /// about them one after the other could pair somebody who has left with somebody who came after.
    /// </summary>
    Task<bool> ShareRoomAsync(
        string roomId, string principalId, string actorKind, string actorId, CancellationToken ct = default);

    /// <summary>
    /// The people a message in the room may notify: everyone in it who has not muted it. Null when
    /// it is not an open room.
    /// </summary>
    Task<RoomAudience?> FindRoomAudienceAsync(string roomId, CancellationToken ct = default);

    /// <summary>
    /// <b>awaited</b> — a person's message in a room. One transaction: a resend is recognised before
    /// anything else is decided, then the message is written once and one command per agent it is
    /// for. It may be for none.
    /// </summary>
    Task<AcceptSubmissionResult> AcceptRoomMessageAsync(
        AcceptRoomMessageRequest request, CancellationToken ct = default);

    /// <summary>
    /// <b>awaited</b> — queues a cancel for each agent working on something the caller may stop.
    /// </summary>
    /// <returns>How many were queued. Zero writes nothing.</returns>
    Task<int> CancelRoomTurnsAsync(CancelRoomTurnsRequest request, CancellationToken ct = default);

    /// <summary>
    /// <b>awaited</b> — a message an agent sends to a room first, as
    /// <see cref="IConversationStore.AppendAgentMessageAsync"/> does to a person. No agent is sent it.
    /// </summary>
    /// <returns>Null when the agent is not in an open room of this id.</returns>
    Task<AppendAgentMessageResult?> AppendRoomAgentMessageAsync(
        string roomId, string agentName, string text, CancellationToken ct = default);
}

/// <summary>What a list or a lookup says of a room, to someone who is in it.</summary>
/// <param name="Members">Principal ids.</param>
/// <param name="Muted">Whether the caller has muted it.</param>
public sealed record RoomInfo(
    string Title, IReadOnlyList<string> Agents, IReadOnlyList<string> Members, bool Muted);

/// <param name="Unmuted">Principal ids.</param>
public sealed record RoomAudience(string Title, IReadOnlyList<string> Unmuted);

public sealed record CreateRoomRequest
{
    public required string ChannelId { get; init; }
    public required string Title { get; init; }
    public required IReadOnlyList<string> Members { get; init; }
    public required IReadOnlyList<string> Agents { get; init; }
}

/// <summary>Null leaves that part of the room as it is.</summary>
public sealed record UpdateRoomRequest
{
    public required string RoomId { get; init; }
    public string? Title { get; init; }
    public IReadOnlyList<string>? Members { get; init; }
    public IReadOnlyList<string>? Agents { get; init; }
}

public sealed record AcceptRoomMessageRequest
{
    public required string RoomId { get; init; }

    /// <summary>Who is writing, from the credential.</summary>
    public required EventActor Author { get; init; }

    public required string ExternalSubmissionId { get; init; }
    public string? IdempotencyKey { get; init; }
    public required string PayloadFingerprint { get; init; }
    public required string Text { get; init; }
    public string? ReplyToEventId { get; init; }
    public bool? Transcribed { get; init; }

    /// <summary>
    /// As <see cref="AcceptSubmissionRequest.Forwarded"/>. Which agents the message is for is then
    /// read from its note alone: the forwarded words name nobody here.
    /// </summary>
    public ForwardedMessage? Forwarded { get; init; }

    public IReadOnlyList<string>? AttachmentIds { get; init; }
    public required string CommandKind { get; init; }

    /// <summary>
    /// Writes the command for one agent the message is for. The envelope is the route's; which
    /// agents, and what the room said before, are known only inside the transaction.
    /// </summary>
    public required Func<RoomDispatch, string> CommandPayloadJson { get; init; }
}

/// <param name="SubmissionId">The id the service made for this agent's copy of the message.</param>
/// <param name="EventId">The message itself: what the agent names to react to it (#878).</param>
/// <param name="Recent">The messages before this one, oldest first, bounded.</param>
public sealed record RoomDispatch(
    string AgentName, string SubmissionId, string EventId, string RoomTitle, ReplyTarget? ReplyTo,
    IReadOnlyList<RoomRecentMessage> Recent);

/// <summary>An earlier room message, as an agent is given it.</summary>
public sealed record RoomRecentMessage(string ActorKind, string ActorName, string Text);

public sealed record CancelRoomTurnsRequest
{
    public required string RoomId { get; init; }

    /// <summary>Who is asking, from the credential.</summary>
    public required string PrincipalId { get; init; }

    /// <summary>The owner may stop any turn in the room. Anyone else, only their own.</summary>
    public required bool IsOwner { get; init; }

    /// <summary>Only this agent's work, when named.</summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// Only this work, when named: the id an agent's events carry, or the one the caller sent their
    /// own message with.
    /// </summary>
    public string? TargetSubmissionId { get; init; }

    public required string PayloadFingerprint { get; init; }

    /// <summary>Writes the cancel command for one agent.</summary>
    public required Func<RoomCancel, string> CommandPayloadJson { get; init; }
}

/// <param name="SubmissionId">The id the service made for the cancel itself.</param>
/// <param name="TargetSubmissionId">
/// What it may stop, with <paramref name="TargetAttemptId"/>. Both null when the owner named nothing:
/// whatever the agent is running in the room.
/// </param>
public sealed record RoomCancel(
    string AgentName, string SubmissionId, string? TargetSubmissionId, string? TargetAttemptId);
