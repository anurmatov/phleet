namespace Fleet.Protocol;

// D12: enforcement of the privacy allowlist is STRUCTURAL. Every payload below is a sealed
// record carrying exactly the fields D5 enumerates, so a denied field — raw reasoning, tool
// arguments or results, local filesystem paths, provider session ids, credentials, capability
// URLs, correlation ids, workflow ids, relay sender names, the execution stats block — cannot
// be attached without editing this file. ProtocolAllowlistTests asserts the serialized property
// set of every kind is a subset of the allowlist.

/// <summary>
/// The intake refused an inbound event, before any turn exists (D7). Only <c>channelId</c> is
/// required in the identity; conversation, submission and turn ids are all optional.
/// <see cref="Message"/> comes from the fixed table in <see cref="ProtocolErrors"/> — never from
/// runtime text, provider text or an exception message (Constraint 4).
/// </summary>
public sealed record ProtocolRejectedPayload
{
    public required ProtocolErrorCode Code { get; init; }
    public required string Message { get; init; }
}

/// <summary>
/// The transcript entry for an accepted submission: the text the user sent (#305).
/// </summary>
/// <remarks>
/// <para>
/// One field, deliberately. Whether the submission was a <c>create</c> or a <c>steer</c> is already
/// on the wire as <c>submission.accepted { disposition }</c> — <c>injected</c> is precisely a steer
/// folded into a running turn — and a second encoding of the same fact is a second thing to keep in
/// step.
/// </para>
/// <para>
/// There is no <c>truncated</c> flag because this text is never truncated. The inbound cap
/// (<see cref="ProtocolLimits.MaxInboundTextBytes"/>) is enforced BEFORE the submission becomes
/// durable, so an over-cap submission has no transcript entry rather than a shortened one.
/// </para>
/// </remarks>
public sealed record SubmissionTextPayload
{
    public required string Text { get; init; }

    /// <summary>
    /// Attachments the user sent with this message (#308 D1). A field on the transcript entry, not a
    /// sibling kind.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Nullable and omitted, never an empty array.</b> <see cref="FleetProtocolJson"/> omits nulls,
    /// so a text-only submission serializes byte-identically to the pre-#308 payload and no deployed
    /// client sees a shape change. A non-nullable property defaulting to <c>[]</c> would emit
    /// <c>"attachments":[]</c> on every message ever sent.
    /// </para>
    /// <para>
    /// The invariant <i>one accepted submission produces exactly one transcript entry</i> is what
    /// decides this. A sibling kind per attachment would produce N+1 entries for one submission; a
    /// separate attachment record referenced by id would put the reference and the text on different
    /// events with different retention, so a pruned text and a live image could disagree.
    /// </para>
    /// <para>
    /// This differs from #305's own "new kind, not a field" reasoning, and the difference is the
    /// point: there the alternative host had a DIFFERENT LIFETIME. <c>submission.text</c> has exactly
    /// the lifetime an attachment reference needs, because it <b>is</b> the user's message.
    /// </para>
    /// </remarks>
    public IReadOnlyList<AttachmentDescriptor>? Attachments { get; init; }

    /// <summary>
    /// The event this message answers: the <c>eventId</c> of an earlier message of the same
    /// conversation, as the client named it and the server confirmed it at accept.
    /// </summary>
    /// <remarks>
    /// Nullable and omitted, like <see cref="Attachments"/>, so a message that answers nothing keeps
    /// the payload it always had. Carried here because this event IS the message: every client that
    /// reads the thread, not only the one that sent it, can show what it was a reply to. The target
    /// may later age out of retention; a client that cannot find it says so and shows the message.
    /// </remarks>
    public string? ReplyToEventId { get; init; }

    /// <summary>
    /// True when the words came from speech-to-text (#831): the client dictated them, so a name, a
    /// path, a number or a command may be mis-heard.
    /// </summary>
    /// <remarks>
    /// Only <c>true</c> is ever written; anything else is null and omitted, so a typed message keeps
    /// the payload it always had and a client that never sends the field sees no change.
    /// </remarks>
    public bool? Transcribed { get; init; }

    /// <summary>
    /// The message was forwarded from another chat (#996): whose words it passes on. <see cref="Text"/>
    /// then holds the forwarder's note and the words. Nullable and omitted, so a message that was
    /// written here keeps the payload it always had.
    /// </summary>
    public ForwardedMessage? Forwarded { get; init; }
}

/// <summary>
/// What a forwarded message says of where its words are from (#996): who wrote them, and the
/// forwarder's own note. Never the chat they are from, which its readers may have no access to.
/// </summary>
public sealed record ForwardedMessage
{
    private const string Break = "\n\n";

    /// <summary><see cref="EventActor.User"/> or <see cref="EventActor.Agent"/>.</summary>
    public required string FromKind { get; init; }

