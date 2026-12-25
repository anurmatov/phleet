using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Agent.Tests.Harness;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

/// <summary>
/// End-to-end tests for the persistent ACP <see cref="GeminiExecutor"/> driven against a local
/// Python JSON-RPC 2.0 ACP stand-in over stdio.
/// </summary>
public sealed class GeminiAcpExecutorTests : IDisposable
{
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), $"gemini-acp-test-{Guid.NewGuid():N}");
    private readonly string _scriptPath;
    private readonly string _tracePath;
    private readonly string _envLogPath;

    public GeminiAcpExecutorTests()
    {
        Directory.CreateDirectory(_workDir);
        _scriptPath = Path.Combine(_workDir, "fake_acp.py");
        _tracePath = Path.Combine(_workDir, "trace.jsonl");
        _envLogPath = Path.Combine(_workDir, "env.json");

        File.WriteAllText(_scriptPath, """
            import json, os, sys

            trace_path = os.environ["FAKE_ACP_TRACE"]
            env_log_path = os.environ["FAKE_ACP_ENV"]
            fail_load = os.environ.get("FAKE_ACP_FAIL_LOAD") == "1"
            ask_permission = os.environ.get("FAKE_ACP_ASK_PERMISSION") == "1"
            fail_prompt = os.environ.get("FAKE_ACP_FAIL_PROMPT") == "1"
            tool_name = os.environ.get("FAKE_ACP_TOOL_NAME")
            fail_config_once = os.environ.get("FAKE_ACP_FAIL_CONFIG_ONCE")

            with open(env_log_path, "w") as f:
                json.dump({
                    "GEMINI_API_KEY": os.environ.get("GEMINI_API_KEY"),
                    "GOOGLE_API_KEY": os.environ.get("GOOGLE_API_KEY"),
                    "AGY_CLI_DISABLE_AUTO_UPDATE": os.environ.get("AGY_CLI_DISABLE_AUTO_UPDATE"),
                }, f)

            def trace(obj):
                with open(trace_path, "a") as f:
                    f.write(json.dumps(obj) + "\n")

            def send(obj):
                sys.stdout.write(json.dumps(obj) + "\n")
                sys.stdout.flush()

            session_counter = 0
            current_session = None

            for raw in sys.stdin:
                raw = raw.strip()
                if not raw:
                    continue
                msg = json.loads(raw)
                trace(msg)
                method = msg.get("method")
                req_id = msg.get("id")
                params = msg.get("params") or {}

                if method == "initialize":
                    send({
                        "jsonrpc": "2.0", "id": req_id,
                        "result": {
                            "protocolVersion": 1,
                            "agentCapabilities": {
                                "loadSession": True,
                                "mcpCapabilities": {"http": True},
                                "_meta": {"antigravity": {"systemPrompt": {"append": True}}}
                            }
                        }
                    })
                elif method == "session/new":
                    session_counter += 1
                    current_session = f"acp-sess-{session_counter}"
                    send({
                        "jsonrpc": "2.0", "id": req_id,
                        "result": {"sessionId": current_session, "configOptions": []}
                    })
                elif method == "session/load":
                    if fail_load:
                        send({"jsonrpc": "2.0", "id": req_id, "error": {"code": -32004, "message": "session not found"}})
                    else:
                        current_session = params["sessionId"]
                        # Replay historical updates that must be ignored during load!
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": current_session,
                            "update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": "HISTORICAL-REPLAY"}}
                        }})
                        send({"jsonrpc": "2.0", "id": req_id, "result": {"sessionId": current_session}})
                elif method == "session/set_config_option":
                    if fail_config_once and not os.path.exists(fail_config_once):
                        open(fail_config_once, "w").close()
                        send({"jsonrpc": "2.0", "id": req_id, "error": {"code": -32603, "message": "synthetic config failure"}})
                    else:
                        send({"jsonrpc": "2.0", "id": req_id, "result": {"configOptions": []}})
                elif method == "session/prompt":
                    sid = params["sessionId"]
                    text = params["prompt"][0]["text"].split("\n")[-1]
                    if ask_permission:
                        send({
                            "jsonrpc": "2.0", "id": 9001, "method": "session/request_permission",
                            "params": {"sessionId": sid, "options": [{"optionId": "opt-allow", "kind": "allow_once"}]}
                        })
                        # Wait for client's permission response
                        perm_raw = sys.stdin.readline()
                        trace(json.loads(perm_raw))
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid,
                        "update": {"sessionUpdate": "usage_update", "used": 1000, "size": 1048576}
                    }})
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid,
                        "update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": "Checking workspace..."}}
                    }})
                    tool = {"sessionUpdate": "tool_call", "toolCallId": "tc-1", "status": "in_progress"}
                    if tool_name == "run_command":
                        tool.update(name=tool_name, args={"CommandLine": "echo ok"})
                    else:
                        tool["title"] = "Read sample.txt"
                        if tool_name is not None:
                            tool["name"] = tool_name
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid, "update": tool
                    }})
                    done_tool = {"sessionUpdate": "tool_call_update", "toolCallId": "tc-1", "status": "completed"}
                    if text == "capture":
                        done_tool["rawOutput"] = {"content": [{"type": "image", "data": "AQID", "mimeType": "image/jpeg"}]}
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid, "update": done_tool
                    }})
                    if fail_prompt:
                        send({"jsonrpc": "2.0", "id": req_id, "error": {"code": -32001, "message": "synthetic prompt failure"}})
                        continue
                    if text == "quota":
                        send({"jsonrpc": "2.0", "id": req_id, "error": {"code": -32603, "message": "429 RESOURCE_EXHAUSTED: You have exhausted your quota on this model. Your quota will reset after 2h5m."}})
                        continue
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid,
                        "update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": "Echo: "}}
                    }})
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid,
                        "update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": text}}
                    }})
                    send({
                        "jsonrpc": "2.0", "id": req_id,
                        "result": {
                            "stopReason": "end_turn",
                            "usage": {
                                "inputTokens": 420, "outputTokens": 55,
                                "cachedReadTokens": 120, "cachedWriteTokens": 10,
                                "thoughtTokens": 15, "totalTokens": 475
                            }
                        }
                    })
            """);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch { }
    }

    private GeminiExecutor CreateExecutor(
        UsageReporter? usage = null,
        bool failLoad = false,
        bool askPermission = false,
        string model = "gemini-4-neon-high",
        bool failPrompt = false,
        string? toolName = "run_command",
        string? usageJson = null,
        int usageExit = 0,
        double usageDelaySeconds = 0,
        bool failConfigOnce = false)
    {
        var opts = Options.Create(new AgentOptions
        {
            Name = "test-gemini",
            Role = "developer",
            WorkDir = _workDir,
            Provider = "gemini",
            Model = model,
        });
        var prompts = new PromptBuilder(opts, NullLogger<PromptBuilder>.Instance,
            skills: new SkillsHolder(Path.Combine(_workDir, "skills-index.json")));

        Process? Starter(ProcessStartInfo original)
        {
            if (original.ArgumentList.FirstOrDefault() == "-p")
                return StartUsageProbe(original, usageJson ?? "", usageExit, usageDelaySeconds);

            Assert.Equal("agy", original.FileName);
            Assert.Equal(["acp", "--dangerously-skip-permissions"], original.ArgumentList);
            Assert.Equal("true", original.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            Assert.False(original.Environment.ContainsKey("GEMINI_API_KEY"));
            Assert.False(original.Environment.ContainsKey("GOOGLE_API_KEY"));

            var psi = new ProcessStartInfo
            {
                FileName = "python3",
                WorkingDirectory = original.WorkingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(_scriptPath);
            foreach (var kv in original.Environment)
                psi.Environment[kv.Key] = kv.Value;
            psi.Environment["FAKE_ACP_TRACE"] = _tracePath;
            psi.Environment["FAKE_ACP_ENV"] = _envLogPath;
            psi.Environment["FAKE_ACP_FAIL_LOAD"] = failLoad ? "1" : "0";
            psi.Environment["FAKE_ACP_ASK_PERMISSION"] = askPermission ? "1" : "0";
            psi.Environment["FAKE_ACP_FAIL_PROMPT"] = failPrompt ? "1" : "0";
            if (failConfigOnce)
                psi.Environment["FAKE_ACP_FAIL_CONFIG_ONCE"] = Path.Combine(_workDir, "config-failed-once");
            if (toolName is null)
                psi.Environment.Remove("FAKE_ACP_TOOL_NAME");
            else
                psi.Environment["FAKE_ACP_TOOL_NAME"] = toolName;
            return Process.Start(psi);
        }

        return new GeminiExecutor(opts, prompts, NullLogger<GeminiExecutor>.Instance, Starter, usage,
            probeUsage: usageJson is not null);
    }

    /// <summary>Every usage probe the executor started (#728), as its arguments.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<string[]> _usageProbes = new();

    /// <summary>A stand-in for <c>agy -p "/usage"</c>: prints <paramref name="output"/>, exits with <paramref name="exitCode"/>.</summary>
    private Process? StartUsageProbe(ProcessStartInfo original, string output, int exitCode, double delaySeconds = 0)
    {
        Assert.Equal("agy", original.FileName);
        Assert.False(original.Environment.ContainsKey("GEMINI_API_KEY"));
        _usageProbes.Enqueue([.. original.ArgumentList]);
        var psi = new ProcessStartInfo
        {
            FileName = "python3",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("import os, sys, time; time.sleep(float(os.environ['FAKE_USAGE_DELAY'])); sys.stdout.write(os.environ['FAKE_USAGE']); sys.exit(int(os.environ['FAKE_USAGE_EXIT']))");
        psi.Environment["FAKE_USAGE_DELAY"] = delaySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment["FAKE_USAGE"] = output;
        psi.Environment["FAKE_USAGE_EXIT"] = exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Process.Start(psi);
    }

    private static string UsageJson(double fiveHour, double weekly) => """
        {"type":"result","num_turns":0,"command":{"name":"usage","data":{"groups":[
          {"name":"Claude and GPT models","buckets":[{"window":"5h","remaining_fraction":0.01}]},
          {"name":"Gemini Models","buckets":[
            {"window":"5h","remaining_fraction":FIVE,"reset_time":"2030-01-01T05:00:00Z"},
            {"window":"weekly","remaining_fraction":WEEK}]}]}}}
        """.Replace("FIVE", fiveHour.ToString(System.Globalization.CultureInfo.InvariantCulture))
           .Replace("WEEK", weekly.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static async Task RunAsync(GeminiExecutor executor, string task)
    {
        await foreach (var _ in executor.ExecuteAsync(task)) { }
    }

    private static async Task ProbeDoneAsync(GeminiExecutor executor)
    {
        if (executor.QuotaProbeForTests is { } probe)
            await probe.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task UsageProbe_RunsOnceAtStart_WithoutATurn_AndGivesTheWindows()
    {
        await using var executor = CreateExecutor(usageJson: UsageJson(0.4, 0.1));

        await RunAsync(executor, "hello");
        await ProbeDoneAsync(executor);
        await RunAsync(executor, "hello again");   // within the interval: no second probe
        await ProbeDoneAsync(executor);

        var args = Assert.Single(_usageProbes);
        Assert.Equal(["-p", "/usage", "--output-format", "json", "--print-timeout", "10s"], args);
        var quota = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal("warning", quota.Status);
        Assert.Equal([("five_hour", 60.0), ("seven_day", 90.0)], quota.Windows.Select(w => (w.Kind, w.UsedPercent!.Value)));
        // No probe line ever reached the ACP process.
        Assert.DoesNotContain(ReadTrace(), m => m.ToString().Contains("/usage"));
    }

    [Fact]
    public async Task UsageProbe_AfterAQuotaError_NeverClearsTheLimit_AndASuccessfulTurnDoes()
    {
        await using var executor = CreateExecutor(usageJson: UsageJson(0.5, 0.5));
        await RunAsync(executor, "hello");
        await ProbeDoneAsync(executor);
        Assert.Equal("ok", executor.Quota!.Status);

        await RunAsync(executor, "quota");
        await ProbeDoneAsync(executor);   // the immediate probe after the error says ok: not applied

        Assert.Equal(2, _usageProbes.Count);
        Assert.Equal("limited", executor.Quota!.Status);

        await RunAsync(executor, "hello again");
        Assert.Equal("ok", executor.Quota!.Status);
    }

    [Fact]
    public async Task UsageProbe_StartedBeforeATurnClearedALimit_CannotBringTheLimitBack()
    {
        // The start-up probe is slow and will say limited; it is still running when the quota error
        // arrives and when the next turn succeeds and clears the limit.
        await using var executor = CreateExecutor(usageJson: UsageJson(0, 0.5), usageDelaySeconds: 3);
        await RunAsync(executor, "quota");
        Assert.Equal("limited", executor.Quota!.Status);
        await RunAsync(executor, "hello again");
        Assert.Equal("ok", executor.Quota!.Status);

        await ProbeDoneAsync(executor);

        Assert.Single(_usageProbes);
        Assert.Equal("ok", executor.Quota!.Status);
    }

    [Theory]
    [InlineData("not json", 0)]
    [InlineData("", 1)]
    public async Task UsageProbe_ThatFails_ChangesNothing_AndTheTurnSucceeds(string output, int exitCode)
    {
        await using var executor = CreateExecutor(usageJson: output, usageExit: exitCode);

        var events = new List<AgentProgress>();
        await foreach (var ev in executor.ExecuteAsync("hello"))
            events.Add(ev);
        await ProbeDoneAsync(executor);

        Assert.False(Assert.Single(events, e => e.FinalResult is not null).IsErrorResult);
        Assert.Single(_usageProbes);
        var quota = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal(("ok", 0), (quota.Status, quota.Windows.Length));
    }

    private List<JsonElement> ReadTrace() =>
        File.ReadAllLines(_tracePath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

    [Fact]
    public async Task AcpMcpImageResultIsCapturedEvenAfterItsToolProgressWasReported()
    {
        await using var executor = CreateExecutor();
        var results = new List<AgentProgress>();
        foreach (var prompt in new[] { "capture", "next turn" })
        {
            await foreach (var progress in executor.ExecuteAsync(prompt))
                if (progress.FinalResult is not null)
                    results.Add(progress);
        }

        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(results[0].McpImages!).Bytes);
        Assert.Null(results[1].McpImages);
    }

    /// <summary>#726: a turn that fails on quota is limited until a later turn succeeds.</summary>
    [Fact]
    public async Task AQuotaErrorIsLimited_AndTheNextSuccessfulTurnClearsIt()
    {
        await using var executor = CreateExecutor();
        Assert.Null(executor.Quota);

        var before = DateTimeOffset.UtcNow;
        var failed = new List<AgentProgress>();
        await foreach (var ev in executor.ExecuteAsync("quota"))
            failed.Add(ev);

        Assert.True(Assert.Single(failed, e => e.FinalResult is not null).IsErrorResult);
        var limited = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal(("gemini", "limited"), (limited.Provider, limited.Status));
        var resetsAt = Assert.Single(limited.Windows).ResetsAt!.Value;
        Assert.InRange(resetsAt, before.AddMinutes(125), DateTimeOffset.UtcNow.AddMinutes(125));

        await foreach (var _ in executor.ExecuteAsync("hello again")) { }

        var cleared = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal("ok", cleared.Status);
        Assert.Empty(cleared.Windows);
        Assert.True(cleared.ObservedAt >= limited.ObservedAt);
    }

    [Fact]
    public async Task ExecutesTurnWithNarrationToolsUsageAndStripsApiKeys()
    {
        var usage = ProviderUsageTests.Reporter(enabled: true);
        await using var executor = CreateExecutor(usage: usage, askPermission: true);

        var events = new List<AgentProgress>();
        await foreach (var ev in executor.ExecuteAsync("hello acp"))
            events.Add(ev);

        var tool = Assert.Single(events, e => e.EventType == "tool_use");
        Assert.Equal("run_command", tool.ToolName);
        Assert.Equal("echo ok", tool.ToolArgs);
        Assert.Equal("Checking workspace...", tool.Narration);

        var result = Assert.Single(events, e => e.FinalResult is not null);
        Assert.False(result.IsErrorResult);
        Assert.Contains("hello acp", result.FinalResult);
        Assert.DoesNotContain("Checking workspace...", result.FinalResult);
        Assert.Equal("acp-sess-1", result.SessionId);
        Assert.Equal(420, result.Stats?.InputTokens);
        Assert.Equal(55, result.Stats?.OutputTokens);
        Assert.Equal(120, result.Stats?.CacheReadTokens);
        Assert.Equal(10, result.Stats?.CacheCreationTokens);
        Assert.Equal(1048576, result.Stats?.ContextWindow);
        Assert.Equal("new", executor.SessionOrigin);
        Assert.True(executor.IsProcessWarm);

        // UsageReporter received non-cumulative ACP usage row
        var row = Assert.Single(ProviderUsageTests.Drain(usage));
        Assert.Equal("gemini", row.GetProperty("provider").GetString());
        Assert.Equal("gemini-4-neon-high", row.GetProperty("model").GetString());
        Assert.Equal(420, row.GetProperty("input_tokens").GetInt64());
        Assert.Equal(55, row.GetProperty("output_tokens").GetInt64());
        Assert.Equal(120, row.GetProperty("cache_read_tokens").GetInt64());
        Assert.Equal(10, row.GetProperty("cache_creation_tokens").GetInt64());
        Assert.Equal(1048576, row.GetProperty("context_window").GetInt64());

        // Permission prompt was auto-approved and model config option was sent
        var trace = ReadTrace();
        Assert.Contains(trace, m => m.TryGetProperty("method", out var meth) && meth.GetString() == "session/set_config_option" &&
            m.GetProperty("params").GetProperty("value").GetString() == "gemini-4-neon-high");
        Assert.Contains(trace, m => m.TryGetProperty("id", out var id) && id.GetInt32() == 9001 &&
            m.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString() == "opt-allow");
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task RunTurn_ToolDisplaySettings_ControlTelegramSends(
        bool showStats, bool suppressToolMessages, bool failPrompt)
    {
        await using var executor = CreateExecutor(failPrompt: failPrompt);
        var rig = ReplyRig.Build(_workDir, showStats: showStats, journal: false);
        rig.AgentOptions.Value.SuppressToolMessages = suppressToolMessages;
        await RunTurnAsync(rig.Manager(executor), GoldenRow.Chat);

        var calls = rig.Bot.Calls;
        Assert.All(calls, call =>
        {
            Assert.True(call.Ok);
            Assert.Equal("sendMessage", call.Method);
        });
        Assert.Equal(suppressToolMessages ? 1 : 2, calls.Count);
        if (!suppressToolMessages)
        {
            Assert.StartsWith("<blockquote expandable>", calls[0].Text);
            Assert.Contains("run_command", calls[0].Text);
            Assert.Contains("echo ok", calls[0].Text);
        }

        var answer = failPrompt
            ? "Gemini ACP error (-32001): synthetic prompt failure [incomplete — executor reported an error]"
            : "Echo: question";
        var final = calls[^1].Text;
        if (showStats)
        {
            Assert.StartsWith(answer, final);
            Assert.Contains("420 in / 55 out", final);
            Assert.EndsWith("<blockquote expandable>run_command(echo ok)</blockquote>", final);
            Assert.Equal(1, final!.Split("<blockquote expandable>").Length - 1);
        }
        else
        {
            Assert.DoesNotContain("<blockquote", final!);
            Assert.Equal(answer, final);
        }
    }

    [Theory]
    [InlineData("run_command", "run_command")]
    [InlineData(null, "tool")]
    [InlineData(" ", "tool")]
    public async Task RunTurn_WithTelegramToolDisplaysOff_PublishesOnlyTheToolName(
        string? toolName, string expectedName)
    {
        await using var executor = CreateExecutor(toolName: toolName);
        var rig = ReplyRig.Build(_workDir, showStats: false, journal: false);
        rig.AgentOptions.Value.SuppressToolMessages = true;
        var registry = new ConversationRegistry();
        var identity = new ConversationIdentity
        {
            ChannelId = LoopbackChannelAdapter.DefaultChannelId,
            ConversationId = "c_1",
            PrincipalId = "p_owner",
            SubmissionId = "s_1",
            Role = PrincipalRole.Owner,
            Attempt = 1,
        };
        var key = registry.Resolve(new ConversationRef(identity.ChannelId, identity.ConversationId, identity.PrincipalId));
        var bus = new ConversationEventBus(registry, new ConversationEventCounters(), NullLogger<ConversationEventBus>.Instance);
        await RunTurnAsync(rig.Manager(executor, bus), key, identity);

        var toolEvents = new List<ConversationEvent>();
        while (bus.ProgressReader.TryRead(out var pending))
        {
            var evt = pending.Event;
            if (evt.Kind == ConversationEventKind.TurnProgress &&
                evt.PayloadAs<TurnProgressPayload>()?.Activity == ProgressActivity.Tool)
                toolEvents.Add(evt);
        }

        var progress = Assert.Single(toolEvents);
        Assert.True(JsonNode.DeepEquals(
            new JsonObject { ["activity"] = "tool", ["toolName"] = expectedName },
            progress.Payload), progress.Payload?.ToJsonString());
    }

    private static async Task RunTurnAsync(TaskManager manager, long key, ConversationIdentity? identity = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OnTaskCompleted += (_, _, _, _, _, _, _, _) => done.TrySetResult();
        await manager.StartTask(key, "question", "question", isSessionTask: true, identity: identity);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TryStopProcessKeepsSessionFileAndResumesViaSessionLoadWithoutReplayingHistory()
    {
        await using var first = CreateExecutor();
        var events1 = new List<AgentProgress>();
        await foreach (var ev in first.ExecuteAsync("turn 1"))
            events1.Add(ev);
        Assert.Equal("acp-sess-1", first.LastSessionId);

        // Token refresh path stops idle process while preserving session.json
        Assert.True(await first.TryStopProcessAsync());
        Assert.False(first.IsProcessWarm);

        File.WriteAllText(Path.Combine(_workDir, "skills-index.json"),
            """[{"Name":"review","Description":"Review diffs","Version":1}]""");

        var events2 = new List<AgentProgress>();
        await foreach (var ev in first.ExecuteAsync("turn 2"))
            events2.Add(ev);

        Assert.Equal("resumed", first.SessionOrigin);
        Assert.Equal("acp-sess-1", first.LastSessionId);
        var result2 = Assert.Single(events2, e => e.FinalResult is not null);
        Assert.Contains("turn 2", result2.FinalResult);
        // Historical message replayed during session/load must NOT leak into turn 2 output
        Assert.DoesNotContain("HISTORICAL-REPLAY", result2.FinalResult);

        var trace = ReadTrace();
        Assert.Contains(trace, m => m.TryGetProperty("method", out var meth) && meth.GetString() == "session/load");
    }

    [Fact]
    public async Task FailedSessionLoadFallsBackToFreshSessionNew()
    {
        await using (var first = CreateExecutor())
        {
            await foreach (var _ in first.ExecuteAsync("seed")) { }
        }

        await using var second = CreateExecutor(failLoad: true);
        var events = new List<AgentProgress>();
        await foreach (var ev in second.ExecuteAsync("after missing"))
            events.Add(ev);

        Assert.Equal("new", second.SessionOrigin);
        var result = Assert.Single(events, e => e.FinalResult is not null);
        Assert.False(result.IsErrorResult);
        Assert.Contains("after missing", result.FinalResult);
    }

    // ── warmup (#851) ────────────────────────────────────────────────────────

    private List<JsonElement> Requests(string method) =>
        ReadTrace().Where(m => m.TryGetProperty("method", out var meth) && meth.GetString() == method).ToList();

    private List<string?> PromptTexts() =>
        Requests("session/prompt").Select(p => p.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()).ToList();

    /// <summary>
    /// Warmup starts <c>agy acp</c> and opens the session with no <c>session/prompt</c>; the first
    /// real turn, on the same process, is the one that says the session is new.
    /// </summary>
    [Fact]
    public async Task Warmup_OpensANewSession_WithoutAPrompt_AndTheFirstTurnCarriesTheNewSessionLine()
    {
        await using var executor = CreateExecutor();

        await executor.WarmupAsync(CancellationToken.None);

        Assert.Equal("new", executor.SessionOrigin);
        Assert.Single(Requests("session/new"));
        Assert.Empty(Requests("session/prompt"));

        await RunAsync(executor, "first task");
        await RunAsync(executor, "second task");

        Assert.Equal([PromptAssembler.WithNewSessionLine("first task"), "second task"], PromptTexts());
        Assert.Single(Requests("initialize"));
    }

    [Fact]
    public async Task Warmup_OfALoadedSession_AddsNothingToTheFirstTurn()
    {
        await using (var first = CreateExecutor())
            await RunAsync(first, "seed");

        await using var second = CreateExecutor();
        await second.WarmupAsync(CancellationToken.None);
        Assert.Equal("resumed", second.SessionOrigin);
        Assert.Single(Requests("session/load"));
        Assert.Single(Requests("session/prompt"));

        await RunAsync(second, "after warmup");

        Assert.Equal("after warmup", PromptTexts().Last());
    }

    private string SessionFilePath => Path.Combine(_workDir, ".fleet", "session.json");

    /// <summary>
    /// A warmup that fails at the model configuration leaves a session nobody prompted. It is not
    /// resumed: the first real turn is in a new session and says so; the next one does not.
    /// </summary>
    [Fact]
    public async Task AWarmupThatFailsAtConfiguration_LeavesTheNewSessionLineForTheFirstTurn()
    {
        await using var executor = CreateExecutor(failConfigOnce: true);

        await Assert.ThrowsAnyAsync<Exception>(() => executor.WarmupAsync(CancellationToken.None));
        Assert.False(File.Exists(SessionFilePath));

        await RunAsync(executor, "first task");
        await RunAsync(executor, "second task");

        Assert.Empty(Requests("session/load"));
        Assert.Equal([PromptAssembler.WithNewSessionLine("first task"), "second task"], PromptTexts());
        Assert.True(File.Exists(SessionFilePath));
    }

    /// <summary>
    /// An idle credential restart between the warmup and the first turn does not take the line from
    /// it. After that first turn the session is resumed by the next restart, without the line.
    /// </summary>
    [Fact]
    public async Task AnIdleRestartBeforeTheFirstTurn_LeavesTheNewSessionLineForIt()
    {
        await using var executor = CreateExecutor();
        await executor.WarmupAsync(CancellationToken.None);

        Assert.True(await executor.TryStopProcessAsync());
        await RunAsync(executor, "first task");
        Assert.True(await executor.TryStopProcessAsync());
        await RunAsync(executor, "second task");

        Assert.Equal([PromptAssembler.WithNewSessionLine("first task"), "second task"], PromptTexts());
        Assert.Single(Requests("session/load"));
        Assert.Equal("resumed", executor.SessionOrigin);
    }

    /// <summary>The same across containers: a session only warmed is not the next container's to resume.</summary>
    [Fact]
    public async Task ASessionOnlyWarmed_IsNotResumedByTheNextContainer()
    {
        await using (var first = CreateExecutor())
            await first.WarmupAsync(CancellationToken.None);

        await using var second = CreateExecutor();
        await RunAsync(second, "first task");

        Assert.Empty(Requests("session/load"));
        Assert.Equal("new", second.SessionOrigin);
        Assert.Equal([PromptAssembler.WithNewSessionLine("first task")], PromptTexts());
    }

    [Fact]
    public async Task StopProcessForgetsSessionFileSoNextTurnStartsFresh()
    {
        await using var executor = CreateExecutor();
        await foreach (var _ in executor.ExecuteAsync("before reset")) { }

        await executor.StopProcessAsync();
        Assert.Null(executor.SessionOrigin);

        var events = new List<AgentProgress>();
        await foreach (var ev in executor.ExecuteAsync("after reset"))
            events.Add(ev);

        Assert.Equal("new", executor.SessionOrigin);
        var trace = ReadTrace();
        Assert.DoesNotContain(trace, m => m.TryGetProperty("method", out var meth) && meth.GetString() == "session/load");
    }
}
