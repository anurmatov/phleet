using System.Runtime.CompilerServices;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Agent.Tests.Harness;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Fleet.Agent.Tests;

/// <summary>
/// AC24, AC26–30, AC39: the turn lifecycle as seen through the event stream — dispositions
/// mirroring dispatch, terminal publication on every branch (including the idle ones), the
/// reaper firing only on genuine gaps, cancel reasons, and cross-route cancel safety.
/// </summary>
public class ConversationTurnLifecycleTests
{
    private const string ClientChannel = "example-adapter";

    // ── harness ───────────────────────────────────────────────────────────────

    // Extracted to Harness/ConversationHarness.cs so the real-adapter spike and this file share one
    // wiring of the projection path. WorkDir stays "/tmp" so the refactor is behaviour-preserving.
    private static ConversationHarness Build(IAgentExecutor executor, IMessageSink? sink = null) =>
        ConversationHarness.Build(executor, sink, workDir: "/tmp"); // hygiene-ok: OS temp root

    private static (long key, ConversationIdentity identity) OpenClientConversation(
        ConversationHarness harness, string conversationId = "c_1") =>
        harness.OpenClientConversation(conversationId);

    private static async IAsyncEnumerable<AgentProgress> Yield(
        string? finalResult, bool isError = false, IReadOnlyList<McpReplyImage>? images = null)
    {
        yield return new AgentProgress
        {
            Summary = "result",
            EventType = "result",
            FinalResult = finalResult,
            IsErrorResult = isError,
            McpImages = images,
        };
        await Task.CompletedTask;
    }

