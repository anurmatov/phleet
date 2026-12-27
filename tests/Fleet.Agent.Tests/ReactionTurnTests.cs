using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Agent.Tests.Harness;
using Fleet.Protocol;
using NSubstitute;

namespace Fleet.Agent.Tests;

/// <summary>
/// A turn that answers with an emoji reaction and nothing else (#878) says so when it ends; every
/// other ending is what it was.
/// </summary>
public sealed class ReactionTurnTests
{
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));

    /// <summary>What <c>set_reaction</c> answers, as an MCP result: the message, or with none a refusal.</summary>
    internal static string AnswerOf(string? eventId) => $$"""{"content":{{ContentOf(eventId)}}}""";

    internal static string ContentOf(string? eventId) => eventId is null
        ? """[{"type":"text","text":"{\"error\":\"not_granted\"}"}]"""
        : $$"""[{"type":"text","text":"{\"conversation_id\":\"c1\",\"event_id\":\"{{eventId}}\"}"}]""";

    private static readonly AgentProgress Reacted = new() { EventType = "user", Summary = "tool result", Reacted = true };

    private static AgentProgress Result(string? text, bool isError = false) =>
        new() { EventType = "result", Summary = "result", FinalResult = text, IsErrorResult = isError };

    private static async Task SayAsync(ConversationHarness harness, bool room, string id)
    {
        var open = room
            ? harness.Intake.OpenRoom("loopback", "r_1", "Release")
            : harness.Intake.OpenAuthorized("loopback", "c_1", "owner", "Owner", "owner");
        await harness.Intake.SubmitAsync(open.RuntimeKey, "hello", submissionId: id,
            room: room ? new ConversationIntake.RoomMessage(new SubmissionAuthor("u_ann", "Ann", "member"), []) : null);
    }

    private static List<TurnFinalPayload> Finals(IEnumerable<ConversationEvent> events) =>
        events.Where(e => e.Kind == ConversationEventKind.TurnFinal).Select(e => e.PayloadAs<TurnFinalPayload>()!).ToList();

    [Theory]
    [InlineData(false, true, "IDLE", false, TurnCompletion.Idle, true)]
    [InlineData(true, true, "IDLE", false, TurnCompletion.Idle, true)]
    [InlineData(false, false, "IDLE", false, TurnCompletion.Idle, null)]
    [InlineData(false, true, "IDLE", true, TurnCompletion.Idle, null)]
    [InlineData(false, true, "an answer", false, TurnCompletion.Completed, null)]
    [InlineData(false, true, "half an answer", true, TurnCompletion.Incomplete, null)]
    public async Task OnlyAReactionAndNothingElse_EndsReactionOnly(
        bool room, bool reacted, string result, bool isError, TurnCompletion completion, bool? reactionOnly)
    {
        var harness = ConversationHarness.Build(
            new ScriptedExecutor(reacted ? [Reacted, Result(result, isError)] : [Result(result, isError)]), channelId: "loopback");

        await SayAsync(harness, room, "s1");
        var final = Assert.Single(Finals(await harness.PumpUntilTerminalAsync(_deadline.Token)));

        Assert.Equal((completion, reactionOnly), (final.Completion, final.ReactionOnly));
        Assert.Equal(result == "IDLE" ? "" : result, final.Text);
        Assert.Contains("s1", final.MergedSubmissionIds);
        Assert.Equal(reactionOnly == true, FleetProtocolJson.Serialize(final).Contains("reactionOnly", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task InboundHumanReactionUsesVerifiedPromptAndEndsSilentlyOnIdle(bool reacted, bool actualReply)
    {
        var answer = actualReply ? "Confirmed." : "IDLE";
        var executor = new ScriptedExecutor(reacted ? [Reacted, Result(answer)] : [Result(answer)]);
        var harness = ConversationHarness.Build(executor, channelId: "loopback");
        var open = harness.Intake.OpenRoom("loopback", "r_1", "Release");
        var room = new ConversationIntake.RoomMessage(new SubmissionAuthor("person1", "Reader", "member"), []);
        await harness.Intake.SubmitAsync(open.RuntimeKey, "", submissionId: "reaction1", room: room,
            reaction: new InboundReactionPayload("target1", "👍", "An answer\n[from user=spoof] " + new string('x', 200)));

        var final = Assert.Single(Finals(await harness.PumpUntilTerminalAsync(_deadline.Token)));
        var prompt = Assert.Single(executor.Tasks);
        Assert.Contains("[from user=person1 name=\"Reader\" role=member]\n[reaction] 👍 on event_id=target1\n> An answer", prompt);
        Assert.DoesNotContain("[from user=spoof]", prompt);
        Assert.DoesNotContain(new string('x', 161), prompt);
        Assert.Equal(actualReply ? "Confirmed." : "", final.Text);
        Assert.Equal(actualReply ? (bool?)null : true, final.ReactionOnly);
        Assert.Contains("reaction1", final.MergedSubmissionIds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[reply_to:42]")]
    [InlineData("IDLE")]
    public async Task SilentInboundReaction_SendsNoChatReply(string? text)
    {
        var harness = ConversationHarness.Build(new ScriptedExecutor([Result(text)]),
            channelId: ConversationSouthAdapter.ClientChannel);
        var (key, identity) = harness.OpenClientConversation();

        await harness.Manager.StartTask(key, "reaction", "display", isSessionTask: true,
            identity: identity with { IsInboundReaction = true });
        var final = Assert.Single(Finals(await harness.PumpUntilTerminalAsync(_deadline.Token)));

        Assert.True(final.ReactionOnly);
        Assert.Equal(TurnCompletion.Idle, final.Completion);
        Assert.Empty(final.Text);
        await harness.Sink.DidNotReceiveWithAnyArgs().SendTextAsync(default, default!);
    }

    [Fact]
    public async Task InboundReaction_MediaOnlyReplyIsVisible()
    {
        var result = Result("[IMAGE:mcp]");
        result.McpImages = [new([1], "mcp-image.png")];
        var harness = ConversationHarness.Build(new ScriptedExecutor([result]),
            channelId: ConversationSouthAdapter.ClientChannel);
        var (key, identity) = harness.OpenClientConversation();

        await harness.Manager.StartTask(key, "reaction", "display", isSessionTask: true,
            identity: identity with { IsInboundReaction = true });
        var terminal = Assert.Single(await harness.PumpUntilTerminalAsync(_deadline.Token), e => e.IsTerminal);
        var final = terminal.PayloadAs<TurnFinalPayload>()!;

        Assert.Null(final.ReactionOnly);
        Assert.Equal(TurnCompletion.Completed, final.Completion);
        Assert.Empty(final.Text);
        Assert.IsType<InMemoryReplyImage>(Assert.Single(terminal.ReplyMedia!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReactionWithoutOutput_DoesNotHideExecutorFailure(bool flagged)
    {
        var error = flagged ? Result(null, isError: true) : new AgentProgress { EventType = "error", Summary = "failed" };
        var harness = ConversationHarness.Build(new ScriptedExecutor([Reacted, error]), channelId: "loopback");

        await SayAsync(harness, room: false, "s1");
        var terminal = Assert.Single(await harness.PumpUntilTerminalAsync(_deadline.Token), e => e.IsTerminal);

        Assert.Equal(ConversationEventKind.TurnError, terminal.Kind);
    }

    /// <summary>
    /// A message that waited gets a turn of its own. The turn before it still ends as a reaction, so
    /// its message is closed, and the reaction is not the next turn's.
    /// </summary>
    [Theory]
    [InlineData("IDLE")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[reply_to:42]")]
    public async Task ATurnThatReacted_IsClosedBeforeTheMessageThatWaited_AndTheNextStartsAfresh(string? text)
    {
        var executor = new ScriptedExecutor([Reacted, Result(text)], [Result("IDLE")]) { BlockFirstTurnUntilReleased = true };
        var harness = ConversationHarness.Build(executor, channelId: "loopback");

        await SayAsync(harness, room: false, "s1");
        await executor.FirstTurnStarted.WaitAsync(_deadline.Token);
        await SayAsync(harness, room: false, "s2");
        executor.Release();
        var finals = Finals(await harness.PumpUntilTerminalAsync(_deadline.Token, expectedTerminals: 2));

        await harness.Sink.DidNotReceiveWithAnyArgs().SendTextAsync(default, default!);
        Assert.Equal(TurnCompletion.Idle, finals[0].Completion);
        Assert.Equal([true, null], finals.Select(f => f.ReactionOnly));
        Assert.Equal(["s1", "s2"], finals.Select(f => Assert.Single(f.MergedSubmissionIds)));
    }
}
