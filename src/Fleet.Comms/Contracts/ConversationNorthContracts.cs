using Fleet.Conversations.Contracts;
using Fleet.Protocol;

namespace Fleet.Comms.Contracts;

// The exact wire shapes of docs/first-party-api.md §5.1 for the six conversation routes. Every
// body carries `protocol`, and every one is serialized through FleetProtocolJson.Options — the
// same options the auth bodies use, so the wire form is the protocol's rather than this project's.
//
// Request records use nullable properties and no `required`: a missing field is a client error this
// boundary answers with a fixed body, never a deserialization exception that would reach the client
// as `500 internal`.

/// <summary>`POST /v1/conversations` request.</summary>
public sealed record OpenConversationBody
{
    public string? Protocol { get; init; }

    /// <summary>The client's own stable name for the thread. Resolution is by this, per §5.</summary>
    public string? ExternalRef { get; init; }

    /// <summary>
    /// The agent this conversation is with: its unique name, as <c>GET /api/chat/agents</c> lists it
    /// (#530 D9). Required. It must accept chat when the conversation is opened, and it is the
    /// conversation's for life: the same reference with another agent is another conversation.
    /// </summary>
    public string? Agent { get; init; }

    /// <summary>
    /// Opaque bookkeeping label for cursors (§4). <b>Not a credential and not device identity</b>,
    /// so it is never used for authorisation — the principal comes from the validated token.
    /// </summary>
    public string? ClientInstanceId { get; init; }
}

/// <summary>`POST /v1/conversations` response.</summary>
public sealed record OpenConversationResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string ConversationId { get; init; }
    public required string Agent { get; init; }
    public required ulong NextSeq { get; init; }
    public required ulong RetainedFloorSeq { get; init; }
}

/// <summary>`GET /v1/conversations` response: the caller's conversations, most recently active first.</summary>
public sealed record ConversationListResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required IReadOnlyList<ConversationListItem> Conversations { get; init; }
}

/// <summary>One conversation in <see cref="ConversationListResponse"/>.</summary>
public sealed record ConversationListItem
{
    public required string ConversationId { get; init; }
    public required string Agent { get; init; }
    public required string ExternalRef { get; init; }
    public required ulong NextSeq { get; init; }
    public required ulong RetainedFloorSeq { get; init; }
    public required DateTimeOffset LastActivityAt { get; init; }

    /// <summary>
    /// The start of the conversation's newest message and who wrote it, for a list that shows a
    /// line of each thread. Omitted when nothing has been said or everything said has aged out.
    /// </summary>
    public ConversationListLastMessage? LastMessage { get; init; }

    // ── a room (#877). All absent on a direct conversation. ──

    /// <summary><c>room</c>. A room's <see cref="Agent"/> is empty: it has <see cref="Agents"/>.</summary>
    public string? Kind { get; init; }

    public string? Title { get; init; }
    public IReadOnlyList<string>? Agents { get; init; }

    /// <summary>Principal ids, the caller's own included.</summary>
    public IReadOnlyList<string>? Members { get; init; }

    /// <summary>Whether the caller has muted it.</summary>
    public bool? Muted { get; init; }

    /// <summary><see cref="Members"/>, then <see cref="Agents"/>, with the picture of each (#878).</summary>
    public IReadOnlyList<RoomParticipant>? Participants { get; init; }
}

/// <summary>Someone in a room.</summary>
public sealed record RoomParticipant
{
    /// <summary><c>user</c> or <c>agent</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>A principal id, or an agent's name.</summary>
    public required string Id { get; init; }

    /// <summary>
    /// The version of their picture, for <c>?v=</c> on
    /// <c>GET /v1/conversations/{id}/avatars/{kind}/{actorId}</c>. Omitted when they have none.
    /// </summary>
    public string? AvatarVersion { get; init; }
}

/// <summary>One line of a thread, in a list of threads.</summary>
public sealed record ConversationListLastMessage
{
    /// <summary><c>user</c> or <c>agent</c>.</summary>
    public required string From { get; init; }

    /// <summary>At most 160 characters. Empty for a message that was files only.</summary>
    public required string Text { get; init; }

    /// <summary>Present, and true, only when the message is longer than what is shown.</summary>
    public bool? Truncated { get; init; }
}

/// <summary>`GET /v1/conversations/{id}/events` response.</summary>
public sealed record CatchUpResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;

    /// <summary>
    /// Owed durable history, when garbage collection has passed the reader's cursor. Present only
    /// then, and <b>first</b> — it is a field rather than an element of <see cref="Events"/>,
    /// because the gap payload carries `seq: null` and is never stored (#276 D-16).
    /// </summary>
    public ConversationReplayGapPayload? Gap { get; init; }

    public required IReadOnlyList<ConversationEvent> Events { get; init; }
    public required ulong NextAfterSeq { get; init; }
    public required bool HasMore { get; init; }

    /// <summary>An <c>aroundSeq</c> or <c>aroundEventId</c> window only (#833): retained events remain above it.</summary>
    public bool? HasOlder { get; init; }

    /// <summary>An <c>aroundSeq</c> or <c>aroundEventId</c> window only (#833): events remain below it.</summary>
    public bool? HasNewer { get; init; }

    /// <summary>
    /// The reactions on this page's messages (#878), by event id, as they are at
    /// <see cref="ReactionsAsOfSeq"/>. Always written: a message of the page that is not in it has
    /// none at that seq, which is how a client learns that the last one was taken off.
    /// </summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<MessageReaction>> Reactions { get; init; }

    /// <summary>
    /// The conversation's last seq when the page was read. A <c>reaction.updated</c> at or below it
    /// is already in <see cref="Reactions"/>; one above it is newer.
    /// </summary>
    public required ulong ReactionsAsOfSeq { get; init; }
}

