using Fleet.Shared;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Serialization;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services.Dispatch;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Fleet.Agent.Services;

/// <summary>
/// The agent half of the south seam: consume, claim, disposition, start, append, commit, ack
/// (#303).
/// </summary>
/// <remarks>
/// <para>
/// Everything that needs a retry, a bounded wait or an acknowledgement lives here rather than in
/// <see cref="ConversationSouthAdapter"/>, because the pump cancels an adapter call at five seconds
/// and swallows the exception (D10). This class owns every south HTTP call, all backoff, the
/// commit→ack handshake, and — through <see cref="ConversationOrdinalAllocator"/> — ordinal
/// allocation <b>at the send site</b> (D7a).
/// </para>
/// <para>
/// <b>The ack is the last thing that happens, never the first.</b> An ack-then-commit ordering
/// loses a turn's outcome permanently on a crash in the window and nothing detects it; a
/// commit-then-ack ordering can at worst redeliver, and a redelivery meets a <c>done</c> claim and
/// becomes a no-op (MUST NOT 5).
/// </para>
/// <para>
/// <b>Per conversation there is ONE in-order sender.</b> Every south call for a conversation —
/// disposition, turn start, appends, commit — is issued while holding that conversation's sender
/// gate, and its ordinal is taken inside the gate immediately before the call. Transmission order
/// and ordinal order therefore advance together by construction, which is what makes the store's
/// fence meaningful: an out-of-order rejection can only mean a real defect. Conversations are
/// independent and drain concurrently.
/// </para>
/// <para>
/// ⚠️ This class declares nothing and binds nothing on the broker. The queue, its
/// <c>x-queue-type: quorum</c> argument and its binding are owned by the publishing service, so a
/// submission published before the agent ever started is still there when it first attaches. A
/// consumer that re-declared with any argument mismatch would take a channel-level
/// <c>PRECONDITION_FAILED</c>; one that attaches before the service has ever declared takes
/// <c>NOT_FOUND</c>. Both are retried with backoff rather than treated as fatal.
/// </para>
/// </remarks>
public sealed class ConversationSouthConsumer : BackgroundService
{
    /// <summary>Attempts at a retried south call before the caller's failure path runs.</summary>
    private const int RetryAttempts = 5;

    /// <summary>
    /// Attempts at a terminal commit. Higher than the rest on purpose: a commit that never lands
    /// costs the client its answer, and the message stays unacked until it does.
    /// </summary>
    private const int CommitAttempts = 8;

    /// <summary>How long a graceful stop waits for in-flight terminals before giving up.</summary>
    public static readonly TimeSpan ShutdownDrainBudget = TimeSpan.FromSeconds(15);

    private readonly ConversationsOptions _options;
    private readonly string _agentName;

    /// <summary>The agent's working directory: with the temp directory, where a reply file may be (#847).</summary>
    private readonly string _workDir;
    private readonly IAgentBrokerConnection _broker;
    private readonly ConversationSouthClient _client;
    private readonly ConversationSouthHandoff _handoff;
    private readonly ConversationOrdinalAllocator _allocator;
    private readonly ConversationIntake _intake;

    /// <summary>
    /// Null when attachments are not configured, which leaves every attachment path here inert and a
    /// command carrying ids behaving exactly as a text-only one (#308).
    /// </summary>
    private readonly ConversationAttachmentFetcher? _attachments;

    private readonly ConversationSouthCounters _counters;
    private readonly ILogger<ConversationSouthConsumer> _logger;

    private readonly ConcurrentDictionary<string, OwnedDelivery> _owned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _attempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConversationState> _conversations = new(StringComparer.Ordinal);

    private readonly IFleetBus? _bus;
    private IAsyncDisposable? _subscription;
    private readonly SemaphoreSlim _intakeGate = new(1, 1);
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<DeliveryDisposition>> _pending = new();
    private ulong _nextTag;
    private volatile bool _draining;
    private IChannel? _channel;
    private string? _consumerTag;

    public ConversationSouthConsumer(
        IOptions<ConversationsOptions> options,
        IOptions<AgentOptions> agent,
        IAgentBrokerConnection broker,
        ConversationSouthClient client,
        ConversationSouthHandoff handoff,
        ConversationOrdinalAllocator allocator,
        ConversationIntake intake,
        ConversationSouthCounters counters,
        ILogger<ConversationSouthConsumer> logger,
        ConversationAttachmentFetcher? attachments = null, IFleetBus? bus = null)
    {
        _bus = bus;
        _options = options.Value;

        // The agent's unique NAME, verbatim (#530 D9): the routing key the chat service publishes
        // this agent's commands under and the subject of the token it presents back. Not the short
        // name, which is not unique, and not lowercased — a case fold applied on one side only is
        // exactly the divergence the pattern check exists to prevent.
        _agentName = agent.Value.Name;
        _workDir = agent.Value.WorkDir;
        _broker = broker;
        _client = client;
        _handoff = handoff;
        _allocator = allocator;
        _intake = intake;
        _attachments = attachments;
        _counters = counters;
        _logger = logger;
    }

    /// <summary>
    /// Who this process is, in a claim row and on a transferred lease.
    /// </summary>
    /// <remarks>
    /// The agent name alone would make two instances of one agent indistinguishable in the claim
    /// row — which is precisely the case a claim race is about. The per-process epoch is already a
    /// ULID minted at construction, so it separates them without inventing a second identity. It is
    /// an identity, never a credential.
    /// </remarks>
    public string Owner => $"{_agentName}:{_allocator.Epoch}";

