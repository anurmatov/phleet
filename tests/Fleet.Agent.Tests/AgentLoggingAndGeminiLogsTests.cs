using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

public sealed class AgentLoggingAndGeminiLogsTests : IDisposable
{
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), $"gemini-log-test-{Guid.NewGuid():N}");
    private readonly string _scriptPath;
    private readonly ConcurrentQueue<Process> _processes = new();

    public AgentLoggingAndGeminiLogsTests()
    {
        Directory.CreateDirectory(_workDir);
        _scriptPath = Path.Combine(_workDir, "fake_acp_logs.py");
        File.WriteAllText(_scriptPath, """
            import json, os, sys

            omit_usage = os.environ.get("FAKE_ACP_OMIT_USAGE") == "1"
            secret_cases = os.environ.get("FAKE_ACP_SECRET_CASES") == "1"
            oversized_case = os.environ.get("FAKE_ACP_OVERSIZED_CASE") == "1"
            tool_calls = json.loads(os.environ.get("FAKE_ACP_TOOL_CALLS") or "[]")

            def send(obj):
                sys.stdout.write(json.dumps(obj) + "\n")
                sys.stdout.flush()

            for raw in sys.stdin:
                raw = raw.strip()
                if not raw:
                    continue
                msg = json.loads(raw)
                method = msg.get("method")
                rid = msg.get("id")
                params = msg.get("params") or {}
                if method == "initialize":
                    send({"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": 1, "agentCapabilities": {"loadSession": True}}})
                elif method == "session/new":
                    send({"jsonrpc": "2.0", "id": rid, "result": {"sessionId": "acp-log-sess-1"}})
                elif method == "session/set_config_option":
                    send({"jsonrpc": "2.0", "id": rid, "result": {}})
                elif method == "session/prompt":
                    sid = params["sessionId"]
                    if tool_calls:
                        for index, call in enumerate(tool_calls):
                            send({"jsonrpc": "2.0", "method": "session/update", "params": {
                                "sessionId": sid,
                                "update": {"sessionUpdate": "tool_call", "toolCallId": f"tc-{index}", **call},
                            }})
                    elif secret_cases:
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-nested",
                                "name": "http_request",
                                "args": {
                                    "url": "https://api.example.com/v1/items",
                                    "headers": {"Authorization": "Bearer NESTED_AUTH_SECRET_991"},
                                    "items": [{"nestedSecret": "NESTED_ARR_SECRET_992"}],
                                },
                            },
                        }})
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-cmd",
                                "name": "run_command",
                                "args": {
                                    "CommandLine": "curl -H 'Authorization: Bearer CMD_BEARER_993' --password=CMD_PASS_994 --token CMD_FLAG_995 https://svc:CMD_URLPASS_996@api.example.com/status",
                                },
                            },
                        }})
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-title",
                                "name": "external_tool",
                                "title": "GET https://svc:TITLE_URLPASS_997@api.example.com token=TITLE_TOK_998 Basic TITLE_BASIC_999",
                            },
                        }})
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-json-cmd",
                                "name": "run_command",
                                "args": {
                                    "CommandLine": "curl -X POST -d '{\"user\":\"alice\",\"password\":\"JSON_BODY_SECRET_881\",\"api_key\":\"JSON_KEY_SECRET_882\"}' https://api.example.com/login",
                                },
                            },
                        }})
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-json-title",
                                "name": "http_post",
                                "title": "POST /login {\"password\":\"TITLE_JSON_SECRET_883\"}",
                            },
                        }})
                    elif oversized_case:
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-huge-cmd",
                                "name": "run_command",
                                "args": {"CommandLine": "echo " + ("a" * 100000)},
                            },
                        }})
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-huge-json",
                                "name": "bulk_write",
                                "args": {"content": "b" * 100000},
                            },
                        }})
                    else:
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-1",
                                "name": "run_command",
                                "args": {"CommandLine": "git status --short"},
                            },
                        }})
                        # Duplicate update for same toolCallId must not produce a second tool_use log.
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call_update",
                                "toolCallId": "tc-1",
                                "status": "completed",
                            },
                        }})
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {
                            "sessionId": sid,
                            "update": {
                                "sessionUpdate": "tool_call",
                                "toolCallId": "tc-2",
                                "name": "custom_api",
                                "args": {"endpoint": "/v1/check", "apiKey": "super-secret-value", "payload": "x" * 400},
                            },
                        }})
                    send({"jsonrpc": "2.0", "method": "session/update", "params": {
                        "sessionId": sid,
                        "update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": "Done"}},
                    }})
                    result = {"stopReason": "end_turn"}
                    if not omit_usage:
                        result["usage"] = {"inputTokens": 321, "outputTokens": 45, "cachedReadTokens": 120}
                    send({"jsonrpc": "2.0", "id": rid, "result": result})
            """);
    }

    public void Dispose()
    {
        foreach (var process in _processes)
            try { if (!process.HasExited) process.Kill(); } catch { }
        try { Directory.Delete(_workDir, recursive: true); } catch { }
    }

    private GeminiExecutor CreateExecutor(
        CapturingLogger<GeminiExecutor> logger,
        bool omitUsage = false,
        int truncateLength = 1000,
        bool secretCases = false,
        bool oversizedCase = false,
        string toolCalls = "")
    {
        var opts = Options.Create(new AgentOptions
        {
            Name = "agent1",
            Role = "developer",
            WorkDir = _workDir,
            Provider = "gemini",
            Model = "gemini-4-hydrogen-low",
            ToolArgsTruncateLength = truncateLength,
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
            psi.Environment["FAKE_ACP_OMIT_USAGE"] = omitUsage ? "1" : "0";
            psi.Environment["FAKE_ACP_SECRET_CASES"] = secretCases ? "1" : "0";
            psi.Environment["FAKE_ACP_OVERSIZED_CASE"] = oversizedCase ? "1" : "0";
            psi.Environment["FAKE_ACP_TOOL_CALLS"] = toolCalls;
            var process = Process.Start(psi)!;
            _processes.Enqueue(process);
            return process;
        }

        return new GeminiExecutor(opts, new PromptBuilder(opts, NullLogger<PromptBuilder>.Instance), logger, Starter);
    }

    [Fact]
    public async Task GeminiExecutor_LogsTurnStart_ToolCalls_AndTurnCompletionWithUsage()
    {
        var logger = new CapturingLogger<GeminiExecutor>();
        await using var executor = CreateExecutor(logger);

        const string promptSecret = "DO_NOT_LOG_THIS_PROMPT_BODY";
        await foreach (var _ in executor.ExecuteAsync(promptSecret)) { }

        var infoLogs = logger.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();

        Assert.Contains(infoLogs, m => m.Contains("Gemini turn started", StringComparison.Ordinal)
            && m.Contains("acp-log-sess-1", StringComparison.Ordinal)
            && m.Contains("message #1", StringComparison.Ordinal));
        Assert.DoesNotContain(infoLogs, m => m.Contains(promptSecret, StringComparison.Ordinal));

        var toolLogs = infoLogs.Where(m => m.StartsWith("[gemini tool_use:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, toolLogs.Count);
        Assert.Equal("[gemini tool_use:run_command] git status --short", toolLogs[0]);
        Assert.StartsWith("[gemini tool_use:custom_api] ", toolLogs[1]);
        Assert.Contains("[REDACTED]", toolLogs[1]);
        Assert.DoesNotContain("super-secret-value", toolLogs[1]);
        Assert.EndsWith("…", toolLogs[1]);
        Assert.True(toolLogs[1].Length <= "[gemini tool_use:custom_api] ".Length + 201);

        Assert.Contains(infoLogs, m => m.Contains("Gemini turn completed", StringComparison.Ordinal)
            && m.Contains("stopReason=end_turn", StringComparison.Ordinal)
            && m.Contains("in=321", StringComparison.Ordinal)
            && m.Contains("out=45", StringComparison.Ordinal)
            && m.Contains("cacheRead=120", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GeminiExecutor_LogsTurnCompletionWithoutUsageWhenAbsent()
    {
        var logger = new CapturingLogger<GeminiExecutor>();
        await using var executor = CreateExecutor(logger, omitUsage: true);

        await foreach (var _ in executor.ExecuteAsync("hello")) { }

        var completion = Assert.Single(
            logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("Gemini turn completed", StringComparison.Ordinal));
        Assert.Contains("stopReason=end_turn", completion.Message);
        Assert.Contains("duration=", completion.Message);
        Assert.DoesNotContain("in=", completion.Message);
    }

    [Fact]
    public async Task GeminiExecutor_RedactsNestedCredentials_InlineCommandSecrets_AndTitleSecretsInInformationLogs()
    {
        var logger = new CapturingLogger<GeminiExecutor>();
        await using var executor = CreateExecutor(logger, secretCases: true);

        await foreach (var _ in executor.ExecuteAsync("run secret cases")) { }

        var infoLogs = logger.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        var toolLogs = infoLogs.Where(m => m.StartsWith("[gemini tool_use:", StringComparison.Ordinal)).ToList();
        Assert.Equal(5, toolLogs.Count);

        // 1. Nested Authorization header + nested array credential redacted while preserving structure/URL context.
        Assert.StartsWith("[gemini tool_use:http_request] ", toolLogs[0]);
        Assert.Contains("https://api.example.com/v1/items", toolLogs[0]);
        Assert.Contains("[REDACTED]", toolLogs[0]);
        Assert.DoesNotContain("NESTED_AUTH_SECRET_991", toolLogs[0]);
        Assert.DoesNotContain("NESTED_ARR_SECRET_992", toolLogs[0]);

        // 2. Inline command secrets (Bearer, --password=, --token, URL user:pass@) scrubbed while keeping command readable.
        Assert.StartsWith("[gemini tool_use:run_command] curl ", toolLogs[1]);
        Assert.Contains("https://svc:[REDACTED]@api.example.com/status", toolLogs[1]);
        Assert.DoesNotContain("CMD_BEARER_993", toolLogs[1]);
        Assert.DoesNotContain("CMD_PASS_994", toolLogs[1]);
        Assert.DoesNotContain("CMD_FLAG_995", toolLogs[1]);
        Assert.DoesNotContain("CMD_URLPASS_996", toolLogs[1]);

        // 3. Title-only fallback secrets scrubbed while preserving action and host.
        Assert.StartsWith("[gemini tool_use:external_tool] GET ", toolLogs[2]);
        Assert.Contains("https://svc:[REDACTED]@api.example.com", toolLogs[2]);
        Assert.DoesNotContain("TITLE_URLPASS_997", toolLogs[2]);
        Assert.DoesNotContain("TITLE_TOK_998", toolLogs[2]);
        Assert.DoesNotContain("TITLE_BASIC_999", toolLogs[2]);

        // 4. Command carrying a JSON body with quoted "password" / "api_key" fields is redacted while keeping curl context readable.
        Assert.StartsWith("[gemini tool_use:run_command] curl -X POST ", toolLogs[3]);
        Assert.Contains("https://api.example.com/login", toolLogs[3]);
        Assert.Contains("[REDACTED]", toolLogs[3]);
        Assert.DoesNotContain("JSON_BODY_SECRET_881", toolLogs[3]);
        Assert.DoesNotContain("JSON_KEY_SECRET_882", toolLogs[3]);

        // 5. Title-only JSON body with quoted "password" field is redacted while keeping path readable.
        Assert.StartsWith("[gemini tool_use:http_post] POST /login ", toolLogs[4]);
        Assert.Contains("[REDACTED]", toolLogs[4]);
        Assert.DoesNotContain("TITLE_JSON_SECRET_883", toolLogs[4]);
    }

    [Fact]
    public async Task GeminiExecutor_Oversized100kArgument_LogsBoundedPreviewAndCompletesTurnWithoutThrowing()
    {
        var logger = new CapturingLogger<GeminiExecutor>();
        await using var executor = CreateExecutor(logger, oversizedCase: true);

        var events = new List<Fleet.Agent.Models.AgentProgress>();
        await foreach (var ev in executor.ExecuteAsync("run oversized case"))
            events.Add(ev);

        Assert.Equal(2, events.Count(e => e.EventType == "tool_use"));
        var result = Assert.Single(events, e => e.EventType == "result");
        Assert.False(result.IsErrorResult);
        Assert.Equal("Done", result.FinalResult);

        var infoLogs = logger.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        var toolLogs = infoLogs.Where(m => m.StartsWith("[gemini tool_use:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, toolLogs.Count);
        Assert.StartsWith("[gemini tool_use:run_command] echo ", toolLogs[0]);
        Assert.EndsWith("…", toolLogs[0]);
        Assert.True(toolLogs[0].Length <= "[gemini tool_use:run_command] ".Length + 201);
        Assert.StartsWith("[gemini tool_use:bulk_write] ", toolLogs[1]);
        Assert.EndsWith("…", toolLogs[1]);
        Assert.True(toolLogs[1].Length <= "[gemini tool_use:bulk_write] ".Length + 201);
        Assert.Contains(infoLogs, m => m.Contains("Gemini turn completed", StringComparison.Ordinal));
    }

    [Fact]
    public void FormatToolArgsForLog_RespectsSmallerConfiguredLimitAndCollapsesNewlines()
    {
        var update = new JsonObject
        {
            ["args"] = new JsonObject { ["CommandLine"] = "line1\nline2\r\n" + new string('a', 120) },
        };
        var preview = GeminiExecutor.FormatToolArgsForLog(update, "line1\nline2\r\n" + new string('a', 120), configuredLimit: 30);
        Assert.DoesNotContain('\n', preview);
        Assert.DoesNotContain('\r', preview);
        Assert.EndsWith("…", preview);
        Assert.True(preview.Length <= 31);
    }

    /// <summary>The text of a message to a person: in the arguments of every call below (#868).</summary>
    private const string PrivateText = "synthetic private message body";

    [Theory]
    [InlineData("send_to_owner")]
    [InlineData("send_to_room")]
    [InlineData("send_to_user")]
    [InlineData("set_reaction")]
    public void CodexExecutor_NeverLogsTheTextOfAMessageToAPerson(string tool)
    {
        var logger = new CapturingLogger<CodexExecutor>();
        var options = Options.Create(new AgentOptions { Name = "agent1", Role = "developer", WorkDir = _workDir, Provider = "codex" });
        var executor = new CodexExecutor(
            options, Options.Create(new TelegramOptions()), new PromptBuilder(options, NullLogger<PromptBuilder>.Instance), logger);
        void Call(string server, string name) => executor.BuildItemStartedProgressForTests(new JsonObject
        {
            ["item"] = new JsonObject
            {
                ["type"] = "mcpToolCall",
                ["id"] = name,
                ["server"] = server,
                ["tool"] = name,
                ["arguments"] = new JsonObject { ["user_id"] = "user1", ["text"] = PrivateText },
            },
        });

        Call("fleet-comms", tool);
        Call("notes", "add_note");

        AssertOnlyTheOrdinaryCallShowsItsArguments(logger, $"[codex tool_use:{tool}] [not logged]");
    }

    [Theory]
    [InlineData("send_to_owner")]
    [InlineData("send_to_room")]
    [InlineData("send_to_user")]
    [InlineData("set_reaction")]
    public void ClaudeExecutor_NeverLogsTheTextOfAMessageToAPerson(string tool)
    {
        var logger = new CapturingLogger<ClaudeExecutor>();
        var options = Options.Create(new AgentOptions { Name = "agent1", Role = "developer", WorkDir = _workDir, Provider = "claude" });
        var executor = new ClaudeExecutor(options, logger, new PromptBuilder(options, NullLogger<PromptBuilder>.Instance));
        var name = $"mcp__fleet-comms__{tool}";
        var frame = $$$"""
            {"type":"assistant","message":{"content":[
              {"type":"tool_use","id":"toolu_1","name":"{{{name}}}","input":{"user_id":"user1","text":"{{{PrivateText}}}"}},
              {"type":"tool_use","id":"toolu_2","name":"mcp__notes__add_note","input":{"text":"{{{PrivateText}}}"}}
            ]},"parent_tool_use_id":null}
            """;

        executor.ParseAllProgressForTests(JsonSerializer.Deserialize<Fleet.Agent.Models.ClaudeStreamEvent>(frame)!);

        AssertOnlyTheOrdinaryCallShowsItsArguments(logger, $"Tool call: {name}([not logged])");
    }

    /// <summary>Under its own name, through the CLI's <c>call_mcp_tool</c>, and named only by a title.</summary>
    [Theory]
    [InlineData("send_to_owner")]
    [InlineData("send_to_room")]
    [InlineData("send_to_user")]
    [InlineData("set_reaction")]
    public async Task GeminiExecutor_NeverLogsTheTextOfAMessageToAPerson(string tool)
    {
        var logger = new CapturingLogger<GeminiExecutor>();
        var arguments = new { user_id = "user1", text = PrivateText };
        await using var executor = CreateExecutor(logger, toolCalls: JsonSerializer.Serialize(new object[]
        {
            new { name = $"mcp__fleet-comms__{tool}", args = arguments },
            new { name = "call_mcp_tool", args = new { ServerName = "fleet-comms", ToolName = tool, Arguments = arguments } },
            new { title = $"fleet-comms/{tool}", rawInput = arguments },
            new { title = $"{tool}: {PrivateText}" },
            new { name = "add_note", args = arguments },
        }));

        await foreach (var _ in executor.ExecuteAsync("send it")) { }

        AssertOnlyTheOrdinaryCallShowsItsArguments(
            logger,
            $"[gemini tool_use:mcp__fleet-comms__{tool}] [not logged]",
            "[gemini tool_use:call_mcp_tool] [not logged]",
            "[gemini tool_use:tool] [not logged]",
            "[gemini tool_use:tool] [not logged]");
    }

    /// <summary>Only the chat service's <c>set_reaction</c>, and only one that was made, is a reaction (#878).</summary>
    [Theory]
    [InlineData("""{"name":"mcp__fleet-comms__set_reaction"}""", "conversation_id", true)]
    [InlineData("""{"name":"call_mcp_tool","args":{"ServerName":"fleet-comms","ToolName":"set_reaction","Arguments":{}}}""", "conversation_id", true)]
    [InlineData("""{"title":"fleet-comms/set_reaction","rawInput":{}}""", "conversation_id", true)]
    [InlineData("""{"name":"mcp__fleet-comms__set_reaction","args":{"event_id":"e1"}}""", "error", false)]
    [InlineData("""{"name":"mcp__fleet-telegram__set_reaction"}""", "conversation_id", false)]
    [InlineData("""{"name":"mcp__fleet-comms__set_reaction"}""", null, false)]
    public async Task GeminiExecutor_ReportsAReactionThatWasMade(string call, string? answer, bool reacted)
    {
        var update = JsonNode.Parse(call)!.AsObject();
        update["status"] = "completed";
        if (answer is not null)
            update["rawOutput"] = JsonNode.Parse(ReactionTurnTests.AnswerOf(answer == "error" ? null : "e1"));
        await using var executor = CreateExecutor(new CapturingLogger<GeminiExecutor>(), toolCalls: $"[{update.ToJsonString()}]");

        var events = new List<Fleet.Agent.Models.AgentProgress>();
        await foreach (var progress in executor.ExecuteAsync("react")) events.Add(progress);

        Assert.Equal(reacted, events.Single(e => e.FinalResult is not null).Reacted);
    }

    /// <summary>
    /// The send calls are logged as <paramref name="sendLines"/>, in order, and the one line at any
    /// level that holds <see cref="PrivateText"/> is the ordinary tool's, whose preview stays.
    /// </summary>
    private static void AssertOnlyTheOrdinaryCallShowsItsArguments<T>(CapturingLogger<T> logger, params string[] sendLines)
    {
        Assert.Equal(sendLines, logger.Entries
            .Where(e => e.Level == LogLevel.Information && e.Message.Contains("[not logged]", StringComparison.Ordinal))
            .Select(e => e.Message));
        var shown = Assert.Single(logger.Entries, e => e.Message.Contains(PrivateText, StringComparison.Ordinal));
        Assert.Contains("add_note", shown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigureAgentLogging_DefaultsHttpClientAndAspNetCoreToWarning_AndPreservesFleetInformation()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.AddConfiguration(config.GetSection("Logging"));
            logging.ConfigureAgentLogging(config);
            logging.AddProvider(new DummyLoggerProvider());
        });

        using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<ILoggerFactory>();

        var httpLogger = factory.CreateLogger("System.Net.Http.HttpClient.JournalClient.LogicalHandler");
        Assert.False(httpLogger.IsEnabled(LogLevel.Information));
        Assert.True(httpLogger.IsEnabled(LogLevel.Warning));

        var aspNetLogger = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
        Assert.False(aspNetLogger.IsEnabled(LogLevel.Information));
        Assert.True(aspNetLogger.IsEnabled(LogLevel.Warning));

        var fleetLogger = factory.CreateLogger("Fleet.Agent.Services.GeminiExecutor");
        Assert.True(fleetLogger.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public void ConfigureAgentLogging_AllowsExplicitConfigurationOverrides()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:System.Net.Http.HttpClient"] = "Information",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Debug",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.AddConfiguration(config.GetSection("Logging"));
            logging.ConfigureAgentLogging(config);
            logging.AddProvider(new DummyLoggerProvider());
        });

        using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<ILoggerFactory>();

        Assert.True(factory.CreateLogger("System.Net.Http.HttpClient.JournalClient.LogicalHandler").IsEnabled(LogLevel.Information));
        Assert.True(factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Debug));
    }

    [Fact]
    public void BakedAppsettingsJson_SetsHttpClientAndAspNetCoreToWarning()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var path = Path.Combine(repoRoot, "src", "Fleet.Agent", "appsettings.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var levels = doc.RootElement.GetProperty("Logging").GetProperty("LogLevel");

        Assert.Equal("Information", levels.GetProperty("Default").GetString());
        Assert.Equal("Warning", levels.GetProperty("Microsoft.AspNetCore").GetString());
        Assert.Equal("Warning", levels.GetProperty("System.Net.Http.HttpClient").GetString());
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue(new LogEntry(logLevel, formatter(state, exception)));
    }

    private sealed class DummyLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => AlwaysEnabledLogger.Instance;
        public void Dispose() { }
    }

    private sealed class AlwaysEnabledLogger : ILogger
    {
        public static AlwaysEnabledLogger Instance { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
