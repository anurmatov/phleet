using System.Diagnostics;
using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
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
                    send({"jsonrpc": "2.0", "id": req_id, "result": {"configOptions": []}})
                elif method == "session/prompt":
                    sid = params["sessionId"]
                    text = params["prompt"][0]["text"]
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
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid,
                        "update": {
                            "sessionUpdate": "tool_call", "toolCallId": "tc-1",
                            "name": "run_command", "args": {"CommandLine": "echo ok"}, "status": "in_progress"
                        }
                    }})
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid,
                        "update": {
                            "sessionUpdate": "tool_call_update", "toolCallId": "tc-1",
                            "name": "run_command", "status": "completed"
                        }
                    }})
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
        string model = "gemini-4-neon-high")
    {
        var opts = Options.Create(new AgentOptions
        {
            Name = "test-gemini",
            Role = "developer",
            WorkDir = _workDir,
            Provider = "gemini",
            Model = model,
        });
        var prompts = new PromptBuilder(opts, NullLogger<PromptBuilder>.Instance);

        Process? Starter(ProcessStartInfo original)
        {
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
            return Process.Start(psi);
        }

        return new GeminiExecutor(opts, prompts, NullLogger<GeminiExecutor>.Instance, Starter, usage);
    }

    private List<JsonElement> ReadTrace() =>
        File.ReadAllLines(_tracePath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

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
