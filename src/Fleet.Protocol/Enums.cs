namespace Fleet.Protocol;

/// <summary>
/// The principal's role in a conversation. v1 accepts <see cref="Owner"/> only; the runtime
/// rejects everything else with <c>unsupported_role</c> (D3, D9). <see cref="Member"/> and
/// <see cref="Guest"/> exist so a future multi-principal phase is an additive change (D17),
/// not a major bump.
/// </summary>
public enum PrincipalRole
{
    Owner,
    Member,
    Guest,
}

/// <summary>
/// What the runtime did with a submission. Maps 1:1 onto the runtime's dispatch outcome —
/// do not invent a parallel vocabulary (D5).
/// </summary>
public enum SubmissionDisposition
{
    Ran,
    Injected,
    Queued,
    QueueFull,
    Dropped,
}

/// <summary>Kind of in-turn activity reported by <c>turn.progress</c> (D5).</summary>
public enum ProgressActivity
{
    Typing,
    Tool,
}

/// <summary>
/// How a turn ended. Maps 1:1 onto the runtime's completion kind (D5) — do not invent a
/// parallel vocabulary.
/// </summary>
public enum TurnCompletion
{
    Completed,
    Incomplete,
    Idle,
    Failed,
}

/// <summary>
/// Why a turn was cancelled (D13). There is deliberately no <c>shutdown</c> member: turn
/// cancellation runs on the per-task token source, which is not linked to any host token, so
/// a <c>shutdown</c> member would have no producer (Constraint 15). If a future change links
/// turn cancellation to application stop, that change adds the member — append-only evolution.
/// </summary>
public enum TurnCancelReason
{
    /// <summary>Default when no canceller recorded a reason.</summary>
    Unknown,
    /// <summary>A chat <c>/cancel</c>, or a client <c>submission.cancel</c> through the intake.</summary>
    User,
    /// <summary>The operator HTTP cancel endpoints.</summary>
    Operator,
    /// <summary>Cancellation by bridge task id.</summary>
    Bridge,
}

/// <summary>Why the runtime could assert neither success nor failure (D10).</summary>
public enum OutcomeUnknownReason
{
    /// <summary>The turn left its run loop without ever publishing a terminal event.</summary>
    TurnReaped,
    /// <summary>The terminal event exceeded the hard serialized cap even after truncation.</summary>
    TerminalEventOversize,

    /// <summary>
    /// The attempt's lease expired, or the grace period after service recovery elapsed, and the
    /// reconciler terminated it without ever seeing a terminal.
    ///
    /// <para>Produced by the reconciler and by nothing else. <see cref="TurnReaped"/> belongs to the
    /// agent's own run loop and is stored verbatim when it arrives; producing it here would make two
    /// components answerable for the same reason and neither answerable for its own.</para>
    ///
    /// <para>Appended, never inserted.</para>
    /// </summary>
    AttemptAbandoned,
}

/// <summary>What a <c>control.ack</c> acknowledges. v1 acknowledges cancels only (D5, D8).</summary>
public enum ControlTarget
{
    Cancel,
}

/// <summary>
/// Stable, append-only error codes (D7, D12). Renaming or removing a member is a major bump.
/// The human-readable message for each is a fixed constant (<see cref="ProtocolErrors"/>) —
/// runtime text, provider text and exception messages are never serialized.
/// </summary>
public enum ProtocolErrorCode
{
    Unauthorized,
    UnsupportedProtocol,
    UnsupportedKind,
    UnsupportedRole,
    UnsupportedAttachments,
    PayloadTooLarge,
    ConversationNotFound,
    RateLimited,
    RuntimeBusy,
    ExecutorError,
    Canceled,
    Internal,

    /// <summary>
    /// The owner already has an active device (docs/first-party-api.md §3, §5.2).
    ///
    /// <para>Appended, never inserted: enum values are append-only (D-versioning), and a deployed
    /// client keys behaviour on the wire value.</para>
    /// </summary>
    DeviceLimit,

    /// <summary>
    /// The same idempotency key was presented with a different payload fingerprint
    /// (#276 §7). The original submission is untouched.
    /// </summary>
    IdempotencyConflict,

    /// <summary>
    /// A cursor that is negative, non-integral, out of range, at or beyond <c>nextSeq</c>, or
    /// otherwise not a position this conversation can be read from (#276 §4.8, §4.10).
    ///
    /// <para>Never a clamp: a cursor ahead of the server means client corruption or a restored
    /// backup, and silently clamping it hands back partial history the client believes is
    /// complete.</para>
    /// </summary>
    InvalidCursor,

