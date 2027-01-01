using System.Runtime.CompilerServices;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;

namespace Fleet.Comms.Tests;

/// <summary>
/// An in-process <see cref="IConversationStore"/> for the route tests.
/// </summary>
/// <remarks>
/// <para>
/// A substitute, deliberately, and only for the questions these tests ask: what the route table is,
/// which status a given request produces, what the body looks like, and whether a disabled install
/// touches the store at all. None of those is a question about MySQL.
/// </para>
/// <para>
/// The transactional behaviour — admission, idempotency, claims, seq allocation — is exercised
/// against a real database in <c>Fleet.Conversations.Tests</c>, which fails rather than skips
/// without one. This class must never be used to make a claim about that layer.
/// </para>
/// </remarks>
internal sealed class FakeConversationStore : IConversationStore
{
    /// <summary>Principal the fake conversation belongs to. Anything else is not-found.</summary>
    public string OwnerPrincipalId { get; set; } = "p_owner";

    public string ConversationId { get; set; } = "01JCONVERSATION00000000001";

    /// <summary>The agent the fake conversation is with (#530 D9).</summary>
    public string AgentName { get; set; } = NorthTestHost.ChatAgent;

    /// <summary>Every open this store was asked for, in order.</summary>
    public List<OpenConversationRequest> Opened { get; } = [];

    public ulong NextSeq { get; set; } = 41;

    public ulong RetainedFloorSeq { get; set; } = 1;

    /// <summary>What the next accept returns. Set per test.</summary>
    public AcceptOutcome NextOutcome { get; set; } = AcceptOutcome.Accepted;

    /// <summary>Commands this store was asked to dispatch, in order.</summary>
    public List<AcceptSubmissionRequest> Accepted { get; } = [];

    public List<AckCursorRequest> Cursors { get; } = [];

    /// <summary>Events catch-up returns. Empty unless a test sets them.</summary>
    public List<StoredEvent> Events { get; } = [];

    /// <summary>Every read asked of the store, in order.</summary>
    public List<ReadConversationRequest> Reads { get; } = [];

    public ConversationReplayGapPayload? Gap { get; set; }

    /// <summary>When set, every read fails as an unreachable database would.</summary>
    public bool Unavailable { get; set; }

    public Task<OpenConversationResult> OpenConversationAsync(
        OpenConversationRequest request, CancellationToken ct = default)
    {
        Opened.Add(request);

        return Task.FromResult(new OpenConversationResult
        {
            ConversationId = ConversationId,
            NextSeq = NextSeq,
            RetainedFloorSeq = RetainedFloorSeq,
        });
    }

    /// <summary>The newest message of the one conversation, as a list would be given it.</summary>
    public ConversationLastMessage? LastMessage { get; set; }

    private ConversationSummary Summary() => new()
    {
        LastMessage = LastMessage,
        ConversationId = ConversationId,
        AgentName = AgentName,
        ExternalRef = "main-thread",
        NextSeq = NextSeq,
        RetainedFloorSeq = RetainedFloorSeq,
        LastActivityAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Room = Room,
    };

    /// <summary>Whether the one conversation is this person's: theirs, or a room they are in.</summary>
    private bool IsFor(string? principalId) => Room is null
        ? string.Equals(principalId, OwnerPrincipalId, StringComparison.Ordinal)
        : Room.Members.Contains(principalId, StringComparer.Ordinal);

    public Task<ConversationSummary?> FindConversationAsync(
        string conversationId, string principalId, CancellationToken ct = default) =>
        Task.FromResult(
            string.Equals(conversationId, ConversationId, StringComparison.Ordinal) && IsFor(principalId)
                ? Summary()
                : null);