    /// <summary>The author's name at the moment the message was forwarded.</summary>
    public required string FromName { get; init; }

    /// <summary>What the forwarder added. Null and omitted when that is nothing.</summary>
    public string? Note { get; init; }

    /// <summary>
    /// The <c>text</c> of the message: the note, a blank line, the words. A reader that does not know
    /// this record misses neither. A message with files and no words has only the note, or nothing.
    /// </summary>
    public string TextWith(string words) =>
        Note is null ? words : words.Length == 0 ? Note : Note + Break + words;

    /// <summary>The words alone, out of what <see cref="TextWith"/> made.</summary>
    public string WordsIn(string text) =>
        Note is null ? text : text.Length > Note.Length + Break.Length ? text[(Note.Length + Break.Length)..] : "";

    /// <summary>
    /// The name as an agent is given it, inside a bracketed line of its prompt: on one line, and with
    /// nothing in it that could close the bracket.
    /// </summary>
    public string PlainName()
    {
        var plain = string.Concat(FromName.Select(c =>
            char.IsControl(c) || char.IsSeparator(c) || c is '[' or ']' ? ' ' : c));
        var name = string.Join(' ', plain.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return name.Length > 0 ? name : "someone";
    }
}

/// <summary>What dispatch did with the submission (D5).</summary>
public sealed record SubmissionAcceptedPayload
{
    public required SubmissionDisposition Disposition { get; init; }
    public int? QueuePosition { get; init; }
}

/// <summary>A turn was registered and began running. No fields.</summary>
public sealed record TurnStartedPayload;

/// <summary>
/// In-turn activity. Only <see cref="ToolName"/> leaves the runtime — the Telegram path emits
/// truncated tool ARGUMENTS alongside the tool name, and that string must never be reused here
/// (Constraint 4).
/// </summary>
public sealed record TurnProgressPayload
{
    public required ProgressActivity Activity { get; init; }
    public string? ToolName { get; init; }
}

/// <summary>A user-facing runtime warning emitted mid-turn.</summary>
public sealed record TurnNoticePayload
{
    public required string Text { get; init; }
    public bool? Truncated { get; init; }
}

/// <summary>
/// Agent text that belongs to no running turn: a stale answer from a prior turn, preserved across a
/// drain, or a message the agent sent first (#868).
/// </summary>
public sealed record TurnRecoveredAnswerPayload
{
    public required string Text { get; init; }
    public bool? Truncated { get; init; }

    /// <summary>
    /// True when the agent sent this first, so a client does not label it "recovered". Only
    /// <c>true</c> is ever written; anything else is null and omitted.
    /// </summary>
    public bool? Proactive { get; init; }

    /// <summary>As <see cref="TurnFinalPayload.ReplyToEventId"/>, on an answer that came after its turn was given up on.</summary>
    public string? ReplyToEventId { get; init; }
}

/// <summary>
/// A whole assistant message written mid-turn, before a tool call (#286). Chat-visible text, passed
/// through the same sanitizer as the answer. Never the answer itself: that is <c>turn.final</c>.
/// </summary>
public sealed record TurnMessagePayload
{
    public required string Text { get; init; }
    public bool? Truncated { get; init; }
}

/// <summary>
/// Terminal. <see cref="Text"/> is the CHAT-VISIBLE text, matching what the main reply path
/// delivers. The concatenated all-texts form the workflow callback receives is deliberately a
/// different string and stays exclusive to that callback — assuming one canonical final string
/// silently changes one of the two consumers.
///
/// <see cref="MergedSubmissionIds"/> lists every submission this turn answered, so coalesced and
/// mid-turn-injected submissions terminate on the client instead of hanging forever.
/// </summary>
public sealed record TurnFinalPayload
{
    public required string Text { get; init; }
    public required TurnCompletion Completion { get; init; }
    public required bool IsPartial { get; init; }
    public required bool Truncated { get; init; }
    public required IReadOnlyList<string> MergedSubmissionIds { get; init; }

    /// <summary>
    /// Files the agent sent with its reply (#847). Written by the store when <c>/turns:commit</c>
    /// binds them, never by the agent, and omitted when there are none, so a text-only answer keeps
    /// its pre-#847 shape.
    /// </summary>
    public IReadOnlyList<AttachmentDescriptor>? Attachments { get; init; }

    /// <summary>
    /// The agent answered with an emoji reaction and nothing else (#878): <see cref="Text"/> is
    /// empty, there are no files, and a client closes the turn without showing a message. The store
    /// writes the same for a turn whose answer was deleted (#986). Only <c>true</c> is ever written;
    /// anything else is null and omitted.
    /// </summary>
    public bool? ReactionOnly { get; init; }

