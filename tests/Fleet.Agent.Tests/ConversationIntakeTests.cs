using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Fleet.Agent.Tests;

/// <summary>
/// AC31, AC42, AC46–48 and Constraints 8/9/25: the inbound seam — prompt assembly, the command
/// surface staying unreachable, attachment rejection, cancel acknowledgement, and the guarantee
/// that client text never reaches disk.
/// </summary>
public class ConversationIntakeTests : IDisposable
{
    private const string ClientChannel = "example-adapter";
    private const string Token = "operator-set-token";
    private const long OwnerUserId = 4242L;

    private readonly string _historyDir = Path.Combine(Path.GetTempPath(), $"fleet-intake-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_historyDir))
            Directory.Delete(_historyDir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private sealed class Harness
    {
        public required ConversationIntake Intake { get; init; }
        public required ConversationEventBus Bus { get; init; }
        public required ConversationRegistry Registry { get; init; }
        public required GroupBehavior GroupBehavior { get; init; }
        public required CommandDispatcher Commands { get; init; }
        public required IAgentExecutor Executor { get; init; }
        public required string HistoryPath { get; init; }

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

    private Harness Build(string token = Token, long ownerUserId = OwnerUserId, bool allowlisted = true,
        bool keepsConversation = false)
    {
        Directory.CreateDirectory(_historyDir);

        var agentOpts = Options.Create(new AgentOptions
        {
            Name = "fleet-agent1", Role = "r", WorkDir = _historyDir, Provider = "claude",
        });
        var telegramOpts = Options.Create(new TelegramOptions
        {
            AllowedUserIds = allowlisted ? [ownerUserId] : [],
        });
        var clientOpts = Options.Create(new ClientChannelOptions
        {
            OwnerPrincipalToken = token, OwnerUserId = ownerUserId,
        });
        var rabbitOpts = Options.Create(new RabbitMqOptions());

        var executor = Substitute.For<IAgentExecutor>();
        executor.KeepsConversation.Returns(keepsConversation);
        executor
            .ExecuteAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<MessageImage>?>(),
                Arg.Any<IReadOnlyList<MessageDocument>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Yield("answer"));

        var registry = new ConversationRegistry();
        var counters = new ConversationEventCounters();
        var bus = new ConversationEventBus(registry, counters, NullLogger<ConversationEventBus>.Instance);
        var allowlist = new AllowlistHolder(telegramOpts);
        var relay = new GroupRelayService(agentOpts, rabbitOpts, NullLogger<GroupRelayService>.Instance);
        var manager = new TaskManager(agentOpts, executor, new SessionManager(),
            NullLogger<TaskManager>.Instance, injectionCounter: null, events: bus,
            telegramConfig: null, counters: counters, sink: Substitute.For<IMessageSink>());
        var prompts = new PromptAssembler(executor);
        var commands = new CommandDispatcher(manager, executor, agentOpts, NullLogger<CommandDispatcher>.Instance, sink: Substitute.For<IMessageSink>());
        var groupBehavior = new GroupBehavior(agentOpts, telegramOpts, allowlist, executor, relay,
            manager, commands, prompts, NullLogger<GroupBehavior>.Instance);
        var binder = new PrincipalBinder(clientOpts, agentOpts, allowlist);

        var intake = new ConversationIntake(registry, binder, manager, groupBehavior, bus,
            NullLogger<ConversationIntake>.Instance,
            Options.Create(new ConversationsOptions { PrimaryHumanPrincipalId = "owner" }));

        return new Harness
        {
            Intake = intake, Bus = bus, Registry = registry, GroupBehavior = groupBehavior,
            Commands = commands, Executor = executor,
            HistoryPath = Path.Combine(_historyDir, ".fleet", "chat-history.json"),
        };
    }

    /// <summary>
    /// StartTask returns as soon as dispatch decides; TurnRun.RunAsync runs fire-and-forget, so the
    /// executor has not necessarily been called yet when SubmitAsync returns.
    /// </summary>
    private static async Task<string> WaitForPromptAsync(Harness harness)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var call = harness.Executor.ReceivedCalls()
                .FirstOrDefault(c => c.GetMethodInfo().Name == nameof(IAgentExecutor.ExecuteAsync));
            if (call is not null)
                return (string)call.GetArguments()[0]!;
            await Task.Delay(10, cts.Token);
        }
    }