    public Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(
        string channelId, string principalId, int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ConversationSummary>>(IsFor(principalId) ? [Summary()] : []);

    public Task<string?> FindConversationIdAsync(AgentTargetKind kind, string id, CancellationToken ct = default) =>
        Task.FromResult<string?>(
            kind == AgentTargetKind.Conversation && string.Equals(id, ConversationId, StringComparison.Ordinal)
                ? ConversationId
                : null);

    public Task<bool?> BelongsToAgentAsync(
        AgentTargetKind kind, string id, string agent, CancellationToken ct = default) =>
        Task.FromResult<bool?>(
            (kind == AgentTargetKind.Conversation && string.Equals(id, ConversationId, StringComparison.Ordinal))
            // Every attachment this fake holds is in its one conversation, so belongs to its agent.
            || (kind == AgentTargetKind.Attachment && Attachments.ContainsKey(id))
                ? string.Equals(agent, AgentName, StringComparison.Ordinal)
                : null);

    // ── rooms (#877) ─────────────────────────────────────────────────────────────

    /// <summary>Makes the one conversation a room with these people and agents.</summary>
    public RoomInfo? Room { get; set; }

    public List<CreateRoomRequest> CreatedRooms { get; } = [];
    public List<UpdateRoomRequest> UpdatedRooms { get; } = [];
    public List<AcceptRoomMessageRequest> RoomMessages { get; } = [];
    public List<CancelRoomTurnsRequest> RoomCancels { get; } = [];
    public List<(string RoomId, string Agent, string Text)> RoomAgentMessages { get; } = [];

    private bool IsRoom(string id) => Room is not null && string.Equals(id, ConversationId, StringComparison.Ordinal);

    public Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken ct = default)
    {
        CreatedRooms.Add(request);
        Room = new RoomInfo(request.Title, request.Agents, request.Members, Muted: false);
        return Task.FromResult(ConversationId);
    }

    public Task<IReadOnlyList<string>?> UpdateRoomAsync(UpdateRoomRequest request, CancellationToken ct = default)
    {
        if (!IsRoom(request.RoomId)) return Task.FromResult<IReadOnlyList<string>?>(null);
        UpdatedRooms.Add(request);
        var before = Room!;
        Room = new RoomInfo(
            request.Title ?? before.Title, request.Agents ?? before.Agents, request.Members ?? before.Members, before.Muted);
        return Task.FromResult<IReadOnlyList<string>?>([.. before.Members.Except(Room.Members, StringComparer.Ordinal)]);
    }

    public Task<bool> CloseRoomAsync(string roomId, CancellationToken ct = default)
    {
        var closed = IsRoom(roomId);
        if (closed) Room = Room! with { Members = [] };
        return Task.FromResult(closed);
    }

    public Task<bool> MuteRoomAsync(string roomId, string principalId, bool muted, CancellationToken ct = default)
    {
        if (!IsRoom(roomId) || !IsFor(principalId)) return Task.FromResult(false);
        Room = Room! with { Muted = muted };
        return Task.FromResult(true);
    }

    /// <summary>What a membership read waits for, whatever its token says. Null answers at once.</summary>
    public Task? MembershipRead { get; set; }

    public async Task<bool> IsRoomMemberAsync(string roomId, string principalId, CancellationToken ct = default)
    {
        if (MembershipRead is { } read) await read;
        return IsRoom(roomId) && IsFor(principalId);
    }

    public Task<bool> ShareRoomAsync(
        string roomId, string principalId, string actorKind, string actorId, CancellationToken ct = default)
    {
        var there = actorKind switch { EventActor.User => Room?.Members, EventActor.Agent => Room?.Agents, _ => null };
        return Task.FromResult(IsRoom(roomId) && IsFor(principalId) && there?.Contains(actorId, StringComparer.Ordinal) == true);
    }

    public Task<RoomAudience?> FindRoomAudienceAsync(string roomId, CancellationToken ct = default) =>
        Task.FromResult(IsRoom(roomId) ? new RoomAudience(Room!.Title, Room.Members) : null);

    public Task<AcceptSubmissionResult> AcceptRoomMessageAsync(
        AcceptRoomMessageRequest request, CancellationToken ct = default)
    {
        RoomMessages.Add(request);
        return Task.FromResult(new AcceptSubmissionResult
        {
            Outcome = NextOutcome,
            SubmissionId = "01JSUBMISSION0000000000001",
            ExternalSubmissionId = request.ExternalSubmissionId,
            AcceptedSeq = NextOutcome is AcceptOutcome.Accepted or AcceptOutcome.Replay ? NextSeq : null,
        });
    }

