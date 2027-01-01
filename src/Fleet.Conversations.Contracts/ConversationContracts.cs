using System.Text.Json.Serialization;
using Fleet.Protocol;

namespace Fleet.Conversations.Contracts;

// SubmissionDisposition is NOT redefined here. Fleet.Protocol already owns it as a wire enum
// governed by the append-only rule, and a second copy in this assembly would be a second thing to
// keep in step — with the drift showing up as a value that serializes correctly and means something
// else. `using Fleet.Protocol;` above brings it in.
//
// QueueFull and Dropped are dispositions on a submission that is ALREADY DURABLE, not errors:
// reporting either as an HTTP failure would tell a client a committed submission had failed, and a
// client that retried would create a second one.

/// <summary>
/// Lease timings both sides of the south seam have to agree on.
/// </summary>
/// <remarks>
/// <para>
/// The agent cannot read the service's configured lease at runtime — there is no endpoint that
/// reports it, and adding one would make a config value a network dependency. So the bound lives
/// HERE, in the one assembly both sides already reference, rather than as a literal duplicated on
/// each side. A duplicated literal drifts silently, and the symptom of the drift is
/// <c>attempt_abandoned</c> on healthy turns, which reads as a store fault rather than as a
/// configuration error.
/// </para>
/// <para>
/// ⚠️ An operator who lowers the SERVICE-side lease below twice the agent's heartbeat re-opens the
/// same failure through a door the agent cannot see. That is documented in
/// <c>docs/comms-deployment.md</c> rather than guarded, because nothing the agent can read would
/// reveal it.
/// </para>
/// </remarks>
public static class ConversationLeaseDefaults
{
    /// <summary>How long an attempt's lease is good for without a heartbeat.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The largest heartbeat interval that still gives an owner room to renew: half the lease, so a
    /// single lost renewal is survivable.
    /// </summary>
    public static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromTicks(LeaseDuration.Ticks / 2);
}

/// <summary>Lifecycle state of a submission as the store records it (#276 §6).</summary>
public enum SubmissionState
{
    PendingDispatch,
    Running,
    Queued,
    Merged,
    Terminal,
}

/// <summary>Lifecycle state of one execution attempt (#276 §6).</summary>
public enum AttemptState
{
    Pending,
    Running,
    Merged,
    Committed,
    Abandoned,
}

/// <summary>Whether an event survives garbage collection (#276 §4.3).</summary>
public enum EventRetentionClass
{
    /// <summary>Prunable. Its absence at a seq is NOT a gap.</summary>
    Ephemeral,

    /// <summary>Retained for the durable horizon. Its absence beneath the floor IS a gap.</summary>
    Durable,
}

// ─────────────────────────────────────────────────────────────── open

/// <param name="ClientInstanceId">
/// Opaque bookkeeping label, never a credential and never device identity.
/// </param>
/// <remarks>
/// A conversation's identity is (<see cref="ChannelId"/>, <see cref="PrincipalId"/>,
/// <see cref="AgentName"/>, <see cref="ExternalRef"/>): the same four always open the same
/// conversation, and no two people, and no two agents, ever share one.
/// </remarks>
public sealed record OpenConversationRequest
{
    public required string ChannelId { get; init; }
    public required string ExternalRef { get; init; }
    public required string PrincipalId { get; init; }

    /// <summary>
    /// The agent this conversation is with: the routing key its commands are published under, and
    /// the subject an agent's token must carry to act on it. Never empty for a new conversation.
    /// </summary>
    public required string AgentName { get; init; }

    public string? ClientInstanceId { get; init; }
}

public sealed record OpenConversationResult
{
    public required string ConversationId { get; init; }
    public required ulong NextSeq { get; init; }
    public required ulong RetainedFloorSeq { get; init; }
}