    private static async IAsyncEnumerable<AgentProgress> Yield(string result)
    {
        yield return new AgentProgress { Summary = "r", EventType = "result", FinalResult = result };
        await Task.CompletedTask;
    }

    private static ConversationOpenPayload OpenPayload(
        string value = Token, string scheme = PrincipalBinding.LegacyOwnerScheme,
        PrincipalRole role = PrincipalRole.Owner, string channelId = ClientChannel) => new()
    {
        ChannelId = channelId,
        PrincipalBinding = new PrincipalBinding { Scheme = scheme, Value = value },
        Role = role,
    };

    // ── AC42: open and its rejections ─────────────────────────────────────────

    [Fact]
    public void Open_SucceedsWithAValidBinding()
    {
        var harness = Build();

        var result = harness.Intake.Open(OpenPayload());

        Assert.True(result.Success);
        Assert.True(ConversationRegistry.IsReservedKey(result.RuntimeKey));
        Assert.StartsWith("p_", result.PrincipalId);
    }

    /// <summary>AC42: a rejected open must create NO registry entry.</summary>
    [Theory]
    [InlineData("wrong-token", PrincipalBinding.LegacyOwnerScheme, PrincipalRole.Owner)]
    [InlineData(Token, "device", PrincipalRole.Owner)]
    public void Open_RejectedBinding_CreatesNoRegistryEntry(string value, string scheme, PrincipalRole role)
    {
        var harness = Build();

        var result = harness.Intake.Open(OpenPayload(value, scheme, role));

        Assert.False(result.Success);
        Assert.Equal(ProtocolErrorCode.Unauthorized, result.Error);
        Assert.Equal(0, result.RuntimeKey);
        Assert.Null(harness.Registry.Lookup(ConversationRegistry.ReservedBandStart));
    }

    [Fact]
    public void Open_WithNonOwnerRole_IsRejectedAsUnsupportedRole()
    {
        var harness = Build();

        var result = harness.Intake.Open(OpenPayload(role: PrincipalRole.Member));

        Assert.False(result.Success);
        Assert.Equal(ProtocolErrorCode.UnsupportedRole, result.Error);
    }

    [Fact]
    public void Open_WithAnEmptyToken_IsRejected()
    {
        var harness = Build(token: "");

        Assert.False(harness.Intake.Open(OpenPayload()).Success);
    }

    [Fact]
    public void Open_WithADeAllowlistedOwner_IsRejected()
    {
        var harness = Build(allowlisted: false);

        Assert.False(harness.Intake.Open(OpenPayload()).Success);
    }

    /// <summary>
    /// A client must not be able to claim a runtime-owned channel — that would be asking to be
    /// routed through the bot client.
    /// </summary>
    [Theory]
    [InlineData("telegram")]
    [InlineData("relay")]
    public void Open_ClaimingARuntimeOwnedChannel_IsRejected(string channelId)
    {
        var harness = Build();

        Assert.False(harness.Intake.Open(OpenPayload(channelId: channelId)).Success);
    }

    // ── AC31: prompt assembly ─────────────────────────────────────────────────

    /// <summary>
    /// AC31. A client prompt must carry the channel anchor, never a Telegram DM anchor, and must
    /// not fabricate a [telegram_message_id:] tag or a reply block.
    /// </summary>
    [Fact]
    public async Task ClientSubmission_ProducesAChannelAnchorAndNoTelegramTags()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        await harness.Intake.SubmitAsync(open.RuntimeKey, "hello there", replyToEventId: "e_123");

        var prompt = await WaitForPromptAsync(harness);

        Assert.Contains($"[channel: {ClientChannel} conversation={open.ConversationId}]", prompt);
        Assert.DoesNotContain("[channel: dm", prompt);
        Assert.DoesNotContain("telegram_message_id", prompt);
        // replyToEventId is an EVENT id, not text. The agent cannot turn one into words, so an id
        // that arrives without the chat service's quote puts nothing about a reply in the prompt.
        Assert.DoesNotContain("replying to", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hello there", prompt);
    }

    /// <summary>
    /// #831. Dictated words reach the model with the marker a Telegram voice message gets, ahead of
    /// the words, so a mis-heard name or command is treated as one; typed words never carry it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADictatedSubmission_CarriesTheVoiceTranscriptionMarker_ATypedOneDoesNot(bool transcribed)
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        await harness.Intake.SubmitAsync(open.RuntimeKey, "restart agent one", transcribed: transcribed);

