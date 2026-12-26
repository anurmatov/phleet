using System.Text;
using Fleet.Contracts;
using Fleet.Orchestrator.Services;
using Fleet.WireFixtures;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// The activity feed's one writer (#876): what an agent's events, the poller's snapshots and the closed
/// runs become, how lost endings are closed, what survives a restart, and how often a page is told.
/// </summary>
public sealed class ActivityFeedServiceTests : IAsyncLifetime
{
    // A type and a phase in which SignalRegistry has a person's signal waiting.
    private const string GateType = "UweHumanInputWorkflow";
    private const string GatePhase = "request-input";

    private readonly ActivityRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _rig.DisposeAsync();

    // ── turns ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAgentsEvents_BecomeOneCard_WithItsSteps()
    {
        await _rig.ApplyAsync(
            _rig.Event("t1", 0, "started", "please look", origin: "workflow", ns: "default", workflowId: "wf-1", runId: "run-1"),
            _rig.Event("t1", 1, "message", "I will read it"),
            _rig.Event("t1", 2, "tool", "Read"));
        await _rig.ApplyAsync(_rig.Event("t1", 3, "ended", "all good", "done"));

        var card = Assert.Single(_rig.Cards());
        Assert.Equal(("turn:t1", "turn", "workflow", "agent1", "a title"), (card.ItemKey, card.Kind, card.Origin, card.Agent, card.Title));
        Assert.Equal(("done", "Read", 2, 2), (card.Status, card.LastStep, card.StepCount, card.Rev));
        Assert.Equal(("default", "wf-1", "run-1"), (card.Namespace, card.WorkflowId, card.RunId));
        Assert.Equal(_rig.Now.UtcDateTime, card.EndedAt);
        Assert.Equal([(0, "request", "please look"), (1, "message", "I will read it"), (2, "tool", "Read"), (3, "result", "all good")],
            card.Steps.OrderBy(s => s.Seq).Select(s => (s.Seq, s.Kind, s.Text)));
    }

    [Fact]
    public async Task ARetriedBatch_ChangesNothing_AndNoEventReopensAnEndedCard()
    {
        var batch = new[] { _rig.Event("t1", 0, "started", "please look"), _rig.Event("t1", 1, "tool", "Read"), _rig.Event("t1", 2, "ended", "ok", "failed") };
        await _rig.ApplyAsync(batch);

        await _rig.ApplyAsync(batch);
        await _rig.ApplyAsync(_rig.Event("t1", 2, "ended", "ok", "done"));

        var card = Assert.Single(_rig.Cards());
        Assert.Equal(("failed", 1, 3), (card.Status, card.StepCount, card.Steps.Count));
    }

    /// <summary>Half a batch is stored when its first commit was not confirmed; the retry adds the rest.</summary>
    [Fact]
    public async Task ABatchStoredInPart_IsCompleted()
    {
        var started = _rig.Event("t1", 0, "started", "please look");
        await _rig.ApplyAsync(started, _rig.Event("t1", 1, "tool", "Read"));

        await _rig.ApplyAsync(started, _rig.Event("t1", 1, "tool", "Read"), _rig.Event("t1", 2, "tool", "Edit"));

        var card = Assert.Single(_rig.Cards());
        Assert.Equal([0, 1, 2], card.Steps.Select(s => s.Seq).Order());
        Assert.Equal(("Edit", 2), (card.LastStep, card.StepCount));
    }

    [Fact]
    public async Task ACardWhoseStartWasLost_IsMadeFromItsNextEvent()
    {
        await _rig.ApplyAsync(_rig.Event("t1", 4, "tool", "Read"));

        var card = Assert.Single(_rig.Cards());
        Assert.Equal(("running", "relay", "a title", 4), (card.Status, card.Origin, card.Title, card.StepCount));
    }