/// <summary>`PUT /v1/conversations/{id}/events/{eventId}/reactions` request (#878).</summary>
public sealed record ReactionBody
{
    public string? Protocol { get; init; }
    public string? Emoji { get; init; }
}

/// <summary>One message's reactions after a change to them, in the terms a page gives them.</summary>
public sealed record ReactionsResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string EventId { get; init; }
    public required IReadOnlyList<MessageReaction> Reactions { get; init; }
    public required ulong ReactionsAsOfSeq { get; init; }
}

/// <summary>`GET /v1/conversations/{id}/search` response (#833): newest match first.</summary>
public sealed record SearchResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required IReadOnlyList<SearchMatchBody> Matches { get; init; }

    /// <summary>More matches exist; ask again with <c>beforeSeq</c> = the last match's seq.</summary>
    public required bool HasMore { get; init; }
}

public sealed record SearchMatchBody
{
    public required ulong Seq { get; init; }
    public required string EventId { get; init; }
    public required string Kind { get; init; }
    public required DateTimeOffset EmittedAt { get; init; }

    /// <summary>The words around the first match, on one line, cut at a whole character.</summary>
    public required string Snippet { get; init; }

    /// <summary>Who wrote it, in a room (#877). Absent in a direct conversation.</summary>
    public EventActor? Actor { get; init; }
}

/// <summary>`POST /v1/conversations/{id}/submissions` request. One route, two types.</summary>
public sealed record SubmitBody
{
    public string? Protocol { get; init; }

    /// <summary>`create` or `steer`. There is no second route and no second code path.</summary>
    public string? Type { get; init; }

    public string? SubmissionId { get; init; }
    public string? IdempotencyKey { get; init; }
    public string? Text { get; init; }
    public string? ReplyToEventId { get; init; }

    /// <summary>
    /// The text was dictated (#831). Optional; only <c>true</c> is carried, as
    /// <c>submission.text</c>'s <c>transcribed</c> and on the agent's command.
    /// </summary>
    public bool? Transcribed { get; init; }

    /// <summary>
    /// Attachments this submission references (#308 D2). Each names a <c>sealed</c>, still-unbound
    /// attachment of this same conversation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Refused as a whole when the feature is not configured — explicitly, never as a silently
    /// ignored field, because a client that attached a photo and got a text-only answer has been
    /// lied to.
    /// </para>
    /// <para>
    /// An explicit <c>[]</c> is treated as absent rather than as an error: it says the same thing
    /// omitting the key says, and refusing it would make a perfectly clear request an error.
    /// </para>
    /// </remarks>
    public IReadOnlyList<SubmitAttachmentRef>? Attachments { get; init; }
}

/// <summary>
/// `POST /v1/conversations/{id}/forwards` request (#996): the message to pass on, and what the
/// person adds to it. The conversation in the path is where it goes.
/// </summary>
public sealed record ForwardBody
{
    public string? Protocol { get; init; }

    /// <summary>Also the idempotency key: a retry sends the same one.</summary>
    public string? SubmissionId { get; init; }

    public string? SourceConversationId { get; init; }
    public string? SourceEventId { get; init; }
    public string? Note { get; init; }
}

/// <summary>
/// One attachment reference on a submission. Only the id is load-bearing.
/// </summary>
/// <remarks>
/// <c>kind</c> is accepted because the protocol descriptor carries it, and is deliberately NOT
/// trusted: the stored row's kind is what the transcript entry reports. A client cannot relabel an
/// attachment by re-declaring it at submit time.
/// </remarks>
public sealed record SubmitAttachmentRef
{
    public string? AttachmentId { get; init; }
    public string? Kind { get; init; }
}

/// <summary>`POST /v1/conversations/{id}/attachments` request — reserve, before any byte moves.</summary>
/// <remarks>
/// Every field here is a CLAIM about bytes that do not exist yet. <see cref="ByteSize"/> and
/// <see cref="Sha256"/> are recorded so the seal can check what actually arrives against them;
/// <see cref="ContentType"/> is checked against the accepted set here and then decided again, from
/// the bytes themselves, at seal.
/// </remarks>
public sealed record ReserveAttachmentBody
{
    public string? Protocol { get; init; }

    /// <summary>`image` in v1. The four accepted container types are all images.</summary>
    public string? Kind { get; init; }

    public string? ContentType { get; init; }
    public long? ByteSize { get; init; }