/// <summary>One conversation as its owner sees it in a list.</summary>
public sealed record ConversationSummary
{
    public required string ConversationId { get; init; }
    public required string AgentName { get; init; }
    public required string ExternalRef { get; init; }
    public required ulong NextSeq { get; init; }
    public required ulong RetainedFloorSeq { get; init; }
    public required DateTimeOffset LastActivityAt { get; init; }

    /// <summary>
    /// The newest message of the conversation, for a list that shows a line of each thread. Read
    /// only where a list is asked for; null on every other read, and for a conversation in which
    /// nothing has been said or everything said has aged out.
    /// </summary>
    public ConversationLastMessage? LastMessage { get; init; }

    /// <summary>Set on a room (#877), whose <see cref="AgentName"/> is empty; null on a direct conversation.</summary>
    public RoomInfo? Room { get; init; }
}

/// <summary>
/// The start of a conversation's newest message, and who wrote it.
/// </summary>
/// <remarks>
/// A message is one of the kinds a reply may point at (<see cref="ReplyTarget.Kinds"/>): what the
/// person said and what the agent said. Progress, notices and acknowledgements are not messages,
/// so a turn that is still running shows the person's last message until the agent says something.
/// </remarks>
public sealed record ConversationLastMessage
{
    /// <summary>How much of the message a list is given.</summary>
    public const int MaxChars = 160;

    public required bool FromUser { get; init; }

    /// <summary>At most <see cref="MaxChars"/> characters. Empty for a message that was files only.</summary>
    public required string Text { get; init; }

    public required bool Truncated { get; init; }
}

/// <summary>
/// What an agent-facing request names, so the conversation it belongs to — and so the agent that
/// may act on it — can be found before anything is changed.
/// </summary>
public enum AgentTargetKind
{
    /// <summary>A command's broker message id (<c>command_outbox.message_id</c>).</summary>
    Message,
    Submission,
    Attempt,
    Conversation,
    Attachment,
}

// ─────────────────────────────────────────────────────────────── accept (TX1a)

public sealed record AcceptSubmissionRequest
{
    public required string ConversationId { get; init; }
    public required string ExternalSubmissionId { get; init; }
    public required string PayloadFingerprint { get; init; }
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// <c>submission.create</c> or <c>submission.steer</c> — the command this submission dispatches
    /// as.
    /// </summary>
    /// <remarks>
    /// There is no second route and no second code path for a steer: inject-versus-queue is decided
    /// by the agent's ordinary dispatch, and the client learns which happened from the disposition.
    /// </remarks>
    public required string CommandKind { get; init; }

    /// <summary>
    /// The serialized command envelope, written to the command outbox IN THIS TRANSACTION.
    /// </summary>
    /// <remarks>
    /// <para>Carries the server-derived <c>principalId</c>, never a caller-supplied binding token:
    /// under device authentication the server has already authenticated the caller, so putting a
    /// shared secret into a durable broker queue would add a credential to a new surface and buy
    /// nothing.</para>
    /// <para>It carries no <c>attemptId</c>. Publishing one before anyone owns it would hand a
    /// redelivery an identifier another process is mid-way through using; the claim returns it,
    /// which is where ownership actually transfers.</para>
    /// </remarks>
    public required string CommandPayloadJson { get; init; }

    /// <summary>
    /// The user-visible text this submission carries, appended as a durable <c>submission.text</c>
    /// event in the accept transaction (#305).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately separate from <see cref="CommandPayloadJson"/>, which is the agent's command
    /// envelope and carries routing fields a client must never be handed. The store does not parse
    /// the command envelope to find the text; it is given the text it is meant to store.
    /// </para>
    /// <para>
    /// <b>Null means no transcript entry</b>, which is what a <c>submission.cancel</c> is: a cancel
    /// is a submission through the same transaction but it is not something the user said, and an
    /// entry for it would put a control action into the conversation as if it were a message.
    /// </para>
    /// <para>
    /// The caller has already enforced <c>ProtocolLimits.MaxInboundTextBytes</c>, so what arrives
    /// here is stored whole. The store re-checks rather than trusting it, because "never truncated"
    /// is a property the transcript depends on and an unchecked one is a comment.
    /// </para>
    /// </remarks>
    public string? TranscriptText { get; init; }