    public Task<int> CancelRoomTurnsAsync(CancelRoomTurnsRequest request, CancellationToken ct = default)
    {
        RoomCancels.Add(request);
        return Task.FromResult(0);
    }

    public Task<AppendAgentMessageResult?> AppendRoomAgentMessageAsync(
        string roomId, string agentName, string text, CancellationToken ct = default)
    {
        if (Unavailable) throw new InvalidOperationException("the conversation database is unreachable");
        if (!IsRoom(roomId) || !Room!.Agents.Contains(agentName, StringComparer.Ordinal))
            return Task.FromResult<AppendAgentMessageResult?>(null);
        RoomAgentMessages.Add((roomId, agentName, text));
        return Task.FromResult<AppendAgentMessageResult?>(
            new AppendAgentMessageResult(ConversationId, "01JEVENT000000000000000001", NextSeq));
    }

    public Task<AcceptSubmissionResult> AcceptSubmissionAsync(
        AcceptSubmissionRequest request, CancellationToken ct = default)
    {
        Accepted.Add(request);

        return Task.FromResult(new AcceptSubmissionResult
        {
            Outcome = NextOutcome,
            SubmissionId = "01JSUBMISSION0000000000001",
            ExternalSubmissionId = request.ExternalSubmissionId,
            AcceptedSeq = NextOutcome is AcceptOutcome.Accepted or AcceptOutcome.Replay
                ? NextSeq
                : null,
        });
    }

    /// <summary>The messages a reply may point at, by event id.</summary>
    public Dictionary<string, ReplyTarget> ReplyTargets { get; } = new(StringComparer.Ordinal);

    public Task<ReplyTarget?> FindReplyTargetAsync(
        string conversationId, string eventId, CancellationToken ct = default) =>
        Task.FromResult(
            string.Equals(conversationId, ConversationId, StringComparison.Ordinal)
                ? ReplyTargets.GetValueOrDefault(eventId)
                : null);

    // ── reactions (#878) ─────────────────────────────────────────────────────────

    public List<SetReactionRequest> ReactionRequests { get; } = [];

    /// <summary>What the next change answers. By default the one emoji asked for, or none.</summary>
    public SetReactionResult? NextReaction { get; set; }

    /// <summary>What a page says of its messages' reactions.</summary>
    public Dictionary<string, IReadOnlyList<MessageReaction>> Reactions { get; } = new(StringComparer.Ordinal);

    public Task<SetReactionResult> SetReactionAsync(SetReactionRequest request, CancellationToken ct = default)
    {
        if (Unavailable) throw new InvalidOperationException("the conversation database is unreachable");
        ReactionRequests.Add(request);
        var isIn = request.Actor.Kind == EventActor.Agent
            ? Room?.Agents.Contains(request.Actor.Id, StringComparer.Ordinal) ?? request.Actor.Id == AgentName
            : IsFor(request.Actor.Id);
        if (!string.Equals(request.ConversationId, ConversationId, StringComparison.Ordinal) || !isIn)
            return Task.FromResult(SetReactionResult.Refused(ReactionOutcome.ConversationNotFound));
        return Task.FromResult(NextReaction ?? new SetReactionResult(
            ReactionOutcome.Done,
            request.Action == ReactionAction.Add ? [new MessageReaction(request.Emoji!, [request.Actor])] : [],
            NextSeq));
    }

    // ── deletion (#986) ──────────────────────────────────────────────────────────

    public List<DeleteMessageRequest> Deletions { get; } = [];

    /// <summary>What the next deletion answers. By default the message is gone and had no files.</summary>
    public DeleteMessageResult? NextDeletion { get; set; }

    public Task<DeleteMessageResult> DeleteMessageAsync(DeleteMessageRequest request, CancellationToken ct = default)
    {
        if (Unavailable) throw new InvalidOperationException("the conversation database is unreachable");
        Deletions.Add(request);
        return Task.FromResult(NextDeletion ?? new DeleteMessageResult(DeleteMessageOutcome.Deleted, ConversationId, []));
    }

    // ── forwarding (#996): what the real store does with these is its own tests' to show ──

    public Task<AcceptSubmissionResult?> FindReplayAsync(
        string conversationId, string? roomAuthor, string submissionId, string payloadFingerprint,
        CancellationToken ct = default) => Task.FromResult<AcceptSubmissionResult?>(null);

