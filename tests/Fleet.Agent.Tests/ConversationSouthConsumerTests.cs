using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Fleet.Agent.Tests;

/// <summary>
/// <see cref="ConversationSouthConsumer"/> — the half that retries, allocates and acknowledges
/// (#303 D10).
/// </summary>
/// <remarks>
/// <para>
/// A recording <see cref="HttpMessageHandler"/> stands in for the south listener, so the ORDER and
/// the CONTENT of the calls are observable. The broker is not stood in for: the claim → ack loop
/// against a real queue belongs to the round-trip suite, which has one. What is asserted here is
/// everything that is decided before the socket — which endpoint an outcome takes, what an
/// unhandled envelope does, where the ordinal comes from, and that the ack never precedes the
/// commit.
/// </para>
/// <para>
/// <c>ConversationIntake</c> is passed as <c>null!</c> on the transmission paths. It is not a
/// convenience: the dispatch path is the one thing these tests must not exercise, because reaching
/// it would mean the transmission path had acquired a dependency on the runtime — and a
/// <c>NullReferenceException</c> is a louder way to learn that than a mocked call that silently
/// succeeded.
/// </para>
/// </remarks>
public sealed class ConversationSouthConsumerTests
{
    private const string ConversationId = "c_01HZZZ";
    private const string SubmissionId = "s_01HZZZ";
    private const string AttemptId = "a_01HZZZ";
    private const string MessageId = "m_01HZZZ";

    // ── the fake listener ────────────────────────────────────────────────────

    private abstract class RecordingHandler : HttpMessageHandler
    {
        /// <summary>Path and body of every call, in the order they were sent.</summary>
        public ConcurrentQueue<(string Path, string Body)> Calls { get; } = new();
    }

    private sealed class RecordingSouth : RecordingHandler
    {
        private readonly Func<string, HttpStatusCode>? _status;
        private readonly Action<string>? _onCall;
        private readonly Func<string, string>? _claimResponse;

        public RecordingSouth(Func<string, HttpStatusCode>? status = null, Action<string>? onCall = null, Func<string, string>? claimResponse = null)
        {
            _status = status;
            _onCall = onCall;
            _claimResponse = claimResponse;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

            Calls.Enqueue((path, body));
            _onCall?.Invoke(path);

            var status = _status?.Invoke(path) ?? HttpStatusCode.OK;
            if (status != HttpStatusCode.OK)
                return new HttpResponseMessage(status) { Content = new StringContent("{}") };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(path == "/deliveries:claim" && _claimResponse is not null
                    ? _claimResponse(body) : ResponseFor(path), Encoding.UTF8, "application/json"),
            };
        }

