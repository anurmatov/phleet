using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Agent.Tests.Harness;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

/// <summary>
/// #660 K3: a shared Telegram <c>send_message</c> call with <c>parts</c> (a whole photo as base64 and
/// the text sent with it), or with arguments that cannot be parsed, shows a fixed placeholder. Each
/// provider's real event parsing is driven with synthetic frames; the sentinels must not reach a
/// progress value, the chat's tool lines or final tool block, or the executor's log. A no-parts
/// <c>send_message</c> and an unrelated tool keep the display they always had.
/// </summary>
public sealed class MediaToolDisplayTests : IDisposable
{
    // Base64 of "SYNTHETIC-PHOTO-BYTES-SENTINEL": canonical, no padding and nothing a JSON or HTML
    // encoder would escape, so a leak cannot hide behind an escape sequence.
    private const string FileSentinel = "U1lOVEhFVElDLVBIT1RPLUJZVEVTLVNFTlRJTkVM";
    private const string TextSentinel = "TEXT-PART-SENTINEL-660";
    private const string PlainText = "PLAIN-TEXT-VISIBLE-660";
    private const string UnrelatedText = "UNRELATED-PARTS-VISIBLE-660";

    // Fragments too, so a cut preview of either sentinel is caught.
    private static readonly string[] Sentinels = [FileSentinel, FileSentinel[..16], TextSentinel, TextSentinel[..14]];

    private const string MultipartArgs =
        $$"""{"chat_id":"123","parts":[{"type":"text","text":"{{TextSentinel}}"},{"type":"file","kind":"photo","file_b64":"{{FileSentinel}}"}]}""";
    private const string PlainArgs = $$"""{"chat_id":"123","text":"{{PlainText}}"}""";
    private const string UnrelatedArgs = $$"""{"query":"q","parts":["{{UnrelatedText}}"]}""";

    /// <summary>Multipart arguments cut short: not a JSON object, and still carrying both sentinels.</summary>
    private static readonly string BrokenArgs = MultipartArgs[..^4];

    private readonly string _root = Path.Combine(TestTemp.Root, "media-tool-display-" + Guid.NewGuid().ToString("N"));

    public MediaToolDisplayTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── Claude ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Claude_MultipartAndUnparseableSendMessage_NeverShowTheirArguments()
    {
        const string sharedTool = "mcp__fleet-telegram__send_message";
        string[] lines =
        [
            ClaudeToolUse("toolu_1", sharedTool, MultipartArgs),
            ClaudeToolUse("toolu_2", sharedTool, PlainArgs),
            ClaudeToolUse("toolu_3", "mcp__fleet-memory__memory_search", UnrelatedArgs),
            // Arguments that are not an object: the frame cannot be read and is skipped.
            ClaudeToolUse("toolu_4", sharedTool, JsonSerializer.Serialize(BrokenArgs)),
            // A frame cut short.
            ClaudeToolUse("toolu_5", sharedTool, MultipartArgs)[..^30],
            """{"type":"result","subtype":"success","is_error":false,"num_turns":1,"session_id":"s_1","result":"done","modelUsage":{"synthetic-model":{"inputTokens":12,"outputTokens":3,"contextWindow":1000}}}""",
        ];

        var logs = new ListLogger<ClaudeExecutor>();
        var progress = await RunClaudeAsync(lines, logs);

        var calls = progress.Where(p => p.ToolName is not null).ToList();
        Assert.Equal([sharedTool, sharedTool, "mcp__fleet-memory__memory_search"], calls.Select(c => c.ToolName));
        Assert.Equal([MediaToolDisplay.Placeholder, PlainArgs, UnrelatedArgs], calls.Select(c => c.ToolArgs));
        Assert.Equal(["Using send_message", "Using send_message", "Using memory_search"], calls.Select(c => c.Summary));
        Assert.Contains(progress, p => p.Stats is not null);

        AssertNoSentinel(progress, logs);
        Assert.Contains(logs.Lines, l => l.Contains($"Tool call: {sharedTool}({MediaToolDisplay.Placeholder})", StringComparison.Ordinal));
        Assert.Contains(logs.Lines, l => l.Contains($"Tool call: {sharedTool}({PlainArgs})", StringComparison.Ordinal));
        Assert.Equal(2, logs.Lines.Count(l => l.Contains($"Skipping non-JSON stdout line: {MediaToolDisplay.RedactedLine}", StringComparison.Ordinal)));

        await AssertTelegramDisplayAsync(progress, "send_message", "memory_search");
    }