    /// <summary>
    /// The id the transcript entry takes, when the command names it to the agent (#878), which is
    /// serialized before this call. Null lets the store make one.
    /// </summary>
    public string? TranscriptEventId { get; init; }

    /// <summary>
    /// The event this message answers, already confirmed by <c>FindReplyTargetAsync</c> to be a
    /// message of this conversation, and confirmed again under the conversation's lock. Written on
    /// the transcript entry and nowhere else; null for a message that answers nothing, and for a
    /// cancel.
    /// </summary>
    public string? ReplyToEventId { get; init; }

    /// <summary>
    /// The text was dictated (#831): written on the transcript entry as <c>transcribed: true</c>.
    /// Null, never false, for a typed message and for a cancel.
    /// </summary>
    public bool? Transcribed { get; init; }

    /// <summary>
    /// The message is a forwarded one (#996): written on the transcript entry, whose files then keep
    /// the order of <see cref="AttachmentIds"/>. Null for any other.
    /// </summary>
    public ForwardedMessage? Forwarded { get; init; }

    /// <summary>
    /// Attachment ids this submission references, in client order (#308 D3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bound INSIDE the accept transaction, after the <c>submissions</c> INSERT and before the
    /// <c>submission.text</c> append, by one conditional UPDATE. Binding after the transaction would
    /// leave a window in which the row is <c>sealed</c>-but-unreferenced and the sweep is entitled to
    /// collect it as "uploaded, never submitted" — deleting the image out from under a transcript
    /// entry minutes later.
    /// </para>
    /// <para>
    /// <b>A shortfall aborts the whole accept.</b> If the UPDATE affects fewer rows than there are
    /// distinct ids, at least one was unknown, foreign, unsealed or already bound, and the
    /// transaction rolls back: no submission row, no transcript entry, no command. Dropping the
    /// attachment and accepting the text would show the owner a sent message whose photo never
    /// arrived (MUST NOT 1, MUST NOT 3).
    /// </para>
    /// <para>
    /// Neither idempotent-replay path reaches the bind. A key whose submission already exists returns
    /// before it, which is correct — the attachments were bound on the original accept. Because the
    /// fingerprint covers the ordered id list, the same key with a DIFFERENT image is a conflict
    /// rather than a silent replay of the old one.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string>? AttachmentIds { get; init; }
}

/// <summary>
/// At least one referenced attachment could not be bound, so the accept was rolled back whole.
/// </summary>
/// <remarks>
/// Deliberately one exception for every negative case — unknown, foreign, unsealed, expired, or
/// already bound — so the route answers with the single indistinguishable
/// <c>attachment_not_found</c> and is not an existence oracle (#308 D2).
/// </remarks>
public sealed class AttachmentNotBindableException()
    : Exception("One or more attachments could not be bound to this submission.");

/// <summary>Which of #276 §7's four accept outcomes occurred.</summary>
public enum AcceptOutcome
{
    /// <summary>A new submission was created. The client sees <c>201</c>.</summary>
    Accepted,

    /// <summary>
    /// The same key and the same fingerprint, and the original is resolved. The client sees the
    /// original <c>201</c> again, byte-identically.
    /// </summary>
    Replay,

    /// <summary>
    /// The same key and the same fingerprint, but the disposition transaction is still outstanding,
    /// so there is no disposition to report yet. The client sees <c>202</c>.
    ///
    /// <para>A FIRST accept is never this — it is <see cref="Accepted"/>. This is only ever a
    /// same-key retry arriving mid-flight.</para>
    /// </summary>
    ReplayPending,

    /// <summary>Same key, different fingerprint. The client sees <c>409</c> and nothing changes.</summary>
    Conflict,

    /// <summary>
    /// The message answers something that is not a message of its conversation, or no longer is one
    /// (#877, #986). Nothing changes.
    /// </summary>
    ReplyTargetNotFound,
}