    /// <summary>
    /// Every attempt this process owns and has not committed — running and
    /// dispositioned-but-unstarted alike.
    /// </summary>
    /// <remarks>
    /// Heartbeating only the running attempt abandons a full queue at the lease bound and reports it
    /// to the client as an unknown outcome, which is the failure the contract's own
    /// <c>HeartbeatRequest.AttemptIds</c> documentation exists to prevent. Populated on a successful
    /// claim, removed on commit or terminal-on-arrival.
    /// </remarks>
    public IReadOnlyCollection<string> OwnedAttemptIds => _attempts.Keys.ToArray();

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = _client.InitialBackoff;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await AttachAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Type only — a broker error carries a host and a virtual host, and the connection
                // string is a credential (MUST NOT 19). The agent's other paths keep running; a
                // broker that is down must never block host startup.
                _logger.LogWarning(
                    "south consumer could not attach to the inbound queue: {Error}. Retrying in {Delay}.",
                    e.GetType().Name, delay);

                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) { return; }

                delay = _client.Backoff(delay);
            }
        }
    }

    private async Task AttachAsync(CancellationToken ct)
    {
        if (_bus is not null)
        {
            await _bus.DeclareExchangeAsync(CommandExchange, ExchangeKind.Direct, true, ct);
            _subscription = await _bus.SubscribeAsync(new(CommandExchange, ExchangeKind.Direct, QueueName, _agentName,
                Arguments: ConversationBroker.CommandQueueArguments(), Prefetch: _options.Prefetch),
                delivery => HandleLocalAsync(delivery, ct), ct);
            return;
        }

        // The agent's own connection, with a channel of our own on it. Null means its owner has
        // not connected yet — this throws into the caller's bounded-backoff retry rather than
        // waiting here, because nothing in this loop may block host startup.
        var connection = _broker.Connection
            ?? throw new InvalidOperationException(
                "the agent's broker connection is not open yet");

        _channel = await connection.CreateChannelAsync(cancellationToken: ct);

        // Prefetch must be greater than one. A delivery is not acked until its terminal commits, so
        // a prefetch of one would stop a second submission ever being delivered while the first turn
        // ran — and `injected` and `queued`, the two dispositions this seam exists to report, could
        // then never occur.
        await _channel.BasicQosAsync(0, _options.Prefetch, global: false, cancellationToken: ct);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                await HandleDeliveryAsync(ea, ct);
            }
            catch (Exception e)
            {
                // A handler that threw has not acked, so the delivery is redelivered after the
                // channel closes or the claim expires. Never let it take the consumer down.
                _logger.LogError(e, "south delivery handler failed");
            }
        };

        // Declared here as well as by the publishing service, with the same arguments, so whichever
        // side comes first the other's declaration is a no-op. An agent whose chat was just turned on
        // otherwise retries a missing queue until someone sends it a first message.
        await _channel.ExchangeDeclareAsync(
            CommandExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
        await _channel.QueueDeclareAsync(
            QueueName, durable: true, exclusive: false, autoDelete: false,
            arguments: ConversationBroker.CommandQueueArguments(),
            cancellationToken: ct);
        await _channel.QueueBindAsync(QueueName, CommandExchange, routingKey: _agentName, cancellationToken: ct);

        _consumerTag = await _channel.BasicConsumeAsync(
            QueueName, autoAck: false, consumer: consumer, cancellationToken: ct);

        _logger.LogInformation("South conversation consumer attached to {Queue}", QueueName);
    }

    /// <summary>
    /// The per-agent inbound queue and the exchange it is bound to: the one definition the chat
    /// service declares them from too. It lives in <c>Fleet.Contracts</c> because this assembly may
    /// not reference the chat service's (#303 MUST NOT 14).
    /// </summary>
    private string QueueName => ConversationBroker.CommandQueue(_agentName);

    private const string CommandExchange = ConversationBroker.CommandExchange;

    // ── one delivery ─────────────────────────────────────────────────────────

    internal Task HandleDeliveryAsync(BasicDeliverEventArgs ea, CancellationToken ct) =>
        HandleCommandAsync(ea.DeliveryTag, ea.BasicProperties.MessageId, ea.Body, ct);

    private async Task<DeliveryDisposition> HandleLocalAsync(BusDelivery delivery, CancellationToken ct)
    {
        // Match Rabbit's serial intake, but keep the prefetch window open until commit signals Ack.
        var pending = new TaskCompletionSource<DeliveryDisposition>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tag = Interlocked.Increment(ref _nextTag);
        _pending[tag] = pending;
        try
        {
            await _intakeGate.WaitAsync(ct);
            try
            {
                if (!_draining)
                    await HandleCommandAsync(tag, delivery.Headers?.GetValueOrDefault("MessageId"), delivery.Body, ct);
            }
            finally { _intakeGate.Release(); }
            return await pending.Task.WaitAsync(ct);
        }
        finally { _pending.TryRemove(tag, out _); }
    }

    private async Task HandleCommandAsync(ulong deliveryTag, string? messageId, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            // The claim key IS the message id. Without one there is nothing to claim and nothing
            // that could make a redelivery idempotent, so requeuing is an infinite loop. Terminate.
            _counters.Disposition("no_message_id");
            _logger.LogError("south delivery carried no message id; acknowledged without a claim");
            await AckAsync(deliveryTag);
            return;
        }

        ClaimDeliveryResult claim;
        try
        {
            claim = await _client.ClaimAsync(
                new ClaimDeliveryRequest { MessageId = messageId, Owner = Owner }, ct);
        }
        catch (SouthCallException e)
        {
            // Status only, never the credential or the header. A misconfigured token must not spin
            // a hot loop, so every failed claim backs off before the requeue.
            _logger.LogWarning(
                "south claim failed with status {Status}; requeuing after backoff", (int)e.Status);
            await BackoffThenNackAsync(deliveryTag, ct);
            return;
        }
        catch (Exception e)
        {
            _logger.LogWarning("south claim failed: {Error}; requeuing after backoff", e.GetType().Name);
            await BackoffThenNackAsync(deliveryTag, ct);
            return;
        }

        _counters.Claim(claim.Outcome.ToString());

        switch (claim.Outcome)
        {
            case ClaimOutcome.DuplicateDone:
                // Already processed. Within its retention this row is the only thing standing
                // between a redelivery and a duplicate turn (AC2).
                await AckAsync(deliveryTag);
                return;

            case ClaimOutcome.HeldElsewhere:
                // A live claim elsewhere — a normal outcome of a race, not an error, so it is logged
                // at Debug and requeued AFTER a backoff. The store returns HeldElsewhere without
                // comparing owner, so a redelivery to the holder itself lands here too; an immediate
                // requeue would then spin against the store for the claim-hold duration.
                _logger.LogDebug("south delivery is claimed elsewhere; requeuing after backoff");
                await BackoffThenNackAsync(deliveryTag, ct);
                return;
        }

        var submissionId = claim.SubmissionId;
        var attemptId = claim.AttemptId;
        var conversationId = claim.ConversationId;

        if (submissionId is null || attemptId is null || conversationId is null)
        {
            _logger.LogError("south claim reported Claimed without identifiers; requeuing after backoff");
            await BackoffThenNackAsync(deliveryTag, ct);
            return;
        }

        var envelope = ParseEnvelope(body.Span);
        var state = Conversation(conversationId);

        // Claimed: this process now owns the attempt, so the heartbeat must cover it from here —
        // including a submission that is about to be queued and has no turn yet.
        _attempts[attemptId] = 0;
        var owned = new OwnedDelivery(messageId, submissionId, attemptId, conversationId, deliveryTag);
        _owned[submissionId] = owned;

        if (envelope is { Kind: ConversationEventKind.SubmissionCancel })
        {
            await CancelAsync(state, owned, envelope, ct);
            return;
        }

        if (envelope is null || !IsDispatchable(envelope.Kind))
        {
            await TerminateOnArrivalAsync(state, owned, ConversationSouthCounters.DispositionUnknownKind, ct);
            return;
        }

        await DispatchAsync(state, owned, envelope, ct);
    }

    /// <summary>
    /// Run a cancel (#530 D11): stop the conversation's current turn, or every turn and queued
    /// submission of it, then close the cancel's own delivery.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The intake does the stopping and publishes <c>control.ack</c>; the turn it stopped publishes
    /// its own <c>turn.canceled</c>. The cancel's own submission is then closed exactly as it was
    /// before cancels ran — <c>/deliveries:complete{dropped}</c> — because a cancel starts no turn
    /// and so has no terminal of its own. That keeps the store's contract unchanged.
    /// </para>
    /// <para>
    /// Scoped to THIS conversation's runtime key, with no user id, so a chat cancel can never reach
    /// a Telegram turn or another conversation's (see <see cref="ConversationIntake.CancelAsync"/>).
    /// </para>
    /// <para>
    /// The sender gate is NOT held while the turn is stopped. Stopping runs the turn's cancellation
    /// callbacks, and the stopped turn's own terminal goes out through this conversation's drain,
    /// which takes the same gate; holding it here would put the cancel and the turn it stops in each
    /// other's way. The completion below takes the gate itself.
    /// </para>
    /// </remarks>
    private async Task CancelAsync(
        ConversationState state, OwnedDelivery owned, CommandEnvelope envelope, CancellationToken ct)
    {
        var open = Open(owned, envelope);

        if (open.Success)
        {
            if (state.TryBindRuntimeKey(open.RuntimeKey))
            {
                _counters.ConversationRegistered();
                state.StartDrain(this, ct);
            }

            var scope = string.Equals(envelope.Payload?.Scope, "all", StringComparison.Ordinal)
                ? CancelScope.All
                : CancelScope.Current;

            // A room cancel (#877) always says who asks. One that does not is nobody's.
            var bound = envelope.Room is null
                ? null
                : new BoundCancel(
                    envelope.Payload?.RequesterPrincipalId ?? "",
                    string.Equals(envelope.Payload?.RequesterRole, "owner", StringComparison.Ordinal),
                    envelope.Payload?.TargetSubmissionId, envelope.Payload?.TargetAttemptId);

            await _intake.CancelAsync(open.RuntimeKey, scope, bound);
        }

        if (await CompleteDeliveryAsync(state, owned, SubmissionDisposition.Dropped, senderHeld: false, ct))
        {
            _counters.Disposition(ConversationSouthCounters.DispositionCancel);
            Forget(owned);
            await AckAsync(owned.DeliveryTag);
        }
    }

    /// <summary>
    /// The conversation a command is for: a room, which everyone in it shares, or one person's own.
    /// </summary>
    private ConversationOpenResult Open(OwnedDelivery owned, CommandEnvelope envelope) =>
        envelope.Room is { } room
            ? _intake.OpenRoom(ConversationSouthAdapter.ClientChannel, owned.ConversationId, room.Title)
            : _intake.OpenAuthorized(
                ConversationSouthAdapter.ClientChannel, owned.ConversationId, envelope.PrincipalId ?? "",
                envelope.PrincipalDisplayName, envelope.PrincipalRole);

    /// <summary>
    /// Who wrote a room message and what came before it. Null when the command names no verified
    /// author, and such a message is refused: in a room nothing else says whose it is.
    /// </summary>
    private static ConversationIntake.RoomMessage? RoomMessageOf(CommandEnvelope envelope) =>
        envelope is { PrincipalId: { Length: > 0 } author, PrincipalRole: "owner" or "member" }
            ? new ConversationIntake.RoomMessage(
                new SubmissionAuthor(author, envelope.PrincipalDisplayName ?? "", envelope.PrincipalRole),
                [.. (envelope.RecentMessages ?? []).Select(message => new ConversationIntake.RecentMessage(
                    string.Equals(message.ActorKind, EventActor.User, StringComparison.Ordinal),
                    message.ActorName ?? "", message.Text ?? ""))])
            : null;

    /// <summary>
    /// The two kinds that become a turn. A cancel is run by <see cref="CancelAsync"/>; anything else
    /// is terminated on arrival (D11, D12).
    /// </summary>
    private static bool IsDispatchable(string? kind) =>
        kind is ConversationEventKind.SubmissionCreate or ConversationEventKind.SubmissionSteer
            or ConversationEventKind.SubmissionReaction;

    /// <summary>
    /// Claim, <c>/deliveries:complete{dropped}</c>, ack — for an unrecognised kind, or a submission
    /// intake refused (D11, D12).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Silence is not an option and neither is a requeue. An unclaimed or undispositioned envelope
    /// leaves a held claim and a live lease, which the reconciler eventually turns into
    /// <c>turn.outcome_unknown { attempt_abandoned }</c> against a client that is still waiting; a
    /// requeue of something this consumer cannot handle is an infinite broker loop (MUST NOT 11, 12).
    /// </para>

    /// </remarks>
    private async Task TerminateOnArrivalAsync(
        ConversationState state, OwnedDelivery owned, string label, CancellationToken ct)
    {
        // Identifiers only. The kind string is safe; the payload is conversation text.
        _logger.LogInformation(
            "south delivery terminated on arrival ({Label}): submissionId={SubmissionId}", label, owned.SubmissionId);

        var completed = await CompleteDeliveryAsync(state, owned, SubmissionDisposition.Dropped, senderHeld: false, ct);
        if (!completed) return;

        _counters.Disposition(label);
        Forget(owned);
        await AckAsync(owned.DeliveryTag);
    }

    private async Task DispatchAsync(
        ConversationState state, OwnedDelivery owned, CommandEnvelope envelope, CancellationToken ct)
    {
        // The sender gate is taken BEFORE dispatch and held until the disposition is recorded, so
        // this conversation's drain loop cannot transmit a `turn.started` for a submission the store
        // has not been told about yet. It is the same gate every south call for the conversation
        // takes, which is what keeps ordinal order and transmission order identical.
        await state.Sender.WaitAsync(ct);

        // Released EXACTLY ONCE, in the finally. An earlier revision released inline before each
        // early return and again in a catch, which double-releases a binary semaphore the moment an
        // exception follows an inline release — and a semaphore silently counting to two is a second
        // concurrent sender, which is the one thing this gate exists to prevent.
        var outcome = TaskDispatchOutcome.Dropped;
        var dispatched = false;
        var terminateReason = (string?)null;

        try
        {
            var isReaction = envelope.Kind == ConversationEventKind.SubmissionReaction;
            var room = envelope.Room is null ? null : RoomMessageOf(envelope);
            var validReaction = !isReaction || (envelope is
                { Reaction: not null, PrincipalId.Length: > 0, PrincipalRole: "owner" or "member" });
            var open = validReaction ? Open(owned, envelope) : default;

            if (!open.Success || (envelope.Room is not null && room is null))
            {
                terminateReason = ConversationSouthCounters.DispositionIntakeRejected;
            }
            else
            {
                if (state.TryBindRuntimeKey(open.RuntimeKey))
                {
                    // Nothing evicts this (D9a), so growth has to be observable rather than inferred.
                    _counters.ConversationRegistered();
                    state.StartDrain(this, ct);
                }

                // Bytes are fetched BEFORE dispatch (#308 D7), because the executor takes them as a
                // turn input and there is no way to hand it an image once the turn is running.
                //
                // A fetch that fails never abandons the turn: the turn runs with its text and the
                // client is told which image did not arrive, rather than receiving an answer that
                // reads as though none was sent (AC-29).
                var requested = envelope.Payload?.Attachments ?? [];
                var fetched = _attachments is null || requested.Count == 0
                    ? ConversationAttachmentFetcher.Fetched.None
                    : await _attachments.FetchAsync(requested, ct);

                var dispatch = await _intake.SubmitAsync(
                    open.RuntimeKey,
                    envelope.Payload?.Text ?? string.Empty,
                    replyToEventId: envelope.Payload?.ReplyToEventId,
                    submissionId: owned.SubmissionId,
                    images: fetched.Images,
                    documents: fetched.Documents,
                    replyQuote: envelope.Payload?.ReplyTo is { } quoted
                        ? new ConversationIntake.ReplyQuote(
                            FromUser: string.Equals(quoted.From, "user", StringComparison.Ordinal),
                            Text: quoted.Text ?? string.Empty,
                            Truncated: quoted.Truncated == true,
                            Name: quoted.Name)
                        : null,
                    transcribed: envelope.Payload?.Transcribed == true,
                    room: room,
                    attemptId: owned.AttemptId,
                    eventId: envelope.EventId,
                    reaction: isReaction ? envelope.Reaction : null);

                // A notice, not a failure, and emitted through the intake — which already owns the
                // event publisher and the identity plumbing. A second publish path here would be a
                // second answer to "which identity does a client event carry".
                //
                // Fires for a PARTIAL failure and for a total one alike: the turn runs on its text
                // either way (AC-29). Refusing the submission when nothing could be fetched would be
                // a lie about a message the service already made durable.
                if (fetched.Unavailable > 0 && dispatch is not null)
                    _intake.PublishAttachmentNotice(open.RuntimeKey, fetched.Unavailable);

                if (dispatch is null)
                {
                    // Intake refused it — an oversize body, or an attachment this phase does not
                    // carry. The runtime published its own protocol.rejected; the delivery still has
                    // to be dispositioned or it leaks a claim (MUST NOT 11).
                    terminateReason = ConversationSouthCounters.DispositionIntakeRejected;
                }
                else
                {
                    outcome = dispatch.Value;
                    dispatched = true;
                }
            }

            if (dispatched && TerminatesOnArrival(outcome))
            {
                // Terminal on arrival: no turn start, no commit, and submission.accepted is appended
                // exactly once — by /deliveries:complete rather than /submissions:disposition (D3).
                var disposition = outcome is TaskDispatchOutcome.QueueFull
                    ? SubmissionDisposition.QueueFull
                    : SubmissionDisposition.Dropped;

                if (await CompleteDeliveryAsync(state, owned, disposition, senderHeld: true, ct))
                {
                    _counters.Disposition(disposition.ToString());
                    Forget(owned);
                    await AckAsync(owned.DeliveryTag);
                }

                return;
            }

            if (dispatched)
            {
                if (!await RecordDispositionAsync(state, owned, Map(outcome), ct)) return;

                _counters.Disposition(outcome.ToString());
                state.NoteDispositioned(owned.SubmissionId, outcome);

                // Ran, Injected and Queued all leave the message UNACKED. Ran and Queued are acked
                // when their own terminal commits; Injected is acked when the host turn's commit
                // closes it through MergedSubmissionIds (D6a).
            }
        }
        finally
        {
            state.Sender.Release();
        }

        if (terminateReason is not null)
            await TerminateOnArrivalAsync(state, owned, terminateReason, ct);
    }

    /// <summary>
    /// Which of the two disposition endpoints an outcome takes (D3).
    /// </summary>
    /// <remarks>
    /// The store refuses the wrong endpoint for each set, in both directions, because recording a
    /// submission through both would append <c>submission.accepted</c> twice for one submission.
    /// </remarks>
    internal static bool TerminatesOnArrival(TaskDispatchOutcome outcome) =>
        outcome is TaskDispatchOutcome.QueueFull or TaskDispatchOutcome.Dropped;

    /// <summary>The 1:1 mapping between the runtime's dispatch outcome and the wire enum.</summary>
    internal static SubmissionDisposition Map(TaskDispatchOutcome outcome) => outcome switch
    {
        TaskDispatchOutcome.Ran => SubmissionDisposition.Ran,
        TaskDispatchOutcome.Injected => SubmissionDisposition.Injected,
        TaskDispatchOutcome.Queued => SubmissionDisposition.Queued,
        TaskDispatchOutcome.QueueFull => SubmissionDisposition.QueueFull,
        _ => SubmissionDisposition.Dropped,
    };

    // ── the per-conversation in-order sender ─────────────────────────────────

    /// <summary>
    /// Drains one conversation's hand-off queue, strictly FIFO, one item at a time.
    /// </summary>
    /// <remarks>
    /// The sender gate is taken per item and the ordinal is allocated inside it, so whatever order
    /// the gate grants is the order both the calls and their ordinals take. A terminal that the bus
    /// delivered ahead of earlier progress therefore carries the LOWER ordinal, commits, and the
    /// trailing progress falls into the store's documented after-terminal drop with a
    /// <c>null</c> seq — rather than tripping the fence with a reordering of our own making.
    /// </remarks>
    internal async Task DrainConversationAsync(ConversationState state, CancellationToken ct)
    {
        var reader = _handoff.Reader(state.ConversationId);

        try
        {
            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out var item))
                {
                    await state.Sender.WaitAsync(ct);
                    try
                    {
                        await TransmitAsync(state, item, ct);
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(
                            "south transmission failed: action={Action} kind={Kind} conversationId={ConversationId} error={Error}",
                            item.Action, item.Event.Kind, state.ConversationId, e.GetType().Name);
                    }
                    finally
                    {
                        state.Sender.Release();
                        _handoff.Release(state.ConversationId);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping. Anything still queued is not acked, so its lease expires and the reconciler
            // records the honest outcome rather than a silent success.
        }
    }

    private Task TransmitAsync(ConversationState state, SouthOutboundItem item, CancellationToken ct) =>
        item.Action switch
        {
            SouthOutboundAction.StartTurn => StartTurnAsync(state, item, ct),
            SouthOutboundAction.Commit => CommitAsync(state, item, ct),
            _ => AppendAsync(state, item, ct),
        };

    private async Task StartTurnAsync(ConversationState state, SouthOutboundItem item, CancellationToken ct)
    {
        if (item.SubmissionId is null || item.TurnId is null) return;

        // Already started — either this submission's terminal overtook its `turn.started` and started
        // it (see CommitAsync), or the same start arrived twice. Sending a second /turns:start is not
        // harmless: the attempt is no longer `pending`, so the store takes its lost-attempt branch
        // and ABANDONS the merged children of a turn that is running or has already answered.
        //
        // Checked BEFORE the ownership lookup on purpose. A committed delivery is forgotten, so the
        // lookup below would also swallow the late start — but only as a side effect of the ack
        // having already happened, which leaves the window between commit and ack uncovered and says
        // nothing in the counters about a duplicate that did arrive.
        if (state.TurnStarted(item.SubmissionId))
        {
            _counters.TurnStartSuppressed();
            return;
        }

        if (!_owned.TryGetValue(item.SubmissionId, out var owned)) return;

        // Submissions queued for this conversation BEFORE the turn began are coalesced into it by
        // the task manager and never get a turn of their own, so /turns:start moves their attempts
        // pending → merged and the host commit closes them (D6a).
        var merged = state.TakeQueuedExcept(item.SubmissionId);

        try
        {
            var result = await _client.ExecuteWithRetryAsync(
                token => _client.StartTurnAsync(new StartTurnRequest
                {
                    AttemptId = owned.AttemptId,
                    TurnId = item.TurnId,
                    Epoch = _allocator.Epoch,
                    Ordinal = _allocator.Next(state.ConversationId),
                    MergedSubmissionIds = merged.Count == 0 ? null : merged,
                }, token),
                "turns:start", RetryAttempts, ct);

            _counters.TurnStarted();
            state.BeginTurn(item.TurnId, owned.AttemptId, item.SubmissionId, merged);

            if (result.Replayed)
                _logger.LogDebug("south turn start replayed: attemptId={AttemptId}", owned.AttemptId);
        }
        catch (SouthCallException e) when (e.Status == System.Net.HttpStatusCode.Conflict)
        {
            // A different turn id on an already-running attempt — the resume path reaches here.
            // Log it and do NOT start a second turn for one attempt.
            _counters.TurnStartConflict();
            _logger.LogWarning(
                "south turn start refused as a conflict: attemptId={AttemptId} turnId={TurnId}",
                owned.AttemptId, item.TurnId);

            // The attempt IS running, just under another turn id, so a later duplicate start must
            // not fire either.
            state.NoteStarted(item.SubmissionId);

            // The merged set still belongs to the running turn, or it would never be closed.
            state.RestoreMerged(merged);
        }
    }

    private async Task AppendAsync(ConversationState state, SouthOutboundItem item, CancellationToken ct)
    {
        var owned = item.SubmissionId is null ? null : Lookup(item.SubmissionId);

        // The stop is scoped to the ATTEMPT, never the conversation (MUST NOT 10). A conversation-
        // wide stop turns one rejected write into permanent silence for that client.
        if (owned is not null && state.AppendsStopped(owned.AttemptId)) return;

        try
        {
            var result = await _client.ExecuteWithRetryAsync(
                token => _client.AppendAsync(new AppendBatchRequest
                {
                    ConversationId = state.ConversationId,
                    Epoch = _allocator.Epoch,
                    Events =
                    [
                        new StagedEvent
                        {
                            Event = item.Event,
                            Ordinal = _allocator.Next(state.ConversationId),
                            SubmissionId = owned?.SubmissionId,
                            AttemptId = owned?.AttemptId,
                            RetentionClass = item.RetentionClass,
                        },
                    ],
                }, token),
                "events:append", RetryAttempts, ct);

            var dropped = result.Seqs.Count(seq => seq is null);

            // A null seq means the event was dropped after a terminal. Expected, not an error — the
            // client already has its terminal — but counted, because "expected" and "invisible" are
            // different things.
            if (dropped > 0) _counters.AppendDroppedAfterTerminal(dropped);
            _counters.Appended(result.Seqs.Count - dropped);
        }
        catch (Exception e)
        {
            // The listener does not map the store's fence exceptions to a distinguishable status, so
            // an exhausted retry is treated as the worst case it could be. With send-site allocation
            // and in-order transmission, a fence trip can only mean a second appender or a rewound
            // counter — hence Error, and a counter, rather than a warning. Ordinals are never
            // renumbered to force the write through (MUST NOT 8).
            _counters.FenceRejection();

            if (owned is not null) state.StopAppends(owned.AttemptId);

            _logger.LogError(
                "south append failed and appending is stopped for this attempt: kind={Kind} conversationId={ConversationId} error={Error}",
                item.Event.Kind, state.ConversationId, e.GetType().Name);
        }
    }

    private async Task CommitAsync(ConversationState state, SouthOutboundItem item, CancellationToken ct)
    {
        if (item.SubmissionId is null) return;
        if (!_owned.TryGetValue(item.SubmissionId, out var owned)) return;

        // ⚠️ The terminal can legitimately arrive BEFORE its own turn.started.
        //
        // `ConversationEventPump` drains the per-conversation terminal outboxes first, every
        // iteration, ahead of the shared progress channel — deliberately, and `turn.started` travels
        // on the progress side. The store requires the start first: /turns:commit only moves an
        // attempt out of `running`, so a commit on a `pending` attempt appends the terminal, leaves
        // the attempt open for the reconciler to abandon, and the turn.started that follows is
        // dropped with a null seq because the submission is already terminal. The conversation then
        // reads `submission.accepted, turn.final` with no turn.started, and an answered turn is
        // reported to the client as turn.outcome_unknown { attempt_abandoned } when the lease runs
        // out. Observed in CI on a run where the terminal won; AC1 and AC2 both saw it.
        //
        // The terminal carries the same identity.turnId as the start it overtook, so the start can
        // be made here from the terminal itself rather than waiting for an event that is behind us.
        if (!state.TurnStarted(item.SubmissionId) && item.TurnId is not null)
        {
            try
            {
                await StartTurnAsync(state, item, ct);
                _counters.TurnStartedFromTerminal();
            }
            catch (Exception e)
            {
                // Same rule as a failed commit: leave the message unacked rather than record a
                // terminal against an attempt the store never saw start.
                _logger.LogError(
                    "south turn start ahead of its terminal failed; the message stays unacked: "
                    + "attemptId={AttemptId} error={Error}",
                    owned.AttemptId, e.GetType().Name);
                return;
            }
        }

        var merged = state.EndTurn(item.SubmissionId);

        // #847: the reply's files go up first, so the commit can bind them. One that cannot be sent
        // costs the answer nothing: it commits without that file and says so in the fixed sentence.
        var (attachmentIds, terminalEvent) = await UploadReplyFilesAsync(state.ConversationId, item, ct);

        try
        {
            var result = await _client.ExecuteWithRetryAsync(
                token => _client.CommitTerminalAsync(new CommitTerminalRequest
                {
                    AttemptId = owned.AttemptId,
                    TerminalEvent = terminalEvent,
                    MergedSubmissionIds = merged.Count == 0 ? null : merged,
                    Epoch = _allocator.Epoch,
                    Ordinal = _allocator.Next(state.ConversationId),
                    AttachmentIds = attachmentIds,
                }, token),
                "turns:commit", CommitAttempts, ct);

            _counters.Commit();

            if (result.RecoveredAnswer)
            {
                // The reconciler won the race and the answer was preserved as
                // turn.recovered_answer. That is a SUCCESSFUL commit; retrying it would be wrong.
                _counters.RecoveredAnswer();
                _logger.LogInformation(
                    "south terminal arrived after abandonment and was preserved: attemptId={AttemptId}",
                    owned.AttemptId);
            }
        }
        catch (Exception e)
        {
            // Leave the message UNACKED. A redelivery meets a done claim and is a no-op, and the
            // lease expires into an honest outcome_unknown — both are better than acking a turn
            // whose outcome was never recorded.
            _logger.LogError(
                "south terminal commit failed after retries; the message stays unacked: attemptId={AttemptId} error={Error}",
                owned.AttemptId, e.GetType().Name);
            return;
        }

        // Only now. The commit is durable, so the redelivery this ack prevents can no longer cost
        // anything (MUST NOT 5).
        Forget(owned);
        await AckAsync(owned.DeliveryTag);

        // The children this turn answered are closed by the same transaction, so their deliveries
        // are done too.
        foreach (var child in merged)
        {
            if (!_owned.TryGetValue(child, out var childDelivery)) continue;
            Forget(childDelivery);
            await AckAsync(childDelivery.DeliveryTag);
        }
    }

    /// <summary>
    /// Upload a terminal's reply files (#847), and the terminal to commit: as it came, or with the
    /// fixed sentence added to its text for each file that was not sent.
    /// </summary>
    /// <remarks>
    /// Before every attempt the file is read again and checked against the fingerprint taken when
    /// the turn ended — the same confined path, size and SHA-256 — and only those bytes are sent. A
    /// file that changed, before the first attempt or between two, is not sent again and ends the
    /// retries.
    /// </remarks>
    private async Task<(IReadOnlyList<string>? Ids, EventDescriptor Event)> UploadReplyFilesAsync(
        string conversationId, SouthOutboundItem item, CancellationToken ct)
    {
        if (item.ReplyMedia is not { Count: > 0 } files) return (null, item.Event);

        var ids = new List<string>();
        var notices = new List<string>();

        foreach (var file in files)
        {
            try
            {
                // Null is "the file changed": a result, not a failure, so it is never retried.
                var uploaded = await _client.ExecuteWithRetryAsync<AgentAttachmentResult?>(
                    async token =>
                    {
                        if (file is InMemoryReplyImage image)
                            return await _client.UploadAttachmentAsync(
                                conversationId, image.FileName, image.Bytes, image.Sha256, token, image.ContentType);

                        if (file is not LocalReplyMedia local) return null;
                        var bytes = await Interfaces.ClientReplyFiles.ReadUnchangedAsync(local, _workDir, token);
                        return bytes is null
                            ? null
                            : await _client.UploadAttachmentAsync(conversationId, Path.GetFileName(local.Path), bytes, local.Sha256, token);
                    },
                    "attachments:upload", RetryAttempts, ct);

                if (uploaded is null)
                {
                    _logger.LogWarning("south reply file changed after the turn ended; not sent: kind={Kind}", file.Kind);
                    notices.Add(Interfaces.ClientReplyFiles.NoticeFor(file.Kind));
                    continue;
                }

                ids.Add(uploaded.AttachmentId);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "south reply file upload failed after retries; committing without it: kind={Kind} error={Error} status={Status}",
                    file.Kind, e.GetType().Name, e is SouthCallException south ? (int?)south.Status : null);
                notices.Add(Interfaces.ClientReplyFiles.NoticeFor(file.Kind));
            }
        }

        var terminal = notices.Count == 0
            ? item.Event
            : item.Event with { PayloadJson = WithNotices(item.Event.PayloadJson, notices) };

        return (ids.Count == 0 ? null : ids, terminal);
    }

    /// <summary>The payload with <paramref name="notices"/> after its text, still within the final-text bound.</summary>
    internal static string? WithNotices(string? payloadJson, IReadOnlyList<string> notices)
    {
        if (payloadJson is null || System.Text.Json.Nodes.JsonNode.Parse(payloadJson) is not System.Text.Json.Nodes.JsonObject payload)
            return payloadJson;

        var suffix = string.Join("\n", notices);
        var text = payload["text"]?.GetValue<string>() ?? "";
        var room = ProtocolLimits.MaxFinalTextChars - suffix.Length - 2;

        if (text.Length > room)
        {
            text = text[..Math.Max(0, room)];
            payload["truncated"] = true;
        }

        payload["text"] = text.Length == 0 ? suffix : $"{text}\n\n{suffix}";
        return payload.ToJsonString();
    }

    // ── broker acknowledgement ───────────────────────────────────────────────

    /// <summary>
    /// Test seam for the ONE property that cannot be observed without a broker: that the ack happens
    /// after the commit and never before it.
    /// </summary>
    /// <remarks>
    /// The alternative — inferring the ordering from which identifiers are still tracked — proves
    /// that <c>Forget</c> ran, not that the ack did, and the mutation this guards against is exactly
    /// a reordering of those two lines. Never set outside tests.
    /// </remarks>
    internal Func<ulong, Task>? AckHook { get; set; }

    /// <summary>Record a claimed delivery without a broker. Test seam.</summary>
    internal void TrackForTesting(OwnedDelivery owned)
    {
        _attempts[owned.AttemptId] = 0;
        _owned[owned.SubmissionId] = owned;
    }

    /// <summary>True while this process still owns the submission's delivery. Test seam.</summary>
    internal bool OwnsForTesting(string submissionId) => _owned.ContainsKey(submissionId);

    private async Task AckAsync(ulong deliveryTag)
    {
        if (_pending.TryGetValue(deliveryTag, out var pending))
        {
            pending.TrySetResult(DeliveryDisposition.Ack);
            return;
        }
        if (AckHook is { } hook)
        {
            await hook(deliveryTag);
            return;
        }

        var channel = _channel;
        if (channel is null || !channel.IsOpen) return;

        try
        {
            await channel.BasicAckAsync(deliveryTag, multiple: false);
        }
        catch (Exception e)
        {
            // The connection went away. The delivery is redelivered and meets a done claim.
            _logger.LogWarning("south ack failed: {Error}", e.GetType().Name);
        }
    }

    private async Task BackoffThenNackAsync(ulong deliveryTag, CancellationToken ct)
    {
        try { await Task.Delay(_client.InitialBackoff, ct); }
        catch (OperationCanceledException) { return; }

        if (_pending.TryGetValue(deliveryTag, out var pending))
        {
            pending.TrySetResult(DeliveryDisposition.NackRequeue);
            _counters.Nack();
            return;
        }
        var channel = _channel;
        if (channel is null || !channel.IsOpen) return;

        try
        {
            await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: true);
            _counters.Nack();
        }
        catch (Exception e)
        {
            _logger.LogWarning("south nack failed: {Error}", e.GetType().Name);
        }
    }

    // ── south writes that need the sender gate already held ──────────────────

    private async Task<bool> RecordDispositionAsync(
        ConversationState state, OwnedDelivery owned, SubmissionDisposition disposition, CancellationToken ct)
    {
        try
        {
            // Idempotent on the claim: a retry that finds it already done writes nothing and
            // returns the recorded result, so no event is appended twice.
            await _client.ExecuteWithRetryAsync(
                token => _client.RecordDispositionAsync(new RecordDispositionRequest
                {
                    MessageId = owned.MessageId,
                    SubmissionId = owned.SubmissionId,
                    AttemptId = owned.AttemptId,
                    Disposition = disposition,
                    Epoch = _allocator.Epoch,
                    Ordinal = _allocator.Next(state.ConversationId),
                    Owner = Owner,
                }, token),
                "submissions:disposition", RetryAttempts, ct);

            return true;
        }
        catch (Exception e)
        {
            _logger.LogError(
                "south disposition failed after retries; the message stays unacked: submissionId={SubmissionId} error={Error}",
                owned.SubmissionId, e.GetType().Name);
            return false;
        }
    }

    /// <param name="senderHeld">
    /// Whether the caller already holds the conversation's sender gate. Passed explicitly rather
    /// than probed from the semaphore's count: a count of zero says <i>someone</i> holds it, not that
    /// <i>this</i> caller does, and a wrong answer either deadlocks or opens a second sender.
    /// </param>
    private async Task<bool> CompleteDeliveryAsync(
        ConversationState state, OwnedDelivery owned, SubmissionDisposition disposition,
        bool senderHeld, CancellationToken ct)
    {
        if (!senderHeld) await state.Sender.WaitAsync(ct);

        try
        {
            await _client.ExecuteWithRetryAsync(
                token => _client.CompleteDeliveryAsync(new CompleteDeliveryRequest
                {
                    MessageId = owned.MessageId,
                    SubmissionId = owned.SubmissionId,
                    AttemptId = owned.AttemptId,
                    Disposition = disposition,
                    Epoch = _allocator.Epoch,
                    Ordinal = _allocator.Next(state.ConversationId),
                }, token),
                "deliveries:complete", RetryAttempts, ct);

            return true;
        }
        catch (Exception e)
        {
            // Do not ack until it succeeds. An unacked delivery is redelivered; an acked one that
            // was never dispositioned leaks a claim.
            _logger.LogError(
                "south delivery completion failed after retries; the message stays unacked: submissionId={SubmissionId} error={Error}",
                owned.SubmissionId, e.GetType().Name);
            return false;
        }
        finally
        {
            if (!senderHeld) state.Sender.Release();
        }
    }

    // ── bookkeeping ──────────────────────────────────────────────────────────

    private OwnedDelivery? Lookup(string submissionId) =>
        _owned.TryGetValue(submissionId, out var owned) ? owned : null;

    private void Forget(OwnedDelivery owned)
    {
        _owned.TryRemove(owned.SubmissionId, out _);
        _attempts.TryRemove(owned.AttemptId, out _);

        // The conversation's per-submission bookkeeping ends with the delivery. A conversation
        // lives as long as the process, so what it kept for every submission it ever saw only grew.
        if (_conversations.TryGetValue(owned.ConversationId, out var state))
            state.Release(owned.SubmissionId, owned.AttemptId);
    }

    internal ConversationState Conversation(string conversationId) =>
        _conversations.GetOrAdd(conversationId, static id => new ConversationState(id));

    // ── shutdown ─────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Stop CONSUMING first, so nothing new is claimed while in-flight turns finish. Then wait a
        // bounded budget for terminals already on their way. Anything still owned after that is left
        // unacked on purpose: its lease expires and the reconciler records
        // turn.outcome_unknown { attempt_abandoned }, which is the honest outcome for work whose
        // result was never committed.
        var channel = _channel;

        if (channel is { IsOpen: true } && _consumerTag is not null)
        {
            try { await channel.BasicCancelAsync(_consumerTag, noWait: false, cancellationToken); }
            catch (Exception e) { _logger.LogDebug("south consumer cancel failed: {Error}", e.GetType().Name); }
        }

        _draining = true;
        var deadline = DateTimeOffset.UtcNow + ShutdownDrainBudget;
        while (!_owned.IsEmpty && DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);

        if (!_owned.IsEmpty)
        {
            _logger.LogWarning(
                "south consumer stopped with {Count} uncommitted delivery(ies); their leases will expire",
                _owned.Count);
        }

        _handoff.CompleteAll();

        await base.StopAsync(cancellationToken);

        // The CHANNEL only. The connection is the agent's, shared with relay traffic, and disposing
        // it here would take that down on a south shutdown.
        if (_subscription is not null) await _subscription.DisposeAsync();
        if (channel is not null) await channel.DisposeAsync();
    }

    // ── envelope ─────────────────────────────────────────────────────────────

    private CommandEnvelope? ParseEnvelope(ReadOnlySpan<byte> body)
    {
        try
        {
            return FleetProtocolJson.Deserialize<CommandEnvelope>(Encoding.UTF8.GetString(body));
        }
        catch (Exception e)
        {
            // The body can contain conversation text, so the exception type is all that is logged.
            _logger.LogWarning("south command envelope could not be read: {Error}", e.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// The command envelope the service publishes.
    /// </summary>
    /// <remarks>
    /// It deliberately carries no <c>attemptId</c>: publishing one before anyone owned it would hand
    /// a redelivery an identifier another process is mid-way through using. Identifiers come from
    /// the claim (D2).
    /// </remarks>
    internal sealed record CommandEnvelope
    {
        [JsonPropertyName("kind")] public string? Kind { get; init; }
        [JsonPropertyName("principalId")] public string? PrincipalId { get; init; }
        [JsonPropertyName("principalDisplayName")] public string? PrincipalDisplayName { get; init; }
        [JsonPropertyName("principalRole")] public string? PrincipalRole { get; init; }
        [JsonPropertyName("channelId")] public string? ChannelId { get; init; }
        [JsonPropertyName("conversationId")] public string? ConversationId { get; init; }
        [JsonPropertyName("submissionId")] public string? SubmissionId { get; init; }

        /// <summary>
        /// The event the message is stored as (#878), which names it to <c>set_reaction</c>. Absent
        /// on every command from a chat service older than this field.
        /// </summary>
        [JsonPropertyName("eventId")] public string? EventId { get; init; }
        [JsonPropertyName("payload")] public CommandPayload? Payload { get; init; }
        [JsonPropertyName("reaction")] public InboundReactionPayload? Reaction { get; init; }

        /// <summary>The room the conversation is (#877). Absent for a person's own conversation.</summary>
        [JsonPropertyName("room")] public CommandRoom? Room { get; init; }

        /// <summary>What was said in the room before this message, oldest first. Absent when nothing was.</summary>
        [JsonPropertyName("recentMessages")] public IReadOnlyList<CommandRecentMessage>? RecentMessages { get; init; }
    }

    internal sealed record CommandRoom
    {
        [JsonPropertyName("title")] public string? Title { get; init; }
    }

    internal sealed record CommandRecentMessage
    {
        [JsonPropertyName("actorKind")] public string? ActorKind { get; init; }
        [JsonPropertyName("actorName")] public string? ActorName { get; init; }
        [JsonPropertyName("text")] public string? Text { get; init; }
    }

    internal sealed record CommandPayload
    {
        [JsonPropertyName("text")] public string? Text { get; init; }
        [JsonPropertyName("replyToEventId")] public string? ReplyToEventId { get; init; }

        /// <summary>The text was dictated (#831). Absent on a typed message and on any older envelope.</summary>
        [JsonPropertyName("transcribed")] public bool? Transcribed { get; init; }

        /// <summary>
        /// Attachment ids this submission bound (#308 D7). <b>Descriptors only, never bytes and
        /// never a path</b> — the bytes are fetched over the south listener.
        /// </summary>
        /// <remarks>
        /// Absent on a text-only command, so an envelope written before #308 binds unchanged.
        /// </remarks>
        [JsonPropertyName("attachments")] public IReadOnlyList<string>? Attachments { get; init; }

        /// <summary>A cancel's scope: <c>current</c> or <c>all</c>. Anything else is <c>current</c>.</summary>
        [JsonPropertyName("scope")] public string? Scope { get; init; }

        /// <summary>A room cancel's exact target (#877), and who asks. Absent on every other command.</summary>
        [JsonPropertyName("targetSubmissionId")] public string? TargetSubmissionId { get; init; }
        [JsonPropertyName("targetAttemptId")] public string? TargetAttemptId { get; init; }
        [JsonPropertyName("requesterPrincipalId")] public string? RequesterPrincipalId { get; init; }
        [JsonPropertyName("requesterRole")] public string? RequesterRole { get; init; }

        /// <summary>
        /// What the message answers, as the chat service found it when it accepted the message:
        /// who wrote it and how it starts. Absent on a message that answers nothing and on every
        /// command from a chat service older than this field.
        /// </summary>
        [JsonPropertyName("replyTo")] public CommandReplyTo? ReplyTo { get; init; }
    }

    internal sealed record CommandReplyTo
    {
        /// <summary><c>user</c> or <c>agent</c>. Anything else is read as the agent's.</summary>
        [JsonPropertyName("from")] public string? From { get; init; }
        [JsonPropertyName("text")] public string? Text { get; init; }
        [JsonPropertyName("truncated")] public bool? Truncated { get; init; }

        /// <summary>In a room (#877), the name of whoever wrote it. Absent elsewhere.</summary>
        [JsonPropertyName("name")] public string? Name { get; init; }
    }

    /// <summary>One claimed delivery this process owns until its terminal is committed.</summary>
    internal sealed record OwnedDelivery(
        string MessageId, string SubmissionId, string AttemptId, string ConversationId, ulong DeliveryTag);
}

/// <summary>
/// Per-conversation sender state: the in-order gate, the merged-submission bookkeeping, and the
/// attempt-scoped append stop.
/// </summary>
internal sealed class ConversationState(string conversationId)
{
    public string ConversationId { get; } = conversationId;

    /// <summary>The conversation's single in-order sender (D10).</summary>
    public SemaphoreSlim Sender { get; } = new(1, 1);

    /// <summary>
    /// How many submissions whose delivery is finished a conversation still remembers as started.
    /// </summary>
    /// <remarks>
    /// A <c>turn.started</c> can arrive after its own terminal (see
    /// <see cref="ConversationSouthConsumer"/>'s commit path), and it is recognised, and counted,
    /// by this memory. The two travel through in-process queues a few events apart, so the last
    /// few dozen submissions cover it. One that arrives later still sends nothing: its delivery is
    /// no longer owned, and the start is not transmitted for a delivery this process does not own.
    /// </remarks>
    internal const int RememberedFinishedSubmissions = 64;

    private readonly object _lock = new();
    private readonly List<string> _queued = [];
    private readonly HashSet<string> _stoppedAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _startedSubmissions = new(StringComparer.Ordinal);
    private readonly Queue<string> _finishedStarts = new();
    private RunningTurn? _turn;
    private long _runtimeKey;
    private Task? _drain;

    /// <summary>True when this call was the one that bound the runtime key.</summary>
    public bool TryBindRuntimeKey(long runtimeKey)
    {
        lock (_lock)
        {
            if (_runtimeKey != 0) return false;
            _runtimeKey = runtimeKey;
            return true;
        }
    }

    /// <summary>Start this conversation's drain loop exactly once.</summary>
    public void StartDrain(ConversationSouthConsumer consumer, CancellationToken ct)
    {
        lock (_lock)
        {
            _drain ??= Task.Run(() => consumer.DrainConversationAsync(this, ct), CancellationToken.None);
        }
    }

    /// <summary>Record what dispatch did, so the submission can be closed by the right commit.</summary>
    public void NoteDispositioned(string submissionId, TaskDispatchOutcome outcome)
    {
        lock (_lock)
        {
            if (outcome is TaskDispatchOutcome.Injected && _turn is not null)
            {
                // Injected means it went INTO the running turn, which is the turn that will close it.
                _turn.Merged.Add(submissionId);
                return;
            }

            if (outcome is TaskDispatchOutcome.Injected or TaskDispatchOutcome.Queued)
            {
                // Queued — and an injection whose turn.started has not been transmitted yet — are
                // carried on /turns:start instead.
                _queued.Add(submissionId);
            }
        }
    }

    /// <summary>Everything queued before this turn began, minus the turn's own submission.</summary>
    public IReadOnlyList<string> TakeQueuedExcept(string primarySubmissionId)
    {
        lock (_lock)
        {
            var taken = _queued.Where(id => !string.Equals(id, primarySubmissionId, StringComparison.Ordinal)).ToList();
            _queued.Clear();
            return taken;
        }
    }

    /// <summary>Put a merged set back when the turn start was refused.</summary>
    public void RestoreMerged(IReadOnlyList<string> merged)
    {
        lock (_lock) _queued.AddRange(merged);
    }

    public void BeginTurn(string turnId, string attemptId, string submissionId, IReadOnlyList<string> merged)
    {
        lock (_lock)
        {
            _turn = new RunningTurn(turnId, attemptId, submissionId, [.. merged]);
            _startedSubmissions.Add(submissionId);
        }
    }

    /// <summary>
    /// True once <c>/turns:start</c> has been transmitted for this submission by this process.
    /// </summary>
    /// <remarks>
    /// Never cleared by <see cref="EndTurn"/>: the question a late <c>turn.started</c> asks is "has
    /// this submission's turn ever been started", not "is a turn running now", and those differ for
    /// exactly the ordering this exists to survive. It is forgotten only some time after the
    /// submission's delivery is finished; see <see cref="Release"/>.
    /// </remarks>
    public bool TurnStarted(string submissionId)
    {
        lock (_lock) return _startedSubmissions.Contains(submissionId);
    }

    /// <summary>Record a submission's turn as started without owning a running turn for it.</summary>
    public void NoteStarted(string submissionId)
    {
        lock (_lock) _startedSubmissions.Add(submissionId);
    }

    /// <summary>The submissions this turn answered besides its own. Clears the running turn.</summary>
    public IReadOnlyList<string> EndTurn(string submissionId)
    {
        lock (_lock)
        {
            if (_turn is null || !string.Equals(_turn.SubmissionId, submissionId, StringComparison.Ordinal))
                return [];

            var merged = _turn.Merged.ToList();
            _turn = null;
            return merged;
        }
    }

    /// <summary>
    /// The submission's delivery is finished: committed, or completed without a turn. Its attempt
    /// can stop no more appends, so that entry goes now. A started submission stays remembered as
    /// started until <see cref="RememberedFinishedSubmissions"/> later ones have finished too.
    /// </summary>
    /// <remarks>
    /// Only a FINISHED submission is ever forgotten. Forgetting one whose turn is still running
    /// would let a duplicate <c>turn.started</c> through, and a second <c>/turns:start</c> abandons
    /// the merged children of a running turn.
    /// </remarks>
    public void Release(string submissionId, string attemptId)
    {
        lock (_lock)
        {
            _stoppedAttempts.Remove(attemptId);
            if (!_startedSubmissions.Contains(submissionId)) return;

            _finishedStarts.Enqueue(submissionId);
            while (_finishedStarts.Count > RememberedFinishedSubmissions)
                _startedSubmissions.Remove(_finishedStarts.Dequeue());
        }
    }

    /// <summary>How many submissions are remembered as started, and how many attempts as stopped. Test seam.</summary>
    internal (int StartedSubmissions, int StoppedAttempts) TrackedForTesting
    {
        get { lock (_lock) return (_startedSubmissions.Count, _stoppedAttempts.Count); }
    }

    public void StopAppends(string attemptId)
    {
        lock (_lock) _stoppedAttempts.Add(attemptId);
    }

    public bool AppendsStopped(string attemptId)
    {
        lock (_lock) return _stoppedAttempts.Contains(attemptId);
    }

    private sealed record RunningTurn(string TurnId, string AttemptId, string SubmissionId, HashSet<string> Merged);
}