    /// <summary>64 lowercase hex characters. The digest the uploaded bytes must produce.</summary>
    public string? Sha256 { get; init; }

    /// <summary>A label. Stored and echoed; never used to build a path.</summary>
    public string? FileName { get; init; }
}

/// <summary>`201` — the slot is reserved and the capability is issued.</summary>
/// <remarks>
/// ⚠️ <see cref="UploadToken"/> is the <b>only</b> time the capability's plaintext exists anywhere.
/// The store holds its SHA-256 and nothing else, so it cannot be recovered, re-issued or logged
/// (#308 D6, AC-20).
/// </remarks>
public sealed record ReserveAttachmentResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string AttachmentId { get; init; }
    public required string UploadUrl { get; init; }
    public required string UploadToken { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required long MaxBytes { get; init; }
}

/// <summary>`201` — the bytes were verified and the attachment is now referenceable.</summary>
/// <remarks>
/// <see cref="ContentType"/> is the SNIFFED type, which may differ from the declared one only by
/// being the truth — a mismatch fails the seal rather than being reported here.
/// </remarks>
public sealed record SealAttachmentResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string AttachmentId { get; init; }
    public string State { get; init; } = "sealed";
    public required string ContentType { get; init; }
    public required long ByteSize { get; init; }
}

/// <summary>`201` — the submission is durable and dispatched.</summary>
public sealed record SubmitAcceptedResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string SubmissionId { get; init; }

    /// <summary>
    /// The catch-up floor: the conversation's `next_seq` as read inside the accept transaction —
    /// the first seq any event about this submission can occupy.
    ///
    /// <para>⚠️ NOT #276 §6's internal <c>accepted_seq</c> column, which is the seq of the
    /// <c>submission.accepted</c> event and is NULL until the disposition. A client catching up on
    /// the whole lifecycle asks for <c>afterSeq = acceptedSeq - 1</c>.</para>
    /// </summary>
    public required ulong AcceptedSeq { get; init; }
}

/// <summary>
/// `202` — a same-key retry arriving while the disposition transaction is still outstanding.
/// </summary>
/// <remarks>
/// It carries no <c>acceptedSeq</c>, because it is not yet known. <b>A first accept is never
/// 202</b>; this is only ever a retry.
/// </remarks>
public sealed record SubmitPendingResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required string SubmissionId { get; init; }
}

/// <summary>`POST /v1/conversations/{id}:cancel` request.</summary>
public sealed record CancelBody
{
    public string? Protocol { get; init; }

    /// <summary>`current` or `all`.</summary>
    public string? Scope { get; init; }

    /// <summary>In a room (#877), only this agent's turn. Not read in a direct conversation.</summary>
    public string? Agent { get; init; }

    /// <summary>
    /// In a room, only this submission: the id on a turn's events, or the one the caller sent their
    /// own message with. Not read in a direct conversation.
    /// </summary>
    public string? TargetSubmissionId { get; init; }
}

/// <summary>
/// `POST /v1/conversations/{id}:cancel` response — the request was accepted, and nothing more.
/// </summary>
/// <remarks>
/// ⚠️ It deliberately does NOT carry <c>hadRunningTask</c>. Only the agent runtime knows whether a
/// turn was running, and with cancel dispatched asynchronously through the command outbox the north
/// route cannot know it at response time. Inventing a value here would contradict the
/// <c>control.ack</c> event that follows over the stream and catch-up.
/// </remarks>
public sealed record CancelResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public bool Accepted { get; init; } = true;
}

/// <summary>`POST /v1/conversations/{id}/cursor` request. Monotonic; never moves backwards.</summary>
public sealed record CursorBody
{
    public string? Protocol { get; init; }
    public string? ClientInstanceId { get; init; }
    public ulong? DeliveredSeq { get; init; }
    public ulong? ReadSeq { get; init; }
}

/// <summary>The `hello` frame a stream sends before any event (§9).</summary>
public sealed record StreamHello
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public string Kind { get; init; } = "hello";
    public required string ConversationId { get; init; }
    public required ulong NextSeq { get; init; }
    public required ulong RetainedFloorSeq { get; init; }
    public required SessionLimits Limits { get; init; }
}

/// <summary>
/// `POST /v1/rooms` and `PATCH /v1/rooms/{id}` request (#877). A change leaves what it does not
/// name as it is; a new room must name its title.
/// </summary>
public sealed record RoomBody
{
    public string? Protocol { get; init; }
    public string? Title { get; init; }

    /// <summary>Principal ids, all of them. The owner is always in a room and need not be named.</summary>
    public IReadOnlyList<string>? MemberIds { get; init; }

    /// <summary>All of them.</summary>
    public IReadOnlyList<string>? AgentNames { get; init; }
}

/// <summary>The room as it now is, in the shape the list gives it.</summary>
public sealed record RoomResponse
{
    public string Protocol { get; init; } = ProtocolVersion.Current;
    public required ConversationListItem Room { get; init; }
}

/// <summary>`PUT /v1/rooms/{id}/mute` request.</summary>
public sealed record MuteRoomBody
{
    public string? Protocol { get; init; }
    public bool? Muted { get; init; }
}