    /// <summary>
    /// The attachment cannot be resolved for this caller (#308 D2, D6).
    /// </summary>
    /// <remarks>
    /// <b>One code for every negative case, deliberately.</b> An id that never existed, one belonging
    /// to another conversation, one still <c>reserved</c>, one that <c>failed</c> its seal, one past
    /// its window, and one already bound to an earlier submission are all reported identically — so
    /// the route is not an existence oracle. The upload capability presented on the download route
    /// gets <see cref="Unauthorized"/> instead, and a session bearer presented on the upload route
    /// gets this.
    /// </remarks>
    AttachmentNotFound,

    /// <summary>
    /// An attachment bound was exceeded (#308 D4): too many per submission, a duplicate id within one
    /// submission, or the per-conversation or per-deployment live-byte cap.
    /// </summary>
    AttachmentLimit,

    /// <summary>
    /// The declared or sniffed media type is not one of the four accepted image types (#308 D4).
    /// </summary>
    /// <remarks>
    /// HEIC and HEIF are refused here, at reserve, before a byte moves. The four accepted types are
    /// exactly the four the provider vision APIs accept, so no server-side transcode is ever needed —
    /// the client converts.
    /// </remarks>
    UnsupportedMediaType,

    /// <summary>
    /// The attachment existed and its bytes are permanently gone (#308 D5, MUST NOT 11).
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="AttachmentNotFound"/> and from a transient 5xx, because the client
    /// renders three different things: a permanent placeholder, a message that never had that
    /// attachment, and a retryable load failure. A missing byte file is never a 500 and never an
    /// empty 200.
    /// </remarks>
    AttachmentGone,

    /// <summary>
    /// The agent a conversation is with does not accept chat: it is unknown, or chat is turned off
    /// for it (#530).
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="ConversationNotFound"/>, because the client says a different thing:
    /// "this agent no longer accepts chat" is a state someone can change in the agent's settings,
    /// while a missing conversation is one the client opens again. Appended, never inserted.
    /// </remarks>
    AgentUnavailable,

    /// <summary>
    /// A submission named a <c>replyToEventId</c> that is not a message of its conversation: the id
    /// is malformed, unknown, belongs to another conversation, has aged out, or names an event that
    /// is not something anyone said (progress, an acknowledgement).
    /// </summary>
    /// <remarks>
    /// One code for every negative case, so the route does not say which ids exist elsewhere. The
    /// submission is refused whole rather than accepted without its reference: a message the agent
    /// reads without knowing what it answers is a different message. Appended, never inserted.
    /// </remarks>
    ReplyTargetNotFound,

    /// <summary>The current runtime cannot consume a quoted reply; ordinary chat is unchanged.</summary>
    ReplyUnavailable,

    /// <summary>
    /// A room (#877) named a person who cannot be in it: unknown, or their access was revoked. An
    /// agent that cannot be is <see cref="AgentUnavailable"/>. Appended, never inserted.
    /// </summary>
    MemberUnavailable,

    /// <summary>
    /// The room is closed: its messages take no more reactions (#878). Only someone who was in it is
    /// told; to anyone else it is <see cref="ConversationNotFound"/>. Appended, never inserted.
    /// </summary>
    ConversationClosed,

    /// <summary>
    /// A reaction (#878) named an event that is not a message of its conversation: unknown, aged out,
    /// in another conversation, or not something anyone said. One code for all of them.
    /// </summary>
    ReactionTargetNotFound,

    /// <summary>A reaction (#878) that is not one emoji.</summary>
    InvalidEmoji,

    /// <summary>The message already has as many different reactions as it may have (#878).</summary>
    ReactionLimit,

    /// <summary>
    /// A read around an event (#978) named one that is not in its conversation: unknown, aged out, or
    /// in another conversation. One code for all of them. Appended, never inserted.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="ConversationNotFound"/>, which tells a client to open the
    /// conversation again: here the conversation is fine and only the link is stale.
    /// </remarks>
    EventNotFound,
}

/// <summary>Coarse attachment classification (D14). Metadata only — no bytes, no URL.</summary>
public enum AttachmentKind
{
    Image,
    Document,
    Audio,
    Video,
    Other,
}
