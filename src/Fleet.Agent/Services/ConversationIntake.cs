using System.Text;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// The inbound seam: turns client events into runtime dispatch decisions (D8, D8.1, D9, D14).
///
/// This class deliberately does NOT go through <c>MessageRouter</c> or <c>CommandDispatcher</c>.
/// Phase 0 has no authentication, and the command surface includes a global kill switch and a raw
/// executor passthrough; neither may become reachable from a channel that cannot yet authenticate
/// its caller. Slash-prefixed text is conversation content, verbatim.
/// </summary>
public sealed class ConversationIntake
{
    private readonly ConversationRegistry _registry;
    private readonly PrincipalBinder _binder;
    private readonly TaskManager _taskManager;
    private readonly GroupBehavior _groupBehavior;
    private readonly IConversationEventPublisher _events;
    private readonly ILogger<ConversationIntake> _logger;
    private readonly string _primaryHumanPrincipalId;

    /// <param name="options">
    /// Names the deployment's primary human (#530 D11). Absent or empty, every chat message is
    /// routine, as before.
    /// </param>
    public ConversationIntake(
        ConversationRegistry registry,
        PrincipalBinder binder,
        TaskManager taskManager,
        GroupBehavior groupBehavior,
        IConversationEventPublisher events,
        ILogger<ConversationIntake> logger,
        IOptions<ConversationsOptions>? options = null)
    {
        _registry = registry;
        _binder = binder;
        _taskManager = taskManager;
        _groupBehavior = groupBehavior;
        _events = events;
        _logger = logger;
        _primaryHumanPrincipalId = options?.Value.PrimaryHumanPrincipalId ?? string.Empty;
    }

    /// <summary>
    /// Whether a conversation's principal is the deployment's primary human. Exact, and never true
    /// when none is named.
    /// </summary>
    internal bool IsPrimaryHuman(string? principalId) =>
        _primaryHumanPrincipalId.Length > 0
        && string.Equals(principalId, _primaryHumanPrincipalId, StringComparison.Ordinal);

    /// <summary>
    /// Open (or re-resolve) a conversation. Any binding failure creates NO registry entry —
    /// a rejected open must not leave a resolvable key behind.
    /// </summary>
    public ConversationOpenResult Open(ConversationOpenPayload payload, string? externalRef = null)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var channelId = payload.ChannelId;
        if (string.IsNullOrWhiteSpace(channelId) || ChannelIds.IsRuntimeOwned(channelId))
        {
            // 'telegram' and 'relay' are owned by the existing runtime paths; a client claiming
            // one of them would be asking to be routed through the bot client.
            return Reject(channelId ?? "", ProtocolErrorCode.Unauthorized);
        }

        var binding = _binder.Bind(payload.PrincipalBinding, payload.Role ?? PrincipalRole.Owner);
        if (!binding.Success)
            return Reject(channelId, binding.Error ?? ProtocolErrorCode.Unauthorized);

        var conversationId = string.IsNullOrWhiteSpace(externalRef ?? payload.ExternalConversationRef)
            ? Guid.NewGuid().ToString("N")
            : (externalRef ?? payload.ExternalConversationRef)!;

        var reference = new ConversationRef(channelId, conversationId, binding.PrincipalId);
        var runtimeKey = _registry.Resolve(reference);

        // The channel anchor is set ONCE, here. A reserved key is positive and would otherwise
        // render as a Telegram DM anchor in the prompt.
        _groupBehavior.GetGroupBuffer(runtimeKey).ChannelAnchorOverride =
            $"[channel: {channelId} conversation={conversationId}]";

        _logger.LogInformation(
            "Client conversation opened: channelId={ChannelId} runtimeKey={RuntimeKey}", channelId, runtimeKey);