public sealed record AcceptSubmissionResult
{
    public required AcceptOutcome Outcome { get; init; }

    /// <summary>Internal submission id. Null only on <see cref="AcceptOutcome.Conflict"/>.</summary>
    public string? SubmissionId { get; init; }

    /// <summary>Wire submission id, echoed to the client.</summary>
    public string? ExternalSubmissionId { get; init; }

    /// <summary>
    /// The wire <c>acceptedSeq</c>: the conversation's <c>next_seq</c> as read INSIDE the accept
    /// transaction — the first seq any event about this submission can occupy.
    ///
    /// <para>⚠️ This is NOT #276 §6's <c>accepted_seq</c> column, and the names are close enough to
    /// be a trap. That column is the seq of the <c>submission.accepted</c> event and is NULL until
    /// the disposition; returning it here would hand back <c>null</c> on every first accept. This
    /// value is stored on the submission row as <c>accept_floor_seq</c> so the first response, an
    /// idempotent replay and the abandoned replay all return the SAME number.</para>
    ///
    /// <para>A client catching up on the whole lifecycle asks for
    /// <c>afterSeq = acceptedSeq - 1</c>, because <c>afterSeq</c> means "processed up to and
    /// including", while this is the seq the first event will take.</para>
    ///
    /// <para>Null only on <see cref="AcceptOutcome.ReplayPending"/> and
    /// <see cref="AcceptOutcome.Conflict"/>.</para>
    /// </summary>
    public ulong? AcceptedSeq { get; init; }
}

// ─────────────────────────────────────────────────────────────── delivery claim

public sealed record ClaimDeliveryRequest
{
    /// <summary>The broker message id. The claim key is <c>inbound:</c> + this.</summary>
    public required string MessageId { get; init; }

    /// <summary>Who is taking the claim — the agent's own identity, not a credential.</summary>
    public required string Owner { get; init; }
}

public enum ClaimOutcome
{
    /// <summary>This caller now owns the delivery and should proceed.</summary>
    Claimed,

    /// <summary>Already processed. Acknowledge the broker message and stop — start no turn.</summary>
    DuplicateDone,

    /// <summary>A live claim is held by someone else. Negative-acknowledge with requeue.</summary>
    HeldElsewhere,
}

public sealed record ClaimDeliveryResult
{
    public required ClaimOutcome Outcome { get; init; }

    /// <summary>
    /// Set only on <see cref="ClaimOutcome.Claimed"/>. The claim is where ownership actually
    /// transfers, so it is the honest place to hand over the identifiers every later call is keyed
    /// on — putting <c>attemptId</c> in the broker message instead would publish it before anyone
    /// owned it and leave a redelivery carrying an identifier another process is mid-way using.
    ///
    /// <para><see cref="ClaimOutcome.DuplicateDone"/> and <see cref="ClaimOutcome.HeldElsewhere"/>
    /// return no identifiers at all.</para>
    /// </summary>
    public string? SubmissionId { get; init; }

    /// <inheritdoc cref="SubmissionId"/>
    public string? AttemptId { get; init; }

    /// <inheritdoc cref="SubmissionId"/>
    public string? ConversationId { get; init; }
}

// ─────────────────────────────────────────────────────────────── disposition (TX1b)

/// <summary>
/// Records what the agent did with a command, for <see cref="SubmissionDisposition.Ran"/>,
/// <see cref="SubmissionDisposition.Injected"/> and <see cref="SubmissionDisposition.Queued"/>.
///
/// <para>ONE transaction: appends <c>submission.accepted</c>, sets <c>accepted_seq</c>, moves the
/// submission, transfers the lease to the agent, and marks the claim <c>done</c>. The claim
/// completes HERE rather than after the turn, because a turn can outlive the broker's
/// acknowledgement timeout and the requeue that follows would meet a live claim and loop for the
/// duration of the turn.</para>
/// </summary>
public sealed record RecordDispositionRequest
{
    public required string MessageId { get; init; }
    public required string SubmissionId { get; init; }
    public required string AttemptId { get; init; }
    public required SubmissionDisposition Disposition { get; init; }
    public int? QueuePosition { get; init; }
    public required string Epoch { get; init; }
    public required ulong Ordinal { get; init; }