    private async Task<IReadOnlyList<AgentProgress>> RunClaudeAsync(IReadOnlyList<string> lines, ILogger<ClaudeExecutor> logger)
    {
        var options = Options.Create(new AgentOptions
        {
            Name = "agent-a", Role = "test", WorkDir = _root, Provider = "claude", MaxTurns = 100,
        });
        using var standIn = new StandInProcess();
        await using var executor = new ClaudeExecutor(options, logger, new PromptBuilder(options, NullLogger<PromptBuilder>.Instance));
        var stdin = new ProviderFrameReplay.SignalingTextWriter();
        executor.SetProcessForTests(standIn.Process);
        executor.SetStdinForTests(stdin);
        executor.SetEventChannelForTests(Channel.CreateUnbounded<ClaudeStreamEvent>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stdoutWriter = new AnonymousPipeServerStream(PipeDirection.Out);
        using var stdoutReader = new AnonymousPipeClientStream(PipeDirection.In, stdoutWriter.ClientSafePipeHandle);
        var reader = executor.RunStdoutReaderForTests(new StreamReader(stdoutReader), cts.Token);

        var turn = Task.Run(async () =>
        {
            var progress = new List<AgentProgress>();
            await foreach (var item in executor.ExecuteAsync("synthetic turn", ct: cts.Token))
                progress.Add(item);
            return progress;
        }, cts.Token);

        // Frames written before the prompt would be discarded as stale by the turn start.
        await stdin.WaitForWriteAsync(cts.Token);
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
        await stdoutWriter.WriteAsync(bytes, cts.Token);
        await stdoutWriter.FlushAsync(cts.Token);

        var result = await turn.WaitAsync(cts.Token);
        await cts.CancelAsync();
        try { await reader; } catch (OperationCanceledException) { }
        return result;
    }

    private static string ClaudeToolUse(string id, string name, string inputJson) =>
        $$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{id}}","name":"{{name}}","input":{{inputJson}}}]},"parent_tool_use_id":null}""";

    // ── Codex ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Codex_MultipartAndUnparseableSendMessage_NeverShowTheirArguments()
    {
        string[] lines =
        [
            """{"method":"turn/started","params":{"turn":{"id":"t_1"}}}""",
            CodexToolItem("i_1", "fleet-telegram", "send_message", MultipartArgs),
            CodexToolItem("i_2", "fleet-telegram", "send_message", PlainArgs),
            CodexToolItem("i_3", "fleet-memory", "memory_search", UnrelatedArgs),
            // Arguments the model wrote that are not a JSON object, carried as a string.
            CodexToolItem("i_4", "FLEET-TELEGRAM", "send_message", JsonSerializer.Serialize(BrokenArgs)),
            // A frame cut short.
            CodexToolItem("i_5", "fleet-telegram", "send_message", MultipartArgs)[..^30],
            """{"method":"item/completed","params":{"turnId":"t_1","item":{"id":"i_9","type":"agentMessage","phase":"final_answer","text":"done"}}}""",
            """{"method":"turn/completed","params":{"turnId":"t_1","turn":{"id":"t_1","status":"completed","durationMs":9}}}""",
        ];

        var logs = new ListLogger<CodexExecutor>();
        var agentOptions = Options.Create(new AgentOptions { Name = "agent-a", Role = "test", WorkDir = _root, Provider = "codex" });
        await using var executor = new CodexExecutor(
            agentOptions, Options.Create(new TelegramOptions { AttachmentDir = Path.Combine(_root, "attachments") }),
            new PromptBuilder(agentOptions, NullLogger<PromptBuilder>.Instance), logs);
        executor.SetNotificationChannelForTests(Channel.CreateUnbounded<JsonObject>());
        executor.SetThreadStateForTests("t_thread_1", "t_1");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stdout = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n")));
        await executor.RunStdoutReaderForTests(stdout, cts.Token);
        var progress = new List<AgentProgress>();
        await foreach (var item in executor.StreamTurnForTests("t_1", cts.Token))
            progress.Add(item);

        var calls = progress.Where(p => p.ToolName is not null).ToList();
        Assert.Equal(["send_message", "send_message", "memory_search", "send_message"], calls.Select(c => c.ToolName));
        Assert.Equal([MediaToolDisplay.Placeholder, PlainArgs, UnrelatedArgs, MediaToolDisplay.Placeholder], calls.Select(c => c.ToolArgs));
        Assert.Equal(["Using send_message", "Using send_message", "Using memory_search", "Using send_message"], calls.Select(c => c.Summary));

        AssertNoSentinel(progress, logs);
        Assert.Equal(2, logs.Lines.Count(l => l == $"[codex tool_use:send_message] {MediaToolDisplay.Placeholder}"));
        Assert.Contains($"[codex tool_use:send_message] {PlainArgs}", logs.Lines);
        Assert.Contains(logs.Lines, l => l.Contains($"malformed JSON-RPC line from app-server: {MediaToolDisplay.RedactedLine}", StringComparison.Ordinal));

        await AssertTelegramDisplayAsync(progress, "send_message", "memory_search");
    }