    public Task<IReadOnlyList<string>> DiscardAttachmentsAsync(
        IReadOnlyList<string> attachmentIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<string?> FindDirectPrincipalAsync(
        string conversationId, string agentName, CancellationToken ct = default)
    {
        if (Unavailable) throw new InvalidOperationException("the conversation database is unreachable");
        return Task.FromResult(
            Room is null && conversationId == ConversationId && agentName == AgentName ? OwnerPrincipalId : null);
    }

    public Task<ReadConversationResult> ReadAsync(
        ReadConversationRequest request, CancellationToken ct = default)
    {
        if (Unavailable) throw new InvalidOperationException("the conversation database is unreachable");

        // The existence oracle the real store closes, closed here too: a conversation belonging to
        // someone else is reported exactly as one that does not exist.
        if (!IsFor(request.PrincipalId)) throw new Fleet.Conversations.ConversationNotFoundException();

        Reads.Add(request);

        // Backwards (#832), as the real store reads: the newest retained events below beforeSeq,
        // oldest first, and whether retained events remain below them.
        if (request.BeforeSeq is { } before)
        {
            if (before < 1 || before > NextSeq)
                throw new Fleet.Conversations.InvalidCursorException("beforeSeq is outside this conversation");
            var below = Events.Where(e => e.Seq < before && e.Seq >= RetainedFloorSeq).OrderBy(e => e.Seq).ToList();
            var page = below.TakeLast(request.Limit).ToList();
            return Task.FromResult(new ReadConversationResult
            {
                Events = page,
                Reactions = Reactions,
                NextAfterSeq = before - 1,
                HasMore = below.Count > page.Count,
                NextSeq = NextSeq,
                RetainedFloorSeq = RetainedFloorSeq,
            });
        }

        // A window around one seq (#833), as the real store reads it.
        var aroundSeq = request.AroundEventId is { } eventId
            ? Events.FirstOrDefault(e => e.EventId == eventId && e.Seq >= RetainedFloorSeq)?.Seq
                ?? throw new Fleet.Conversations.EventNotFoundException()
            : request.AroundSeq;
        if (aroundSeq is { } around)
        {
            if (around < 1 || around >= NextSeq)
                throw new Fleet.Conversations.InvalidCursorException("aroundSeq is outside this conversation");
            var retained = Events.Where(e => e.Seq >= RetainedFloorSeq).OrderBy(e => e.Seq).ToList();
            var olderShare = request.Limit / 2;
            var below = retained.Where(e => e.Seq < around).ToList();
            var from = retained.Where(e => e.Seq >= around).ToList();
            var older = below.TakeLast(olderShare).ToList();
            var newer = from.Take(request.Limit - olderShare).ToList();
            var window = older.Concat(newer).ToList();
            return Task.FromResult(new ReadConversationResult
            {
                Events = window,
                Reactions = Reactions,
                NextAfterSeq = window.Count > 0 ? window[^1].Seq : around - 1,
                HasMore = from.Count > newer.Count,
                HasOlder = below.Count > older.Count,
                HasNewer = from.Count > newer.Count,
                NextSeq = NextSeq,
                RetainedFloorSeq = RetainedFloorSeq,
            });
        }

        if (request.AfterSeq >= NextSeq)
            throw new Fleet.Conversations.InvalidCursorException("cursor is at or beyond nextSeq");

        return Task.FromResult(new ReadConversationResult
        {
            Gap = Gap,
            Events = Events,
            Reactions = Reactions,
            NextAfterSeq = Events.Count > 0 ? Events[^1].Seq : request.AfterSeq,
            HasMore = false,
            NextSeq = NextSeq,
            RetainedFloorSeq = RetainedFloorSeq,
        });
    }

    /// <summary>Every search asked of the store, in order (#833).</summary>
    public List<SearchConversationRequest> Searches { get; } = [];

    /// <summary>What a search answers with. The fake does not match; the real store's tests do.</summary>
    public SearchConversationResult SearchResult { get; set; } = new() { Matches = [], HasMore = false };

    public Task<SearchConversationResult> SearchAsync(SearchConversationRequest request, CancellationToken ct = default)
    {
        if (Unavailable) throw new InvalidOperationException("the conversation database is unreachable");
        if (!IsFor(request.PrincipalId)) throw new Fleet.Conversations.ConversationNotFoundException();
        Searches.Add(request);
        return Task.FromResult(SearchResult);
    }

    public Task AckCursorAsync(AckCursorRequest request, CancellationToken ct = default)
    {
        Cursors.Add(request);
        return Task.CompletedTask;
    }

    public bool ContinuousTraffic { get; set; }

    public async IAsyncEnumerable<StoredEvent> TailAsync(
        string conversationId, ulong afterSeq, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var stored in Events.Where(e => e.Seq > afterSeq))
            yield return stored;

        // A busy conversation can keep emitting without ever being idle for a ping interval.
        var seq = afterSeq + 1;
        while (ContinuousTraffic)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            yield return Stored(seq++, ConversationEventKind.TurnStarted);
        }
        // Then wait, like the real tail does, rather than completing and closing the socket.
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    // ── south surface: not reachable from the north listener, and never called here ──