    /// <summary>The agent taking ownership of the lease from this point on.</summary>
    public required string Owner { get; init; }
}

/// <summary>
/// Terminates a command on arrival, for <see cref="SubmissionDisposition.QueueFull"/> and
/// <see cref="SubmissionDisposition.Dropped"/>.
///
/// <para>Replaces the disposition, turn and commit steps entirely rather than running alongside
/// them: <c>submission.accepted</c> is appended exactly ONCE per submission on every path.</para>
/// </summary>
public sealed record CompleteDeliveryRequest
{
    public required string MessageId { get; init; }
    public required string SubmissionId { get; init; }
    public required string AttemptId { get; init; }
    public required SubmissionDisposition Disposition { get; init; }
    public required string Epoch { get; init; }
    public required ulong Ordinal { get; init; }
}

/// <summary>
/// The result of a disposition or delivery-completion write.
///
/// <para><see cref="Replayed"/> distinguishes a write from a retry that found the claim already
/// <c>done</c>: a retried call writes nothing and returns the recorded result, so no event is
/// appended twice and no legitimate retry is refused.</para>
/// </summary>
public sealed record DispositionResult
{
    public required ulong AcceptedSeq { get; init; }
    public required bool Replayed { get; init; }
}

// ─────────────────────────────────────────────────────────────── a message the agent sends first

/// <summary>A message an agent sends outside any turn (#868).</summary>
/// <param name="Thread">Whose thread with which agent. Created when it does not exist yet.</param>
public sealed record AppendAgentMessageRequest(OpenConversationRequest Thread, string Text);

public sealed record AppendAgentMessageResult(string ConversationId, string EventId, ulong Seq);

// ─────────────────────────────────────────────────────────────── turns

public sealed record StartTurnRequest
{
    public required string AttemptId { get; init; }
    public required string TurnId { get; init; }
    public required string Epoch { get; init; }
    public required ulong Ordinal { get; init; }
    public IReadOnlyList<string>? MergedSubmissionIds { get; init; }
}

public sealed record StartTurnResult
{
    /// <summary>Seq of the <c>turn.started</c> event.</summary>
    public required ulong Seq { get; init; }
    public required bool Replayed { get; init; }
}

/// <summary>
/// An event the caller wants appended, WITHOUT a seq.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately not a <see cref="ConversationEvent"/>. That envelope carries a required
/// <c>Seq</c> whose own documentation says it is assigned at publish — but under the durable
/// design <b>seq is allocated at durable append and does not exist before the row commits</b>.
/// A caller handing in a full envelope would have to invent a number the store then ignores and
/// replaces, and the invented one is exactly what would leak onto the wire if anyone ever read it
/// back from the request instead of the result.
/// </para>
/// <para>
/// The envelope is rebuilt on the way out, with the allocated seq.
/// </para>
/// </remarks>
public sealed record EventDescriptor
{
    public required string Kind { get; init; }

    /// <summary>Receivers dedupe on this; an append is idempotent on it.</summary>
    public required string EventId { get; init; }

    /// <summary>
    /// Serialized payload, already restricted to the protocol allowlist. The store adds one field to
    /// one payload — <c>attachments</c> on a terminal whose commit bound files (#847) — and otherwise
    /// never inspects it beyond storing it.
    /// </summary>
    public string? PayloadJson { get; init; }
}

public sealed record CommitTerminalRequest
{
    public required string AttemptId { get; init; }
    public required EventDescriptor TerminalEvent { get; init; }
    public IReadOnlyList<string>? MergedSubmissionIds { get; init; }
    public required string Epoch { get; init; }
    public required ulong Ordinal { get; init; }