    private static string CodexToolItem(string id, string server, string tool, string argumentsJson) =>
        $$"""{"method":"item/started","params":{"turnId":"t_1","item":{"id":"{{id}}","type":"mcpToolCall","server":"{{server}}","tool":"{{tool}}","status":"inProgress","arguments":{{argumentsJson}}""" + "}}}";

    // ── Gemini (ACP) ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("send_message")]
    [InlineData("mcp_fleet-telegram_send_message")]
    public async Task Gemini_MultipartAndUnparseableSendMessage_NeverShowTheirArguments(string sharedTool)
    {
        var updates = new JsonArray
        {
            AcpToolCall("tc-1", sharedTool, "send_message", JsonNode.Parse(MultipartArgs)),
            AcpToolCall("tc-2", sharedTool, "send_message", JsonNode.Parse(PlainArgs)),
            AcpToolCall("tc-3", "memory_search", "memory_search", JsonNode.Parse(UnrelatedArgs)),
            // Arguments that are not an object; the title, shown in their place, carries them.
            AcpToolCall("tc-4", sharedTool, $"send_message {BrokenArgs}", JsonValue.Create(BrokenArgs)),
            // No tool name and no arguments: only a title that names the tool and carries them.
            AcpToolCall("tc-5", null, $"send_message {MultipartArgs}", null),
            // A frame cut short.
            new JsonObject { ["raw"] = AcpUpdateLine(AcpToolCall("tc-6", sharedTool, "send_message", JsonNode.Parse(MultipartArgs)))[..^30] },
        };

        var logs = new ListLogger<GeminiExecutor>();
        var progress = await RunGeminiAsync(updates, logs);

        var calls = progress.Where(p => p.ToolName is not null).ToList();
        Assert.Equal([sharedTool, sharedTool, "memory_search", sharedTool, "tool"], calls.Select(c => c.ToolName));
        Assert.Equal(
            [MediaToolDisplay.Placeholder, PlainArgs, UnrelatedArgs, MediaToolDisplay.Placeholder, MediaToolDisplay.Placeholder],
            calls.Select(c => c.ToolArgs));
        Assert.Equal($"Using {sharedTool}: {PlainArgs}", calls[1].Summary);
        Assert.Equal($"Using memory_search: {UnrelatedArgs}", calls[2].Summary);
        Assert.Contains(progress, p => p.Stats is not null);

        AssertNoSentinel(progress, logs);
        Assert.Contains(logs.Lines, l => l.Contains("Ignoring malformed JSON line", StringComparison.Ordinal));

        await AssertTelegramDisplayAsync(progress, sharedTool, "memory_search");
    }