        var prompt = await WaitForPromptAsync(harness);
        if (transcribed)
            Assert.Contains($"{PromptAssembler.VoiceTranscriptionMarker}\nrestart agent one", prompt);
        else
            Assert.DoesNotContain("voice_transcription", prompt);
    }

    // ── files that are not pictures ───────────────────────────────────────────

    /// <summary>
    /// A file reaches the model as a line naming where the agent's tools can open it, after the
    /// person's words, in the words the Telegram path uses; a message that was only a file is that
    /// line alone.
    /// </summary>
    [Theory]
    [InlineData("summarise this", "summarise this\n[document attachment: /workspace/attachments/conv-A.pdf]\n[file attachment: /workspace/attachments/conv-B.csv]")]
    [InlineData("", "[document attachment: /workspace/attachments/conv-A.pdf]\n[file attachment: /workspace/attachments/conv-B.csv]")]
    public async Task Files_ReachThePromptAsPathsTheAgentMayOpen(string text, string expected)
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        await harness.Intake.SubmitAsync(open.RuntimeKey, text, documents:
        [
            new MessageDocument("A", "application/pdf", 10, null) { FilePath = "/workspace/attachments/conv-A.pdf" },
            new MessageDocument("B", "application/octet-stream", 10, null) { FilePath = "/workspace/attachments/conv-B.csv" },
        ]);

        var prompt = await WaitForPromptAsync(harness);
        Assert.Contains(expected, prompt);
    }

    // ── replies ───────────────────────────────────────────────────────────────

    /// <summary>
    /// A reply reaches the model as the person's words after a line saying what they answer, with
    /// the start of that message quoted line by line — so nothing in the quotation can be read as
    /// the beginning of the new message.
    /// </summary>
    [Fact]
    public async Task AReply_PutsWhatItAnswersAheadOfThePersonsWords_QuotedLineByLine()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        await harness.Intake.SubmitAsync(open.RuntimeKey, "yes, do that", replyToEventId: "e_123",
            replyQuote: new ConversationIntake.ReplyQuote(FromUser: false, Text: "I can turn each row into a card.\nWant a PR?", Truncated: false));

        var prompt = await WaitForPromptAsync(harness);

        Assert.Contains(
            "[The user is replying to an earlier message of yours in this chat:]\n> I can turn each row into a card.\n> Want a PR?\n\nyes, do that",
            prompt);
        Assert.DoesNotContain("telegram_message_id", prompt);
        Assert.DoesNotContain("reply_to_message_id", prompt);
    }

    [Fact]
    public void AReplyQuote_SaysWhoseMessageItWas_MarksACut_AndBoundsWhatItRepeats()
    {
        Assert.Equal("plain", ConversationIntake.WithReplyQuote("plain", null));

        Assert.StartsWith(
            "[The user is replying to an earlier message of their own in this chat:]\n> the first one […]\n\n",
            ConversationIntake.WithReplyQuote("again", new ConversationIntake.ReplyQuote(true, "the first one", Truncated: true)));

        // A message that was pictures only has no words to quote, and says so.
        Assert.Equal(
            "[The user is replying to an earlier message of their own in this chat, which had no text.]\n\nthis one",
            ConversationIntake.WithReplyQuote("this one", new ConversationIntake.ReplyQuote(true, "  ", false)));

        // Bounded here as well as at the chat service: a pointer, not a second copy.
        var longQuote = ConversationIntake.WithReplyQuote(
            "ok", new ConversationIntake.ReplyQuote(false, new string('x', ProtocolLimits.MaxReplyQuoteChars * 3), false));
        Assert.Contains("> " + new string('x', ProtocolLimits.MaxReplyQuoteChars) + " […]\n\nok", longQuote);
        Assert.DoesNotContain(new string('x', ProtocolLimits.MaxReplyQuoteChars + 1), longQuote);

        // Every line of the quotation is marked, whatever line endings it came with.
        Assert.Contains("> a\n> b\n> c\n\n", ConversationIntake.WithReplyQuote("ok", new ConversationIntake.ReplyQuote(false, "a\r\nb\rc", false)));
    }

    // ── AC47 / Constraint 8: the command surface stays unreachable ─────────────

    /// <summary>
    /// AC47. The command surface includes a global kill switch (/stop) and a raw executor
    /// passthrough (/run). Neither may become reachable from a channel that cannot authenticate
    /// its caller, so slash-prefixed text is conversation content, verbatim.
    /// </summary>
    [Theory]
    [InlineData("/stop")]
    [InlineData("/run rm -rf /")]
    [InlineData("/reset")]
    [InlineData("/new")]
    [InlineData("/status")]
    public async Task SlashPrefixedText_IsPassedThroughAsContentAndNeverDispatched(string text)
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        var outcome = await harness.Intake.SubmitAsync(open.RuntimeKey, text);

        // The text reached the EXECUTOR as ordinary content rather than being interpreted.
        Assert.Equal(TaskDispatchOutcome.Ran, outcome);
        Assert.Contains(text, await WaitForPromptAsync(harness));
    }

    /// <summary>
    /// The structural half of Constraint 8, and the stronger one: the intake has no
    /// CommandDispatcher dependency at all, so no client path CAN reach the command surface.
    /// A behavioural "was never called" assertion would only prove it did not happen this time;
    /// this proves it cannot be wired up without changing the constructor.
    /// </summary>
    [Fact]
    public void Intake_HasNoCommandDispatcherDependency()
    {
        var parameterTypes = typeof(ConversationIntake)
            .GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .ToList();

        Assert.DoesNotContain(typeof(CommandDispatcher), parameterTypes);
        Assert.DoesNotContain(typeof(MessageRouter), parameterTypes);
    }

    // ── AC46 / Constraint 9: attachments ──────────────────────────────────────

    /// <summary>
    /// AC46, as amended by #308: attachments no longer make a submission a refusal at this seam.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Before #308 every attachment array was rejected outright. The bytes now travel as
    /// <c>images</c>, and an attachment that could not be fetched is reported as a
    /// <c>turn.notice</c> by the caller rather than refused here — AC-29 requires the turn to run on
    /// its text either way, and a refusal would be a lie about a submission the service already made
    /// durable.
    /// </para>
    /// <para>
    /// The all-attachments-failed path is exercised where it actually occurs, in
    /// <c>ConversationSouthConsumerTests</c>, against a real command envelope. A test here would
    /// have to call this method in a shape no production caller produces.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task SubmissionWithNoImages_Proceeds()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        var outcome = await harness.Intake.SubmitAsync(open.RuntimeKey, "hello", images: []);

        Assert.Equal(TaskDispatchOutcome.Ran, outcome);
    }

    /// <summary>
    /// #308: a submission whose attachments WERE fetched reaches the executor, and the bytes travel
    /// through the <c>images</c> parameter every provider is already wired for.
    /// </summary>
    /// <remarks>
    /// This is the assertion that makes "no executor changes" true rather than asserted: the image
    /// arrives on the same argument a Telegram photo does, so the Claude content-block path, the
    /// Codex <c>local_image</c> path and the Gemini <c>@path</c> resolver all pick it up unmodified.
    /// </remarks>
    [Fact]
    public async Task SubmissionWithFetchedBytes_ReachesTheExecutorAsAnImage()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        var image = new MessageImage([1, 2, 3], "image/png") { FilePath = "/workspace/attachments/x.png" };

        var outcome = await harness.Intake.SubmitAsync(
            open.RuntimeKey, "what is this?", images: [image]);

        Assert.Equal(TaskDispatchOutcome.Ran, outcome);

        await WaitForPromptAsync(harness);

        var call = harness.Executor.ReceivedCalls()
            .First(c => c.GetMethodInfo().Name == nameof(IAgentExecutor.ExecuteAsync));

        var images = call.GetArguments()
            .OfType<IReadOnlyList<MessageImage>>()
            .SingleOrDefault();

        Assert.NotNull(images);
        Assert.Same(image, Assert.Single(images!));
    }

    /// <summary>
    /// #308 AC-29: an image that could not be fetched becomes a notice naming a COUNT — never a
    /// path, never an id, never a transport reason.
    /// </summary>
    /// <remarks>
    /// The turn is not the subject here; the notice is. An image must never abandon a turn, and it
    /// must equally never be dropped in silence, because a silent drop produces an answer that reads
    /// as though no image was sent.
    /// </remarks>
    [Fact]
    public void AnUnavailableAttachment_PublishesANoticeCarryingNoIdentifier()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        harness.Intake.PublishAttachmentNotice(open.RuntimeKey, unavailable: 2);

        var notice = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.TurnNotice);
        var text = notice.PayloadAs<TurnNoticePayload>()!.Text;

        Assert.Contains("2 files", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/", text, StringComparison.Ordinal);
        Assert.DoesNotContain("attachment_", text, StringComparison.Ordinal);
    }

    /// <summary>Nothing unavailable is nothing to say.</summary>
    [Fact]
    public void AnAttachmentNoticeForZeroUnavailable_PublishesNothing()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        harness.Intake.PublishAttachmentNotice(open.RuntimeKey, unavailable: 0);

        Assert.Empty(harness.Drain());
    }

    // ── AC54: inbound bound ───────────────────────────────────────────────────

    [Fact]
    public async Task OversizeInboundText_IsRejectedAsPayloadTooLarge()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        var outcome = await harness.Intake.SubmitAsync(
            open.RuntimeKey, new string('a', ProtocolLimits.MaxInboundTextBytes + 1));

        Assert.Null(outcome);
        var rejected = Assert.Single(harness.Drain(), e => e.Kind == ConversationEventKind.ProtocolRejected);
        Assert.Equal(ProtocolErrorCode.PayloadTooLarge, rejected.PayloadAs<ProtocolRejectedPayload>()!.Code);
    }

    [Fact]
    public async Task InboundTextExactlyAtTheBound_IsAccepted()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        var outcome = await harness.Intake.SubmitAsync(
            open.RuntimeKey, new string('a', ProtocolLimits.MaxInboundTextBytes));

        Assert.Equal(TaskDispatchOutcome.Ran, outcome);
    }

    /// <summary>
    /// A submission against a key that was never opened creates no turn.
    ///
    /// Note what CANNOT happen here: the rejection event itself has nowhere to go, because the
    /// conversation is exactly the thing that is not registered, so there is no owning channel to
    /// route it to. The bus drops it and counts it rather than inventing a destination. A client
    /// learns about this from its own open failing, not from an event on a conversation it never
    /// successfully opened.
    /// </summary>
    [Fact]
    public async Task SubmissionToAnUnknownConversation_CreatesNoTurn()
    {
        var harness = Build();

        var outcome = await harness.Intake.SubmitAsync(ConversationRegistry.ReservedBandStart + 999, "hi");

        Assert.Null(outcome);
        Assert.Empty(harness.Drain());
        Assert.Empty(harness.Executor.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAgentExecutor.ExecuteAsync)));
    }

    // ── AC48: cancel acknowledgement ──────────────────────────────────────────

    /// <summary>
    /// AC48. When nothing was running, no turn.canceled follows and the ack is the whole story —
    /// which is exactly why hadRunningTask is on the wire rather than left for the client to infer
    /// from a timeout.
    /// </summary>
    [Fact]
    public async Task CancelWithNoRunningTask_AcksWithHadRunningTaskFalseAndNoTurnCanceled()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());

        var hadRunning = await harness.Intake.CancelAsync(open.RuntimeKey, CancelScope.Current);

        Assert.False(hadRunning);
        var events = harness.Drain();
        var ack = Assert.Single(events, e => e.Kind == ConversationEventKind.ControlAck);
        var payload = ack.PayloadAs<ControlAckPayload>()!;
        Assert.True(payload.Accepted);
        Assert.False(payload.HadRunningTask);
        Assert.DoesNotContain(events, e => e.Kind == ConversationEventKind.TurnCanceled);
    }

    // ── AC32 / Constraint 25: client text never reaches disk ──────────────────

    /// <summary>
    /// A dashboard or phone chat is not Telegram, but its prompt comes from the same assembler and
    /// the same rule: the earlier messages of the conversation are put above the new one only for
    /// a provider that keeps no conversation. One that keeps it has them in its session.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChatPrompt_CarriesRecentHistory_OnlyForAProviderThatKeepsNoConversation(bool keepsConversation)
    {
        var harness = Build(keepsConversation: keepsConversation);
        var open = harness.Intake.Open(OpenPayload());
        harness.GroupBehavior.BufferMessage(open.RuntimeKey, "user", "an earlier chat message", replyTo: null);
        harness.GroupBehavior.BufferBotResponse(open.RuntimeKey, "an earlier answer");

        await harness.Intake.SubmitAsync(open.RuntimeKey, "the new message");

        var prompt = await WaitForPromptAsync(harness);
        Assert.Contains("the new message", prompt);
        Assert.Equal(!keepsConversation, prompt.Contains("[Recent conversation]", StringComparison.Ordinal));
        Assert.Equal(!keepsConversation, prompt.Contains("an earlier chat message", StringComparison.Ordinal));
        Assert.Equal(!keepsConversation, prompt.Contains("an earlier answer", StringComparison.Ordinal));
    }

    /// <summary>
    /// AC32 and Constraint 25: client text never reaches disk. It once took a filter in the save
    /// path to guarantee that, because every completion rewrote the chat history file. No agent
    /// writes that file any more, so the claim is now simply that it does not exist.
    /// </summary>
    [Fact]
    public async Task ClientText_IsNeverWrittenToTheOnDiskHistory()
    {
        var harness = Build();
        var open = harness.Intake.Open(OpenPayload());
        const string secretish = "my private client message";

        await harness.Intake.SubmitAsync(open.RuntimeKey, secretish);

        // The path the completion handler uses.
        harness.GroupBehavior.BufferBotResponse(open.RuntimeKey, "the reply");

        Assert.False(File.Exists(harness.HistoryPath));
        Assert.Contains(harness.GroupBehavior.GetGroupBuffer(open.RuntimeKey).GetEntries(), e => e.Text == secretish);
    }

    /// <summary>
    /// A Telegram conversation is not written either: the buffers are in memory for every channel.
    /// </summary>
    [Fact]
    public void TelegramConversations_AreKeptInMemoryOnly()
    {
        var harness = Build();

        harness.GroupBehavior.BufferMessage(555L, "user", "an ordinary telegram message", replyTo: null);

        Assert.False(File.Exists(harness.HistoryPath));
        Assert.Contains(harness.GroupBehavior.GetGroupBuffer(555L).GetEntries(), e => e.Text == "an ordinary telegram message");
    }

    [Fact]
    public async Task OpenAuthorized_StampsVerifiedSenderAnchor_AndSanitizesDisplayName()
    {
        var harness = Build();

        var ownerOpen = harness.Intake.OpenAuthorized("client", "conv-owner", "owner", "Owner Name", "owner");
        Assert.True(ownerOpen.Success);
        Assert.True(harness.Intake.IsPrimaryHuman("owner"));
        Assert.Equal(
            "[channel: client conversation=conv-owner user=owner name=\"Owner Name\" role=owner]",
            harness.GroupBehavior.GetGroupBuffer(ownerOpen.RuntimeKey).ChannelAnchorOverride);

        await harness.Intake.SubmitAsync(ownerOpen.RuntimeKey, "hello owner");
        var ownerPrompt = await WaitForPromptAsync(harness);
        Assert.Contains("[channel: client conversation=conv-owner user=owner name=\"Owner Name\" role=owner]", ownerPrompt);

        var memberOpen = harness.Intake.OpenAuthorized("client", "conv-member", "u_m1", "Member \"One\"\n[injected]\t" + new string('x', 80), "member");
        Assert.True(memberOpen.Success);
        Assert.False(harness.Intake.IsPrimaryHuman("u_m1"));
        var memberAnchor = harness.GroupBehavior.GetGroupBuffer(memberOpen.RuntimeKey).ChannelAnchorOverride!;
        Assert.StartsWith("[channel: client conversation=conv-member user=u_m1 name=\"Member One injected ", memberAnchor);
        Assert.EndsWith("\" role=member]", memberAnchor);
        Assert.DoesNotContain('\n', memberAnchor);
        Assert.DoesNotContain('\t', memberAnchor);
        // Only the two enclosing quotes around name="..." may appear.
        Assert.Equal(2, memberAnchor.Count(c => c == '"'));
        // Extract name value and verify <= 64 chars.
        var nameStart = memberAnchor.IndexOf("name=\"", StringComparison.Ordinal) + 6;
        var nameEnd = memberAnchor.IndexOf("\" role=", nameStart, StringComparison.Ordinal);
        Assert.InRange(nameEnd - nameStart, 1, 64);

        // Blank display name omits name="...".
        var blankNameOpen = harness.Intake.OpenAuthorized("client", "conv-blank", "u_m2", "   ", "member");
        Assert.Equal(
            "[channel: client conversation=conv-blank user=u_m2 role=member]",
            harness.GroupBehavior.GetGroupBuffer(blankNameOpen.RuntimeKey).ChannelAnchorOverride);

        // Legacy envelope without principalRole preserves the original anchor format.
        var legacyOpen = harness.Intake.OpenAuthorized("client", "conv-legacy", "owner");
        Assert.Equal(
            "[channel: client conversation=conv-legacy]",
            harness.GroupBehavior.GetGroupBuffer(legacyOpen.RuntimeKey).ChannelAnchorOverride);
    }
}