    [Fact]
    public async Task AtMost500StepsAreStored_WithTheResult_AndTheCountGoesOn()
    {
        await _rig.ApplyAsync([_rig.Event("t1", 0, "started", "request"),
            .. Enumerable.Range(1, 700).Select(seq => _rig.Event("t1", seq, "tool", "Read"))]);
        await _rig.ApplyAsync(_rig.Event("t1", 701, "ended", "the result", "done"));

        var card = Assert.Single(_rig.Cards());
        Assert.Equal(700, card.StepCount);
        Assert.Equal(ActivityFeedService.MaxStoredSteps + 2, card.Steps.Count);
        Assert.Equal("the result", card.Steps.Single(s => s.Kind == "result").Text);
    }

    // ── what is accepted from the broker ─────────────────────────────────────

    [Fact]
    public async Task TheWireSample_IsAccepted_AndStored()
    {
        Assert.True(_rig.Feed.TryEnqueue("activity.agent1", WireGolden.SampleBytes("orchestrator.activity.json")));

        await RunFeedUntilStoredAsync();
        var card = _rig.Card("turn:turn-1");
        Assert.Equal(("agent1", "workflow", "Review the change", "default", "wf-1", "run-1"),
            (card.Agent, card.Origin, card.Title, card.Namespace, card.WorkflowId, card.RunId));
    }