    /// <summary>
    /// The agent's reply files, uploaded over the south listener before this commit (#847). Bound
    /// in the commit's transaction and written onto the terminal as <c>attachments</c>; an id that
    /// does not bind (not an agent upload, not sealed, another conversation) is left out.
    /// </summary>
    public IReadOnlyList<string>? AttachmentIds { get; init; }

    /// <summary>An empty reaction-only terminal is neither a reply nor a recovered answer.</summary>
    public bool IsSilentReaction()
    {
        if (TerminalEvent.Kind != ConversationEventKind.TurnFinal
            || AttachmentIds is { Count: > 0 } || TerminalEvent.PayloadJson is not { } json)
            return false;

        try
        {
            return FleetProtocolJson.Deserialize<TurnFinalPayload>(json) is { ReactionOnly: true } final
                && string.IsNullOrWhiteSpace(final.Text) && final.Attachments is not { Count: > 0 };
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}

public sealed record CommitTerminalResult
{
    public required ulong Seq { get; init; }
    public required bool Replayed { get; init; }

    /// <summary>
    /// True when the terminal arrived after the reconciler had already abandoned the attempt, and
    /// was therefore preserved as <c>turn.recovered_answer</c> rather than overwriting the terminal
    /// that won. A successful answer is never destroyed by a store outage.
    /// </summary>
    public required bool RecoveredAnswer { get; init; }

    /// <summary>The conversation's owning principal, for scoping reply notifications.</summary>
    public string? PrincipalId { get; init; }
}

// ─────────────────────────────────────────────────────────────── append, read, cursor

public sealed record AppendBatchRequest
{
    public required string ConversationId { get; init; }
    public required string Epoch { get; init; }
    public required IReadOnlyList<StagedEvent> Events { get; init; }

    /// <summary>
    /// Which agent is appending, from its token and never from the body. A room (#877) keeps one
    /// append fence per agent, and its events say whose they are.
    /// </summary>
    [JsonIgnore]
    public string? AgentName { get; init; }
}

public sealed record StagedEvent
{
    public required EventDescriptor Event { get; init; }
    public required ulong Ordinal { get; init; }
    public string? SubmissionId { get; init; }
    public string? AttemptId { get; init; }
    public required EventRetentionClass RetentionClass { get; init; }
}

public sealed record AppendBatchResult
{
    /// <summary>Seq assigned per event, in request order. An event dropped after a terminal is null.</summary>
    public required IReadOnlyList<ulong?> Seqs { get; init; }
}

public sealed record ReadConversationRequest
{
    public required string ConversationId { get; init; }
    public required ulong AfterSeq { get; init; }
    public required int Limit { get; init; }

    /// <summary>
    /// Read backwards (#832): the newest <see cref="Limit"/> retained events below this seq, returned
    /// in ascending order. Null for the forward read from <see cref="AfterSeq"/>; when set,
    /// <see cref="AfterSeq"/> is not used.
    /// </summary>
    /// <remarks>
    /// <para>
    /// At least 1 and at most the conversation's <c>next_seq</c>; anything else is an invalid
    /// cursor, never clamped. <c>next_seq</c> itself reads the tail.
    /// </para>
    /// <para>
    /// The page has no gap (history below the floor is simply not there to page into), its
    /// <c>HasMore</c> says whether retained events remain below its first one, and its
    /// <c>NextAfterSeq</c> is <c>BeforeSeq - 1</c>: the forward cursor a client that read the tail
    /// attaches the stream from, so nothing appended after the read is missed.
    /// </para>
    /// </remarks>
    public ulong? BeforeSeq { get; init; }

    /// <summary>
    /// A window centred on this seq (#833): up to half of <see cref="Limit"/> retained events below
    /// it, then it and the events after it, oldest first. For jumping to an old message without
    /// reading everything between it and the end. Exclusive with <see cref="BeforeSeq"/>; when set,
    /// <see cref="AfterSeq"/> is not used.
    /// </summary>
    /// <remarks>
    /// At least 1 and below the conversation's <c>next_seq</c>; anything else is an invalid cursor.
    /// The result says <c>HasOlder</c> and <c>HasNewer</c>, and its <c>NextAfterSeq</c> is the last
    /// seq returned: the forward cursor to page down from.
    /// </remarks>
    public ulong? AroundSeq { get; init; }

    /// <summary>
    /// The same window, centred on the event with this id (#978): for a link to a message, which
    /// names it by id. An id that names no retained event of this conversation is not found,
    /// whether or not it exists in another. When set, no cursor is used.
    /// </summary>
    public string? AroundEventId { get; init; }

    /// <summary>
    /// The caller's principal. A conversation belonging to someone else is reported as
    /// not-found, byte-identically to one that does not exist, so there is no existence oracle.
    /// </summary>
    public required string PrincipalId { get; init; }
}

public sealed record ReadConversationResult
{
    /// <summary>
    /// Owed durable history, when garbage collection has passed the reader's cursor. Delivered
    /// FIRST, before the suffix — catch-up is request/response, so ordering is array order.
    /// Synthetic and never stored.
    /// </summary>
    public ConversationReplayGapPayload? Gap { get; init; }

    public required IReadOnlyList<StoredEvent> Events { get; init; }
    public required ulong NextAfterSeq { get; init; }
    public required bool HasMore { get; init; }

    /// <summary>
    /// The conversation's <c>next_seq</c>: the seq the next appended event will take.
    /// </summary>
    /// <remarks>
    /// Read from the conversation row inside the same transaction as the events, so it cannot
    /// disagree with the page it came with. A caller that needed it — the stream's <c>hello</c>
    /// frame does — would otherwise have to derive it from the last event returned, which is wrong
    /// for an empty page and wrong again whenever the page is not the tail.
    /// </remarks>
    public required ulong NextSeq { get; init; }

    /// <summary>
    /// The conversation's <c>retained_floor_seq</c>: the lowest seq still readable.
    /// </summary>
    /// <remarks>
    /// Always present, not only when a gap was produced. <see cref="Gap"/> is emitted only when the
    /// reader's own cursor fell beneath the floor; a client that inferred the floor from the gap's
    /// absence would conclude there was none.
    /// </remarks>
    public required ulong RetainedFloorSeq { get; init; }

    /// <summary>A window read (#833): retained events remain below its first event.</summary>
    public bool HasOlder { get; init; }

    /// <summary>A window read (#833): events remain after its last event.</summary>
    public bool HasNewer { get; init; }

    /// <summary>
    /// The reactions on the page's messages by event id (#878), as they are at <see cref="NextSeq"/>
    /// minus one: read in the same transaction, so every message on the page that is not here has
    /// none at that seq. Null for the stream's reads, which carry no snapshot.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<MessageReaction>>? Reactions { get; init; }
}

/// <summary>In-conversation search (#833): the caller's own messages and the agent's answers.</summary>
public sealed record SearchConversationRequest
{
    public required string ConversationId { get; init; }

    /// <summary>The caller's principal. Another principal's conversation is not found.</summary>
    public required string PrincipalId { get; init; }

    /// <summary>Matched as a case-insensitive substring of the message text, literally.</summary>
    public required string Query { get; init; }

    /// <summary>Only matches below this seq: the next page after a page's last match.</summary>
    public ulong? BeforeSeq { get; init; }

    public required int Limit { get; init; }
}

public sealed record SearchConversationResult
{
    /// <summary>Newest first.</summary>
    public required IReadOnlyList<SearchMatch> Matches { get; init; }

    /// <summary>More matches exist below the last one.</summary>
    public required bool HasMore { get; init; }
}

public sealed record SearchMatch
{
    public required ulong Seq { get; init; }
    public required string EventId { get; init; }
    public required string Kind { get; init; }
    public required DateTimeOffset EmittedAt { get; init; }

    /// <summary>The message's whole text; the route cuts the snippet from it.</summary>
    public required string Text { get; init; }

    /// <summary>Who wrote it, in a room (#877).</summary>
    public EventActor? Actor { get; init; }
}

public sealed record StoredEvent
{
    public required ulong Seq { get; init; }
    public required string EventId { get; init; }
    public required string Kind { get; init; }
    public required DateTimeOffset EmittedAt { get; init; }
    public string? PayloadJson { get; init; }
    public required bool IsTerminal { get; init; }
    public required EventRetentionClass RetentionClass { get; init; }

    /// <summary>
    /// The submission this event is about, when it is about one.
    /// </summary>
    /// <remarks>
    /// Needed to rebuild the protocol envelope on the way out: <c>ConversationIdentity</c> carries
    /// it and a catch-up response is the same envelope a stream frame is. Null only for an event
    /// that belongs to the conversation rather than to a submission.
    /// </remarks>
    public string? SubmissionId { get; init; }

    /// <summary>The attempt this event was emitted under, when it was emitted under one.</summary>
    public string? AttemptId { get; init; }

    /// <summary>Who said or did it, in a room (#877). Null in a direct conversation.</summary>
    public EventActor? Actor { get; init; }
}

public sealed record AckCursorRequest
{
    public required string ClientInstanceId { get; init; }
    public required string ConversationId { get; init; }
    public required ulong DeliveredSeq { get; init; }
    public ulong? ReadSeq { get; init; }
}

// ─────────────────────────────────────────────────────────────── leases

public sealed record HeartbeatRequest
{
    /// <summary>
    /// EVERY attempt this caller owns and has not committed — running ones and
    /// dispositioned-but-unstarted ones alike.
    ///
    /// <para>Heartbeating only the running attempt abandons a full queue at the lease bound and
    /// reports it to the client as an unknown outcome, which is the failure #276 D-15c exists to
    /// prevent.</para>
    /// </summary>
    public required IReadOnlyList<string> AttemptIds { get; init; }

    public required string Owner { get; init; }
}

public sealed record HeartbeatResult
{
    /// <summary>Attempts whose lease was renewed.</summary>
    public required IReadOnlyList<string> Renewed { get; init; }

    /// <summary>
    /// Attempts this caller no longer owns — already abandoned, committed, or leased elsewhere.
    /// Reported rather than silently ignored so a caller can stop working on them.
    /// </summary>
    public required IReadOnlyList<string> NotOwned { get; init; }
}

/// <summary>
/// A message a reply may point at: what kind of event it is, and what it says.
/// </summary>
/// <remarks>
/// Only the four kinds that are something someone said are ever returned — the user's
/// <c>submission.text</c>, and the agent's <c>turn.final</c>, <c>turn.message</c> and
/// <c>turn.recovered_answer</c>. Progress, notices, acknowledgements and terminals without words are
/// not messages, and a reply to one is refused like a reply to nothing.
/// </remarks>
public sealed record ReplyTarget
{
    public required string Kind { get; init; }

    /// <summary>The message's text, whole. Empty for a message that was pictures only.</summary>
    public required string Text { get; init; }

    /// <summary>Who wrote it, in a room (#877).</summary>
    public EventActor? Actor { get; init; }

    /// <summary>Whose words it passes on, when it was itself forwarded (#996).</summary>
    public ForwardedMessage? Forwarded { get; init; }

    /// <summary>The files it shows, in its order.</summary>
    public IReadOnlyList<string> AttachmentIds { get; init; } = [];

    /// <summary>The kinds a reply may point at.</summary>
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal)
    {
        ConversationEventKind.SubmissionText,
        ConversationEventKind.TurnFinal,
        ConversationEventKind.TurnMessage,
        ConversationEventKind.TurnRecoveredAnswer,
    };

    /// <summary>Whether the person wrote it (as opposed to the agent).</summary>
    public bool FromUser => string.Equals(Kind, ConversationEventKind.SubmissionText, StringComparison.Ordinal);
}
