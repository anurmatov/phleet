using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

/// <summary>
/// #673: mid-turn injection over ACP. The stand-in behaves as <c>agy acp</c> 1.5.28 was observed to:
/// a <c>session/prompt</c> written while another is in flight resolves the earlier one at once with
/// <c>end_turn</c> and the usage so far, the running tool call is not aborted, and the latest prompt
/// is answered when the tool finishes, reading every prompt of the turn.
/// </summary>
public sealed class GeminiAcpSteeringTests : IDisposable
{
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), $"gemini-steer-{Guid.NewGuid():N}");
    private readonly string _scriptPath;
    private readonly string _tracePath;
    private readonly ConcurrentQueue<Process> _processes = new();

    public GeminiAcpSteeringTests()
    {
        Directory.CreateDirectory(_workDir);
        _scriptPath = Path.Combine(_workDir, "fake_acp_steer.py");
        _tracePath = Path.Combine(_workDir, "trace.jsonl");
        File.WriteAllText(_scriptPath, """
            import json, os, select, sys, time

            trace_path = os.environ["FAKE_ACP_TRACE"]
            # One duration per tool, in order; the last one repeats.
            tool_seconds = [float(x) for x in os.environ.get("FAKE_ACP_TOOL_SECONDS", "0.3").split(",")]
            partial_usage = os.environ.get("FAKE_ACP_PARTIAL_USAGE", "1") == "1"
            instant_first = os.environ.get("FAKE_ACP_INSTANT_FIRST") == "1"
            fail_final = os.environ.get("FAKE_ACP_FAIL_FINAL") == "1"
            # initialize is not answered until this file exists
            hold_init = os.environ.get("FAKE_ACP_HOLD_INIT_FILE") or None
            pending_init = None

            def trace(obj):
                with open(trace_path, "a") as f:
                    f.write(json.dumps(obj) + "\n")

            def send(obj):
                sys.stdout.write(json.dumps(obj) + "\n")
                sys.stdout.flush()

            def update(upd):
                send({"jsonrpc": "2.0", "method": "session/update", "params": {"sessionId": "acp-sess-1", "update": upd}})

            active = None
            texts = []
            deadline = None
            tool = 0
            prompts_seen = 0

            def finish():
                global active, texts, deadline
                update({"sessionUpdate": "tool_call_update", "toolCallId": f"tc-{tool}", "status": "completed"})
                update({"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": "Final: " + "+".join(texts)}})
                if fail_final:
                    send({"jsonrpc": "2.0", "id": active, "error": {"code": -32001, "message": "synthetic final failure"}})
                else:
                    send({"jsonrpc": "2.0", "id": active, "result": {"stopReason": "end_turn",
                          "usage": {"inputTokens": 200, "outputTokens": 20, "totalTokens": 220}}})
                trace({"fake": "finished", "id": active})
                active, texts, deadline = None, [], None

            def handle(msg):
                global active, texts, deadline, tool, prompts_seen, pending_init
                trace(msg)
                method, rid, params = msg.get("method"), msg.get("id"), msg.get("params") or {}
                if method == "initialize":
                    if hold_init and not os.path.exists(hold_init):
                        pending_init = rid
                    else:
                        send({"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": 1, "agentCapabilities": {"loadSession": True}}})
                elif method == "session/new":
                    send({"jsonrpc": "2.0", "id": rid, "result": {"sessionId": "acp-sess-1"}})
                elif method == "session/set_config_option":
                    send({"jsonrpc": "2.0", "id": rid, "result": {}})
                elif method == "session/cancel":
                    if active is not None:
                        send({"jsonrpc": "2.0", "id": active, "result": {"stopReason": "cancelled"}})
                    active, texts, deadline = None, [], None
                elif method == "session/prompt":
                    prompts_seen += 1
                    text = params["prompt"][0]["text"].split("\n")[-1]
                    if instant_first and prompts_seen == 1:
                        update({"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": "Answer: " + text}})
                        send({"jsonrpc": "2.0", "id": rid, "result": {"stopReason": "end_turn",
                              "usage": {"inputTokens": 50, "outputTokens": 5, "totalTokens": 55}}})
                    elif active is None:
                        active, texts, tool = rid, [text], tool + 1
                        update({"sessionUpdate": "tool_call", "toolCallId": f"tc-{tool}", "status": "in_progress",
                                "name": "run_command", "args": {"CommandLine": "sleep"}})
                        deadline = time.monotonic() + tool_seconds[min(tool, len(tool_seconds)) - 1]
                        trace({"fake": "tool_started", "tool": tool})
                    else:
                        # Superseded: resolved at once; the tool keeps running.
                        result = {"stopReason": "end_turn"}
                        if partial_usage:
                            result["usage"] = {"inputTokens": 100, "outputTokens": 10, "totalTokens": 110}
                        send({"jsonrpc": "2.0", "id": active, "result": result})
                        active = rid
                        texts.append(text)

            fd = sys.stdin.fileno()
            buf = b""
            while True:
                timeout = None if deadline is None else max(0.0, deadline - time.monotonic())
                if pending_init is not None:
                    timeout = 0.05 if timeout is None else min(timeout, 0.05)
                ready, _, _ = select.select([fd], [], [], timeout)
                if pending_init is not None and os.path.exists(hold_init):
                    send({"jsonrpc": "2.0", "id": pending_init, "result": {"protocolVersion": 1}})
                    pending_init = None
                if not ready:
                    if deadline is not None and time.monotonic() >= deadline:
                        finish()
                    continue
                chunk = os.read(fd, 65536)
                if not chunk:
                    break
                buf += chunk
                while b"\n" in buf:
                    line, buf = buf.split(b"\n", 1)
                    if line.strip():
                        handle(json.loads(line))
            """);
    }

    public void Dispose()
    {
        foreach (var process in _processes)
            try { if (!process.HasExited) process.Kill(); } catch { }
        try { Directory.Delete(_workDir, recursive: true); } catch { }
    }

    private GeminiExecutor CreateExecutor(
        UsageReporter? usage = null, string toolSeconds = "0.3", bool partialUsage = true, bool instantFirst = false,
        bool failFinal = false, string? holdInitUntil = null)
    {
        var opts = Options.Create(new AgentOptions
        {
            Name = "test-gemini", Role = "developer", WorkDir = _workDir, Provider = "gemini", Model = "gemini-4-neon-high",
        });

        Process? Starter(ProcessStartInfo original)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "python3",
                WorkingDirectory = original.WorkingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(_scriptPath);
            psi.Environment["FAKE_ACP_TRACE"] = _tracePath;
            psi.Environment["FAKE_ACP_TOOL_SECONDS"] = toolSeconds;
            psi.Environment["FAKE_ACP_PARTIAL_USAGE"] = partialUsage ? "1" : "0";
            psi.Environment["FAKE_ACP_INSTANT_FIRST"] = instantFirst ? "1" : "0";
            psi.Environment["FAKE_ACP_FAIL_FINAL"] = failFinal ? "1" : "0";
            if (holdInitUntil is not null)
                psi.Environment["FAKE_ACP_HOLD_INIT_FILE"] = holdInitUntil;
            var process = Process.Start(psi)!;
            _processes.Enqueue(process);
            return process;
        }

        return new GeminiExecutor(opts, new PromptBuilder(opts, NullLogger<PromptBuilder>.Instance),
            NullLogger<GeminiExecutor>.Instance, Starter, usage);
    }

    private List<JsonElement> Trace() =>
        !File.Exists(_tracePath) ? [] : File.ReadAllLines(_tracePath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

    private List<JsonElement> Prompts() =>
        Trace().Where(m => m.TryGetProperty("method", out var method) && method.GetString() == "session/prompt").ToList();

    private int FakeMarks(string mark) =>
        Trace().Count(m => m.TryGetProperty("fake", out var name) && name.GetString() == mark);

    private int Count(string method) =>
        Trace().Count(m => m.TryGetProperty("method", out var name) && name.GetString() == method);

    /// <summary>Runs the turn in the background; <c>ToolStarted</c> completes at its first tool event.</summary>
    private static (Task<List<AgentProgress>> Run, Task ToolStarted) Start(
        IAgentExecutor executor, string task, CancellationToken ct = default, Func<AgentProgress, Task>? onEvent = null)
    {
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Task.Run(async () =>
        {
            var events = new List<AgentProgress>();
            await foreach (var ev in executor.ExecuteAsync(task, ct: ct))
            {
                events.Add(ev);
                if (ev.EventType == "tool_use")
                    toolStarted.TrySetResult();
                if (onEvent is not null)
                    await onEvent(ev);
            }
            return events;
        });
        return (run, toolStarted.Task);
    }

    private static async Task<AgentProgress> ResultOf(Task<List<AgentProgress>> run) =>
        Assert.Single(await run.WaitAsync(TimeSpan.FromSeconds(15)), e => e.FinalResult is not null);

    [Theory]
    [InlineData(true, 300, 30)]
    [InlineData(false, 200, 20)]
    public async Task OneInjectionDuringATool_FollowsTheLatestPrompt_AndSumsTheUsage(bool partialUsage, int input, int output)
    {
        var usage = ProviderUsageTests.Reporter(enabled: true);
        await using var executor = CreateExecutor(usage, toolSeconds: "1.0", partialUsage: partialUsage);
        var (run, toolStarted) = Start(executor, "first");
        await toolStarted.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(MidTurnInjectionStatus.Injected, (await executor.TryInjectMessageAsync("second")).Status);

        var result = await ResultOf(run);
        Assert.False(result.IsErrorResult);
        Assert.Equal("Final: first+second", result.FinalResult);
        Assert.Equal(input, result.Stats?.InputTokens);
        Assert.Equal(output, result.Stats?.OutputTokens);
        var row = Assert.Single(ProviderUsageTests.Drain(usage));
        Assert.Equal(input, row.GetProperty("input_tokens").GetInt64());
        Assert.Equal(output, row.GetProperty("output_tokens").GetInt64());
        var prompts = Prompts();
        Assert.Equal(2, prompts.Count);
        Assert.All(prompts, p => Assert.Equal("acp-sess-1", p.GetProperty("params").GetProperty("sessionId").GetString()));
        Assert.Equal(1, Count("initialize"));
    }

    [Fact]
    public async Task RepeatedInjections_AreAllFollowed_AndTheTurnEndsOnce()
    {
        var usage = ProviderUsageTests.Reporter(enabled: true);
        await using var executor = CreateExecutor(usage, toolSeconds: "1.0");
        var (run, toolStarted) = Start(executor, "first");
        await toolStarted.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(MidTurnInjectionStatus.Injected, (await executor.TryInjectMessageAsync("second")).Status);
        Assert.Equal(MidTurnInjectionStatus.Injected, (await executor.TryInjectMessageAsync("third")).Status);

        var events = await run.WaitAsync(TimeSpan.FromSeconds(15));
        var result = Assert.Single(events, e => e.FinalResult is not null);
        Assert.Equal("Final: first+second+third", result.FinalResult);
        Assert.Equal(400, result.Stats?.InputTokens);
        Assert.Equal(40, result.Stats?.OutputTokens);
        Assert.Equal(400, Assert.Single(ProviderUsageTests.Drain(usage)).GetProperty("input_tokens").GetInt64());
        Assert.Single(events, e => e.EventType == "tool_use");
        Assert.Equal(3, Prompts().Count);
    }

    [Fact]
    public async Task WithNoOpenTurn_InjectionIsNoActiveTurn_AndNothingIsWritten()
    {
        await using var executor = CreateExecutor();

        // Never started.
        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, (await executor.TryInjectMessageAsync("idle")).Status);
        Assert.Empty(Prompts());

        // Closing: the turn has its answer and is handing it over.
        MidTurnInjectionResult? atResult = null;
        var (run, _) = Start(executor, "first", onEvent: async ev =>
        {
            if (ev.FinalResult is not null)
                atResult = await executor.TryInjectMessageAsync("late");
        });
        await ResultOf(run);
        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, atResult?.Status);

        // Idle again, process alive.
        Assert.True(executor.IsProcessWarm);
        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, (await executor.TryInjectMessageAsync("after")).Status);
        Assert.Single(Prompts());
    }

    [Fact]
    public async Task AfterTheProcessDied_InjectionIsNoActiveTurn_AndTheTurnFails()
    {
        await using var executor = CreateExecutor(toolSeconds: "60");
        var (run, toolStarted) = Start(executor, "first");
        await toolStarted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(_processes.TryPeek(out var process));

        process.Kill();
        await process.WaitForExitAsync();

        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, (await executor.TryInjectMessageAsync("second")).Status);
        var result = await ResultOf(run);
        Assert.True(result.IsErrorResult);
        Assert.Single(Prompts());
    }

    [Fact]
    public async Task CancelAfterASteer_CancelsTheActivePrompt_AndTheNextTurnIsClean()
    {
        await using var executor = CreateExecutor(toolSeconds: "60,0.3");
        using var cts = new CancellationTokenSource();
        var (run, toolStarted) = Start(executor, "first", cts.Token);
        await toolStarted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(MidTurnInjectionStatus.Injected, (await executor.TryInjectMessageAsync("second")).Status);
        await WaitForAsync(() => Prompts().Count == 2);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, (await executor.TryInjectMessageAsync("third", ct: cts.Token)).Status);
        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, (await executor.TryInjectMessageAsync("third")).Status);
        Assert.True(Count("session/cancel") >= 1);

        // The steered prompt was answered "cancelled", so the process is kept and nothing of the
        // cancelled turn reaches the next one.
        var next = await ExecuteToEndAsync(executor, "after", TimeSpan.FromSeconds(15));
        Assert.Equal("Final: after", next.FinalResult);
        Assert.Equal(1, Count("initialize"));
    }

    /// <summary>
    /// The race CI hit in the test above: the steered prompt's "cancelled" answer is already in the
    /// turn channel when the turn next reads it, so the turn reads it before it looks at the token.
    /// The turn is still cancelled, not ended with a result.
    /// </summary>
    [Fact]
    public async Task ACancelAnsweredBeforeTheTurnReadsIt_StillCancelsTheTurn()
    {
        await using var executor = CreateExecutor(toolSeconds: "60,0.3");
        using var cts = new CancellationTokenSource();
        var paused = false;
        var (run, _) = Start(executor, "first", cts.Token, onEvent: async ev =>
        {
            if (ev.EventType != "tool_use" || paused)
                return;
            paused = true;
            // Paused at the tool call: the injection supersedes the first prompt, and the cancel is
            // answered, before the turn reads on. Written: the tool call (read), the first prompt's
            // completion and the steered prompt's "cancelled" completion.
            Assert.Equal(MidTurnInjectionStatus.Injected, (await executor.TryInjectMessageAsync("second")).Status);
            cts.Cancel();
            await WaitForAsync(() => executor.TurnFramesWrittenForTest >= 3);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(15)));
        var next = await ExecuteToEndAsync(executor, "after", TimeSpan.FromSeconds(15));
        Assert.Equal("Final: after", next.FinalResult);
        Assert.Equal(1, Count("initialize"));
    }

    /// <summary>
    /// The race from #673: the turn's prompt finishes on its own just as an injection is written.
    /// agy answers the injection as a fresh prompt; the turn waits for it, reports both answers,
    /// and leaves nothing on the wire for the next turn.
    /// </summary>
    [Fact]
    public async Task APromptFinishingAsTheInjectionIsWritten_TheTurnStillAnswersTheInjection()
    {
        var usage = ProviderUsageTests.Reporter(enabled: true);
        await using var executor = CreateExecutor(usage, instantFirst: true);
        MidTurnInjectionResult? injected = null;
        executor.TurnPromptResolvedForTest = async () =>
        {
            if (injected is null)
                injected = await executor.TryInjectMessageAsync("second");
        };

        var (run, _) = Start(executor, "first");
        var result = await ResultOf(run);

        Assert.Equal(MidTurnInjectionStatus.Injected, injected?.Status);
        Assert.False(result.IsErrorResult);
        Assert.Equal("Answer: first\n\nFinal: second", result.FinalResult);
        Assert.Equal(250, result.Stats?.InputTokens);
        Assert.Equal(250, Assert.Single(ProviderUsageTests.Drain(usage)).GetProperty("input_tokens").GetInt64());

        executor.TurnPromptResolvedForTest = null;
        var next = await ExecuteToEndAsync(executor, "third", TimeSpan.FromSeconds(15));
        Assert.Equal("Final: third", next.FinalResult);
    }

    /// <summary>
    /// PR #675 finding 1: the turn's consumer is paused while prompt A answers and resolves, an
    /// injection is written, and B's tool call arrives, all before the turn reads A's completion.
    /// A's completion is read at its place in stdout order, so A's answer stays in the final reply
    /// and does not become the narration of B's tool call.
    /// </summary>
    [Fact]
    public async Task APromptAnswerReadAfterTheNextToolCall_StaysInTheFinalAnswer()
    {
        await using var executor = CreateExecutor(toolSeconds: "0.2,1.0");
        MidTurnInjectionResult? injected = null;
        var (run, _) = Start(executor, "first", onEvent: async ev =>
        {
            if (ev.EventType != "tool_use" || injected is not null)
                return;
            // Paused at A's tool call. A's tool finishes and A answers and resolves meanwhile.
            await WaitForAsync(() => FakeMarks("finished") == 1);
            injected = await executor.TryInjectMessageAsync("second");
            // B's tool call has reached the turn. Written: A's tool call (read), then unread A's tool
            // update, A's answer, A's completion and B's tool call.
            await WaitForAsync(() => executor.TurnFramesWrittenForTest >= 5);
        });

        var events = await run.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(MidTurnInjectionStatus.Injected, injected?.Status);
        var result = Assert.Single(events, e => e.FinalResult is not null);
        Assert.Equal("Final: first\n\nFinal: second", result.FinalResult);
        var tools = events.Where(e => e.EventType == "tool_use").ToList();
        Assert.Equal(2, tools.Count);
        Assert.Null(tools[1].Narration);
    }

    /// <summary>
    /// PR #675 finding 2: while the turn is starting (here, ACP initialize is not answered) no turn
    /// accepts injection. The refusal completes before initialization is released and nothing is
    /// written into the turn that opens afterwards.
    /// </summary>
    [Fact]
    public async Task WhileTheTurnIsStarting_InjectionIsRefusedAtOnce_AndNotWrittenLater()
    {
        var release = Path.Combine(_workDir, "release-initialize");
        await using var executor = CreateExecutor(holdInitUntil: release);
        var (run, _) = Start(executor, "first");
        await WaitForAsync(() => Count("initialize") == 1);

        MidTurnInjectionResult refusal;
        int sessionsOpenedAtRefusal;
        try
        {
            refusal = await executor.TryInjectMessageAsync("early").WaitAsync(TimeSpan.FromSeconds(2));
            sessionsOpenedAtRefusal = Count("session/new");
        }
        finally
        {
            // Released either way, so a refusal that waits behind startup fails this test, not the run.
            File.WriteAllText(release, "");
        }

        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, refusal.Status);
        Assert.Equal(0, sessionsOpenedAtRefusal);
        var result = await ResultOf(run);
        Assert.Equal("Final: first", result.FinalResult);
        Assert.Single(Prompts());
    }

    /// <summary>PR #675 finding 3: the last prompt fails; the usage the superseded prompt reported is still reported.</summary>
    [Fact]
    public async Task TheLastPromptFailing_KeepsTheSupersededPromptsUsage()
    {
        var usage = ProviderUsageTests.Reporter(enabled: true);
        await using var executor = CreateExecutor(usage, toolSeconds: "1.0", failFinal: true);
        var (run, toolStarted) = Start(executor, "first");
        await toolStarted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(MidTurnInjectionStatus.Injected, (await executor.TryInjectMessageAsync("second")).Status);

        var result = await ResultOf(run);

        Assert.True(result.IsErrorResult);
        Assert.Contains("synthetic final failure", result.FinalResult);
        Assert.Equal(100, result.Stats?.InputTokens);
        Assert.Equal(10, result.Stats?.OutputTokens);
        var row = Assert.Single(ProviderUsageTests.Drain(usage));
        Assert.Equal(100, row.GetProperty("input_tokens").GetInt64());
        Assert.Equal(10, row.GetProperty("output_tokens").GetInt64());
    }

    /// <summary>A verified human's message steers a running Bridge turn through MidTurnDelivery (#406) on Gemini.</summary>
    [Fact]
    public async Task ABridgeTurn_IsSteeredByAVerifiedHuman_ThroughMidTurnDelivery()
    {
        const long workflowChat = 900, humanChat = 101, human = 7101;
        await using var executor = CreateExecutor(toolSeconds: "1.5");
        var counter = new InjectionOutcomeCounter();
        var sink = new HumanSteeringTests.RecordingSink();
        var manager = new TaskManager(
            Options.Create(new AgentOptions { Name = "agent1", Role = "test", WorkDir = _workDir, Provider = "gemini", ShowStats = false }),
            executor, new SessionManager(), NullLogger<TaskManager>.Instance, counter, sink: sink);
        var completions = new ConcurrentQueue<(long Chat, string Result)>();
        manager.OnTaskCompleted += (chat, result, _, _, _, _, _, _) => completions.Enqueue((chat, result));
        try
        {
            Assert.Equal(TaskDispatchOutcome.Ran, await manager.StartTask(workflowChat, "workflow-only", "workflow", true,
                TaskSource.Bridge, relaySender: "bridge", correlationId: "synthetic-correlation", taskId: "synthetic-wf/step",
                identity: Identity(workflowChat, "submission-wf")));
            await WaitForAsync(() => Trace().Any(m => m.TryGetProperty("fake", out _)));

            var outcome = await manager.StartTask(humanChat, "steer-now", "human", true, userId: human,
                identity: Identity(humanChat, "submission-human"), telegramMessageId: 11, steeringEligible: true);

            Assert.Equal(TaskDispatchOutcome.Queued, outcome);
            Assert.Equal(1, counter.GetCount("gemini", InjectionOutcomeCounter.SteeredNonHumanTurn));
            // Injected means written; the stand-in traces it once it has read the line.
            await WaitForAsync(() => Prompts().Count >= 2);
            var steer = Prompts()[1].GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString();
            Assert.StartsWith(TaskManager.SteeringHeader, steer);
            Assert.EndsWith("steer-now", steer);

            await WaitForAsync(() => completions.Any(c => c.Chat == workflowChat), TimeSpan.FromSeconds(15));
            var workflow = Assert.Single(completions, c => c.Chat == workflowChat);
            Assert.Contains("Final: workflow-only+steer-now", workflow.Result);
        }
        finally
        {
            await manager.CancelAllAsync();
        }
    }

    private static ConversationIdentity Identity(long chat, string submission) => new()
    {
        PrincipalId = "synthetic", Role = PrincipalRole.Owner, ChannelId = ChannelIds.Telegram,
        ConversationId = chat.ToString(System.Globalization.CultureInfo.InvariantCulture), SubmissionId = submission, Attempt = 1,
    };

    private static async Task<AgentProgress> ExecuteToEndAsync(IAgentExecutor executor, string task, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var events = new List<AgentProgress>();
        await foreach (var ev in executor.ExecuteAsync(task, ct: cts.Token))
            events.Add(ev);
        return Assert.Single(events, e => e.FinalResult is not null);
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met");
            await Task.Delay(20);
        }
    }
}