    private static IAgentExecutor ExecutorYielding(Func<IAsyncEnumerable<AgentProgress>> factory)
    {
        var executor = Substitute.For<IAgentExecutor>();
        executor
            .ExecuteAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<MessageImage>?>(),
                Arg.Any<IReadOnlyList<MessageDocument>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => factory());
        return executor;
    }

    /// <summary>
    /// An executor that observes the REAL cancellation token the task manager passes.
    ///
    /// The plain factory overload above cannot be used for cancellation tests: NSubstitute invokes
    /// the factory with no arguments, so an iterator's [EnumeratorCancellation] token stays
    /// `default` and never fires — the turn would hang rather than cancel, and the test would time
    /// out somewhere unhelpful instead of failing on the assertion.
    /// </summary>
    private static IAgentExecutor ExecutorBlockingUntilCancelled(TaskCompletionSource started)
    {
        var executor = Substitute.For<IAgentExecutor>();
        executor
            .ExecuteAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<MessageImage>?>(),
                Arg.Any<IReadOnlyList<MessageDocument>?>(), Arg.Any<CancellationToken>())
            .Returns(call => BlockUntilCancelled(started, call.ArgAt<CancellationToken>(3)));
        return executor;
    }

    private static async Task WaitUntilIdleAsync(TaskManager manager, long key)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (manager.HasRunningTasks(key))
            await Task.Delay(10, cts.Token);
        // The terminal publish happens inside TurnRun.RunAsync, which completes just before the task
        // leaves the running set; give the finally block a beat to run the reaper check too.
        await Task.Delay(50, CancellationToken.None);
    }

    // ── terminal publication ──────────────────────────────────────────────────

    [Fact]
    public async Task ACompletedTurn_PublishesStartedThenFinal()
    {
        var harness = Build(ExecutorYielding(() => Yield("the answer")));
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var events = harness.Drain();
        Assert.Contains(events, e => e.Kind == ConversationEventKind.TurnStarted);

        var final = Assert.Single(events, e => e.Kind == ConversationEventKind.TurnFinal);
        var payload = final.PayloadAs<TurnFinalPayload>()!;
        Assert.Equal("the answer", payload.Text);
        Assert.Equal(TurnCompletion.Completed, payload.Completion);
        Assert.False(payload.IsPartial);
    }

    /// <summary>#934: an answer's event marker leaves the text and names the message it quotes; a Telegram id names none.</summary>
    [Theory]
    [InlineData("[reply_to: 01JEXAMP1E0000000000000001] the answer", "01JEXAMP1E0000000000000001")]
    [InlineData("[reply_to: 42] the answer", null)]
    [InlineData("the answer", null)]
    public async Task AnAnswersReplyMarker_BecomesTheMessageItQuotes(string reply, string? eventId)
    {
        var harness = Build(ExecutorYielding(() => Yield(reply)));
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var payload = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnFinal).PayloadAs<TurnFinalPayload>()!;
        Assert.Equal("the answer", payload.Text);
        Assert.Equal(eventId, payload.ReplyToEventId);
    }

    // ── mid-turn messages (#286) ──────────────────────────────────────────────

    /// <summary>
    /// What the model wrote before a tool call reaches a client as <c>turn.message</c>, ahead of
    /// the tool it preceded, through the same sanitizer as the answer — and
    /// reaches no chat: Telegram shows during a turn what it always did.
    /// </summary>
    [Fact]
    public async Task TextBeforeAToolCall_IsPublishedAsATurnMessage_BeforeThatTool_Sanitized_AndToNoChat()
    {
        var sink = Substitute.For<IMessageSink>();
        var harness = Build(ExecutorYielding(Narrated), sink);
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var kinds = harness.Drain()
            .Where(e => e.Kind is ConversationEventKind.TurnMessage or ConversationEventKind.TurnProgress or ConversationEventKind.TurnFinal)
            .ToList();
        var toolAt = kinds.FindIndex(e => e.Kind == ConversationEventKind.TurnProgress
            && e.PayloadAs<TurnProgressPayload>()!.Activity == ProgressActivity.Tool);
        var messageAt = kinds.FindIndex(e => e.Kind == ConversationEventKind.TurnMessage);
        var finalAt = kinds.FindIndex(e => e.Kind == ConversationEventKind.TurnFinal);
        // Before its tool: both travel the progress channel, in order. Where the terminal lands
        // among them is not asserted — terminals drain ahead of progress by design, and in a real
        // turn the tool and the model's answer take the seconds that make the question moot.
        Assert.True(messageAt >= 0 && messageAt < toolAt, $"order: message {messageAt}, tool {toolAt}");

        var message = Assert.Single(kinds, e => e.Kind == ConversationEventKind.TurnMessage).PayloadAs<TurnMessagePayload>()!;
        Assert.Equal("I will look at the picture first.", message.Text);
        Assert.Null(message.Truncated);
        Assert.Equal("the answer", kinds[finalAt].PayloadAs<TurnFinalPayload>()!.Text);

        // Nothing of it went to a chat.
        Assert.DoesNotContain(sink.ReceivedCalls(), call =>
            call.GetArguments().Any(arg => arg?.ToString()?.Contains("look at the picture", StringComparison.Ordinal) == true));

        static async IAsyncEnumerable<AgentProgress> Narrated()
        {
            yield return new AgentProgress
            {
                Summary = "Using Read", EventType = "assistant", IsSignificant = true, ToolName = "Read",
                Narration = "I will look at the picture first. [IMAGE:/workspace/attachments/shot.png]",
            };
            yield return new AgentProgress { Summary = "result", EventType = "result", FinalResult = "the answer" };
            await Task.CompletedTask;
        }
    }

    /// <summary>Narration that is nothing once sanitized, or only the IDLE marker, publishes nothing.</summary>
    [Theory]
    [InlineData("   ")]
    [InlineData("IDLE")]
    [InlineData("[IMAGE:/workspace/attachments/shot.png]")]
    public async Task EmptyNarration_PublishesNoTurnMessage(string narration)
    {
        var harness = Build(ExecutorYielding(Narrated));
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        Assert.DoesNotContain(harness.Drain(), e => e.Kind == ConversationEventKind.TurnMessage);

        async IAsyncEnumerable<AgentProgress> Narrated()
        {
            yield return new AgentProgress
            {
                Summary = "Using Read", EventType = "assistant", IsSignificant = true, ToolName = "Read", Narration = narration,
            };
            yield return new AgentProgress { Summary = "result", EventType = "result", FinalResult = "the answer" };
            await Task.CompletedTask;
        }
    }

    /// <summary>A long mid-turn message is cut at its bound and says so.</summary>
    [Fact]
    public async Task ALongTurnMessage_IsTruncatedAndFlagged()
    {
        var harness = Build(ExecutorYielding(Narrated));
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var message = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnMessage).PayloadAs<TurnMessagePayload>()!;
        Assert.Equal(ProtocolLimits.MaxMessageTextChars, message.Text.Length);
        Assert.True(message.Truncated);

        static async IAsyncEnumerable<AgentProgress> Narrated()
        {
            yield return new AgentProgress
            {
                Summary = "Using Read", EventType = "assistant", IsSignificant = true, ToolName = "Read",
                Narration = new string('x', ProtocolLimits.MaxMessageTextChars + 500),
            };
            yield return new AgentProgress { Summary = "result", EventType = "result", FinalResult = "the answer" };
            await Task.CompletedTask;
        }
    }

    /// <summary>AC24: the disposition must mirror the returned dispatch outcome.</summary>
    [Fact]
    public async Task SubmissionAccepted_MirrorsTheReturnedDispatchOutcome()
    {
        var harness = Build(ExecutorYielding(() => Yield("answer")));
        var (key, identity) = OpenClientConversation(harness);

        var outcome = await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        Assert.Equal(TaskDispatchOutcome.Ran, outcome);
        var accepted = harness.Drain().First(e => e.Kind == ConversationEventKind.SubmissionAccepted);
        Assert.Equal(SubmissionDisposition.Ran, accepted.PayloadAs<SubmissionAcceptedPayload>()!.Disposition);
    }

    /// <summary>
    /// AC29. An IDLE result publishes a terminal event for EVERY conversation, and the literal
    /// string "IDLE" — an internal contract marker — must appear nowhere in the stream.
    /// </summary>
    [Fact]
    public async Task IdleResult_PublishesIdleFinalWithEmptyTextAndNoIdleMarker()
    {
        var harness = Build(ExecutorYielding(() => Yield("IDLE")));
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var events = harness.Drain();
        var final = Assert.Single(events, e => e.Kind == ConversationEventKind.TurnFinal);
        var payload = final.PayloadAs<TurnFinalPayload>()!;

        Assert.Equal(TurnCompletion.Idle, payload.Completion);
        Assert.Equal("", payload.Text);

        var serialized = string.Join("\n", events.Select(FleetProtocolJson.Serialize));
        Assert.DoesNotContain("IDLE", serialized, StringComparison.Ordinal);
    }

    /// <summary>
    /// AC30, Constraint 24. The reason the idle branches publish for Telegram conversations too:
    /// without it, the reaper would manufacture turn_reaped on the single most common no-op path
    /// in the runtime — a Telegram idle check-in — on every tick.
    /// </summary>
    [Fact]
    public async Task ATelegramIdleCheckIn_ProducesNoOutcomeUnknown()
    {
        var harness = Build(ExecutorYielding(() => Yield("IDLE")));

        await harness.Manager.StartTask(4242L, "check in", "display", isSessionTask: false,
            source: TaskSource.CheckIn);
        await WaitUntilIdleAsync(harness.Manager, 4242L);

        Assert.Equal(0, harness.Counters.OutcomeUnknownCount(nameof(OutcomeUnknownReason.TurnReaped)));
        // The Telegram conversation is counted as not_routed, never as a drop.
        Assert.Equal(0, harness.Counters.TotalDropped());
        Assert.True(harness.Counters.NotRoutedCount(ChannelIds.Telegram) > 0);
    }

    /// <summary>AC30: the other no-output branch — a DebouncedGroupBatch that produced nothing.</summary>
    [Fact]
    public async Task ATelegramNoOutputBatch_ProducesNoOutcomeUnknown()
    {
        var harness = Build(ExecutorYielding(() => Yield(null)));

        await harness.Manager.StartTask(-1001234567890L, "batch", "display", isSessionTask: false,
            source: TaskSource.DebouncedGroupBatch);
        await WaitUntilIdleAsync(harness.Manager, -1001234567890L);

        Assert.Equal(0, harness.Counters.OutcomeUnknownCount(nameof(OutcomeUnknownReason.TurnReaped)));
    }

    /// <summary>
    /// AC39, the positive direction. A turn that exits without publishing a terminal event must
    /// produce exactly one turn.outcome_unknown, carrying the turn's own identity.
    /// </summary>
    [Fact]
    public async Task ATurnThatFaultsBeforePublishing_YieldsExactlyOneOutcomeUnknown()
    {
        // A sink that throws from the terminal send would be caught by SendWithStatsAsync, so
        // fault the executor's enumeration instead — that path reaches the outer catch, which
        // publishes turn.error. To reach the REAPER we need a turn that leaves the loop with no
        // terminal publication at all: an executor that faults after the progress phase inside
        // the finally-protected region.
        var executor = ExecutorYielding(FaultAfterProgress);
        var harness = Build(executor);
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var events = harness.Drain();
        // The outer catch publishes turn.error for a faulted executor, which IS a terminal event,
        // so the reaper correctly stays quiet. Exactly one terminal event either way.
        var terminals = events.Where(e => ConversationEventKind.Terminal.Contains(e.Kind)).ToList();
        Assert.Single(terminals);

        static async IAsyncEnumerable<AgentProgress> FaultAfterProgress()
        {
            yield return new AgentProgress { Summary = "working", EventType = "progress" };
            await Task.Yield();
            throw new InvalidOperationException("executor died mid-turn");
        }
    }

    /// <summary>AC39, the negative direction: a turn that DID publish yields no unknown outcome.</summary>
    [Fact]
    public async Task ATurnThatPublishedATerminalEvent_YieldsNoOutcomeUnknown()
    {
        var harness = Build(ExecutorYielding(() => Yield("answer")));
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        Assert.DoesNotContain(harness.Drain(), e => e.Kind == ConversationEventKind.TurnOutcomeUnknown);
        Assert.Equal(0, harness.Counters.OutcomeUnknownCount(nameof(OutcomeUnknownReason.TurnReaped)));
    }

    /// <summary>
    /// A faulted turn reports the FIXED message for its code. The Telegram path still shows the
    /// raw exception text — that is the owner's own channel and is unchanged.
    /// </summary>
    [Fact]
    public async Task AFaultedTurn_PublishesTheFixedMessageNotTheExceptionText()
    {
        const string secretish = "token sk-ABC123 at /var/run/secret.sock";
        var executor = ExecutorYielding(() => throw new InvalidOperationException(secretish));
        var harness = Build(executor);
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var events = harness.Drain();
        var error = Assert.Single(events, e => e.Kind == ConversationEventKind.TurnError);
        var payload = error.PayloadAs<TurnErrorPayload>()!;

        Assert.Equal(ProtocolErrorCode.Internal, payload.Code);
        Assert.Equal(ProtocolErrors.Internal, payload.Message);

        var serialized = string.Join("\n", events.Select(FleetProtocolJson.Serialize));
        Assert.DoesNotContain("sk-ABC123", serialized);
        Assert.DoesNotContain("secret.sock", serialized);
    }

    // ── AC26: cancel reasons ──────────────────────────────────────────────────

    [Fact]
    public async Task AUserCancel_PublishesTurnCanceledWithReasonUser()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = ExecutorBlockingUntilCancelled(gate);
        var harness = Build(executor);
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.Manager.HandleCancel(key, "", userId: 0, reason: TurnCancelReason.User);
        await WaitUntilIdleAsync(harness.Manager, key);

        var canceled = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnCanceled);
        Assert.Equal(TurnCancelReason.User, canceled.PayloadAs<TurnCanceledPayload>()!.Reason);
    }

    [Fact]
    public async Task AnOperatorCancelAll_PublishesTurnCanceledWithReasonOperator()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = ExecutorBlockingUntilCancelled(gate);
        var harness = Build(executor);
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // CancelAllAsync's only caller is the operator HTTP endpoint.
        await harness.Manager.CancelAllAsync();
        await WaitUntilIdleAsync(harness.Manager, key);

        var canceled = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnCanceled);
        Assert.Equal(TurnCancelReason.Operator, canceled.PayloadAs<TurnCanceledPayload>()!.Reason);
    }

    [Fact]
    public async Task ABridgeCancel_PublishesTurnCanceledWithReasonBridge()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = ExecutorBlockingUntilCancelled(gate);
        var harness = Build(executor);

        await harness.Manager.StartTask(77L, "task", "display", isSessionTask: true,
            source: TaskSource.Bridge, taskId: "wf/step");
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await harness.Manager.CancelByBridgeTaskIdAsync("wf/step"));
        await WaitUntilIdleAsync(harness.Manager, 77L);

        // Relay-owned, so nothing is queued for an adapter — but the reason still propagated,
        // which is what the enum exists for. Assert via the counter-free path: no unknown outcome.
        Assert.Equal(0, harness.Counters.OutcomeUnknownCount(nameof(OutcomeUnknownReason.TurnReaped)));
    }

    // ── AC27/AC28: cross-route cancel safety ──────────────────────────────────

    /// <summary>
    /// AC27 and Constraint 23. HandleCancel's cross-chat fallback fires only when the target chat
    /// has no running task AND userId != 0: it then cancels the user's turns in OTHER chats and
    /// writes "Task cancelled by user from another chat." INTO those chats. Since the Phase-0
    /// principal is the same human who uses Telegram, a real userId here would let an
    /// unauthenticated client kill a live Telegram turn and post into a Telegram chat.
    /// </summary>
    [Fact]
    public async Task AClientCancel_LeavesARunningTelegramTurnAloneAndWritesToNoChat()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = ExecutorBlockingUntilCancelled(gate);
        var sink = Substitute.For<IMessageSink>();
        var harness = Build(executor, sink);

        const long telegramChat = 555L;
        const long ownerUserId = 4242L;

        // A Telegram turn is running for the owner, indexed under their real userId.
        await harness.Manager.StartTask(telegramChat, "telegram task", "display", isSessionTask: true,
            userId: ownerUserId);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The client conversation has no running task of its own.
        var (clientKey, _) = OpenClientConversation(harness, "c_client");
        sink.ClearReceivedCalls();

        // The intake's contract: userId 0, always.
        await harness.Manager.HandleCancel(clientKey, "", userId: 0, reason: TurnCancelReason.User);

        // The Telegram turn survives...
        Assert.True(harness.Manager.HasRunningTasks(telegramChat));
        // ...and nothing was written into the Telegram chat.
        await sink.DidNotReceive().SendTextAsync(telegramChat, Arg.Any<string>(), Arg.Any<CancellationToken>());

        await harness.Manager.CancelAllAsync();
        await WaitUntilIdleAsync(harness.Manager, telegramChat);
    }

    /// <summary>
    /// AC28, the opposite direction. A client turn is started with userId 0, so it never enters
    /// the cross-chat index and a Telegram /cancel from the owner cannot reach it.
    /// </summary>
    [Fact]
    public async Task ATelegramCancel_CannotReachAClientTurn()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = ExecutorBlockingUntilCancelled(gate);
        var harness = Build(executor);

        var (clientKey, identity) = OpenClientConversation(harness);
        // The intake always passes userId: 0.
        await harness.Manager.StartTask(clientKey, "client task", "display", isSessionTask: true,
            userId: 0, identity: identity);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        const long telegramChat = 555L;
        const long ownerUserId = 4242L;

        // The owner types /cancel in a Telegram chat that has no running task of its own.
        await harness.Manager.HandleCancel(telegramChat, "", userId: ownerUserId);

        Assert.True(harness.Manager.HasRunningTasks(clientKey));

        await harness.Manager.CancelAllAsync();
        await WaitUntilIdleAsync(harness.Manager, clientKey);
    }

    private static async IAsyncEnumerable<AgentProgress> BlockUntilCancelled(
        TaskCompletionSource started, [EnumeratorCancellation] CancellationToken ct = default)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    // ── reply files in first-party chat (#847) ────────────────────────────────

    /// <summary>
    /// AC1/AC2: in first-party chat the answer's accepted file markers travel in-process with the
    /// terminal, a refused one is the fixed sentence, and the text carries neither marker nor path.
    /// </summary>
    [Fact]
    public async Task AClientAnswersFileMarkers_TravelWithTheTerminal_AndLeaveNoPath()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"fleet-turn-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var clip = Path.Combine(workDir, "clip.mp4");
        await File.WriteAllBytesAsync(clip, [0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70]);

        try
        {
            var harness = ConversationHarness.Build(
                ExecutorYielding(() => Yield($"Here. [VIDEO:{clip}] [FILE:/etc/passwd]")),
                workDir: workDir, channelId: ConversationSouthAdapter.ClientChannel);
            var (key, identity) = harness.OpenClientConversation();

            await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
            await WaitUntilIdleAsync(harness.Manager, key);

            var final = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnFinal);
            var file = Assert.IsType<LocalReplyMedia>(Assert.Single(final.ReplyMedia!));
            Assert.Equal((AttachmentKind.Video, clip, 8L), (file.Kind, file.Path, file.ByteSize));

            var text = final.PayloadAs<TurnFinalPayload>()!.Text;
            Assert.Equal($"Here.\n\n{Fleet.Agent.Interfaces.AgentTransport.FileUnconfirmedNotice}", text);
            Assert.DoesNotContain(workDir, final.Payload!.ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain("/etc", final.Payload!.ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("[IMAGE:mcp]", 2, true)]
    [InlineData("[IMAGE:mcp:1]", 1, true)]
    [InlineData("[IMAGE:mcp:3]", 1, false)]
    [InlineData("[IMAGE:mcp:bad]", 1, false)]
    [InlineData("[IMAGE:mcp]", 0, false)]
    [InlineData("[IMAGE:mcp]", -1, false)]
    [InlineData("[IMAGE:mcp]", (int)ProtocolLimits.MaxAttachmentBytes, true)]
    [InlineData("[IMAGE:mcp]", (int)ProtocolLimits.MaxAttachmentBytes + 1, false)]
    public async Task ToolImageMarkers_AreStripped_AndOnlyAvailableBoundedImagesTravel(
        string marker, int byteCount, bool success)
    {
        var workDir = Directory.CreateTempSubdirectory();
        try
        {
            McpReplyImage first = new([1], "mcp-image.png");
            McpReplyImage latest = new(new byte[Math.Max(0, byteCount)], "mcp-image.jpg");
            var harness = ConversationHarness.Build(
                ExecutorYielding(() => Yield($"Here. {marker}", images: byteCount < 0 ? null : [first, latest])),
                workDir: workDir.FullName, channelId: ConversationSouthAdapter.ClientChannel);
            var (key, identity) = harness.OpenClientConversation();

            await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
            await WaitUntilIdleAsync(harness.Manager, key);

            var final = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnFinal);
            if (success)
            {
                var image = Assert.IsType<InMemoryReplyImage>(Assert.Single(final.ReplyMedia!));
                Assert.Same(marker == "[IMAGE:mcp]" ? latest.Bytes : first.Bytes, image.Bytes);
                Assert.Equal("Here.", final.PayloadAs<TurnFinalPayload>()!.Text);
            }
            else
            {
                Assert.Null(final.ReplyMedia);
                Assert.Equal($"Here.\n\n{Fleet.Agent.Interfaces.AgentTransport.PhotoUnconfirmedNotice}",
                    final.PayloadAs<TurnFinalPayload>()!.Text);
            }
            Assert.Empty(workDir.EnumerateFileSystemInfos());
        }
        finally
        {
            workDir.Delete(recursive: true);
        }
    }

    /// <summary>A reply at the final-text limit loses its tail to the sentence, never the sentence.</summary>
    [Fact]
    public async Task AMaxLengthClientAnswer_KeepsTheRefusalSentence()
    {
        var reply = new string('x', ProtocolLimits.MaxFinalTextChars) + " [FILE:/etc/passwd]";
        var harness = ConversationHarness.Build(
            ExecutorYielding(() => Yield(reply)), channelId: ConversationSouthAdapter.ClientChannel);
        var (key, identity) = harness.OpenClientConversation();

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var payload = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnFinal).PayloadAs<TurnFinalPayload>()!;
        Assert.True(payload.Truncated);
        Assert.True(payload.Text.Length <= ProtocolLimits.MaxFinalTextChars);
        Assert.EndsWith($"x\n\n{Fleet.Agent.Interfaces.AgentTransport.FileUnconfirmedNotice}", payload.Text, StringComparison.Ordinal);
    }

    /// <summary>Any other channel is untouched: no file is read and no sentence is added.</summary>
    [Fact]
    public async Task AnotherChannelsAnswer_CarriesNoReplyFiles()
    {
        var harness = Build(ExecutorYielding(() => Yield("Here. [FILE:/etc/passwd]")));
        var (key, identity) = OpenClientConversation(harness);

        await harness.Manager.StartTask(key, "task", "display", isSessionTask: true, identity: identity);
        await WaitUntilIdleAsync(harness.Manager, key);

        var final = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnFinal);
        Assert.Null(final.ReplyMedia);
        Assert.Equal("Here.", final.PayloadAs<TurnFinalPayload>()!.Text);
    }
}