        return new ConversationOpenResult(true, runtimeKey, conversationId, binding.PrincipalId, null);
    }

    /// <summary>
    /// Open (or re-resolve) a conversation whose caller the SERVICE already authenticated
    /// (#303 D8, D9a).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="PrincipalBinder"/> is deliberately not on this path. It derives a principal id
    /// from the operator token plus the agent name, which is a <b>different value</b> from the
    /// server-derived <c>principalId</c> the command envelope carries — re-binding would attach one
    /// principal to the events and another to the stored conversation, for the same human.
    /// </para>
    /// <para>
    /// The south path is authenticated by the service before the message is published, by a
    /// credential this process never sees. <c>ClientChannelOptions.OwnerPrincipalToken</c> is
    /// therefore not required here, and its absence must not disable this path (MUST NOT 13).
    /// </para>
    /// <para>
    /// The runtime key comes from the existing <see cref="ConversationRegistry"/> and no second
    /// cache is introduced. <see cref="ConversationRegistry.Resolve"/> is idempotent, so a
    /// redelivery, a resume and a second submission in the same conversation land on the same key,
    /// the same buffer and the same model context. Nothing on this path ever calls
    /// <c>Unregister</c> (MUST NOT 15): the key also anchors the conversation's buffered context,
    /// and evicting a conversation a client may return to would silently drop its history.
    /// </para>
    /// </remarks>
    /// <returns>The resolved runtime key.</returns>
    public ConversationOpenResult OpenAuthorized(
        string channelId, string conversationId, string principalId,
        string? principalDisplayName = null, string? principalRole = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);

        if (ChannelIds.IsRuntimeOwned(channelId))
        {
            // Same refusal as the client-facing open, for the same reason: 'telegram' and 'relay'
            // are owned by the existing runtime paths.
            return Reject(channelId, ProtocolErrorCode.Unauthorized);
        }

        var reference = new ConversationRef(channelId, conversationId, principalId);
        var runtimeKey = _registry.Resolve(reference);

        _groupBehavior.GetGroupBuffer(runtimeKey).ChannelAnchorOverride =
            FormatChannelAnchor(channelId, conversationId, principalId, principalDisplayName, principalRole);

        _logger.LogInformation(
            "South conversation resolved: channelId={ChannelId} runtimeKey={RuntimeKey}", channelId, runtimeKey);

        return new ConversationOpenResult(true, runtimeKey, conversationId, principalId, null);
    }

    /// <summary>
    /// Format the channel anchor stamped into the agent prompt. When a server-verified role is
    /// present, include the verified user id, sanitized display name (when non-blank), and role so
    /// the agent knows cryptographically who is speaking. Legacy envelopes without a role keep the
    /// original anchor shape.
    /// </summary>
    internal static string FormatChannelAnchor(
        string channelId, string conversationId, string principalId,
        string? principalDisplayName, string? principalRole)
    {
        if (principalRole is not ("owner" or "member"))
            return $"[channel: {channelId} conversation={conversationId}]";

        var safeUser = SanitizeAnchorField(principalId);
        var safeName = SanitizeAnchorField(principalDisplayName);
        return safeName.Length > 0
            ? $"[channel: {channelId} conversation={conversationId} user={safeUser} name=\"{safeName}\" role={principalRole}]"
            : $"[channel: {channelId} conversation={conversationId} user={safeUser} role={principalRole}]";
    }

    internal static string SanitizeAnchorField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        const int maxChars = 64;
        var sb = new StringBuilder(Math.Min(value.Length, maxChars));
        var previousSpace = false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || ch is '"' or '[' or ']')
            {
                if (!previousSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    previousSpace = true;
                }
                continue;
            }
            if (char.IsWhiteSpace(ch))
            {
                if (!previousSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    previousSpace = true;
                }
                continue;
            }
            sb.Append(ch);
            previousSpace = false;
        }

        var cleaned = sb.ToString().Trim();
        return cleaned.Length <= maxChars
            ? cleaned
            : cleaned[..Fleet.Shared.TextTruncation.SafeCutIndex(cleaned, maxChars)].TrimEnd();
    }

    /// <summary>
    /// Submit conversation content. <c>submission.create</c> and <c>submission.steer</c> take the
    /// SAME path: steering is not a separate code path, and inject-vs-queue is decided by the
    /// task manager's dispatch exactly as it is for Telegram.
    /// </summary>
    /// <param name="submissionId">
    /// The store's submission id, when the caller has one (#303 D9). It must appear on every event
    /// so each one routes to the right submission and attempt in <c>StagedEvent</c>. Null keeps the
    /// pre-existing behaviour of minting one locally, which is correct for a caller that is itself
    /// the origin of the submission.
    /// </param>
    /// <param name="images">
    /// Bytes already fetched for this submission's attachments (#308 D7). The caller does the
    /// fetching, because it owns the south client and the failure policy; this seam only routes what
    /// it is handed.
    /// </param>
    /// <remarks>
    /// <para>
    /// ⚠️ <b>There is deliberately no <c>attachments</c> parameter and no refusal path for an
    /// attachment that could not be fetched.</b> An earlier revision of #308 had both: a descriptor
    /// list alongside the bytes, and a rejection when the list was non-empty and nothing had been
    /// fetched.
    /// </para>
    /// <para>
    /// That branch contradicted AC-29, which says a failed fetch <i>still runs the turn</i> with its
    /// text and a <c>turn.notice</c> naming what is missing. It was also dead: the only production
    /// caller never populated the list, so the only thing exercising it was a unit test calling this
    /// method in a shape nothing produced. A rejection here would additionally be a lie about a
    /// submission the service has already made durable — the client's message WAS accepted; only its
    /// image failed to reach the executor.
    /// </para>
    /// <para>
    /// So the honest reporting lives in exactly one place: the caller counts what it could not fetch
    /// and calls <see cref="PublishAttachmentNotice"/>. Do not reintroduce a refusal here.
    /// </para>
    /// </remarks>
    public async Task<TaskDispatchOutcome?> SubmitAsync(
        long runtimeKey, string text,
        string? replyToEventId = null, string? submissionId = null,
        IReadOnlyList<MessageImage>? images = null,
        ReplyQuote? replyQuote = null,
        IReadOnlyList<MessageDocument>? documents = null,
        bool transcribed = false)
    {
        var reference = _registry.Lookup(runtimeKey);
        if (reference is null)
        {
            PublishRejection(ConversationIdentity.ForChannel(""), ProtocolErrorCode.ConversationNotFound, runtimeKey);
            return null;
        }

        var identity = NewSubmissionIdentity(reference, replyToEventId, submissionId);

        if (text is null || Encoding.UTF8.GetByteCount(text) > ProtocolLimits.MaxInboundTextBytes)
        {
            PublishRejection(identity, ProtocolErrorCode.PayloadTooLarge, runtimeKey);
            return null;
        }

        // The size check above is on what the person wrote. What follows is what the model reads:
        // the same words, after a line saying which earlier message they answer.
        var said = text;
        text = WithReplyQuote(text, replyQuote);

        // Files that are not pictures reach the agent as paths it may open, in the same words the
        // Telegram path uses. Pictures are left as they were: the model is shown them directly.
        if (documents is { Count: > 0 })
        {
            var hints = AttachmentSweeper.BuildHints([], documents);
            if (hints.Length > 0) text = text.Length > 0 ? $"{text}\n{hints}" : hints;
        }

        // Buffer in memory exactly as the DM path does: the chat buffer of this conversation.
        _groupBehavior.BufferMessage(runtimeKey, "user", text, replyTo: null);

        // Reuse the existing DM prompt shape rather than inventing one:
        //   telegramMessageId: 0  -> no [telegram_message_id:] tag (ForDm gates on > 0)
        //   chatUsername/FirstName null -> ChatLabel stays null, so the anchor comes from
        //                                  ChannelAnchorOverride, never a Telegram DM anchor
        //   replyToTelegramMessageId: null -> replyToEventId belongs to the client channel,
        //                                      never to the Telegram message-id namespace
        //   isVoiceTranscription  -> the client dictated the text (#831): the same marker a
        //                            Telegram voice message gets, so a mis-heard name or command
        //                            is treated as one
        var prompt = _groupBehavior.BuildDmTask(
            chatId: runtimeKey,
            taskText: text,
            replyToTelegramMessageId: null,
            telegramMessageId: 0,
            chatUsername: null,
            chatFirstName: null,
            isVoiceTranscription: transcribed);
        // The same prompt for a provider process restarted while this message waits its turn
        // (the same text, for a provider that keeps the conversation).
        var coldStartPrompt = _groupBehavior.BuildDmColdStartTask(
            chatId: runtimeKey,
            taskText: text,
            replyToTelegramMessageId: null,
            telegramMessageId: 0,
            chatUsername: null,
            chatFirstName: null,
            isVoiceTranscription: transcribed);

        // userId: 0 is a SAFETY BOUNDARY, not a default. StartTaskCore indexes a task into the
        // cross-chat user index only when userId != 0, so a client turn never enters that index
        // and a Telegram /cancel can never reach it. See CancelAsync for the other direction.
        // `images` reaches the executor through the parameter the Telegram photo path already uses,
        // so Claude gets native content blocks, Codex gets `local_image` blocks from the persisted
        // path, and Gemini gets a path hint in the text — with no executor change at all (#308 D7).
        //
        // The primary human's chat message is first-class (#530 D11): the priority lane, and
        // eligibility to steer a running workflow turn — exactly what their Telegram message gets.
        // The principal is the conversation's, bound from the server-derived envelope, never a
        // field the client chose. Steering stays scoped to (this runtime key, userId 0), so a chat
        // turn can steer only a turn this conversation owns or an unowned one.
        var primary = IsPrimaryHuman(reference.PrincipalId);

        return await _taskManager.StartTask(
            runtimeKey, prompt, Display(said), isSessionTask: true,
            source: TaskSource.UserMessage, images: images, documents: documents, userId: 0, identity: identity,
            priority: primary ? TaskPriority.PrimaryHuman : TaskPriority.Routine,
            steeringEligible: primary,
            coldStartTask: coldStartPrompt);
    }

    /// <summary>
    /// What a reply answers: who wrote the earlier message and how it starts, as the chat service
    /// read it from the conversation when it accepted the reply.
    /// </summary>
    public sealed record ReplyQuote(bool FromUser, string Text, bool Truncated);

    /// <summary>
    /// The message with a line ahead of it naming what it answers, and that message's start as a
    /// quotation. A reply to a message with no words (pictures only) says so and quotes nothing.
    /// </summary>
    /// <remarks>
    /// The quoted words come from this same conversation — the agent's own answer or the person's
    /// own message — so they carry no more authority than the thread already had. They are quoted
    /// line by line so nothing in them can be read as the start of the person's new message, and
    /// bounded here as well as at the chat service: this is a pointer, not a second copy.
    /// </remarks>
    internal static string WithReplyQuote(string text, ReplyQuote? quote)
    {
        if (quote is null) return text;

        var whose = quote.FromUser ? "an earlier message of their own" : "an earlier message of yours";
        var quoted = quote.Text.Trim();
        if (quoted.Length == 0)
            return $"[The user is replying to {whose} in this chat, which had no text.]\n\n{text}";

        var truncated = quote.Truncated;
        if (quoted.Length > ProtocolLimits.MaxReplyQuoteChars)
        {
            quoted = quoted[..Fleet.Shared.TextTruncation.SafeCutIndex(quoted, ProtocolLimits.MaxReplyQuoteChars)];
            truncated = true;
        }

        var lines = quoted.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(line => "> " + line);
        var block = string.Join("\n", lines) + (truncated ? " […]" : string.Empty);
        return $"[The user is replying to {whose} in this chat:]\n{block}\n\n{text}";
    }

    /// <summary>
    /// Tell the client that one or more of its images did not reach the executor (#308, AC-29).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The turn still runs, on its text.</b> An image is never allowed to abandon a turn — but the
    /// client must not receive an answer that reads as though no image was sent, which is the silent
    /// version of the same failure.
    /// </para>
    /// <para>
    /// The text names a COUNT and nothing else: no attachment id, no filesystem path, no transport
    /// reason. A notice is a client event, and client events carry none of those (protocol
    /// Constraints 4 and 5).
    /// </para>
    /// </remarks>
    public void PublishAttachmentNotice(long runtimeKey, int unavailable)
    {
        if (unavailable <= 0) return;

        var reference = _registry.Lookup(runtimeKey);
        if (reference is null) return;

        _events.Publish(
            runtimeKey, ConversationEventKind.TurnNotice,
            NewSubmissionIdentity(reference, null),
            new TurnNoticePayload
            {
                Text = unavailable == 1
                    ? "A file sent with this message is unavailable and was not included."
                    : $"{unavailable} files sent with this message are unavailable and were not "
                      + "included.",
            });
    }

    /// <summary>
    /// Request cancellation. The acknowledgement is owned HERE rather than by the task manager,
    /// whose human-readable strings go to the sink and no-op for a reserved key.
    /// </summary>
    public async Task<bool> CancelAsync(long runtimeKey, CancelScope scope)
    {
        var reference = _registry.Lookup(runtimeKey);
        if (reference is null)
        {
            PublishRejection(ConversationIdentity.ForChannel(""), ProtocolErrorCode.ConversationNotFound, runtimeKey);
            return false;
        }

        var hadRunningTask = _taskManager.HasRunningTasks(runtimeKey);

        // userId: 0 again, and for a sharper reason than above. HandleCancel's cross-chat fallback
        // triggers when the target chat has no running task AND userId != 0: it looks the user up
        // in the cross-chat index, cancels their turns in OTHER chats, and writes "Task cancelled
        // by user from another chat." into those chats. Since the Phase-0 principal binds to the
        // same owner who uses Telegram, passing a real userId would let an unauthenticated client
        // kill an in-flight Telegram turn and post into a Telegram chat.
        await _taskManager.HandleCancel(
            runtimeKey,
            scope == CancelScope.All ? "all" : "",
            userId: 0,
            reason: TurnCancelReason.User);

        var identity = NewSubmissionIdentity(reference, null);
        _events.Publish(runtimeKey, ConversationEventKind.ControlAck, identity,
            new ControlAckPayload
            {
                Target = ControlTarget.Cancel,
                // `accepted` means the REQUEST was accepted, not that the turn stopped. The
                // authoritative outcome is the turn.canceled that follows — and when there was no
                // running task, none follows and this ack is the whole story.
                Accepted = true,
                HadRunningTask = hadRunningTask,
            });

        return hadRunningTask;
    }

    /// <summary>An inbound kind the runtime does not recognise is rejected, never a connection drop.</summary>
    public void RejectUnknownKind(long runtimeKey, string channelId) =>
        PublishRejection(ConversationIdentity.ForChannel(channelId), ProtocolErrorCode.UnsupportedKind, runtimeKey);

    /// <summary>An unsupported protocol string is rejected with a stable code.</summary>
    public void RejectUnsupportedProtocol(long runtimeKey, string channelId) =>
        PublishRejection(ConversationIdentity.ForChannel(channelId), ProtocolErrorCode.UnsupportedProtocol, runtimeKey);

    private ConversationIdentity NewSubmissionIdentity(
        ConversationRef reference, string? replyToEventId, string? submissionId = null) => new()
    {
        PrincipalId = reference.PrincipalId,
        Role = PrincipalRole.Owner,
        ChannelId = reference.ChannelId,
        ConversationId = reference.ConversationId,
        // An externally-supplied id wins. The store already has a row under it, and an event
        // carrying a locally-minted id would route to a submission that does not exist.
        SubmissionId = string.IsNullOrWhiteSpace(submissionId) ? Guid.NewGuid().ToString("N") : submissionId,
        Attempt = 1,
        ReplyToEventId = replyToEventId,
    };

    private ConversationOpenResult Reject(string channelId, ProtocolErrorCode code)
    {
        _logger.LogInformation("Client conversation.open rejected: channelId={ChannelId} code={Code}", channelId, code);
        return new ConversationOpenResult(false, 0, null, null, code);
    }

    private void PublishRejection(ConversationIdentity identity, ProtocolErrorCode code, long runtimeKey) =>
        _events.Publish(runtimeKey, ConversationEventKind.ProtocolRejected, identity,
            new ProtocolRejectedPayload { Code = code, Message = ProtocolErrors.MessageFor(code) });

    private static string Display(string text) =>
        text.Length <= 60 ? text : text[..Fleet.Shared.TextTruncation.SafeCutIndex(text, 60)] + "…";
}

/// <summary>Outcome of <see cref="ConversationIntake.Open"/>.</summary>
public readonly record struct ConversationOpenResult(
    bool Success,
    long RuntimeKey,
    string? ConversationId,
    string? PrincipalId,
    ProtocolErrorCode? Error);