    /// <summary>
    /// The message this answer quotes (#934): the <c>eventId</c> of an earlier message of the same
    /// conversation, which the agent named with <c>[reply_to: EVENT_ID]</c>. The store keeps it only when
    /// it is one, and the answer either way. Null and omitted when the answer quotes nothing.
    /// </summary>
    public string? ReplyToEventId { get; init; }

    /// <summary>
    /// The reply's accepted attachments, in marker order, carried in-process to the south consumer.
    /// Never serialized: this is runtime data, not part of the client protocol.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ReplyMedia>? ReplyMedia { get; init; }
}

/// <summary>One accepted client reply attachment. In-process only.</summary>
public abstract record ReplyMedia(AttachmentKind Kind, string Sha256);

/// <summary>
/// One file a client reply's marker named, as the agent found it (#847): the marker's kind, the
/// confined real path, and the size and SHA-256 of the bytes read then. The upload re-reads the
/// path and sends nothing unless the bytes still match. In-process only.
/// </summary>
public sealed record LocalReplyMedia(AttachmentKind Kind, string Path, long ByteSize, string Sha256)
    : ReplyMedia(Kind, Sha256);

/// <summary>One captured tool image, kept in memory until the client reply upload.</summary>
public sealed record InMemoryReplyImage(byte[] Bytes, string FileName, string ContentType, string Sha256)
    : ReplyMedia(AttachmentKind.Image, Sha256);

/// <summary>
/// Terminal. <see cref="Message"/> comes from the fixed table in <see cref="ProtocolErrors"/>.
/// The runtime's own error text is logged server-side and never serialized (Constraint 4).
/// </summary>
public sealed record TurnErrorPayload
{
    public required ProtocolErrorCode Code { get; init; }
    public required string Message { get; init; }
}

/// <summary>Terminal.</summary>
public sealed record TurnCanceledPayload
{
    public required TurnCancelReason Reason { get; init; }
    public required IReadOnlyList<string> MergedSubmissionIds { get; init; }
}

/// <summary>
/// Terminal. The runtime could assert neither success nor failure (D10). Clients render this as
/// indeterminate, never as success.
/// </summary>
public sealed record TurnOutcomeUnknownPayload
{
    public required OutcomeUnknownReason Reason { get; init; }
}

/// <summary>
/// Acknowledges a control request. <see cref="Accepted"/> means the REQUEST was accepted, not
/// that the turn stopped — the authoritative outcome is the subsequent <c>turn.canceled</c>.
/// When <see cref="HadRunningTask"/> is false no <c>turn.canceled</c> follows and the ack is the
/// whole story (D8).
/// </summary>
public sealed record ControlAckPayload
{
    public required ControlTarget Target { get; init; }
    public required bool Accepted { get; init; }
    public required bool HadRunningTask { get; init; }
}

/// <summary>
/// One reaction put on a message or taken off it (#878). Reactions are applied in <c>seq</c> order
/// per message, actor and emoji.
/// </summary>
public sealed record ReactionUpdatedPayload
{
    /// <summary>The <c>eventId</c> of the message, in the same conversation.</summary>
    public required string TargetEventId { get; init; }

    public required string Emoji { get; init; }
    public required ReactionAction Action { get; init; }
    public required EventActor Actor { get; init; }
}

/// <summary>
/// Which message was deleted (#986). It says nothing of what the message was: no text, no author.
/// </summary>
public sealed record EventDeletedPayload
{
    public required string ConversationId { get; init; }

    /// <summary>The <c>eventId</c> of the message that is gone.</summary>
    public required string EventId { get; init; }

    /// <summary>The <c>seq</c> it had. No later event takes it.</summary>
    public required ulong Seq { get; init; }
}

/// <summary>Service-to-agent reaction input, never a client submission body.</summary>
public sealed record InboundReactionPayload(string TargetEventId, string Emoji, string Excerpt);

/// <summary>What happened to a reaction.</summary>
public enum ReactionAction
{
    Add,
    Remove,
}

// --- Client → runtime ---

/// <summary>Open (or re-resolve) a conversation and bind its principal (D9).</summary>
public sealed record ConversationOpenPayload
{
    public required string ChannelId { get; init; }
    public required PrincipalBinding PrincipalBinding { get; init; }
    public PrincipalRole? Role { get; init; }
    public string? ExternalConversationRef { get; init; }