    public static TheoryData<string, string> Refused => new()
    {
        { "activity.agent2", """{"Agent":"agent1","CardId":"t1","Seq":0,"Kind":"started","At":"2026-01-02T03:04:05+00:00","Origin":"relay"}""" },
        { "activity.agent1", """{"Agent":"agent1","CardId":"","Seq":0,"Kind":"started","At":"2026-01-02T03:04:05+00:00","Origin":"relay"}""" },
        { "activity.agent1", """{"Agent":"agent1","CardId":"t1","Seq":-1,"Kind":"started","At":"2026-01-02T03:04:05+00:00","Origin":"relay"}""" },
        { "activity.agent1", """{"Agent":"agent1","CardId":"t1","Seq":0,"Kind":"started","At":"2026-01-02T03:04:05+00:00","Origin":"elsewhere"}""" },
        { "activity.agent1", """{"Agent":"agent1","CardId":"t1","Seq":1,"Kind":"ended","At":"2026-01-02T03:04:05+00:00","Origin":"relay","Status":"running"}""" },
        { "activity.agent1", "not json" },
        { "activity.agent1", "null" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void AnEventThatIsNotTheAgentsOwn_OrNotWellFormed_IsRefused(string key, string body)
    {
        Assert.False(_rig.Feed.TryEnqueue(key, Encoding.UTF8.GetBytes(body)));
        Assert.Equal(1, _rig.Feed.Dropped);
    }

    [Fact]
    public async Task OverlongFields_AreCut_AndAnIncompleteRunIsNoRun()
    {
        var e = _rig.Event("t1", 0, "started", new string('x', 9_000), ns: "default", workflowId: "wf-1") with { Title = new string('t', 900), Sender = new string('s', 900) };
        Assert.True(_rig.Feed.TryEnqueue("activity.agent1", ActivityRig.Body(e)));

        await RunFeedUntilStoredAsync();
        var card = Assert.Single(_rig.Cards());
        Assert.Equal((300, 100, 4_000, null), (card.Title!.Length, card.Sender!.Length, card.Steps.Single().Text.Length, card.Namespace));
    }

    /// <summary>With nothing being stored, as when the database is away, the consumer is never held up.</summary>
    [Fact]
    public void AFullQueue_RefusesStepsFirst_AndNeverWaits()
    {
        var step = ActivityRig.Body(_rig.Event("t1", 1, "tool", "Read"));
        var accepted = Enumerable.Range(0, ActivityFeedService.QueueCapacity + 500).Count(_ => _rig.Feed.TryEnqueue("activity.agent1", step));

        Assert.Equal(ActivityFeedService.StepCapacity, accepted);
        Assert.True(_rig.Feed.TryEnqueue("activity.agent1", ActivityRig.Body(_rig.Event("t1", 2, "ended", null, "done"))));
    }

    [Theory]
    [InlineData("activity.agent1", true)]
    [InlineData("heartbeat.agent1", false)]
    [InlineData("activities.agent1", false)]
    public void OnlyAnActivityKey_BypassesTheHeartbeatParser(string key, bool activity) =>
        Assert.Equal(activity, HeartbeatConsumerService.IsActivityKey(key));

    // ── lost endings ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ANewTurn_ClosesTheOneBefore_AsUnknown_AndALateEndingReplacesThat()
    {
        await _rig.ApplyAsync(_rig.Event("t1", 0, "started"), _rig.Event("other", 0, "started", agent: "agent2"));

        await _rig.ApplyAsync(_rig.Event("t2", 0, "started"));
        Assert.Equal(("unknown", "running", "running"), (_rig.Card("turn:t1").Status, _rig.Card("turn:t2").Status, _rig.Card("turn:other").Status));

        // A step of the old turn does not bring it back beside the new one.
        await _rig.ApplyAsync(_rig.Event("t1", 1, "tool", "Read"));
        Assert.Equal("unknown", _rig.Card("turn:t1").Status);

        await _rig.ApplyAsync(_rig.Event("t1", 2, "ended", "late", "done"));
        Assert.Equal(("done", "running"), (_rig.Card("turn:t1").Status, _rig.Card("turn:t2").Status));
    }

    [Fact]
    public async Task AKilledAgent_ClosesItsTurnWithinSixMinutes_AndABusyOneRunsForAnHour()
    {
        Enqueue(_rig.Event("t1", 0, "started"), _rig.Event("t2", 0, "started", agent: "agent2"));
        _rig.Heartbeat("busy");
        _rig.Heartbeat("busy", "agent2");

        // agent1 is killed now; agent2 goes on without a single event.
        for (var second = 0; second < 3600; second += 15)
        {
            _rig.Time.Advance(TimeSpan.FromSeconds(15));
            if (second % 30 == 0) _rig.Heartbeat("busy", "agent2");
            await _rig.Feed.CloseLostTurnsAsync(CancellationToken.None);
            if (second + 15 == 285) Assert.Equal("running", _rig.Card("turn:t1").Status);
            if (second + 15 == 360) Assert.Equal("unknown", _rig.Card("turn:t1").Status);
        }
        Assert.Equal("running", _rig.Card("turn:t2").Status);
    }

    [Fact]
    public async Task AnAgentIdleForAMinute_HasNoOpenTurn()
    {
        Enqueue(_rig.Event("t1", 0, "started"));

        for (var i = 0; i <= 4; i++)
        {
            Assert.Equal("running", _rig.Card("turn:t1").Status);
            _rig.Time.Advance(TimeSpan.FromSeconds(15));
            _rig.Heartbeat("idle");
            await _rig.Feed.CloseLostTurnsAsync(CancellationToken.None);
        }
        Assert.Equal("unknown", _rig.Card("turn:t1").Status);
    }

    [Fact]
    public async Task SilenceCountsFromThisProcessesStart_AndALaterStepBringsTheCardBack()
    {
        await _rig.ApplyAsync(_rig.Event("t1", 0, "started"));
        _rig.Time.Advance(TimeSpan.FromHours(1));
        _rig.Restart();

        await _rig.Feed.CloseLostTurnsAsync(CancellationToken.None);
        Assert.Equal("running", _rig.Card("turn:t1").Status);

        _rig.Time.Advance(ActivityFeedService.SilenceLimit);
        await _rig.Feed.CloseLostTurnsAsync(CancellationToken.None);
        Assert.Equal("unknown", _rig.Card("turn:t1").Status);

        await _rig.ApplyAsync(_rig.Event("t1", 1, "tool", "Read"));
        Assert.Equal(("running", null), (_rig.Card("turn:t1").Status, _rig.Card("turn:t1").EndedAt));
    }

    // ── workflow runs ────────────────────────────────────────────────────────

    [Fact]
    public async Task ARun_IsOneCard_WithAStepPerPhase_WaitingForAPerson_AndItsOutcome()
    {
        var statuses = new List<string>();
        foreach (var phase in new[] { "implementing", GatePhase, "merging", "merging" })
        {
            await _rig.PollAsync(_rig.Run("run-1", phase: phase, type: GateType));
            statuses.Add(Assert.Single(_rig.Cards()).Status);
        }
        var closedAt = _rig.Now.AddMinutes(5);
        _rig.Closed = (_, _) => [_rig.Run("run-1", "Failed", "merging", type: GateType, closed: closedAt)];
        await _rig.PollAsync();

        Assert.Equal(["running", "waiting", "running", "running"], statuses);
        var card = Assert.Single(_rig.Cards());
        Assert.Equal(("run:default:run-1", "run", "workflow", null, "failed"), (card.ItemKey, card.Kind, card.Origin, card.Agent, card.Status));
        Assert.Equal(closedAt.UtcDateTime, card.EndedAt);
        Assert.Equal([(1, "phase", "implementing"), (2, "phase", GatePhase), (3, "phase", "merging")],
            card.Steps.OrderBy(s => s.Seq).Select(s => (s.Seq, s.Kind, s.Text)));
    }

    [Theory]
    [InlineData("Completed", "done")]
    [InlineData("ContinuedAsNew", "done")]
    [InlineData("Failed", "failed")]
    [InlineData("TimedOut", "failed")]
    [InlineData("Canceled", "canceled")]
    [InlineData("Terminated", "canceled")]
    public async Task ATemporalOutcome_HasItsStatus(string temporal, string status)
    {
        _rig.Closed = (_, _) => [_rig.Run("run-1", temporal, closed: _rig.Now)];

        await _rig.PollAsync();

        Assert.Equal(status, Assert.Single(_rig.Cards()).Status);
    }

    [Fact]
    public async Task TheSameWorkflowIdInTwoNamespaces_IsTwoRuns()
    {
        await _rig.PollAsync(["default", "other"], _rig.Run("run-1"), _rig.Run("run-2", ns: "other"));

        Assert.Equal(["run:default:run-1", "run:other:run-2"], _rig.Cards().Select(c => c.ItemKey));
    }

    /// <summary>
    /// More than one page of runs opened and closed while the orchestrator was down, and the first two
    /// passes after it fail: Temporal once, then the database half-way.
    /// </summary>
    [Fact]
    public async Task RunsClosedDuringDowntime_AreEachRecordedOnce_ThoughTheFirstPassesFail()
    {
        _rig.Closed = (_, _) => [_rig.Run("before", "Completed", closed: _rig.Now)];
        await _rig.PollAsync();
        var mark = _rig.Now;
        _rig.Time.Advance(TimeSpan.FromHours(2));
        _rig.Restart();

        var asked = new List<DateTimeOffset>();
        var runs = Enumerable.Range(0, 500)
            .Select(i => _rig.Run($"run-{i}", i % 2 == 0 ? "Completed" : "Failed", closed: mark.AddSeconds(10 * i))).Reverse().ToList();
        _rig.Closed = (_, since) =>
        {
            asked.Add(since);
            return asked.Count == 1 ? throw new InvalidOperationException("the second page is not available") : runs;
        };

        await _rig.PollAsync();
        Assert.Single(_rig.Cards());

        _rig.FailSave = saves => saves == 1;
        await _rig.PollAsync();
        Assert.InRange(_rig.Cards().Count, 2, 500);

        await _rig.PollAsync();
        var cards = _rig.Cards();
        Assert.Equal(501, cards.Count);
        Assert.Equal(501, cards.Select(c => c.ItemKey).Distinct().Count());
        Assert.All(runs, run => Assert.Equal(run.Status == "Completed" ? "done" : "failed", cards.Single(c => c.RunId == run.RunId).Status));
        // Oldest close first, so the feed's order is the order they ended in.
        Assert.Equal(cards.Select(c => c.EndedAt), cards.Select(c => c.EndedAt).Order());

        // Read from the cards after the restart, and moved only by what was written.
        Assert.Equal(mark - ActivityFeedService.ClosedRunOverlap, asked[0]);
        Assert.Equal(asked[0], asked[1]);
        Assert.True(asked[2] > asked[1]);
    }

    [Fact]
    public async Task WithoutAnyCard_TheFirstQueryLooksBack14Days()
    {
        DateTimeOffset? asked = null;
        _rig.Closed = (_, since) => { asked = since; return []; };

        await _rig.PollAsync();

        Assert.Equal(_rig.Now - ActivityFeedService.Retention - ActivityFeedService.ClosedRunOverlap, asked);
    }

    [Fact]
    public async Task AMissingRun_IsGivenUpAfterTenMinutes_OnlyWhereThePollerLooked_AndItsRealOutcomeReplacesThat()
    {
        await _rig.PollAsync(["default", "other"], _rig.Run("run-1"), _rig.Run("run-2", ns: "other"), _rig.Run("run-3", ns: "failing"));
        _rig.Closed = (ns, _) => ns == "failing" ? throw new InvalidOperationException("query failed") : [];

        for (var minute = 0; minute <= 10; minute++)
        {
            await _rig.PollAsync(["default", "failing"]);
            if (minute < 10) Assert.Equal("running", _rig.Card("run:default:run-1").Status);
            _rig.Time.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Equal(("unknown", "running", "running"),
            (_rig.Card("run:default:run-1").Status, _rig.Card("run:other:run-2").Status, _rig.Card("run:failing:run-3").Status));

        var closedAt = _rig.Now.AddMinutes(-9);
        _rig.Closed = (_, _) => [_rig.Run("run-1", "Completed", closed: closedAt)];
        await _rig.PollAsync();
        Assert.Equal(("done", closedAt.UtcDateTime), (_rig.Card("run:default:run-1").Status, _rig.Card("run:default:run-1").EndedAt));
    }

    // ── retention ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ACardThatEnded15DaysAgo_IsDeletedWithItsSteps_AndAnOpenOneStays()
    {
        await _rig.ApplyAsync(_rig.Event("old", 0, "started", "request"), _rig.Event("old", 1, "ended", "result", "done"));
        await _rig.PollAsync(_rig.Run("waiting", phase: GatePhase, type: GateType));
        _rig.Time.Advance(TimeSpan.FromDays(13));
        await _rig.ApplyAsync(_rig.Event("newer", 0, "started", "request"), _rig.Event("newer", 1, "ended", "result", "done"));
        _rig.Time.Advance(TimeSpan.FromDays(2));

        await _rig.Feed.PruneAsync(CancellationToken.None);

        Assert.Equal(["run:default:waiting", "turn:newer"], _rig.Cards().Select(c => c.ItemKey));
        Assert.Equal(3, _rig.Read(db => db.ActivitySteps.Count()));
    }

    // ── frames ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task AHundredToolsInFiveSeconds_AreAtMostSixFrames_AndAStatusGoesOutAtOnce()
    {
        await _rig.ApplyAsync(_rig.Event("t1", 0, "started", "request"));
        var page = _rig.Feed.Subscribe();

        for (var seq = 1; seq <= 100; seq++)
        {
            await _rig.ApplyAsync(_rig.Event("t1", seq, "tool", $"Tool{seq}"));
            _rig.Time.Advance(TimeSpan.FromMilliseconds(50));
            _rig.Feed.FlushFrames();
        }
        var steps = ActivityRig.Frames(page);
        Assert.InRange(steps.Count, 5, 6);

        await _rig.ApplyAsync(_rig.Event("t1", 101, "tool", "Last"), _rig.Event("t1", 102, "ended", "the result", "done"));
        var ended = Assert.Single(ActivityRig.Frames(page));
        Assert.Equal(("done", "Last", 101), (ended.Status, ended.LastStep, ended.StepCount));

        // Nothing older follows it, and every frame is newer than the one before.
        _rig.Time.Advance(TimeSpan.FromSeconds(5));
        _rig.Feed.FlushFrames();
        Assert.Empty(ActivityRig.Frames(page));
        Assert.Equal(steps.Append(ended).Select(f => f.Rev).Order().Distinct(), steps.Append(ended).Select(f => f.Rev));
    }

    [Fact]
    public async Task ACardsFrame_CarriesNoStepText()
    {
        var page = _rig.Feed.Subscribe();

        await _rig.ApplyAsync(_rig.Event("t1", 0, "started", "request-text"), _rig.Event("t1", 1, "message", "message-text"),
            _rig.Event("t1", 2, "ended", "result-text", "done"));

        Assert.True(page.Reader.TryRead(out var frame));
        var json = Encoding.UTF8.GetString(frame);
        Assert.DoesNotContain("-text", json);
        Assert.DoesNotContain("itemKey", json);
    }

    [Fact]
    public async Task EachToolResultAndPhase_IsAFrameOnce_AfterItsCard_AndARequestOrAMessageIsNone()
    {
        var page = _rig.Feed.Subscribe();
        AgentActivityEvent[] batch =
        [
            _rig.Event("t1", 0, "started", "request-text"), _rig.Event("t1", 1, "message", "message-text"),
            _rig.Event("t1", 2, "tool", "Read"), _rig.Event("t1", 3, "tool", "Bash"),
        ];
        await _rig.ApplyAsync(batch);

        var frames = ActivityRig.AllFrames(page);
        Assert.IsType<ActivityCard>(frames[0]);
        Assert.Equal([(2, "tool", "Read", "running"), (3, "tool", "Bash", "running")],
            frames.Skip(1).Cast<ActivityStreamEntry>().Select(s => (s.Seq, s.Kind, s.Text, s.Status)));

        // Stored again, as after a commit nobody confirmed: nothing new was written, so nothing is said.
        await _rig.ApplyAsync(batch);
        Assert.Empty(ActivityRig.AllFrames(page).OfType<ActivityStreamEntry>());

        await _rig.ApplyAsync(_rig.Event("t1", 4, "ended", "the result", "done"));
        await _rig.PollAsync(_rig.Run("run-1", phase: "Review"));
        var steps = ActivityRig.AllFrames(page).OfType<ActivityStreamEntry>().ToList();
        Assert.Equal([("turn", "result", "the result", "done", "agent1"), ("run", "phase", "Review", "running", null)],
            steps.Select(s => (s.ItemKind, s.Kind, s.Text, s.Status, s.Agent)));
        Assert.Equal((ActivityRig.Namespace, "wf-1", "run-1"), (steps[1].Namespace, steps[1].WorkflowId, steps[1].RunId));
    }

    [Fact]
    public async Task AStepThatWasNotStored_IsNoFrame()
    {
        await _rig.ApplyAsync(_rig.Event("t1", 0, "started"));
        var page = _rig.Feed.Subscribe();
        _rig.FailSave = _ => true;

        await Assert.ThrowsAnyAsync<Exception>(() => _rig.ApplyAsync(_rig.Event("t1", 1, "tool", "Read")));

        Assert.Empty(ActivityRig.AllFrames(page));
    }

    [Fact]
    public async Task APageThatStoppedReadingSteps_IsLetGo()
    {
        var stuck = _rig.Feed.Subscribe();
        for (var i = 0; i < ActivityFeedService.SubscriberCapacity / 400 + 1; i++)
            await _rig.ApplyAsync([.. Enumerable.Range(1, 400).Select(n => _rig.Event($"t{i}", n, "tool", "Read"))]);

        ActivityRig.AllFrames(stuck);
        Assert.True(stuck.Reader.Completion.IsCompleted);
    }

    [Fact]
    public async Task APageThatStoppedReading_IsLetGo_AndHoldsNobodyUp()
    {
        var stuck = _rig.Feed.Subscribe();
        for (var i = 0; i < ActivityFeedService.SubscriberCapacity / 100 + 1; i++)
            await _rig.ApplyAsync([.. Enumerable.Range(0, 100).Select(n => _rig.Event($"t{i}-{n}", 0, "started", agent: $"agent{n}"))]);

        var reading = _rig.Feed.Subscribe();
        await _rig.ApplyAsync(_rig.Event("last", 0, "started", agent: "agent-x"));

        Assert.Single(ActivityRig.Frames(reading));
        ActivityRig.Frames(stuck);
        Assert.True(stuck.Reader.Completion.IsCompleted);
    }

    // ── private chat turns (#904) ────────────────────────────────────────────

    [Theory]
    [InlineData(AgentActivityOrigin.Chat, "user1", "agent1 → user1")]
    [InlineData(AgentActivityOrigin.Chat, null, "agent1 → chat")]
    [InlineData(AgentActivityOrigin.Telegram, "Sample Owner", "agent1 → Sample Owner")]
    [InlineData(AgentActivityOrigin.Telegram, null, "agent1 → chat")]
    public async Task PrivateChatTurns_StripMessageText_AndEmitCompactSummaryStepOnDoneOrFailed(
        string origin, string? sender, string expectedSummary)
    {
        var page = _rig.Feed.Subscribe();
        // Even if an older agent sends Title / request / message / reply text, none is stored.
        await _rig.ApplyAsync(
            _rig.Event("p1", 0, "started", "secret prompt", origin: origin) with { Sender = sender, Title = "secret title" },
            _rig.Event("p1", 1, "message", "secret narration", origin: origin) with { Sender = sender },
            _rig.Event("p1", 2, "notice", "secret notice", origin: origin) with { Sender = sender },
            _rig.Event("p1", 3, "tool", "Read", origin: origin) with { Sender = sender },
            _rig.Event("p1", 4, "ended", "secret reply", "done", origin: origin) with { Sender = sender });

        var card = _rig.Card("turn:p1");
        Assert.Null(card.Title);
        Assert.Equal(sender, card.Sender);
        Assert.Equal([(3, "tool", "Read"), (4, "result", expectedSummary)],
            card.Steps.OrderBy(s => s.Seq).Select(s => (s.Seq, s.Kind, s.Text)));

        var frames = ActivityRig.AllFrames(page).OfType<ActivityStreamEntry>().ToList();
        Assert.Equal(2, frames.Count);
        Assert.Equal(("tool", "Read"), (frames[0].Kind, frames[0].Text));
        Assert.Equal(("result", expectedSummary, origin, "done"), (frames[1].Kind, frames[1].Text, frames[1].Origin, frames[1].Status));

        // Failed private turn emits summary with failed status and no error/message text; idle/canceled emit no result step.
        await _rig.ApplyAsync(
            _rig.Event("p2", 0, "started", origin: origin) with { Sender = sender },
            _rig.Event("p2", 1, "ended", "secret failure", "failed", origin: origin) with { Sender = sender },
            _rig.Event("p3", 0, "started", origin: origin) with { Sender = sender },
            _rig.Event("p3", 1, "ended", null, "idle", origin: origin) with { Sender = sender },
            _rig.Event("p4", 0, "started", origin: origin) with { Sender = sender },
            _rig.Event("p4", 1, "ended", null, "canceled", origin: origin) with { Sender = sender });

        var failed = _rig.Card("turn:p2");
        var failedStep = Assert.Single(failed.Steps);
        Assert.Equal(("result", expectedSummary, "failed"), (failedStep.Kind, failedStep.Text, failed.Status));
        Assert.Empty(_rig.Card("turn:p3").Steps);
        Assert.Empty(_rig.Card("turn:p4").Steps);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>Through the broker's door, which also notes when each agent was last heard, then stored.</summary>
    private void Enqueue(params AgentActivityEvent[] events)
    {
        foreach (var e in events) Assert.True(_rig.Feed.TryEnqueue($"activity.{e.Agent}", ActivityRig.Body(e)));
        _rig.ApplyAsync(events).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Waits for the frame, which is sent once the card is saved. Reading the cards meanwhile would share
    /// the feed's connection and see a card that is not committed yet, which stopping then rolls back.
    /// </summary>
    private async Task RunFeedUntilStoredAsync()
    {
        var page = _rig.Feed.Subscribe();
        await _rig.Feed.StartAsync(CancellationToken.None);
        await page.Reader.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await _rig.Feed.StopAsync(CancellationToken.None);
    }
}