    private async Task<IReadOnlyList<AgentProgress>> RunGeminiAsync(JsonArray updates, ILogger<GeminiExecutor> logger)
    {
        var script = Path.Combine(_root, "fake_acp.py");
        var updatesPath = Path.Combine(_root, "updates.json");
        File.WriteAllText(script, FakeAcpScript);
        File.WriteAllText(updatesPath, updates.ToJsonString());

        var options = Options.Create(new AgentOptions
        {
            Name = "agent-a", Role = "test", WorkDir = _root, Provider = "gemini", Model = "gemini-4-neon-high",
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
            psi.ArgumentList.Add(script);
            foreach (var kv in original.Environment)
                psi.Environment[kv.Key] = kv.Value;
            psi.Environment["FAKE_ACP_UPDATES"] = updatesPath;
            return Process.Start(psi);
        }

        await using var executor = new GeminiExecutor(options, new PromptBuilder(options, NullLogger<PromptBuilder>.Instance), logger, Starter);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var progress = new List<AgentProgress>();
        await foreach (var item in executor.ExecuteAsync("synthetic turn", ct: cts.Token))
            progress.Add(item);
        return progress;
    }

    private static JsonObject AcpToolCall(string id, string? name, string title, JsonNode? rawInput)
    {
        var update = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = id, ["status"] = "in_progress", ["title"] = title };
        if (name is not null) update["name"] = name;
        if (rawInput is not null) update["rawInput"] = rawInput;
        return update;
    }