    /// <summary>
    /// Opaque, owner-scoped bookkeeping label identifying this client installation, so a durable
    /// cursor can be attributed to it (#276 §4.10).
    ///
    /// <para>NOT a credential, NOT device identity, and it confers no authorization. Two
    /// installations of the same owner have different values and independent cursors; presenting
    /// someone else's buys nothing, because the principal is established by the bearer token.</para>
    /// </summary>
    public string? ClientInstanceId { get; init; }
}

/// <summary>
/// Submit conversation content. <see cref="Attachments"/> exists so clients can be written
/// against the shape, but any non-empty array is rejected outright in Phase 0 — the submission
/// must NOT silently proceed as text-only (D14, Constraint 9).
/// </summary>
public sealed record SubmissionCreatePayload
{
    public required string Text { get; init; }
    public string? ReplyToEventId { get; init; }
    public IReadOnlyList<AttachmentDescriptor>? Attachments { get; init; }

    /// <summary>
    /// Client-chosen key making a retry of this submission safe (#276 §7). At most 128 characters.
    ///
    /// <para>The key is bound to a fingerprint of the payload: the same key with the same payload
    /// replays the original result, and the same key with a DIFFERENT payload is
    /// <see cref="ProtocolErrorCode.IdempotencyConflict"/> rather than a silent second
    /// submission.</para>
    ///
    /// <para>Its honest upper bound is the garbage-collection horizon — once the submission row is
    /// collected the key means nothing, and client-facing copy says so rather than implying
    /// forever.</para>
    /// </summary>
    public string? IdempotencyKey { get; init; }
}

/// <summary>
/// Submit content while a turn may already be running. Not a separate code path — inject-vs-queue
/// is decided by the runtime's dispatch exactly as for Telegram (D5).
/// </summary>
public sealed record SubmissionSteerPayload
{
    public required string Text { get; init; }
    public IReadOnlyList<AttachmentDescriptor>? Attachments { get; init; }
}

/// <summary>Request cancellation.</summary>
public sealed record SubmissionCancelPayload
{
    public required CancelScope Scope { get; init; }
}

/// <summary>Which turns a cancel targets.</summary>
public enum CancelScope
{
    Current,
    All,
}

/// <summary>
/// Attachment metadata (D14, #308 D1). No bytes and no URL — <see cref="AttachmentId"/> is a real,
/// resolvable identifier, and bytes are moved over the dedicated attachment routes.
/// </summary>
/// <remarks>
/// <para>
/// Inbound it names a <c>sealed</c>, still-unbound attachment of the caller's own conversation.
/// Outbound, on a <c>submission.text</c>, it names the bytes
/// <c>GET /v1/attachments/{id}/content</c> serves to that conversation's principal.
/// </para>
/// <para>
/// ⚠️ <see cref="ContentType"/> on an outbound descriptor is the <b>sniffed</b> type recorded at
/// seal, never the one the uploader declared. <see cref="FileName"/> is a client-supplied label and
/// is never used as a path (#308 D3, MUST NOT 8).
/// </para>
/// </remarks>
public sealed record AttachmentDescriptor
{
    public required string AttachmentId { get; init; }
    public required AttachmentKind Kind { get; init; }
    public string? ContentType { get; init; }
    public long? ByteSize { get; init; }
    public string? FileName { get; init; }
}

/// <summary>
/// Request the durable suffix after a cursor (#276 §4.8).
/// </summary>
public sealed record ConversationCatchupPayload
{
    /// <summary>"I have processed up to and including this seq." The reply starts at the next one.</summary>
    public required ulong AfterSeq { get; init; }

    /// <summary>
    /// Page size. Defaults to 200 and is REJECTED above 1000 rather than clamped: a client that
    /// asked for 5000 and silently received 1000 would believe it held the whole suffix.
    /// </summary>
    public int? Limit { get; init; }
}

/// <summary>
/// Advance this client instance's durable cursor (#276 §4.10). Monotonic: both values move forward
/// or not at all, and a lower value is not an error, it is simply not a move.
/// </summary>
public sealed record ConversationAckPayload
{
    public required ulong DeliveredSeq { get; init; }
    public ulong? ReadSeq { get; init; }
}

/// <summary>
/// Durable history the reader will never receive, because garbage collection passed its cursor
/// (#276 §4.8).
///
/// <para>Synthetic: it is computed per request and NEVER stored, and its envelope carries
/// <c>seq: null</c>. Sequencing it would give it the newest seq and sort it after the suffix it
/// announces.</para>
///
/// <para>A pruned EPHEMERAL event is not a gap. Only durable events beneath the floor are — which
/// is why the floor is computed from the durable tier alone.</para>
/// </summary>
public sealed record ConversationReplayGapPayload
{
    /// <summary>First seq that is missing — the reader's cursor plus one.</summary>
    public required ulong FromSeq { get; init; }

    /// <summary>Last seq that is missing — the retained floor minus one.</summary>
    public required ulong ToSeq { get; init; }

    /// <summary>The lowest surviving durable seq; the suffix that follows starts here.</summary>
    public required ulong RetainedFloorSeq { get; init; }
}