    public Task<ClaimDeliveryResult> ClaimDeliveryAsync(
        ClaimDeliveryRequest request, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<DispositionResult> RecordDispositionAsync(
        RecordDispositionRequest request, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<DispositionResult> CompleteDeliveryAsync(
        CompleteDeliveryRequest request, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<StartTurnResult> StartTurnAsync(
        StartTurnRequest request, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<AppendBatchResult> AppendBatchAsync(
        AppendBatchRequest request, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>Messages agents sent first, in order (#868).</summary>
    public List<AppendAgentMessageRequest> AgentMessages { get; } = [];

    public Task<AppendAgentMessageResult> AppendAgentMessageAsync(
        AppendAgentMessageRequest request, CancellationToken ct = default)
    {
        if (Unavailable) throw new InvalidOperationException("the conversation database is unreachable");
        AgentMessages.Add(request);
        return Task.FromResult(new AppendAgentMessageResult(ConversationId, "01JEVENT000000000000000001", NextSeq));
    }

    public Task<CommitTerminalResult> CommitTerminalAsync(
        CommitTerminalRequest request, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<HeartbeatResult> HeartbeatAsync(
        HeartbeatRequest request, CancellationToken ct = default) => throw new NotSupportedException();

    public Task MarkExternalEffectAsync(string attemptId, CancellationToken ct = default) =>
        throw new NotSupportedException();

    // ── attachments (#308) ───────────────────────────────────────────────────────

    /// <summary>What the next reservation returns. Set per test.</summary>
    public ReserveAttachmentResult NextReserve { get; set; } = new()
    {
        Outcome = ReserveOutcome.Reserved,
        AttachmentId = "01JATTACHMENTA10000000000",
        ExpiresAt = new DateTimeOffset(2026, 1, 1, 0, 15, 0, TimeSpan.Zero),
    };

    /// <summary>Rows this fake knows about, by id. Empty means every lookup is not-found.</summary>
    public Dictionary<string, AttachmentMetadata> Attachments { get; } = new(StringComparer.Ordinal);

    /// <summary>Reservations this store was asked for, in order.</summary>
    public List<ReserveAttachmentRequest> Reservations { get; } = [];

    /// <summary>Seals this store was asked for, in order.</summary>
    public List<SealAttachmentRequest> Seals { get; } = [];

    /// <summary>Ids marked failed, in order.</summary>
    public List<string> Failed { get; } = [];

    public Task<ReserveAttachmentResult> ReserveAttachmentAsync(
        ReserveAttachmentRequest request, CancellationToken ct = default)
    {
        Reservations.Add(request);

        if (!string.Equals(request.ConversationId, ConversationId, StringComparison.Ordinal)
            || !string.Equals(request.PrincipalId, OwnerPrincipalId, StringComparison.Ordinal))
        {
            throw new ConversationNotFoundException();
        }

        return Task.FromResult(NextReserve);
    }

    /// <summary>Agent reply-file reservations this store was asked for, in order (#847).</summary>
    public List<ReserveAgentAttachmentRequest> AgentReservations { get; } = [];

    /// <summary>Reserves as <see cref="NextReserve"/> says, and holds the row as reserved.</summary>
    public Task<ReserveAttachmentResult> ReserveAgentAttachmentAsync(
        ReserveAgentAttachmentRequest request, CancellationToken ct = default)
    {
        AgentReservations.Add(request);

        if (NextReserve is { Outcome: ReserveOutcome.Reserved, AttachmentId: { } id })
        {
            Attachments[id] = Attachment(
                id, AttachmentState.Reserved, request.ContentType, request.ByteSize, request.Sha256)
                with { Kind = request.Kind, FileName = request.FileName };
        }

        return Task.FromResult(NextReserve);
    }

    /// <summary>
    /// Seals the row, conditionally on it being <c>reserved</c> — the same predicate the real
    /// store's UPDATE carries.
    /// </summary>
    /// <remarks>
    /// The transition is performed rather than merely recorded, because the single-use property is
    /// exactly what the route tests ask about: a fake that always returned true would let a second
    /// PUT succeed here while the real store refused it.
    /// </remarks>
    public Task<bool> SealAttachmentAsync(
        SealAttachmentRequest request, CancellationToken ct = default)
    {
        Seals.Add(request);

        if (!Attachments.TryGetValue(request.AttachmentId, out var row)
            || row.State != AttachmentState.Reserved)
        {
            return Task.FromResult(false);
        }

        Attachments[request.AttachmentId] = row with
        {
            State = AttachmentState.Sealed,
            ContentType = request.SniffedContentType,
            ByteSize = request.ByteSize,
            SealedAt = DateTimeOffset.UtcNow,
        };

        return Task.FromResult(true);
    }

    public Task<bool> FailAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        Failed.Add(attachmentId);

        if (Attachments.TryGetValue(attachmentId, out var row)
            && row.State == AttachmentState.Reserved)
        {
            Attachments[attachmentId] = row with { State = AttachmentState.Failed };
        }

        return Task.FromResult(true);
    }

    public Task<AttachmentMetadata?> GetAttachmentAsync(
        string attachmentId, CancellationToken ct = default) =>
        Task.FromResult(Attachments.GetValueOrDefault(attachmentId));

    /// <summary>
    /// A foreign principal is not-found, byte-identically to an id that never existed — the same
    /// rule the real store enforces with a JOIN predicate.
    /// </summary>
    public Task<AttachmentMetadata?> GetAttachmentForPrincipalAsync(
        string attachmentId, string principalId, CancellationToken ct = default) =>
        Task.FromResult(
            IsFor(principalId)
                ? Attachments.GetValueOrDefault(attachmentId)
                : null);

    public Task<IReadOnlyList<AttachmentMetadata>> GetSubmissionAttachmentsAsync(
        string submissionId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AttachmentMetadata>>([]);

    /// <summary>A row with the fields these tests care about and defaults for the rest.</summary>
    public static AttachmentMetadata Attachment(
        string id, AttachmentState state = AttachmentState.Sealed,
        string contentType = "image/png", long byteSize = 4,
        string? sha256 = null, string? uploadTokenSha256 = null,
        DateTimeOffset? createdAt = null) =>
        new()
        {
            AttachmentId = id,
            ConversationId = "01JCONVERSATION00000000001",
            State = state,
            Kind = AttachmentKind.Image,
            ContentType = contentType,
            ByteSize = byteSize,
            Sha256 = sha256 ?? new string('a', 64),
            UploadTokenSha256 = uploadTokenSha256 ?? new string('b', 64),
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            SealedAt = state is AttachmentState.Sealed or AttachmentState.Bound
                ? DateTimeOffset.UtcNow
                : null,
        };

    /// <summary>A stored event with the fields these tests care about and defaults for the rest.</summary>
    public static StoredEvent Stored(ulong seq, string kind = ConversationEventKind.TurnStarted) =>
        new()
        {
            Seq = seq,
            EventId = $"01JEVENT{seq:D18}",
            Kind = kind,
            EmittedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            PayloadJson = null,
            IsTerminal = ConversationEventKind.Terminal.Contains(kind),
            RetentionClass = EventRetentionClass.Durable,
            SubmissionId = "01JSUBMISSION0000000000001",
        };
}