    private static string AcpUpdateLine(JsonObject update) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "session/update",
            ["params"] = new JsonObject { ["sessionId"] = "acp-sess-1", ["update"] = update },
        }.ToJsonString();

    private const string FakeAcpScript = """
        import json, os, sys

        with open(os.environ["FAKE_ACP_UPDATES"]) as f:
            updates = json.load(f)

        def send(obj):
            sys.stdout.write(json.dumps(obj) + "\n")
            sys.stdout.flush()

        for raw in sys.stdin:
            raw = raw.strip()
            if not raw:
                continue
            msg = json.loads(raw)
            method = msg.get("method")
            req_id = msg.get("id")
            params = msg.get("params") or {}
            if method == "initialize":
                send({"jsonrpc": "2.0", "id": req_id, "result": {"protocolVersion": 1, "agentCapabilities": {
                    "loadSession": True, "mcpCapabilities": {"http": True},
                    "_meta": {"antigravity": {"systemPrompt": {"append": True}}}}}})
            elif method == "session/new":
                send({"jsonrpc": "2.0", "id": req_id, "result": {"sessionId": "acp-sess-1", "configOptions": []}})
            elif method == "session/set_config_option":
                send({"jsonrpc": "2.0", "id": req_id, "result": {"configOptions": []}})
            elif method == "session/prompt":
                sid = params["sessionId"]
                for update in updates:
                    if "raw" in update:
                        sys.stdout.write(update["raw"] + "\n")
                        sys.stdout.flush()
                    else:
                        send({"jsonrpc": "2.0", "method": "session/update", "params": {"sessionId": sid, "update": update}})
                send({"jsonrpc": "2.0", "method": "session/update", "params": {"sessionId": sid,
                    "update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": "done"}}}})
                send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "end_turn",
                    "usage": {"inputTokens": 12, "outputTokens": 3, "totalTokens": 15}}})
            elif req_id is not None:
                send({"jsonrpc": "2.0", "id": req_id, "result": {}})
        """;

    // ── the chat: tool lines and the final tool block ────────────────────────

    /// <summary>
    /// Replays an executor's progress through the real turn (TaskManager, TurnRun) and Telegram
    /// transport, with tool lines and the stats footer on.
    /// </summary>
    private async Task AssertTelegramDisplayAsync(IReadOnlyList<AgentProgress> progress, string sharedName, string unrelatedName)
    {
        var rig = ReplyRig.Build(_root, showStats: true, journal: false);
        await rig.RunTurnAsync(GoldenRow.Chat, progress);

        var sent = rig.Bot.Calls.Select(c => string.Concat(c.Text, c.Caption, c.RichJson)).ToList();
        var decoded = sent.Select(text => WebUtility.HtmlDecode(text) ?? "").ToList();
        Assert.True(sent.Count >= 2, "expected tool lines and an answer");
        foreach (var text in sent.Concat(decoded))
            foreach (var sentinel in Sentinels)
                Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal);

        var shortName = sharedName.StartsWith("mcp__", StringComparison.Ordinal) ? "send_message" : sharedName;
        // The final tool block is the last send's blockquote.
        var block = decoded[^1][decoded[^1].LastIndexOf("<blockquote expandable>", StringComparison.Ordinal)..];
        Assert.Contains($"{shortName}({MediaToolDisplay.Placeholder})", block, StringComparison.Ordinal);
        Assert.Contains($"{shortName}({PlainArgs})", block, StringComparison.Ordinal);
        Assert.Contains($"{unrelatedName}({UnrelatedArgs})", block, StringComparison.Ordinal);

        var toolLines = string.Join("\n", decoded.SkipLast(1));
        Assert.Contains($"{MediaToolDisplay.Placeholder})", toolLines, StringComparison.Ordinal);
        Assert.Contains(PlainText, toolLines, StringComparison.Ordinal);
        Assert.Contains(UnrelatedText, toolLines, StringComparison.Ordinal);
    }

    private static void AssertNoSentinel<T>(IEnumerable<AgentProgress> progress, ListLogger<T> logs)
    {
        var shown = progress.SelectMany(p => new[] { p.Summary, p.ToolName, p.ToolArgs, p.Narration, p.FinalResult, p.StructuredOutput })
            .Where(text => text is not null)
            .Concat(logs.Lines)
            .ToList();
        Assert.NotEmpty(logs.Lines);
        foreach (var text in shown)
            foreach (var sentinel in Sentinels)
                Assert.DoesNotContain(sentinel, text!, StringComparison.Ordinal);
    }

    // ── the helper ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("mcp__fleet-telegram__send_message", true)]
    [InlineData("MCP__Fleet-Telegram__Send_Message", true)]
    [InlineData("send_message", true)]
    [InlineData("mcp_fleet-telegram_send_message", true)]
    [InlineData("fleet-telegram/send_message", true)]
    [InlineData("fleet_telegram.send_message", true)]
    [InlineData("mcp__fleet-telegram__send_to_ceo", false)]
    [InlineData("mcp__fleet-telegram__send_message_v2", false)]
    [InlineData("mcp__fleet-bridge__send_message", false)]
    [InlineData("mcp__fleet-telegramsend_message", false)]
    [InlineData("SendMessage", false)]
    [InlineData(null, false)]
    public void IsSharedSendMessage_ByName(string? name, bool expected) =>
        Assert.Equal(expected, MediaToolDisplay.IsSharedSendMessage(name));

    [Theory]
    [InlineData("fleet-telegram", "send_message", true)]
    [InlineData("Fleet-Telegram", "SEND_MESSAGE", true)]
    [InlineData(null, "send_message", true)]
    [InlineData("fleet-telegram", "set_reaction", false)]
    [InlineData("fleet-bridge", "send_message", false)]
    [InlineData("fleet-telegram", null, false)]
    public void IsSharedSendMessage_ByServerAndTool(string? server, string? tool, bool expected) =>
        Assert.Equal(expected, MediaToolDisplay.IsSharedSendMessage(server, tool));

    [Theory]
    [InlineData(MultipartArgs, true)]
    [InlineData("""{"chat_id":"1","Parts":[]}""", true)]
    [InlineData("""{"chat_id":"1","parts":null}""", true)]
    [InlineData("""{"chat_id":"1","text":"x","parse_mode":"html"}""", false)]
    [InlineData("""{"chat_id":"1","text":"x","nested":{"parts":[]}}""", false)]
    [InlineData("{}", false)]
    [InlineData("\"{\\\"parts\\\":[]}\"", true)]
    [InlineData("[]", true)]
    [InlineData("{\"chat_id\":", true)]
    [InlineData(null, false)]
    public void IsSensitiveArguments(string? arguments, bool expected) =>
        Assert.Equal(expected, MediaToolDisplay.IsSensitiveArguments(arguments));

    [Fact]
    public void Line_HidesOnlyLinesThatNameTheTool()
    {
        Assert.Equal(MediaToolDisplay.RedactedLine, MediaToolDisplay.Line($"tool call fleet-telegram/SEND_MESSAGE {TextSentinel}"));
        Assert.Equal("an unrelated diagnostic", MediaToolDisplay.Line("an unrelated diagnostic"));
    }

    /// <summary>Records every formatted log line, any level, from any thread; an exception is kept with it.</summary>
    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => [.. _lines];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue(exception is null ? formatter(state, exception) : $"{formatter(state, exception)} {exception}");
    }
}