        private static string ResponseFor(string path) => path switch
        {
            "/deliveries:claim" => FleetProtocolJson.Serialize(new ClaimDeliveryResult
            {
                Outcome = ClaimOutcome.Claimed,
                SubmissionId = SubmissionId,
                AttemptId = AttemptId,
                ConversationId = ConversationId,
            }),
            "/submissions:disposition" or "/deliveries:complete" =>
                FleetProtocolJson.Serialize(new DispositionResult { AcceptedSeq = 1, Replayed = false }),
            "/turns:start" => FleetProtocolJson.Serialize(new StartTurnResult { Seq = 2, Replayed = false }),
            "/turns:commit" => FleetProtocolJson.Serialize(
                new CommitTerminalResult { Seq = 9, Replayed = false, RecoveredAnswer = false }),
            "/events:append" => FleetProtocolJson.Serialize(new AppendBatchResult { Seqs = [3UL] }),
            "/leases:heartbeat" => FleetProtocolJson.Serialize(
                new HeartbeatResult { Renewed = [AttemptId], NotOwned = [] }),
            _ => "{}",
        };
    }

    private static ConversationsOptions SouthOptions() => new()
    {
        SouthBaseUrl = "http://south.invalid",
        SouthBearerToken = "token",
    };

    /// <summary>The agent's own identity — the seam borrows it rather than carrying its own.</summary>
    private static IOptions<AgentOptions> AgentIdentity() =>
        Microsoft.Extensions.Options.Options.Create(new AgentOptions
        {
            Name = "example-agent",
            Role = "example",
            WorkDir = "/tmp",
            ShortName = "example-agent",
        });

    /// <summary>No connection: these tests never attach, they drive the drain loop directly.</summary>
    private sealed class NoBrokerConnection : IAgentBrokerConnection
    {
        public IConnection? Connection => null;
    }

    private static (ConversationSouthConsumer Consumer, ConversationSouthHandoff Handoff,
        ConversationSouthCounters Counters, ConversationOrdinalAllocator Allocator)
        Build(RecordingHandler south, ConversationIntake? intake = null, ConversationSouthHandoff? sharedHandoff = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(SouthOptions());
        var client = new ConversationSouthClient(
            new HttpClient(south), options, NullLogger<ConversationSouthClient>.Instance)
        {
            // The retry schedule is a constant in production; compressed here so an exhausted-retry
            // test does not sit through 30 seconds of real backoff.
            RetryScheduleOverride = TimeSpan.FromMilliseconds(1),
        };

        var handoff = sharedHandoff ?? new ConversationSouthHandoff();
        var counters = new ConversationSouthCounters();
        var allocator = new ConversationOrdinalAllocator();

        var consumer = new ConversationSouthConsumer(
            options, AgentIdentity(), new NoBrokerConnection(), client, handoff, allocator, intake!,
            counters,
            NullLogger<ConversationSouthConsumer>.Instance,

            // Wired only when a real intake is, because only the dispatch path uses it. The
            // transmission tests pass `intake: null` on purpose and must not acquire a runtime
            // dependency through this argument either.
            attachments: intake is null
                ? null
                : new ConversationAttachmentFetcher(
                    client,
                    Microsoft.Extensions.Options.Options.Create(new TelegramOptions
                    {
                        // No directory, so nothing is persisted and nothing needs cleaning up. What
                        // these tests are about is the FETCH, not the write.
                        AttachmentDir = "",
                    }),
                    NullLogger<ConversationAttachmentFetcher>.Instance));

        return (consumer, handoff, counters, allocator);
    }

    /// <summary>
    /// A real <see cref="ConversationIntake"/> over a stub executor, for the dispatch-path tests.
    /// </summary>
    /// <remarks>
    /// Real, not a substitute. The question these tests ask is whether a turn RUNS when every
    /// attachment fetch failed, and a mocked intake would answer whatever it was told.
    /// </remarks>
    private sealed record DispatchHarness(
        ConversationIntake Intake, ConversationEventBus Bus, IAgentExecutor Executor, string WorkDir)
    {
        public List<ConversationEvent> Drain()
        {
            var events = new List<ConversationEvent>();
            foreach (var reader in Bus.TerminalReaders.ToList())
                while (reader.TryRead(out var pending))
                    events.Add(pending.Event);
            while (Bus.ProgressReader.TryRead(out var pending))
                events.Add(pending.Event);
            return events;
        }
    }

    private static DispatchHarness BuildIntake()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"fleet-consumer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        var agentOpts = Microsoft.Extensions.Options.Options.Create(new AgentOptions
        {
            Name = "example-agent", Role = "example", WorkDir = workDir, Provider = "claude",
            ShortName = "example-agent",
        });
        var telegramOpts = Microsoft.Extensions.Options.Options.Create(new TelegramOptions());
        var clientOpts = Microsoft.Extensions.Options.Options.Create(new ClientChannelOptions
        {
            OwnerPrincipalToken = "owner-token", OwnerUserId = 42,
        });

        var executor = Substitute.For<IAgentExecutor>();
        executor
            .ExecuteAsync(Arg.Any<string>(),
                Arg.Any<IReadOnlyList<MessageImage>?>(),
                Arg.Any<IReadOnlyList<MessageDocument>?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Answer());

        var registry = new ConversationRegistry();
        var counters = new ConversationEventCounters();
        var bus = new ConversationEventBus(registry, counters, NullLogger<ConversationEventBus>.Instance);
        var allowlist = new AllowlistHolder(telegramOpts);
        var relay = new GroupRelayService(
            agentOpts, Microsoft.Extensions.Options.Options.Create(new RabbitMqOptions()),
            NullLogger<GroupRelayService>.Instance);
        var manager = new TaskManager(agentOpts, executor, new SessionManager(),
            NullLogger<TaskManager>.Instance, injectionCounter: null, events: bus,
            telegramConfig: null, counters: counters,
            sink: Substitute.For<IMessageSink>());
        var prompts = new PromptAssembler(executor);
        var commands = new CommandDispatcher(manager, executor, agentOpts,
            NullLogger<CommandDispatcher>.Instance,
            sink: Substitute.For<IMessageSink>());
        var groupBehavior = new GroupBehavior(agentOpts, telegramOpts, allowlist, executor, relay,
            manager, commands, prompts, NullLogger<GroupBehavior>.Instance);
        var binder = new PrincipalBinder(clientOpts, agentOpts, allowlist);

        return new DispatchHarness(
            new ConversationIntake(registry, binder, manager, groupBehavior, bus,
                NullLogger<ConversationIntake>.Instance),
            bus, executor, workDir);
    }

    private static async IAsyncEnumerable<AgentProgress> Answer()
    {
        yield return new AgentProgress { Summary = "r", EventType = "result", FinalResult = "answer" };
        await Task.CompletedTask;
    }

    // ── #308: the all-attachments-failed dispatch path ───────────────────────

    /// <summary>
    /// AC-29. Every attachment fetch fails, and the turn STILL RUNS on its text with a notice naming
    /// what is missing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Driven through <c>HandleDeliveryAsync</c> with a real command envelope, because the defect
    /// this closes is a wiring one: an earlier revision passed <c>attachments: null</c> into the
    /// intake, so the refusal branch it also carried could never fire and only a unit test calling
    /// the intake in a shape nothing produced exercised it.
    /// </para>
    /// <para>
    /// The assertion that matters is that the executor was reached. Refusing the submission here
    /// would be a lie about a message the service has already made durable — the client's text WAS
    /// accepted; only its image failed to arrive.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ADeliveryWhoseAttachmentsAllFailToFetch_StillRunsTheTurnAndNoticesTheLoss()
    {
        var harness = BuildIntake();

        // Everything about the attachment routes 404s; every other south call succeeds.
        var south = new RecordingSouth(status: path =>
            path.StartsWith("/attachments/", StringComparison.Ordinal)
                ? HttpStatusCode.NotFound
                : HttpStatusCode.OK);

        var (consumer, _, _, _) = Build(south, harness.Intake);
        consumer.AckHook = _ => Task.CompletedTask;

        await consumer.HandleDeliveryAsync(
            DeliveryWithAttachments("01JATTACHMENTA10000000000", "01JATTACHMENTA20000000000"),
            CancellationToken.None);

        // Both were attempted over SOUTH, with the south bearer — never the north route, which
        // requires a device session bearer the agent must not hold (MUST NOT 10).
        var fetches = south.Calls
            .Where(c => c.Path.StartsWith("/attachments/", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(2, fetches.Count);
        Assert.Contains(fetches, c => c.Path == "/attachments/01JATTACHMENTA10000000000/content");
        Assert.Contains(fetches, c => c.Path == "/attachments/01JATTACHMENTA20000000000/content");

        // The turn ran. This is the assertion the dead branch would have failed.
        Assert.Contains(south.Calls, c => c.Path == "/submissions:disposition");

        var notice = Assert.Single(
            harness.Drain(), e => e.Kind == ConversationEventKind.TurnNotice);

        var text = notice.PayloadAs<TurnNoticePayload>()!.Text;
        Assert.Contains("2 files", text, StringComparison.Ordinal);

        // A count and nothing else — no id, no path, no transport reason (Constraints 4 and 5).
        Assert.DoesNotContain("01JATTACHMENT", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/", text, StringComparison.Ordinal);

        Directory.Delete(harness.WorkDir, recursive: true);
    }

    /// <summary>A text-only delivery fetches nothing and notices nothing.</summary>
    [Fact]
    public async Task ADeliveryWithNoAttachments_MakesNoFetchAndNoNotice()
    {
        var harness = BuildIntake();
        var south = new RecordingSouth();

        var (consumer, _, _, _) = Build(south, harness.Intake);
        consumer.AckHook = _ => Task.CompletedTask;

        await consumer.HandleDeliveryAsync(
            Delivery(ConversationEventKind.SubmissionCreate), CancellationToken.None);

        Assert.DoesNotContain(
            south.Calls, c => c.Path.StartsWith("/attachments/", StringComparison.Ordinal));

        Assert.DoesNotContain(harness.Drain(), e => e.Kind == ConversationEventKind.TurnNotice);

        Directory.Delete(harness.WorkDir, recursive: true);
    }

    /// <summary>
    /// #831. A command saying its words were dictated runs with the voice transcription marker in
    /// the prompt; a command without the field, as every older one is, runs without it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADictatedCommand_ReachesTheModelMarkedAsSpeechToText(bool transcribed)
    {
        var harness = BuildIntake();
        var (consumer, _, _, _) = Build(new RecordingSouth(), harness.Intake);
        consumer.AckHook = _ => Task.CompletedTask;

        var flag = transcribed ? ""","transcribed":true""" : "";
        var body = Encoding.UTF8.GetBytes(
            $$$"""
               {"kind":"submission.create","principalId":"p_1","channelId":"client",
                "conversationId":"{{{ConversationId}}}","submissionId":"{{{SubmissionId}}}",
                "payload":{"text":"open the logs"{{{flag}}} }}
               """);
        await consumer.HandleDeliveryAsync(new BasicDeliverEventArgs(
            consumerTag: "ct", deliveryTag: 1, redelivered: false,
            exchange: "fleet.conversations", routingKey: "example-agent",
            properties: new BasicProperties { MessageId = MessageId }, body: body), CancellationToken.None);

        string? prompt = null;
        await WaitForAsync(() => (prompt = harness.Executor.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAgentExecutor.ExecuteAsync))
            .Select(c => (string)c.GetArguments()[0]!).FirstOrDefault()) is not null);

        Assert.NotNull(prompt);
        Assert.Contains("open the logs", prompt);
        Assert.Equal(transcribed, prompt.Contains(PromptAssembler.VoiceTranscriptionMarker, StringComparison.Ordinal));

        Directory.Delete(harness.WorkDir, recursive: true);
    }

    /// <summary>A delivery whose command names attachments, so dispatch really does fetch.</summary>
    private static BasicDeliverEventArgs DeliveryWithAttachments(params string[] attachmentIds)
    {
        var properties = new BasicProperties { MessageId = MessageId };
        var ids = string.Join(",", attachmentIds.Select(id => "\"" + id + "\""));

        var body = Encoding.UTF8.GetBytes(
            """
            {"kind":"submission.create","principalId":"p_1","channelId":"client",
             "conversationId":"@CONV@","submissionId":"@SUB@",
             "payload":{"text":"what is this?","replyToEventId":null,"attachments":[@IDS@]}}
            """
            .Replace("@CONV@", ConversationId)
            .Replace("@SUB@", SubmissionId)
            .Replace("@IDS@", ids));

        return new BasicDeliverEventArgs(
            consumerTag: "ct", deliveryTag: 1, redelivered: false,
            exchange: "fleet.conversations", routingKey: "example-agent",
            properties: properties, body: body);
    }

    /// <summary>
    /// The chat service's quote of what a reply answers binds from the command, and a command
    /// written before the field existed binds exactly as it did.
    /// </summary>
    [Fact]
    public void ACommand_CarriesWhatAReplyAnswers_AndAnOlderCommandCarriesNone()
    {
        var reply = System.Text.Json.JsonSerializer.Deserialize<ConversationSouthConsumer.CommandEnvelope>(
            """
            {"kind":"submission.create","conversationId":"c","submissionId":"s",
             "payload":{"text":"do that","replyToEventId":"01JEVENT000000000000000001",
                        "replyTo":{"from":"agent","text":"Want a PR?","truncated":true}}}
            """)!;
        Assert.Equal("agent", reply.Payload!.ReplyTo!.From);
        Assert.Equal("Want a PR?", reply.Payload.ReplyTo.Text);
        Assert.True(reply.Payload.ReplyTo.Truncated);

        var older = System.Text.Json.JsonSerializer.Deserialize<ConversationSouthConsumer.CommandEnvelope>(
            """{"kind":"submission.create","payload":{"text":"hello","replyToEventId":null}}""")!;
        Assert.Null(older.Payload!.ReplyTo);
    }

    private static BasicDeliverEventArgs Delivery(string? kind, string? messageId = MessageId)
    {
        var properties = new BasicProperties { MessageId = messageId };

        var body = kind is null
            ? "not json at all"u8.ToArray()
            : Encoding.UTF8.GetBytes(
                $$$"""
                   {"kind":"{{{kind}}}","principalId":"p_1","channelId":"client",
                    "conversationId":"{{{ConversationId}}}","submissionId":"{{{SubmissionId}}}",
                    "payload":{"text":"hello","replyToEventId":null}}
                   """);

        return new BasicDeliverEventArgs(
            consumerTag: "ct", deliveryTag: 1, redelivered: false,
            exchange: "fleet.conversations", routingKey: "example-agent",
            properties: properties, body: body);
    }

    private static SouthOutboundItem Item(
        SouthOutboundAction action, string kind, string? turnId = null) => new()
    {
        ConversationId = ConversationId,
        Action = action,
        Event = new EventDescriptor { Kind = kind, EventId = Ulid.NewUlid(), PayloadJson = "{}" },
        RetentionClass = ConversationSouthAdapter.RetentionFor(kind),
        SubmissionId = SubmissionId,
        TurnId = turnId,
    };

    /// <summary>Run the conversation's drain loop until <paramref name="expected"/> calls land.</summary>
    private static async Task DrainAsync(
        ConversationSouthConsumer consumer, RecordingHandler south, int expected)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var state = consumer.Conversation(ConversationId);
        var loop = Task.Run(() => consumer.DrainConversationAsync(state, cts.Token), CancellationToken.None);

        while (south.Calls.Count < expected && !cts.IsCancellationRequested)
            await Task.Delay(5, CancellationToken.None);

        await cts.CancelAsync();
        await loop;
    }

    // ── D3: the two disposition endpoints ────────────────────────────────────

    /// <summary>
    /// <c>ran</c>, <c>injected</c> and <c>queued</c> go to <c>/submissions:disposition</c>;
    /// <c>queue_full</c> and <c>dropped</c> go to <c>/deliveries:complete</c>.
    /// </summary>
    /// <remarks>
    /// The store refuses the wrong endpoint in BOTH directions, because recording a submission
    /// through both would append <c>submission.accepted</c> twice for one submission.
    /// </remarks>
    [Theory]
    [InlineData(TaskDispatchOutcome.Ran, false)]
    [InlineData(TaskDispatchOutcome.Injected, false)]
    [InlineData(TaskDispatchOutcome.Queued, false)]
    [InlineData(TaskDispatchOutcome.QueueFull, true)]
    [InlineData(TaskDispatchOutcome.Dropped, true)]
    public void DispatchOutcomesSplitAcrossTheTwoEndpoints(TaskDispatchOutcome outcome, bool terminal) =>
        Assert.Equal(terminal, ConversationSouthConsumer.TerminatesOnArrival(outcome));

    /// <summary>The five values map 1:1 onto the wire enum — no invented sixth meaning.</summary>
    [Theory]
    [InlineData(TaskDispatchOutcome.Ran, SubmissionDisposition.Ran)]
    [InlineData(TaskDispatchOutcome.Injected, SubmissionDisposition.Injected)]
    [InlineData(TaskDispatchOutcome.Queued, SubmissionDisposition.Queued)]
    [InlineData(TaskDispatchOutcome.QueueFull, SubmissionDisposition.QueueFull)]
    [InlineData(TaskDispatchOutcome.Dropped, SubmissionDisposition.Dropped)]
    public void TheDispositionMappingIsOneToOne(TaskDispatchOutcome outcome, SubmissionDisposition expected) =>
        Assert.Equal(expected, ConversationSouthConsumer.Map(outcome));

    // ── D2: claim outcomes ───────────────────────────────────────────────────

    /// <summary>
    /// <c>DuplicateDone</c> acks and starts no turn.
    /// </summary>
    /// <remarks>
    /// Within its retention the <c>done</c> claim is the only thing standing between a redelivery
    /// and a duplicate turn, so acting on it again is the failure this outcome exists to prevent.
    /// </remarks>
    [Fact]
    public async Task ADuplicateClaimIsAckedAndStartsNoTurn()
    {
        var duplicate = new RecordingSouthWithClaim(ClaimOutcome.DuplicateDone);
        var (consumer, _, counters, _) = Build(duplicate);

        var acked = new List<ulong>();
        consumer.AckHook = tag => { acked.Add(tag); return Task.CompletedTask; };

        await consumer.HandleDeliveryAsync(
            Delivery(ConversationEventKind.SubmissionCreate), CancellationToken.None);

        Assert.Equal([1UL], acked);
        Assert.Equal(1, counters.ClaimCount(nameof(ClaimOutcome.DuplicateDone)));
        Assert.DoesNotContain(duplicate.Calls, c => c.Path != "/deliveries:claim");
        Assert.Empty(consumer.OwnedAttemptIds);
    }

    /// <summary>
    /// <c>HeldElsewhere</c> is a normal race outcome: no ack, no turn, no error — and a requeue that
    /// happens only after a backoff.
    /// </summary>
    /// <remarks>
    /// The store returns <c>HeldElsewhere</c> on any live claim WITHOUT comparing owner, so a
    /// redelivery to the holder itself lands here too. An immediate requeue would then spin
    /// claim → HeldElsewhere → nack → claim against the store for the whole claim-hold duration.
    /// </remarks>
    [Fact]
    public async Task ALostClaimRaceIsNotAckedAndStartsNoTurn()
    {
        var south = new RecordingSouthWithClaim(ClaimOutcome.HeldElsewhere);
        var (consumer, _, counters, _) = Build(south);

        var acked = new List<ulong>();
        consumer.AckHook = tag => { acked.Add(tag); return Task.CompletedTask; };

        await consumer.HandleDeliveryAsync(
            Delivery(ConversationEventKind.SubmissionCreate), CancellationToken.None);

        Assert.Empty(acked);
        Assert.Equal(1, counters.ClaimCount(nameof(ClaimOutcome.HeldElsewhere)));
        Assert.DoesNotContain(south.Calls, c => c.Path != "/deliveries:claim");
        Assert.Empty(consumer.OwnedAttemptIds);
    }

    // ── D11 / D12: cancel and unknown kinds ──────────────────────────────────

    /// <summary>
    /// A <c>submission.cancel</c> is RUN (#530 D11): the intake stops the conversation's turn and
    /// acknowledges, and the cancel's own delivery is then closed with <c>dropped</c> and acked.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It cannot simply be ignored. An unclaimed or undispositioned cancel leaves a held claim and a
    /// live lease, and the reconciler eventually turns that into
    /// <c>turn.outcome_unknown { attempt_abandoned }</c> against a client that is still waiting.
    /// </para>
    /// <para>
    /// A cancel starts no turn, so it has no terminal of its own: its submission is closed by
    /// <c>/deliveries:complete{dropped}</c>, as before cancels ran, and the store's contract is
    /// unchanged. The client learns the outcome from <c>control.ack</c>.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ACancelIsRunThenClosedAndAcked()
    {
        var harness = BuildIntake();
        var south = new RecordingSouth();
        var (consumer, _, counters, _) = Build(south, harness.Intake);

        var acked = new List<ulong>();
        consumer.AckHook = tag => { acked.Add(tag); return Task.CompletedTask; };

        await consumer.HandleDeliveryAsync(
            Delivery(ConversationEventKind.SubmissionCancel), CancellationToken.None);

        var paths = south.Calls.Select(c => c.Path).ToList();
        Assert.Equal(["/deliveries:claim", "/deliveries:complete"], paths);
        Assert.Equal([1UL], acked);
        Assert.Equal(1, counters.DispositionCount(ConversationSouthCounters.DispositionCancel));

        // No turn was started and nothing is left owned, so no lease can expire against it.
        Assert.DoesNotContain(paths, p => p == "/turns:start");
        Assert.Empty(consumer.OwnedAttemptIds);

        var complete = south.Calls.Single(c => c.Path == "/deliveries:complete").Body;
        Assert.Contains("\"dropped\"", complete, StringComparison.Ordinal);

        // The cancel ran: the intake acknowledged it for THIS conversation. Nothing was running.
        var ack = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.ControlAck);
        Assert.Equal(ConversationId, ack.Identity.ConversationId);
        var payload = ack.PayloadAs<ControlAckPayload>()!;
        Assert.Equal(ControlTarget.Cancel, payload.Target);
        Assert.True(payload.Accepted);
        Assert.False(payload.HadRunningTask);

        Directory.Delete(harness.WorkDir, recursive: true);
    }

    // ── a room (#877) ────────────────────────────────────────────────────────

    private static BasicDeliverEventArgs RoomDelivery(string kind, string author, string payload, string extra = "") => new(
        consumerTag: "ct", deliveryTag: 1, redelivered: false,
        exchange: "fleet.conversations", routingKey: "example-agent",
        properties: new BasicProperties { MessageId = MessageId },
        body: Encoding.UTF8.GetBytes(
            $$"""
              {"kind":"{{kind}}",{{author}}"channelId":"client","conversationId":"{{ConversationId}}","submissionId":"{{SubmissionId}}","eventId":"event-1",
               "room":{"title":"Release"},{{extra}}"payload":{{payload}}}
              """));

    [Fact]
    public async Task AReactionCommandDispatchesThroughTheSouthConsumer()
    {
        var harness = BuildIntake();
        try
        {
            var south = new RecordingSouth();
            var (consumer, _, _, _) = Build(south, harness.Intake);
            consumer.AckHook = _ => Task.CompletedTask;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await consumer.HandleDeliveryAsync(RoomDelivery(ConversationEventKind.SubmissionReaction,
                """ "principalId":"person1","principalDisplayName":"Reader","principalRole":"member", """,
                "{}",
                """ "reaction":{"targetEventId":"target1","emoji":"❓","excerpt":"An earlier answer"}, """),
                deadline.Token);

            string? prompt = null;
            await WaitForAsync(() => (prompt = harness.Executor.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IAgentExecutor.ExecuteAsync))
                .Select(c => (string)c.GetArguments()[0]!).FirstOrDefault()) is not null);
            Assert.Contains("[from user=person1 name=\"Reader\" role=member]\n[reaction] ❓ on event_id=target1\n> An earlier answer", prompt);
            Assert.Contains(south.Calls, c => c.Path == "/submissions:disposition");
        }
        finally { Directory.Delete(harness.WorkDir, recursive: true); }
    }

    /// <summary>Everything a room command says of who, and what came before, reaches the model.</summary>
    [Fact]
    public async Task ARoomCommand_ReachesTheModelWithItsAuthorAndWhatCameBefore()
    {
        var harness = BuildIntake();
        var (consumer, _, _, _) = Build(new RecordingSouth(), harness.Intake);
        consumer.AckHook = _ => Task.CompletedTask;

        await consumer.HandleDeliveryAsync(RoomDelivery("submission.create",
            """ "principalId":"u_ann","principalDisplayName":"Ann","principalRole":"member", """,
            """{"text":"and now?","transcribed":true,"replyTo":{"from":"agent","text":"done","name":"agent2"}}""",
            """ "recentMessages":[{"actorKind":"user","actorName":"Bob","text":"ship it"},{"actorKind":"agent","actorName":"agent2","text":"done"}], """),
            CancellationToken.None);

        string? prompt = null;
        await WaitForAsync(() => (prompt = harness.Executor.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAgentExecutor.ExecuteAsync))
            .Select(c => (string)c.GetArguments()[0]!).FirstOrDefault()) is not null);

        Assert.Contains($"[channel: client room={ConversationId} title=\"Release\"]", prompt);
        Assert.EndsWith(
            "> Bob: ship it\n> agent2 (agent): done\n\n[message event_id=event-1]\n[from user=u_ann name=\"Ann\" role=member]\n"
            + PromptAssembler.VoiceTranscriptionMarker
            + "\n[The user is replying to an earlier message from agent2 in this chat:]\n> done\n\nand now?",
            prompt!.TrimEnd());

        Directory.Delete(harness.WorkDir, recursive: true);
    }

    /// <summary>In a room nothing but the envelope says who wrote a message, so one that does not is refused.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(""" "principalId":"u_ann", """)]
    [InlineData(""" "principalId":"u_ann","principalRole":"admin", """)]
    [InlineData(""" "principalId":"","principalRole":"owner", """)]
    public async Task ARoomCommand_WithNoVerifiedAuthor_RunsNothing(string author)
    {
        var harness = BuildIntake();
        var south = new RecordingSouth();
        var (consumer, _, counters, _) = Build(south, harness.Intake);
        consumer.AckHook = _ => Task.CompletedTask;

        await consumer.HandleDeliveryAsync(
            RoomDelivery("submission.create", author, """{"text":"deploy it"}"""), CancellationToken.None);

        Assert.Equal(1, counters.DispositionCount(ConversationSouthCounters.DispositionIntakeRejected));
        Assert.Contains(south.Calls, c => c.Path == "/deliveries:complete");
        Assert.DoesNotContain(harness.Executor.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IAgentExecutor.ExecuteAsync));

        Directory.Delete(harness.WorkDir, recursive: true);
    }

    /// <summary>An unrecognised kind takes the identical path, under its own counter label.</summary>
    [Fact]
    public async Task AnUnrecognisedKindIsTerminatedRatherThanRequeued()
    {
        var south = new RecordingSouth();
        var (consumer, _, counters, _) = Build(south);

        var acked = new List<ulong>();
        consumer.AckHook = tag => { acked.Add(tag); return Task.CompletedTask; };

        await consumer.HandleDeliveryAsync(Delivery("submission.telepathy"), CancellationToken.None);

        Assert.Equal(
            ["/deliveries:claim", "/deliveries:complete"],
            south.Calls.Select(c => c.Path).ToList());
        Assert.Equal([1UL], acked);
        Assert.Equal(1, counters.DispositionCount(ConversationSouthCounters.DispositionUnknownKind));
        Assert.Empty(consumer.OwnedAttemptIds);
    }

    /// <summary>An unreadable envelope is terminated too — it is an envelope whose kind is unknown.</summary>
    [Fact]
    public async Task AnUnreadableEnvelopeIsTerminatedRatherThanLeaked()
    {
        var south = new RecordingSouth();
        var (consumer, _, counters, _) = Build(south);
        consumer.AckHook = _ => Task.CompletedTask;

        await consumer.HandleDeliveryAsync(Delivery(kind: null), CancellationToken.None);

        Assert.Contains(south.Calls, c => c.Path == "/deliveries:complete");
        Assert.Equal(1, counters.DispositionCount(ConversationSouthCounters.DispositionUnknownKind));
    }

    /// <summary>
    /// A delivery with no message id is acked, not requeued.
    /// </summary>
    /// <remarks>
    /// The claim key IS the message id. Without one there is nothing to claim and nothing that could
    /// make a redelivery idempotent, so a requeue would loop forever against a message that can
    /// never be handled.
    /// </remarks>
    [Fact]
    public async Task ADeliveryWithNoMessageIdIsAckedWithoutAClaim()
    {
        var south = new RecordingSouth();
        var (consumer, _, _, _) = Build(south);

        var acked = new List<ulong>();
        consumer.AckHook = tag => { acked.Add(tag); return Task.CompletedTask; };

        await consumer.HandleDeliveryAsync(
            Delivery(ConversationEventKind.SubmissionCreate, messageId: null), CancellationToken.None);

        Assert.Equal([1UL], acked);
        Assert.Empty(south.Calls);
    }

    // ── D7a: send-site allocation and in-order transmission ──────────────────

    /// <summary>
    /// Ordinals are taken in TRANSMISSION order, so a terminal that the bus handed over ahead of
    /// earlier progress still carries the higher number when it is sent last.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The property under test is that ordinal order and wire order are the same object. Allocation
    /// at translation time would let the two disagree whenever the bus reordered anything — and the
    /// bus reorders by design, draining terminal outboxes before the shared progress channel.
    /// </para>
    /// <para>
    /// The mutation this fails on is moving <c>_allocator.Next(...)</c> out of the send site.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task OrdinalsAreAllocatedAtTheSendSiteInTransmissionOrder()
    {
        var south = new RecordingSouth();
        var (consumer, handoff, _, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));
        consumer.AckHook = _ => Task.CompletedTask;

        Assert.True(handoff.TryEnqueue(Item(SouthOutboundAction.StartTurn, ConversationEventKind.TurnStarted, "t_1")));
        Assert.True(handoff.TryEnqueue(Item(SouthOutboundAction.Append, ConversationEventKind.TurnProgress)));
        Assert.True(handoff.TryEnqueue(Item(SouthOutboundAction.Append, ConversationEventKind.TurnProgress)));
        Assert.True(handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal)));

        await DrainAsync(consumer, south, expected: 4);

        var calls = south.Calls.ToList();
        Assert.Equal(
            ["/turns:start", "/events:append", "/events:append", "/turns:commit"],
            calls.Select(c => c.Path).ToList());

        // 1, 2, 3, 4 — strictly increasing, in the order the calls went out.
        var ordinals = calls.Select(c => OrdinalOf(c.Body)).ToList();
        Assert.Equal([1UL, 2UL, 3UL, 4UL], ordinals);
    }

    /// <summary>
    /// Every south call for a conversation carries the SAME epoch.
    /// </summary>
    /// <remarks>
    /// A per-call epoch would read to the store as a restart on every write, and the store resets
    /// <c>last_ordinal</c> on a higher epoch — a fence that resets on every write is not a fence.
    /// </remarks>
    [Fact]
    public async Task EverySouthCallCarriesTheProcessEpoch()
    {
        var south = new RecordingSouth();
        var (consumer, handoff, _, allocator) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));
        consumer.AckHook = _ => Task.CompletedTask;

        handoff.TryEnqueue(Item(SouthOutboundAction.Append, ConversationEventKind.TurnProgress));
        handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal));

        await DrainAsync(consumer, south, expected: 2);

        Assert.All(south.Calls, call =>
            Assert.Contains($"\"{allocator.Epoch}\"", call.Body, StringComparison.Ordinal));
    }

    // ── MUST NOT 5: commit before ack ────────────────────────────────────────

    /// <summary>
    /// The ack happens AFTER the commit, and only after it succeeds.
    /// </summary>
    /// <remarks>
    /// An ack-then-commit ordering loses a turn's outcome permanently on a crash in the window, and
    /// nothing detects it. Asserted on the ack hook rather than on bookkeeping, because the mutation
    /// this guards against is a reordering of exactly those two statements.
    /// </remarks>
    [Fact]
    public async Task TheTerminalIsCommittedBeforeTheMessageIsAcked()
    {
        // BOTH sides of the ordering are recorded into ONE list. An earlier revision recorded only
        // the ack and asserted `["ack"]`, which is true whatever the commit did — hoisting the ack
        // above the commit left that test green. A relative-order assertion has to observe both
        // events or it is asserting nothing about order at all.
        var order = new List<string>();
        var south = new RecordingSouth(onCall: path =>
        {
            if (path == "/turns:commit") order.Add("commit");
        });

        var (consumer, handoff, counters, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        consumer.AckHook = _ => { order.Add("ack"); return Task.CompletedTask; };

        handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal));

        await DrainAsync(consumer, south, expected: 1);
        await WaitForAsync(() => order.Contains("ack"));

        Assert.Equal("/turns:commit", south.Calls.Single().Path);
        Assert.Equal(["commit", "ack"], order);
        Assert.Equal(1, counters.CommitCount);
        Assert.False(consumer.OwnsForTesting(SubmissionId));
    }

    /// <summary>
    /// A terminal that overtakes its own <c>turn.started</c> starts the turn before committing it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ConversationEventPump</c> drains the per-conversation terminal outboxes before the shared
    /// progress channel, every iteration, and <c>turn.started</c> travels on the progress side — so
    /// a terminal reaching the adapter first is ordinary, not exceptional.
    /// </para>
    /// <para>
    /// Committing straight through leaves the attempt <c>pending</c>, because <c>/turns:commit</c>
    /// only moves an attempt out of <c>running</c>; the <c>turn.started</c> that follows is then
    /// dropped with a null seq because the submission is already terminal. The conversation ends up
    /// reading <c>submission.accepted, turn.final</c> with no start, and the reconciler reports an
    /// answered turn as <c>attempt_abandoned</c>. Observed in CI against a real store.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ATerminalThatOvertakesItsOwnStartStartsTheTurnFirst()
    {
        var south = new RecordingSouth();
        var (consumer, handoff, counters, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal, turnId: "t-1"));

        await DrainAsync(consumer, south, expected: 2);

        Assert.Equal(["/turns:start", "/turns:commit"], south.Calls.Select(c => c.Path).ToList());
        Assert.Equal(1, counters.TurnStartedFromTerminalCount);
        Assert.Equal(1, counters.CommitCount);
    }

    /// <summary>
    /// The <c>turn.started</c> that arrives after its attempt was already started sends nothing.
    /// </summary>
    /// <remarks>
    /// Not a cosmetic suppression. A second <c>/turns:start</c> reaches an attempt that is no longer
    /// <c>pending</c>, which is the store's lost-attempt branch — and that branch ABANDONS the merged
    /// children of the turn, so the late duplicate would destroy the outcome of submissions the turn
    /// had already answered.
    /// </remarks>
    [Fact]
    public async Task ATurnStartedThatArrivesAfterItsTerminalSendsNothing()
    {
        var south = new RecordingSouth();
        var (consumer, handoff, counters, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        // The order the pump actually hands them over when the terminal wins.
        handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal, turnId: "t-1"));
        handoff.TryEnqueue(Item(SouthOutboundAction.StartTurn, ConversationEventKind.TurnStarted, turnId: "t-1"));

        // Drained until the SUPPRESSION lands rather than until a call count: the whole point is
        // that the second item produces no call, so a call-count gate would stop the loop before it
        // was ever read.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var state = consumer.Conversation(ConversationId);
        var loop = Task.Run(() => consumer.DrainConversationAsync(state, cts.Token), CancellationToken.None);

        while (counters.TurnStartSuppressedCount == 0 && !cts.IsCancellationRequested)
            await Task.Delay(5, CancellationToken.None);

        await cts.CancelAsync();
        await loop;

        Assert.Equal(1, counters.TurnStartSuppressedCount);
        Assert.Equal(["/turns:start", "/turns:commit"], south.Calls.Select(c => c.Path).ToList());
    }

    /// <summary>
    /// A commit that fails after its retries leaves the message UNACKED.
    /// </summary>
    /// <remarks>
    /// A redelivery meets a <c>done</c> claim and is a no-op, and the lease expires into an honest
    /// <c>outcome_unknown</c>. Both are better than acking a turn whose outcome was never recorded —
    /// which is silent, permanent loss.
    /// </remarks>
    [Fact]
    public async Task AFailedCommitDoesNotAck()
    {
        var south = new RecordingSouth(path =>
            path == "/turns:commit" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);

        var (consumer, handoff, counters, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        var acked = new List<ulong>();
        consumer.AckHook = tag => { acked.Add(tag); return Task.CompletedTask; };

        handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal));

        // Retried, then given up on — every attempt is a recorded call.
        await DrainAsync(consumer, south, expected: 8);

        Assert.Empty(acked);
        Assert.Equal(0, counters.CommitCount);

        // Still owned, so the heartbeat keeps renewing it and the lease is the thing that decides.
        Assert.True(consumer.OwnsForTesting(SubmissionId));
    }

    // ── D6: a recovered answer is a success ──────────────────────────────────

    /// <summary>
    /// <c>RecoveredAnswer</c> means the reconciler won the race and the answer was preserved as
    /// <c>turn.recovered_answer</c>. It is a successful commit — logged and counted, never retried.
    /// </summary>
    [Fact]
    public async Task ARecoveredAnswerCountsAsACommitAndIsNotRetried()
    {
        var south = new RecoveredAnswerSouth();
        var (consumer, handoff, counters, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));
        consumer.AckHook = _ => Task.CompletedTask;

        handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal));

        await DrainAsync(consumer, south, expected: 1);

        Assert.Single(south.Calls);
        Assert.Equal(1, counters.CommitCount);
        Assert.Equal(1, counters.RecoveredAnswerCount);
    }

    // ── the failure table: a null seq is expected, not an error ──────────────

    /// <summary>
    /// An append that returns a <c>null</c> seq was dropped after a terminal. Counted under its own
    /// label rather than treated as a failure — the client already has its terminal.
    /// </summary>
    [Fact]
    public async Task AnAppendDroppedAfterATerminalIsCountedRatherThanRetried()
    {
        var south = new NullSeqSouth();
        var (consumer, handoff, counters, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));
        consumer.AckHook = _ => Task.CompletedTask;

        handoff.TryEnqueue(Item(SouthOutboundAction.Append, ConversationEventKind.TurnProgress));

        await DrainAsync(consumer, south, expected: 1);

        Assert.Single(south.Calls);
        Assert.Equal(1, counters.AppendDroppedAfterTerminalCount);
        Assert.Equal(0, counters.FenceRejectionCount);
    }

    /// <summary>
    /// A rejected append stops appending for THAT ATTEMPT, and never for the conversation.
    /// </summary>
    /// <remarks>
    /// A conversation-wide stop turns one rejected write into permanent silence for that client, for
    /// the rest of the process lifetime — after the first turn that had anything still queued when
    /// it finished, which is the common case rather than the edge case (MUST NOT 10).
    /// </remarks>
    [Fact]
    public async Task ARejectedAppendStopsTheAttemptAndNotTheConversation()
    {
        var south = new RecordingSouth(path =>
            path == "/events:append" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);

        var (consumer, handoff, counters, _) = Build(south);

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));
        consumer.AckHook = _ => Task.CompletedTask;

        handoff.TryEnqueue(Item(SouthOutboundAction.Append, ConversationEventKind.TurnProgress));
        await DrainAsync(consumer, south, expected: 5);

        Assert.Equal(1, counters.FenceRejectionCount);

        var state = consumer.Conversation(ConversationId);
        Assert.True(state.AppendsStopped(AttemptId));

        // A DIFFERENT attempt in the same conversation is untouched.
        Assert.False(state.AppendsStopped("a_other"));
    }

    // Real intake → event bus/pump → south adapter → recording HTTP, not hand-built events.
    [Theory]
    [InlineData("queued", "submission.create", false)]
    [InlineData("queued", "submission.steer", false)]
    [InlineData("injected", "submission.create", false)]
    [InlineData("injected", "submission.steer", false)]
    [InlineData("coalesced", "submission.create", false)]
    [InlineData("coalesced", "submission.steer", false)]
    [InlineData("queued", "submission.create", true)]
    public async Task RuntimeReplyOwnership_PreservesHostMergedAttemptsAndIndependentCallback(
        string mode, string kind, bool failCommit)
    {
        var south = new RecordingSouth(
            status: path => failCommit && path == "/turns:commit" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK,
            claimResponse: body =>
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                var id = doc.RootElement.GetProperty("messageId").GetString()!;
                return FleetProtocolJson.Serialize(new ClaimDeliveryResult
                {
                    Outcome = ClaimOutcome.Claimed, SubmissionId = id, AttemptId = "a_" + id,
                    ConversationId = ConversationId,
                });
            });
        var handoff = new ConversationSouthHandoff();
        var adapter = new ConversationSouthAdapter(handoff, new ConversationSouthCounters(),
            NullLogger<ConversationSouthAdapter>.Instance);
        await using var h = new ClientReplyOwnershipTests.Harness(adapter);
        var (consumer, _, counters, _) = Build(south, h.Intake, handoff);
        var acked = new ConcurrentQueue<ulong>();
        consumer.AckHook = tag => { acked.Enqueue(tag); return Task.CompletedTask; };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var workflow = mode is "queued" or "coalesced";
        try
        {
            if (workflow) await h.StartWorkflowAsync();
            await consumer.HandleDeliveryAsync(OwnershipDelivery(kind, "s_host", 1), timeout.Token);
            if (!workflow)
            {
                await h.Executor.WaitForTurnsAsync(1);
                // Transmit host start before injecting the child, exercising the running-merge path.
                await h.Pump.DrainOnceAsync(timeout.Token);
                await ClientReplyOwnershipTests.Harness.WaitAsync(() => counters.TurnStartedCount == 1);
            }
            if (mode is "injected" or "coalesced")
                await consumer.HandleDeliveryAsync(OwnershipDelivery(kind, "s_child", 2), timeout.Token);
            if (workflow)
            {
                Assert.Empty(h.Executor.Injected);
                h.Executor.Release(0, ClientReplyOwnershipTests.Result(ClientReplyOwnershipTests.Stale));
                await h.Executor.WaitForTurnsAsync(2);
            }
            h.Executor.Release(workflow ? 1 : 0,
                ClientReplyOwnershipTests.Recovery("mixed", true),
                ClientReplyOwnershipTests.Result(ClientReplyOwnershipTests.Owned));
            await h.WaitIdleAsync();
            await h.Pump.DrainOnceAsync(timeout.Token);
            await ClientReplyOwnershipTests.Harness.WaitAsync(() => failCommit
                ? south.Calls.Count(c => c.Path == "/turns:commit") == 8
                : counters.CommitCount == 1 && acked.Count == (mode == "queued" ? 1 : 2));
            // The final HTTP attempt may have been recorded before the consumer sees its result.
            await ClientReplyOwnershipTests.Harness.WaitAsync(() => handoff.Depth(ConversationId) == 0);

            var start = Assert.Single(south.Calls, c => c.Path == "/turns:start");
            using var startDoc = System.Text.Json.JsonDocument.Parse(start.Body);
            Assert.Equal("a_s_host", startDoc.RootElement.GetProperty("attemptId").GetString());
            var startHasChildren = startDoc.RootElement.TryGetProperty("mergedSubmissionIds", out var startChildren);
            if (mode == "coalesced")
                Assert.Equal("s_child", Assert.Single(startChildren.EnumerateArray()).GetString());
            else Assert.False(startHasChildren);
            var commits = south.Calls.Where(c => c.Path == "/turns:commit").ToArray();
            Assert.Equal(failCommit ? 8 : 1, commits.Length);
            using var commitDoc = System.Text.Json.JsonDocument.Parse(commits[0].Body);
            var commit = commitDoc.RootElement;
            Assert.Equal("a_s_host", commit.GetProperty("attemptId").GetString());
            var hasChildren = commit.TryGetProperty("mergedSubmissionIds", out var children);
            if (mode == "queued") Assert.False(hasChildren);
            else Assert.Equal("s_child", Assert.Single(children.EnumerateArray()).GetString());
            var final = Assert.Single(h.Adapter.Events, e => e.Kind == ConversationEventKind.TurnFinal);
            Assert.Equal("s_host", final.Identity.SubmissionId);
            Assert.Equal(ConversationId, final.Identity.ConversationId);
            Assert.Equal("p_owner", final.Identity.PrincipalId);
            Assert.Equal(mode == "queued" ? new[] { "s_host" } : ["s_host", "s_child"],
                final.PayloadAs<TurnFinalPayload>()!.MergedSubmissionIds);
            Assert.All(south.Calls, c =>
            {
                Assert.DoesNotContain(ClientReplyOwnershipTests.Stale, c.Body);
                Assert.DoesNotContain("synthetic-correlation", c.Body);
                Assert.DoesNotContain("synthetic-task", c.Body);
            });
            Assert.Contains(ClientReplyOwnershipTests.Owned, commits[0].Body);
            Assert.DoesNotContain(h.Adapter.Events, e => e.Kind == ConversationEventKind.TurnRecoveredAnswer);
            if (failCommit)
            {
                Assert.Empty(acked);
                Assert.True(consumer.OwnsForTesting("s_host"));
                Assert.Equal(0, counters.CommitCount);
            }
            else Assert.False(consumer.OwnsForTesting("s_host"));
            if (workflow) await h.AssertWorkflowEnvelopeAsync();
            else Assert.Empty(h.Envelopes);
        }
        finally
        {
            handoff.CompleteAll();
            await timeout.CancelAsync();
            // Join the per-conversation drain started by real command dispatch before disposing.
            var drain = (Task?)typeof(ConversationState).GetField("_drain",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(consumer.Conversation(ConversationId));
            if (drain is not null) await drain;
            consumer.Dispose();
        }
    }

    private static BasicDeliverEventArgs OwnershipDelivery(string kind, string id, ulong tag) => new(
        consumerTag: "ct", deliveryTag: tag, redelivered: false,
        exchange: "fleet.conversations", routingKey: "example-agent",
        properties: new BasicProperties { MessageId = id },
        body: Encoding.UTF8.GetBytes($$$"""
            {"kind":"{{{kind}}}","principalId":"p_owner","channelId":"client",
             "conversationId":"{{{ConversationId}}}","submissionId":"{{{id}}}",
             "payload":{"text":"{{{id}}}"}}
            """));

    // ── helpers ──────────────────────────────────────────────────────────────

    private static ulong OrdinalOf(string body)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var root = document.RootElement;

        if (root.TryGetProperty("ordinal", out var ordinal))
            return ordinal.GetUInt64();

        // An append batch carries the ordinal per staged event.
        return root.GetProperty("events")[0].GetProperty("ordinal").GetUInt64();
    }

    /// <summary>
    /// A conversation remembers the submissions it started only for a while after they finish.
    /// </summary>
    /// <remarks>
    /// The owner's chat is ONE conversation for the life of the process, and every message in it is
    /// a submission. Remembering each one as started for ever was a set that only grew. The memory
    /// exists for a <c>turn.started</c> that arrives after its own terminal, which is a few events
    /// late, never thousands of submissions late.
    /// </remarks>
    [Fact]
    public async Task AConversationForgetsFinishedSubmissionsInsteadOfRememberingEveryOne()
    {
        var south = new RecordingSouth();
        var (consumer, handoff, counters, _) = Build(south);
        consumer.AckHook = _ => Task.CompletedTask;

        var total = ConversationState.RememberedFinishedSubmissions + 40;
        for (var i = 0; i < total; i++)
        {
            consumer.TrackForTesting(new ConversationSouthConsumer.OwnedDelivery(
                $"m_{i}", $"s_{i}", $"a_{i}", ConversationId, (ulong)(i + 1)));
            // Terminal first: the commit starts the turn itself, then commits it.
            Assert.True(handoff.TryEnqueue(ItemFor($"s_{i}", SouthOutboundAction.Commit, ConversationEventKind.TurnFinal, $"t_{i}")));
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var state = consumer.Conversation(ConversationId);
        var loop = Task.Run(() => consumer.DrainConversationAsync(state, cts.Token), CancellationToken.None);
        var last = $"s_{total - 1}";
        while (consumer.OwnsForTesting(last) && !cts.IsCancellationRequested)
            await Task.Delay(5, CancellationToken.None);

        Assert.Equal(total, counters.CommitCount);
        Assert.Equal(ConversationState.RememberedFinishedSubmissions, state.TrackedForTesting.StartedSubmissions);
        Assert.False(state.TurnStarted("s_0"));
        Assert.True(state.TurnStarted(last));

        // A start that arrives after its terminal still sends nothing, remembered or not: the
        // forgotten one because its delivery is no longer owned, the recent one by being recognised.
        var callsBefore = south.Calls.Count;
        handoff.TryEnqueue(ItemFor("s_0", SouthOutboundAction.StartTurn, ConversationEventKind.TurnStarted, "t_0"));
        handoff.TryEnqueue(ItemFor(last, SouthOutboundAction.StartTurn, ConversationEventKind.TurnStarted, $"t_{total - 1}"));
        while (counters.TurnStartSuppressedCount == 0 && !cts.IsCancellationRequested)
            await Task.Delay(5, CancellationToken.None);

        await cts.CancelAsync();
        await loop;

        Assert.Equal(1, counters.TurnStartSuppressedCount);
        Assert.Equal(callsBefore, south.Calls.Count);
    }

    /// <summary>
    /// The append stop is per attempt, and an attempt whose delivery is finished needs none.
    /// </summary>
    [Fact]
    public async Task AStoppedAttemptIsForgottenWhenItsDeliveryIsFinished()
    {
        var south = new RecordingSouth(path =>
            path == "/events:append" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        var (consumer, handoff, counters, _) = Build(south);
        consumer.AckHook = _ => Task.CompletedTask;

        consumer.TrackForTesting(
            new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));
        var state = consumer.Conversation(ConversationId);

        handoff.TryEnqueue(Item(SouthOutboundAction.StartTurn, ConversationEventKind.TurnStarted, turnId: "t-1"));
        handoff.TryEnqueue(Item(SouthOutboundAction.Append, ConversationEventKind.TurnProgress));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var loop = Task.Run(() => consumer.DrainConversationAsync(state, cts.Token), CancellationToken.None);
        while (counters.FenceRejectionCount == 0 && !cts.IsCancellationRequested)
            await Task.Delay(5, CancellationToken.None);

        // The rejected append stopped this attempt, and the stop is on record while it is owned.
        Assert.True(state.AppendsStopped(AttemptId));
        Assert.Equal(1, state.TrackedForTesting.StoppedAttempts);

        handoff.TryEnqueue(Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal, turnId: "t-1"));
        while (consumer.OwnsForTesting(SubmissionId) && !cts.IsCancellationRequested)
            await Task.Delay(5, CancellationToken.None);

        await cts.CancelAsync();
        await loop;

        Assert.Equal(1, counters.CommitCount);
        Assert.Equal(0, state.TrackedForTesting.StoppedAttempts);
    }

    private static SouthOutboundItem ItemFor(string submissionId, SouthOutboundAction action, string kind, string turnId) => new()
    {
        ConversationId = ConversationId,
        Action = action,
        Event = new EventDescriptor { Kind = kind, EventId = Ulid.NewUlid(), PayloadJson = "{}" },
        RetentionClass = ConversationSouthAdapter.RetentionFor(kind),
        SubmissionId = submissionId,
        TurnId = turnId,
    };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(5);
    }

    /// <summary>A listener whose claim always reports a fixed outcome.</summary>
    private sealed class RecordingSouthWithClaim(ClaimOutcome outcome) : RecordingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Enqueue((path, await request.Content!.ReadAsStringAsync(cancellationToken)));

            // DuplicateDone and HeldElsewhere return NO identifiers at all — that is the contract,
            // and a consumer that read them anyway would act on someone else's attempt.
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    FleetProtocolJson.Serialize(new ClaimDeliveryResult { Outcome = outcome }),
                    Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class RecoveredAnswerSouth : RecordingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Enqueue((request.RequestUri!.AbsolutePath,
                await request.Content!.ReadAsStringAsync(cancellationToken)));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    FleetProtocolJson.Serialize(new CommitTerminalResult
                    {
                        Seq = 9, Replayed = false, RecoveredAnswer = true,
                    }), Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class NullSeqSouth : RecordingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Enqueue((request.RequestUri!.AbsolutePath,
                await request.Content!.ReadAsStringAsync(cancellationToken)));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    FleetProtocolJson.Serialize(new AppendBatchResult { Seqs = [null] }),
                    Encoding.UTF8, "application/json"),
            };
        }
    }

    // ── an answer's reply files (#847) ───────────────────────────────────────

    /// <summary>
    /// The south listener for reply files: PUTs answer as <paramref name="putStatus"/> says, and
    /// each PUT's exact bytes and declared digest are kept.
    /// </summary>
    private sealed class ReplyFileSouth(Func<int, HttpStatusCode>? putStatus = null, Action<int>? afterPut = null) : RecordingHandler
    {
        public List<(byte[] Bytes, string? Sha256, string Query, string? ContentType)> Puts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Put)
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                Puts.Add((bytes, request.Headers.TryGetValues(AttachmentFiles.ContentSha256Header, out var sha) ? sha.Single() : null,
                    request.RequestUri.Query, request.Content.Headers.ContentType?.MediaType));
                Calls.Enqueue((path, ""));
                var status = putStatus?.Invoke(Puts.Count) ?? HttpStatusCode.Created;
                afterPut?.Invoke(Puts.Count);
                return status != HttpStatusCode.Created
                    ? new HttpResponseMessage(status) { Content = new StringContent("{}") }
                    : new HttpResponseMessage(status)
                    {
                        Content = new StringContent(FleetProtocolJson.Serialize(new AgentAttachmentResult
                        {
                            AttachmentId = $"01JREPLY{Puts.Count:D18}", ContentType = "video/mp4", ByteSize = bytes.Length,
                        }), Encoding.UTF8, "application/json"),
                    };
            }

            Calls.Enqueue((path, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(FleetProtocolJson.Serialize(
                    new CommitTerminalResult { Seq = 9, Replayed = false, RecoveredAnswer = false }), Encoding.UTF8, "application/json"),
            };
        }
    }

    private static async Task<(string Path, LocalReplyMedia File)> ReplyFileAsync(byte[] bytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fleet-reply-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "clip.mp4");
        await File.WriteAllBytesAsync(path, bytes);

        var (files, _) = await Fleet.Agent.Interfaces.ClientReplyFiles.ExtractAsync(
            $"[VIDEO:{path}]", "/tmp", _ => { }, CancellationToken.None);
        return (path, Assert.IsType<LocalReplyMedia>(Assert.Single(files)));
    }

    private static SouthOutboundItem Answer(ReplyMedia file) =>
        Item(SouthOutboundAction.Commit, ConversationEventKind.TurnFinal) with
        {
            Event = new EventDescriptor
            {
                Kind = ConversationEventKind.TurnFinal,
                EventId = Ulid.NewUlid(),
                PayloadJson = FleetProtocolJson.Serialize(new TurnFinalPayload
                {
                    Text = "Here it is.", Completion = TurnCompletion.Completed, IsPartial = false, Truncated = false,
                    MergedSubmissionIds = [SubmissionId],
                }),
            },
            ReplyMedia = [file],
        };

    private static System.Text.Json.JsonElement CommitBody(RecordingHandler south) =>
        System.Text.Json.JsonDocument.Parse(south.Calls.Single(c => c.Path == "/turns:commit").Body).RootElement;

    private static string CommittedText(RecordingHandler south) =>
        System.Text.Json.JsonDocument.Parse(CommitBody(south).GetProperty("terminalEvent").GetProperty("payloadJson").GetString()!)
            .RootElement.GetProperty("text").GetString()!;

    /// <summary>
    /// AC1: one PUT of exactly the fingerprinted bytes, with their digest, before one commit that
    /// names the id. The answer's text is unchanged and carries no path.
    /// </summary>
    [Fact]
    public async Task AReplyFile_IsUploadedBeforeTheCommit_WhichNamesIt()
    {
        byte[] bytes = [0, 0, 0, 0x18, .. "ftypisom"u8];
        var (path, file) = await ReplyFileAsync(bytes);
        var south = new ReplyFileSouth();
        var (consumer, handoff, _, _) = Build(south);
        consumer.TrackForTesting(new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        handoff.TryEnqueue(Answer(file));
        await DrainAsync(consumer, south, expected: 2);

        Assert.Equal([$"/conversations/{ConversationId}/attachments", "/turns:commit"], south.Calls.Select(c => c.Path).ToList());
        var put = Assert.Single(south.Puts);
        Assert.Equal(bytes, put.Bytes);
        Assert.Equal(file.Sha256, put.Sha256);
        Assert.Equal("?fileName=clip.mp4", put.Query);

        Assert.Equal(["01JREPLY000000000000000001"], CommitBody(south).GetProperty("attachmentIds").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("Here it is.", CommittedText(south));
        Assert.DoesNotContain(Path.GetDirectoryName(path)!, south.Calls.Single(c => c.Path == "/turns:commit").Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolImage_UploadsBytesDirectly_OrCommitsWithTheFixedNotice(bool success)
    {
        byte[] bytes = [0x89, 0x50, 0x4E, 0x47];
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var image = new InMemoryReplyImage(bytes, "mcp-image.png", "image/png", digest);
        var south = new ReplyFileSouth(putStatus: _ =>
            success ? HttpStatusCode.Created : HttpStatusCode.UnprocessableEntity);
        var (consumer, handoff, counters, _) = Build(south);
        consumer.TrackForTesting(new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        handoff.TryEnqueue(Answer(image));
        await DrainAsync(consumer, south, expected: 2);

        Assert.Equal([$"/conversations/{ConversationId}/attachments", "/turns:commit"], south.Calls.Select(c => c.Path));
        var put = Assert.Single(south.Puts);
        Assert.Equal(bytes, put.Bytes);
        Assert.Equal(digest, put.Sha256);
        Assert.Equal("?fileName=mcp-image.png", put.Query);
        Assert.Equal("image/png", put.ContentType);
        Assert.Equal(success, CommitBody(south).TryGetProperty("attachmentIds", out var ids));
        if (success)
            Assert.Equal("01JREPLY000000000000000001", ids[0].GetString());
        Assert.Equal(success ? "Here it is." : $"Here it is.\n\n{Fleet.Agent.Interfaces.AgentTransport.PhotoUnconfirmedNotice}",
            CommittedText(south));
        Assert.Equal(1, counters.CommitCount);
    }

    /// <summary>A retry of an unchanged file, verified again before it, resends the same bytes.</summary>
    [Fact]
    public async Task ARetriedUpload_OfAnUnchangedFile_ResendsTheSameBytes()
    {
        byte[] bytes = [1, 2, 3, 4];
        var (_, file) = await ReplyFileAsync(bytes);
        var south = new ReplyFileSouth(putStatus: n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created);
        var (consumer, handoff, _, _) = Build(south);
        consumer.TrackForTesting(new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        handoff.TryEnqueue(Answer(file));
        await DrainAsync(consumer, south, expected: 3);

        Assert.Equal(2, south.Puts.Count);
        Assert.All(south.Puts, put => Assert.Equal(bytes, put.Bytes));
        Assert.Single(CommitBody(south).GetProperty("attachmentIds").EnumerateArray());
        Assert.Equal("Here it is.", CommittedText(south));
    }

    /// <summary>
    /// AC2: a same-size replacement between a failed PUT and its retry is caught before the retry,
    /// which is never sent. The answer commits without the file and says so.
    /// </summary>
    [Fact]
    public async Task AFileReplacedAfterAFailedUpload_StopsTheRetries_AndSaysSo()
    {
        var (path, file) = await ReplyFileAsync([1, 2, 3, 4]);
        var south = new ReplyFileSouth(
            putStatus: n => n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created,
            afterPut: n => { if (n == 1) File.WriteAllBytes(path, [9, 9, 9, 9]); });
        var (consumer, handoff, _, _) = Build(south);
        consumer.TrackForTesting(new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        handoff.TryEnqueue(Answer(file));
        await DrainAsync(consumer, south, expected: 2);

        Assert.Single(south.Puts);
        Assert.Equal([$"/conversations/{ConversationId}/attachments", "/turns:commit"], south.Calls.Select(c => c.Path).ToList());
        Assert.False(CommitBody(south).TryGetProperty("attachmentIds", out _));
        Assert.Equal($"Here it is.\n\n{Fleet.Agent.Interfaces.AgentTransport.VideoUnconfirmedNotice}", CommittedText(south));
    }

    /// <summary>
    /// AC3: a PUT that still fails after the retry budget costs the answer nothing — it commits
    /// without the file, and the text says, in the fixed sentence, that it was not confirmed.
    /// </summary>
    [Fact]
    public async Task AnUploadThatFailsAfterRetries_CommitsWithoutItAndSaysSo()
    {
        var (_, file) = await ReplyFileAsync([1, 2, 3, 4]);
        var south = new ReplyFileSouth(putStatus: _ => HttpStatusCode.InternalServerError);
        var (consumer, handoff, counters, _) = Build(south);
        consumer.TrackForTesting(new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        handoff.TryEnqueue(Answer(file));
        await DrainAsync(consumer, south, expected: 6);

        Assert.Equal(5, south.Puts.Count);
        Assert.False(CommitBody(south).TryGetProperty("attachmentIds", out _));
        Assert.Equal($"Here it is.\n\n{Fleet.Agent.Interfaces.AgentTransport.VideoUnconfirmedNotice}", CommittedText(south));
        Assert.Equal(1, counters.CommitCount);
    }

    /// <summary>
    /// AC2: a same-size replacement after the turn ended no longer matches its SHA-256, so nothing
    /// is uploaded and the answer says the file was not confirmed.
    /// </summary>
    [Fact]
    public async Task AFileReplacedAfterTheTurn_IsNotUploaded()
    {
        var (path, file) = await ReplyFileAsync([1, 2, 3, 4]);
        await File.WriteAllBytesAsync(path, [4, 3, 2, 1]);
        var south = new ReplyFileSouth();
        var (consumer, handoff, _, _) = Build(south);
        consumer.TrackForTesting(new ConversationSouthConsumer.OwnedDelivery(MessageId, SubmissionId, AttemptId, ConversationId, 1));

        handoff.TryEnqueue(Answer(file));
        await DrainAsync(consumer, south, expected: 1);

        Assert.Empty(south.Puts);
        Assert.Equal(["/turns:commit"], south.Calls.Select(c => c.Path).ToList());
        Assert.EndsWith(Fleet.Agent.Interfaces.AgentTransport.VideoUnconfirmedNotice, CommittedText(south), StringComparison.Ordinal);
    }

    /// <summary>The sentence never pushes an answer past the final-text bound.</summary>
    [Fact]
    public void TheSentence_KeepsTheAnswerWithinItsBound()
    {
        var payload = FleetProtocolJson.Serialize(new TurnFinalPayload
        {
            Text = new string('x', ProtocolLimits.MaxFinalTextChars), Completion = TurnCompletion.Completed,
            IsPartial = false, Truncated = false, MergedSubmissionIds = [],
        });

        var node = System.Text.Json.Nodes.JsonNode.Parse(
            ConversationSouthConsumer.WithNotices(payload, [Fleet.Agent.Interfaces.AgentTransport.FileUnconfirmedNotice])!)!;

        var text = node["text"]!.GetValue<string>();
        Assert.True(text.Length <= ProtocolLimits.MaxFinalTextChars);
        Assert.EndsWith(Fleet.Agent.Interfaces.AgentTransport.FileUnconfirmedNotice, text, StringComparison.Ordinal);
        Assert.True(node["truncated"]!.GetValue<bool>());
    }
}
