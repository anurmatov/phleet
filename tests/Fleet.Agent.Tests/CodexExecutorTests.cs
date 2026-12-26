using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Agent.Services.HostedProviders;
using Fleet.Agent.Tests.Harness;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

public partial class CodexExecutorTests
{
    /// <summary>A thread as codex answers for one it saved: not ephemeral, with its rollout path.</summary>
    private static JsonObject SavedThread(string id) => new()
    {
        ["id"] = id,
        ["ephemeral"] = false,
        ["path"] = $"/home/agent/.codex/sessions/rollout-{id}.jsonl",
    };

    private static CodexExecutor CreateExecutor(
        string attachmentDir = "/workspace/attachments",
        Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process?>? processStarter = null,
        ILogger<CodexExecutor>? logger = null,
        string? model = null,
        string workDir = "/workspace",
        Func<string, string?>? environmentReader = null,
        HostedProviderAdapterHost? adapterHost = null,
        string? effort = null,
        string? codexOssBaseUrl = null,
        int? contextWindow = null,
        string? harnessExtra = null,
        bool readRateLimitsAtStart = false,
        SkillsHolder? skills = null)
    {
        var agentOptions = Options.Create(new AgentOptions
        {
            Name = "test",
            Role = "test",
            WorkDir = workDir,
            Provider = "codex",
        });
        if (model is not null)
            agentOptions.Value.Model = model;
        agentOptions.Value.Effort = effort;
        agentOptions.Value.CodexOssBaseUrl = codexOssBaseUrl;
        agentOptions.Value.ContextWindow = contextWindow;
        agentOptions.Value.HarnessExtra = harnessExtra;
        var telegramOptions = Options.Create(new TelegramOptions
        {
            AttachmentDir = attachmentDir,
        });
        var promptBuilder = new PromptBuilder(agentOptions, NullLogger<PromptBuilder>.Instance, skills: skills);
        var resolvedLogger = logger ?? NullLogger<CodexExecutor>.Instance;
        return processStarter is null && environmentReader is null && !readRateLimitsAtStart
            ? new CodexExecutor(agentOptions, telegramOptions, promptBuilder, resolvedLogger, adapterHost)
            : new CodexExecutor(
                agentOptions, telegramOptions, promptBuilder, resolvedLogger,
                processStarter ?? System.Diagnostics.Process.Start, environmentReader, adapterHost,
                readRateLimitsAtStart: readRateLimitsAtStart);
    }

    /// <summary>Captures log messages for assertion in tests.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Messages.Add(message);
            Entries.Add((logLevel, message));
        }
    }

    [Fact]
    public async Task EnsureProcessReady_StartFailureExhaustsRetryBudget()
    {
        var attempts = 0;
        var executor = CreateExecutor(processStarter: _ =>
        {
            attempts++;
            return null;
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.EnsureProcessReadyForTestsAsync());

        Assert.Contains("after 3 attempts", ex.Message);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task StreamTurn_IgnoresStaleTurnNotifications()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-new");

        await channel.Writer.WriteAsync(TurnCompleted("turn-old", "stale"));
        await channel.Writer.WriteAsync(TurnStarted("turn-new"));
        await channel.Writer.WriteAsync(TurnCompleted("turn-new", "fresh"));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-new"));

        Assert.Equal(2, progress.Count);
        Assert.Equal("system", progress[0].EventType);
        Assert.Equal("result", progress[1].EventType);
        Assert.Equal("fresh", progress[1].FinalResult);
        Assert.Null(executor.ActiveTurnIdForTests);
    }

    [Fact]
    public async Task StreamTurn_ProcessCrashMidTurn_ReturnsErrorAndClearsActiveTurn()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));

        var final = Assert.Single(progress);
        Assert.True(final.IsErrorResult);
        Assert.Contains("exited unexpectedly", final.FinalResult);
        Assert.Null(executor.ActiveTurnIdForTests);
    }

    [Fact]
    public async Task StreamTurn_Cancelled_DrainsInterruptedTurnAndClearsActiveTurn()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        await channel.Writer.WriteAsync(TokenUsage("turn-1", 12, 7));
        await channel.Writer.WriteAsync(TurnCompleted("turn-1", "", "interrupted"));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in executor.StreamTurnForTests("turn-1", cts.Token))
            {
            }
        });

        Assert.Null(executor.ActiveTurnIdForTests);
        Assert.False(channel.Reader.TryRead(out _));
    }

    private static async Task<List<AgentProgress>> CollectAsync(IAsyncEnumerable<AgentProgress> progressStream)
    {
        var progress = new List<AgentProgress>();
        await foreach (var item in progressStream)
            progress.Add(item);
        return progress;
    }

    private static JsonObject TurnStarted(string turnId) =>
        new()
        {
            ["method"] = "turn/started",
            ["params"] = new JsonObject
            {
                ["threadId"] = "thread-1",
                ["turn"] = new JsonObject
                {
                    ["id"] = turnId,
                },
            },
        };

    private static JsonObject TurnCompleted(string turnId, string assistantText, string status = "completed") =>
        new()
        {
            ["method"] = "turn/completed",
            ["params"] = new JsonObject
            {
                ["threadId"] = "thread-1",
                ["turn"] = new JsonObject
                {
                    ["id"] = turnId,
                    ["status"] = status,
                    ["durationMs"] = 1,
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "agentMessage",
                            ["text"] = assistantText,
                        },
                    },
                },
            },
        };

    // Real-wire protocol: text arrives via item/completed(agentMessage) before turn/completed.
    // turn.items in turn/completed is always empty on the live codex app-server.
    [Fact]
    public async Task StreamTurn_AgentMessageViaItemCompleted_UsesAccumulatedText()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        await channel.Writer.WriteAsync(TurnStarted("turn-1"));
        await channel.Writer.WriteAsync(ItemCompleted("turn-1", "agentMessage", "hello from codex"));
        // turn/completed with no items — matches real wire protocol
        await channel.Writer.WriteAsync(TurnCompletedNoItems("turn-1"));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));

        var final = progress.Last(p => p.FinalResult is not null);
        Assert.Equal("hello from codex", final.FinalResult);
        Assert.False(final.IsErrorResult);
    }

    // ── mid-turn messages (#286) ─────────────────────────────────────────────

    // A message is mid-turn text only once a tool item has started after it, and it leaves on that
    // item's event. The turn's last message is the answer and is never sent as narration.
    [Fact]
    public async Task StreamTurn_MessageFollowedByATool_LeavesAsNarrationOnThatTool_AndTheAnswerDoesNot()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        await channel.Writer.WriteAsync(TurnStarted("turn-1"));
        await channel.Writer.WriteAsync(ItemCompleted("turn-1", "agentMessage", "Checking the build first."));
        await channel.Writer.WriteAsync(ToolStarted("turn-1", "dotnet build"));
        await channel.Writer.WriteAsync(ToolStarted("turn-1", "dotnet test"));
        await channel.Writer.WriteAsync(ItemCompleted("turn-1", "agentMessage", "The build is green."));
        await channel.Writer.WriteAsync(TurnCompletedNoItems("turn-1"));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));

        var narrated = Assert.Single(progress, p => p.Narration is not null);
        Assert.Equal("Checking the build first.", narrated.Narration);
        Assert.Equal("shell", narrated.ToolName);
        Assert.Equal("dotnet build", narrated.ToolArgs);
        Assert.Equal("The build is green.", progress.Last(p => p.FinalResult is not null).FinalResult);
    }

    // A message the model declared its final answer is never narration, whatever follows it.
    [Fact]
    public async Task StreamTurn_ADeclaredFinalAnswer_IsNeverNarration()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        var final = ItemCompleted("turn-1", "agentMessage", "This is the answer.");
        final["params"]!["item"]!["phase"] = "final_answer";
        await channel.Writer.WriteAsync(TurnStarted("turn-1"));
        await channel.Writer.WriteAsync(final);
        await channel.Writer.WriteAsync(ToolStarted("turn-1", "true"));
        await channel.Writer.WriteAsync(TurnCompletedNoItems("turn-1"));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));

        Assert.DoesNotContain(progress, p => p.Narration is not null);
        Assert.Equal("This is the answer.", progress.Last(p => p.FinalResult is not null).FinalResult);
    }

    private static JsonObject ToolStarted(string turnId, string command) =>
        new()
        {
            ["method"] = "item/started",
            ["params"] = new JsonObject
            {
                ["turnId"] = turnId,
                ["item"] = new JsonObject { ["type"] = "commandExecution", ["command"] = command },
            },
        };

    // Fallback: when no item/completed(agentMessage) was received, use turn.items.
    // This matches the test fixture shape and guards against future protocol changes.
    [Fact]
    public async Task StreamTurn_AgentMessageInTurnItems_FallsBackToExtractAssistantText()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        // TurnCompleted puts agentMessage in turn.items — the fallback path
        await channel.Writer.WriteAsync(TurnCompleted("turn-1", "fallback text"));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));

        var final = progress.Single(p => p.FinalResult is not null);
        Assert.Equal("fallback text", final.FinalResult);
        Assert.False(final.IsErrorResult);
    }

    private static JsonObject TokenUsage(string turnId, int inputTokens, int outputTokens) =>
        new()
        {
            ["method"] = "thread/tokenUsage/updated",
            ["params"] = new JsonObject
            {
                ["turnId"] = turnId,
                ["tokenUsage"] = new JsonObject
                {
                    ["last"] = new JsonObject
                    {
                        ["inputTokens"] = inputTokens,
                        ["outputTokens"] = outputTokens,
                    },
                },
            },
        };

    // Matches the real wire protocol: item/completed with the given item type and text.
    private static JsonObject ItemCompleted(string turnId, string itemType, string text) =>
        new()
        {
            ["method"] = "item/completed",
            ["params"] = new JsonObject
            {
                ["turnId"] = turnId,
                ["item"] = new JsonObject
                {
                    ["type"] = itemType,
                    ["text"] = text,
                },
            },
        };

    // turn/completed with no items array — matches the real wire protocol where the
    // assistant text arrives via item/completed(agentMessage) before turn/completed.
    private static JsonObject TurnCompletedNoItems(string turnId, string status = "completed") =>
        new()
        {
            ["method"] = "turn/completed",
            ["params"] = new JsonObject
            {
                ["threadId"] = "thread-1",
                ["turn"] = new JsonObject
                {
                    ["id"] = turnId,
                    ["status"] = status,
                    ["durationMs"] = 1,
                    // Intentionally no "items" key — production codex app-server omits it.
                },
            },
        };

    // Concurrent ExecuteAsync calls must queue rather than throw. We hold _turnLock externally,
    // start an ExecuteAsync iteration in the background (which blocks waiting for the lock),
    // then release — verifying the second caller got the lock and proceeded (failing on process
    // startup as expected, but NOT throwing the old "refused to start a second turn" error).
    [Fact]
    public async Task ExecuteAsync_ConcurrentCalls_AreSerialized()
    {
        var executor = CreateExecutor(processStarter: _ => null);

        // Hold the turn lock externally so the background call has to wait.
        await executor.TurnLockForTests.WaitAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Exception? caughtEx = null;
        var backgroundTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in executor.ExecuteAsync("task", ct: cts.Token)) { }
            }
            catch (Exception ex)
            {
                caughtEx = ex;
            }
        });

        // Give the background task time to start and reach _turnLock.WaitAsync.
        await Task.Delay(50);
        Assert.False(backgroundTask.IsCompleted, "ExecuteAsync should be waiting on _turnLock");

        // Release the lock — the background call should now proceed (and fail on process startup).
        executor.TurnLockForTests.Release();
        await backgroundTask;

        // The failure must be the startup-exhaustion error, not the old single-flight throw.
        Assert.NotNull(caughtEx);
        Assert.IsType<InvalidOperationException>(caughtEx);
        Assert.DoesNotContain("refused to start a second turn", caughtEx.Message);
        Assert.Contains("3 attempts", caughtEx.Message);
    }

    [Theory]
    [InlineData(-32600, "no active turn to steer", true)]
    [InlineData(-32600, "expected active turn id `old` but found `new`", true)]
    [InlineData(-32600, "other invalid request", false)]
    [InlineData(-32000, "no active turn to steer", false)]
    public void IsTurnSteerPreconditionFailure_MatchesOnlyTurnBoundaryErrors(long code, string message, bool expected)
    {
        Assert.Equal(expected, CodexExecutor.IsTurnSteerPreconditionFailureForTests(code, message));
    }

    // BuildItemStartedProgress must emit a [codex tool_use:...] log line for every tool item,
    // mirroring ClaudeExecutor's tool-call logger for observability parity.
    [Fact]
    public void BuildItemStartedProgress_LogsToolUse()
    {
        var capturer = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(logger: capturer);

        var progress = executor.BuildItemStartedProgressForTests(Item("commandExecution", item => item["command"] = "ls -la"));

        Assert.NotNull(progress);
        Assert.Equal("tool_use", progress.EventType);

        Assert.Contains(capturer.Messages, m => m == "[codex tool_use:shell] ls -la");
    }

    // ── tool items: names, summaries, and the kinds beyond the first three ───

    // `command` is the whole command line (the item has no separate arguments), so it is the
    // call's ARGUMENT. As the tool name it reached clients in turn.progress, and the chat line
    // printed it twice.
    [Fact]
    public void CommandExecution_IsAShellCall_AndTheCommandIsItsArgument_NeverItsName()
    {
        const string command = "cd /workspace/example &&\ndotnet build --nologo";

        var progress = CreateExecutor().BuildItemStartedProgressForTests(Item("commandExecution", item => item["command"] = command))!;

        Assert.Equal("shell", progress.ToolName);
        Assert.Equal("Running: cd /workspace/example && dotnet build --nologo", progress.Summary);
        Assert.Equal("cd /workspace/example && dotnet build --nologo", progress.ToolArgs);
        // "Using …" is what makes the chat line append the arguments: a shell call must not, or
        // the command is shown twice.
        Assert.False(progress.Summary.StartsWith("Using", StringComparison.Ordinal));
        Assert.True(progress.IsSignificant);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"\"")]
    [InlineData("42")]
    [InlineData("[\"ls\"]")]
    public void CommandExecution_WithoutAUsableCommand_IsStillAShellCall(string? commandJson)
    {
        var progress = CreateExecutor().BuildItemStartedProgressForTests(Item("commandExecution", item =>
        {
            if (commandJson is not null) item["command"] = JsonNode.Parse(commandJson);
        }))!;

        Assert.Equal("shell", progress.ToolName);
        Assert.Equal("Running a shell command", progress.Summary);
        Assert.Equal("{}", progress.ToolArgs);
    }

    [Fact]
    public void FileChange_IsAnEdit_NamingTheChangedPaths_AndNeverTheDiff()
    {
        static JsonObject Change(string path, JsonObject kind) => new()
        {
            ["path"] = path, ["kind"] = kind, ["diff"] = "@@ -1 +1 @@\n-synthetic-old-line\n+synthetic-new-line",
        };

        var progress = CreateExecutor().BuildItemStartedProgressForTests(Item("fileChange", item =>
        {
            item["status"] = "inProgress";
            item["changes"] = new JsonArray
            {
                Change("/workspace/example/src/A.cs", new JsonObject { ["type"] = "update", ["move_path"] = null }),
                Change("/workspace/example/src/B.cs", new JsonObject { ["type"] = "add" }),
                Change("/workspace/example/src/C.cs", new JsonObject { ["type"] = "delete" }),
                Change("/workspace/example/src/D.cs", new JsonObject { ["type"] = "update", ["move_path"] = "/workspace/example/src/E.cs" }),
            };
        }))!;

        const string paths = "/workspace/example/src/A.cs, /workspace/example/src/B.cs (new), "
            + "/workspace/example/src/C.cs (deleted), /workspace/example/src/D.cs → /workspace/example/src/E.cs";
        Assert.Equal("tool_use", progress.EventType);
        Assert.Equal("edit", progress.ToolName);
        Assert.Equal("Editing " + paths, progress.Summary);
        Assert.Equal(paths, progress.ToolArgs);
        Assert.True(progress.IsSignificant);
        Assert.DoesNotContain("synthetic-old-line", progress.Summary + progress.ToolArgs, StringComparison.Ordinal);
    }

    [Fact]
    public void WebSearch_WithItsQuery_IsReportedWhenItStarts()
    {
        var progress = CreateExecutor().BuildItemStartedProgressForTests(Item("webSearch", item => item["query"] = "synthetic query"))!;

        Assert.Equal("web_search", progress.ToolName);
        Assert.Equal("Searching web: \"synthetic query\"", progress.Summary);
        Assert.Equal("synthetic query", progress.ToolArgs);
        Assert.True(progress.IsSignificant);
    }

    // The item may start before its query is known. Reporting it then would put an empty search
    // in the chat; it is reported once, when the completed item carries the query.
    [Fact]
    public void WebSearch_StartingWithoutAQuery_IsReportedOnce_WhenItCompletes()
    {
        var executor = CreateExecutor();

        Assert.Null(executor.BuildItemStartedProgressForTests(Item("webSearch", item => item["query"] = "")));

        JsonObject Completed() => Item("webSearch", item =>
        {
            item["query"] = "synthetic query";
            item["action"] = new JsonObject { ["type"] = "search", ["query"] = "synthetic query" };
        });
        var reported = executor.BuildItemCompletedProgressForTests(Completed())!;
        Assert.Equal("tool_use", reported.EventType);
        Assert.Equal("web_search", reported.ToolName);
        Assert.Equal("Searching web: \"synthetic query\"", reported.Summary);
        Assert.True(reported.IsSignificant);

        var again = executor.BuildItemCompletedProgressForTests(Completed())!;
        Assert.Equal("tool_result", again.EventType);
        Assert.Null(again.ToolName);
    }

    [Theory]
    [InlineData("{\"type\":\"openPage\",\"url\":\"https://example.com/docs\"}", "Opening page: https://example.com/docs")]
    [InlineData("{\"type\":\"findInPage\",\"url\":\"https://example.com/docs\",\"pattern\":\"marker\"}", "Finding in page: \"marker\" in https://example.com/docs")]
    [InlineData("{\"type\":\"search\",\"queries\":[\"first\",\"second\"]}", "Searching web: \"first; second\"")]
    public void WebSearch_ShowsWhatItsActionDoes(string actionJson, string summary)
    {
        var progress = CreateExecutor().BuildItemStartedProgressForTests(Item("webSearch", item =>
        {
            item["query"] = "";
            item["action"] = JsonNode.Parse(actionJson);
        }))!;

        Assert.Equal("web_search", progress.ToolName);
        Assert.Equal(summary, progress.Summary);
    }

    [Fact]
    public void CollabAgentToolCall_IsAnAgentCall_WithItsToolAndAShortFormOfThePrompt()
    {
        var prompt = "Find every caller of the synthetic method\nand report them. " + new string('x', 300);

        var progress = CreateExecutor().BuildItemStartedProgressForTests(Item("collabAgentToolCall", item =>
        {
            item["tool"] = "spawnAgent";
            item["status"] = "inProgress";
            item["model"] = "model-a";
            item["prompt"] = prompt;
        }))!;

        var singleLine = prompt.Replace('\n', ' ');
        Assert.Equal("agent", progress.ToolName);
        Assert.Equal("Agent spawnAgent: " + singleLine[..120] + "...", progress.Summary);
        var args = JsonNode.Parse(progress.ToolArgs!)!;
        Assert.Equal("spawnAgent", args["tool"]!.GetValue<string>());
        Assert.Equal("model-a", args["model"]!.GetValue<string>());
        Assert.Equal(prompt, args["prompt"]!.GetValue<string>());
        Assert.True(progress.IsSignificant);
    }

    [Fact]
    public void CollabAgentToolCall_WithoutAPrompt_NamesItsTool()
    {
        var progress = CreateExecutor().BuildItemStartedProgressForTests(Item("collabAgentToolCall", item => item["tool"] = "wait"))!;

        Assert.Equal("agent", progress.ToolName);
        Assert.Equal("Agent wait", progress.Summary);
        Assert.Equal("{\"tool\":\"wait\"}", progress.ToolArgs);
    }

    [Fact]
    public void ImageView_AndImageGeneration_AreOneShortLineEach()
    {
        var executor = CreateExecutor();

        var view = executor.BuildItemStartedProgressForTests(Item("imageView", item => item["path"] = "/workspace/example/shot.png"))!;
        Assert.Equal("image_view", view.ToolName);
        Assert.Equal("Viewing image /workspace/example/shot.png", view.Summary);
        Assert.Equal("/workspace/example/shot.png", view.ToolArgs);

        var generation = executor.BuildItemStartedProgressForTests(Item("imageGeneration", item => item["status"] = "in_progress"))!;
        Assert.Equal("image_generation", generation.ToolName);
        Assert.Equal("Generating an image", generation.Summary);
        Assert.True(view.IsSignificant && generation.IsSignificant);
    }

    [Theory]
    [InlineData("reasoning")]
    [InlineData("plan")]
    [InlineData("userMessage")]
    [InlineData("contextCompaction")]
    [InlineData("sleep")]
    [InlineData("subAgentActivity")]
    public void AnItemThatIsNotAToolCall_IsNotReported(string itemType)
    {
        var executor = CreateExecutor();

        Assert.Null(executor.BuildItemStartedProgressForTests(Item(itemType)));
        Assert.Null(executor.BuildItemCompletedProgressForTests(Item(itemType)));
    }

    public static TheoryData<string, string> ToolItems() => new()
    {
        { "{\"type\":\"commandExecution\",\"id\":\"item_1\",\"command\":\"dotnet build\"}", "shell" },
        { "{\"type\":\"mcpToolCall\",\"id\":\"item_1\",\"tool\":\"read_file\",\"arguments\":{}}", "read_file" },
        { "{\"type\":\"dynamicToolCall\",\"id\":\"item_1\",\"tool\":\"lookup\",\"arguments\":{}}", "lookup" },
        { "{\"type\":\"fileChange\",\"id\":\"item_1\",\"status\":\"inProgress\",\"changes\":[{\"path\":\"/workspace/example/a.txt\",\"kind\":{\"type\":\"add\"},\"diff\":\"\"}]}", "edit" },
        { "{\"type\":\"webSearch\",\"id\":\"item_1\",\"query\":\"synthetic query\"}", "web_search" },
        { "{\"type\":\"collabAgentToolCall\",\"id\":\"item_1\",\"tool\":\"spawnAgent\",\"prompt\":\"synthetic prompt\"}", "agent" },
        { "{\"type\":\"imageView\",\"id\":\"item_1\",\"path\":\"/workspace/example/shot.png\"}", "image_view" },
        { "{\"type\":\"imageGeneration\",\"id\":\"item_1\",\"status\":\"in_progress\"}", "image_generation" },
    };

    [Theory]
    [MemberData(nameof(ToolItems))]
    public void EveryToolItem_IsLoggedUnderItsToolName(string itemJson, string toolName)
    {
        var capturer = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(logger: capturer);

        var progress = executor.BuildItemStartedProgressForTests(new JsonObject { ["item"] = JsonNode.Parse(itemJson) })!;

        Assert.Equal(toolName, progress.ToolName);
        Assert.Contains(capturer.Messages, m => m.StartsWith($"[codex tool_use:{toolName}] ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task McpImageResultIsOwnedByItsTurnAndNeverIncludedInProgressText()
    {
        const string image = """
            {"type":"mcpToolCall","id":"capture","result":{"content":[
              {"type":"text","text":"capture ready"},
              {"type":"image","mimeType":"image/png","data":"AQIDBA==","text":"AQIDBA=="}
            ]}}
            """;
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(logger: logger);
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        void WriteImage(string turnId) => Assert.True(channel.Writer.TryWrite(new JsonObject
        {
            ["method"] = "item/completed",
            ["params"] = new JsonObject { ["turnId"] = turnId, ["item"] = JsonNode.Parse(image) },
        }));
        WriteImage("stale-turn");
        WriteImage("turn-1");
        Assert.True(channel.Writer.TryWrite(ItemCompleted("turn-1", "agentMessage", "[IMAGE:mcp]")));
        Assert.True(channel.Writer.TryWrite(TurnCompletedNoItems("turn-1")));
        Assert.True(channel.Writer.TryWrite(TurnCompletedNoItems("turn-2")));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));
        Assert.Equal("capture ready", Assert.Single(progress, p => p.EventType == "tool_result").Summary);
        var captured = Assert.Single(progress.Last().McpImages!);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, captured.Bytes);
        Assert.DoesNotContain(logger.Messages, message => message.Contains("AQIDBA==", StringComparison.Ordinal));
        Assert.Null((await CollectAsync(executor.StreamTurnForTests("turn-2"))).Last().McpImages);
    }

    /// <summary>Only the chat service's <c>set_reaction</c>, and only one that was made, is a reaction (#878).</summary>
    [Theory]
    [InlineData("fleet-comms", "e1", true)]
    [InlineData("fleet-comms", null, false)]
    [InlineData("fleet-telegram", "e1", false)]
    public async Task ATurnReportsAReactionThatWasMade(string server, string? eventId, bool reacted)
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");
        channel.Writer.TryWrite(new JsonObject
        {
            ["method"] = "item/completed",
            ["params"] = new JsonObject
            {
                ["turnId"] = "turn-1",
                ["item"] = new JsonObject
                {
                    ["type"] = "mcpToolCall", ["id"] = "react", ["server"] = server, ["tool"] = "set_reaction",
                    ["status"] = "completed", ["arguments"] = new JsonObject { ["event_id"] = "e1" },
                    ["result"] = JsonNode.Parse(ReactionTurnTests.AnswerOf(eventId)),
                },
            },
        });
        channel.Writer.TryWrite(ItemCompleted("turn-1", "agentMessage", "IDLE"));
        channel.Writer.TryWrite(TurnCompletedNoItems("turn-1"));
        channel.Writer.TryComplete();

        Assert.Equal(reacted, (await CollectAsync(executor.StreamTurnForTests("turn-1"))).Last().Reacted);
    }

    // Mid-turn text before a tool item of ANY mapped kind leaves as that item's narration. Before
    // the other kinds were mapped, text written ahead of a file edit waited for the next shell or
    // MCP call and was attributed to it, or was never sent at all.
    [Theory]
    [MemberData(nameof(ToolItems))]
    public async Task StreamTurn_TextBeforeAToolItemOfAnyKind_IsThatItemsNarration(string itemJson, string toolName)
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        JsonObject ItemNotification(string method) => new()
        {
            ["method"] = method,
            ["params"] = new JsonObject { ["turnId"] = "turn-1", ["item"] = JsonNode.Parse(itemJson) },
        };
        await channel.Writer.WriteAsync(TurnStarted("turn-1"));
        await channel.Writer.WriteAsync(ItemCompleted("turn-1", "agentMessage", "Doing the next step now."));
        await channel.Writer.WriteAsync(ItemNotification("item/started"));
        await channel.Writer.WriteAsync(ItemNotification("item/completed"));
        await channel.Writer.WriteAsync(ToolStarted("turn-1", "dotnet test"));
        await channel.Writer.WriteAsync(ItemCompleted("turn-1", "agentMessage", "All done."));
        await channel.Writer.WriteAsync(TurnCompletedNoItems("turn-1"));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));

        var narrated = Assert.Single(progress, p => p.Narration is not null);
        Assert.Equal("Doing the next step now.", narrated.Narration);
        Assert.Equal(toolName, narrated.ToolName);
        // One tool_use per item, and the started item's completion is a tool_result like any other.
        Assert.Equal([toolName, "shell"], progress.Where(p => p.EventType == "tool_use").Select(p => p.ToolName));
        var completion = Assert.Single(progress, p => p.EventType == "tool_result");
        Assert.False(completion.IsSignificant);
        Assert.Equal("All done.", progress.Last(p => p.FinalResult is not null).FinalResult);
    }

    // Through the turn reader: a search that starts without its query is one tool_use, raised by
    // its completion, and the text written before it is its narration.
    [Fact]
    public async Task StreamTurn_ASearchWhoseQueryArrivesWithItsCompletion_IsReportedOnce_WithItsNarration()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        JsonObject Search(string method, string query) => new()
        {
            ["method"] = method,
            ["params"] = new JsonObject
            {
                ["turnId"] = "turn-1",
                ["item"] = new JsonObject { ["type"] = "webSearch", ["id"] = "ws_1", ["query"] = query },
            },
        };
        await channel.Writer.WriteAsync(TurnStarted("turn-1"));
        await channel.Writer.WriteAsync(ItemCompleted("turn-1", "agentMessage", "Looking it up."));
        await channel.Writer.WriteAsync(Search("item/started", ""));
        await channel.Writer.WriteAsync(Search("item/completed", "synthetic query"));
        await channel.Writer.WriteAsync(ItemCompleted("turn-1", "agentMessage", "Found it."));
        await channel.Writer.WriteAsync(TurnCompletedNoItems("turn-1"));
        channel.Writer.TryComplete();

        var progress = await CollectAsync(executor.StreamTurnForTests("turn-1"));

        var search = Assert.Single(progress, p => p.EventType == "tool_use");
        Assert.Equal("web_search", search.ToolName);
        Assert.Equal("Searching web: \"synthetic query\"", search.Summary);
        Assert.Equal("Looking it up.", search.Narration);
        Assert.DoesNotContain(progress, p => p.EventType == "tool_result");
    }

    /// <summary>An item of the pinned protocol's <c>ThreadItem</c> shape, wrapped as notification params.</summary>
    private static JsonObject Item(string type, Action<JsonObject>? fill = null)
    {
        var item = new JsonObject { ["type"] = type, ["id"] = "item_1" };
        fill?.Invoke(item);
        return new JsonObject { ["item"] = item };
    }

    private static JsonObject AgentMessageParams(string? phase, string? text = null) =>
        new()
        {
            ["item"] = new JsonObject
            {
                ["type"] = "agentMessage",
                ["phase"] = phase,
                ["text"] = text ?? "hello",
            },
        };

    [Fact]
    public void BuildItemStartedProgress_AgentMessage_FinalAnswerPhase_SetsFlag()
    {
        var executor = CreateExecutor();
        Assert.False(executor.TurnHasFinalAnswerPhaseForTests);

        executor.BuildItemStartedProgressForTests(AgentMessageParams("final_answer"));

        Assert.True(executor.TurnHasFinalAnswerPhaseForTests);
    }

    [Fact]
    public void BuildItemCompletedProgress_AgentMessage_FinalAnswerPhase_SetsFlag()
    {
        var executor = CreateExecutor();

        executor.BuildItemCompletedProgressForTests(AgentMessageParams("final_answer", "done"));

        Assert.True(executor.TurnHasFinalAnswerPhaseForTests);
    }

    [Fact]
    public void BuildItemStartedProgress_AgentMessage_CommentaryPhase_DoesNotSetFlag()
    {
        var executor = CreateExecutor();

        executor.BuildItemStartedProgressForTests(AgentMessageParams("commentary"));

        Assert.False(executor.TurnHasFinalAnswerPhaseForTests);
    }

    [Fact]
    public void BuildItemStartedProgress_AgentMessage_NoPhase_DoesNotSetFlag()
    {
        var executor = CreateExecutor();
        // Build params without the phase key at all.
        var @params = new JsonObject
        {
            ["item"] = new JsonObject
            {
                ["type"] = "agentMessage",
                ["text"] = "thinking…",
            },
        };

        executor.BuildItemStartedProgressForTests(@params);

        Assert.False(executor.TurnHasFinalAnswerPhaseForTests);
    }

    [Fact]
    public async Task TryInjectMessageAsync_WhenFlagSet_ReturnsNoActiveTurn()
    {
        var executor = CreateExecutor();
        // Simulate having an active turn so the process check would pass.
        executor.SetThreadStateForTests("thread-1", "turn-1");
        // Manually trip the flag via BuildItemStartedProgress.
        executor.BuildItemStartedProgressForTests(AgentMessageParams("final_answer"));

        var result = await executor.TryInjectMessageAsync("late message", null, null, CancellationToken.None);

        Assert.Equal(MidTurnInjectionStatus.NoActiveTurn, result.Status);
        Assert.Contains("final_answer", result.Error ?? "");
    }

    // ── Local model providers (#325) ──────────────────────────────────────────────────────────

    [Theory]
    // Both built-in local providers, matched case-insensitively.
    [InlineData("ollama/gpt-oss:20b", "ollama", "gpt-oss:20b")]
    [InlineData("OLLAMA/gpt-oss:20b", "ollama", "gpt-oss:20b")]
    [InlineData("lmstudio/qwen3-coder", "lmstudio", "qwen3-coder")]
    // A slash alone is not a provider prefix — these must pass through untouched.
    [InlineData("gpt-5", null, "gpt-5")]
    [InlineData("owl/t-lite", null, "owl/t-lite")]
    [InlineData("/gpt-oss:20b", null, "/gpt-oss:20b")]
    [InlineData("ollama/", null, "ollama/")]
    public void SplitLocalModel_RecognisesOnlyBuiltInProviderPrefixes(
        string configured, string? expectedProvider, string expectedModel)
    {
        var (provider, model) = CodexExecutor.SplitLocalModel(configured);

        Assert.Equal(expectedProvider, provider);
        Assert.Equal(expectedModel, model);
    }

    [Theory]
    // Prefixed model, nothing to reach it with — the fault the host-start gate exists for.
    [InlineData("ollama/gpt-oss:20b", null, true)]
    [InlineData("ollama/gpt-oss:20b", "", true)]
    [InlineData("ollama/gpt-oss:20b", "   ", true)]
    [InlineData("lmstudio/qwen3-coder", null, true)]
    // Configured, or not opted in at all.
    [InlineData("ollama/gpt-oss:20b", "http://host.docker.internal:11434/v1", false)]
    [InlineData("gpt-5", null, false)]
    [InlineData("owl/t-lite", null, false)]
    public void DescribeLocalModelFault_FlagsOnlyPrefixedModelsWithNoBaseUrl(
        string model, string? ossBaseUrl, bool expectFault)
    {
        var fault = CodexExecutor.DescribeLocalModelFault(model, ossBaseUrl);

        if (!expectFault)
        {
            Assert.Null(fault);
            return;
        }

        Assert.NotNull(fault);
        Assert.Contains("CODEX_OSS_BASE_URL", fault);
        Assert.Contains(model, fault);
    }

    [Fact]
    public async Task EnsureProcessReady_LocalProviderWithoutBaseUrl_FailsFastBeforeSpawningCodex()
    {
        var starts = 0;
        var executor = CreateExecutor(
            model: "ollama/gpt-oss:20b",
            environmentReader: _ => null,
            processStarter: _ => { starts++; return null; });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.EnsureProcessReadyForTestsAsync());

        Assert.Contains("CODEX_OSS_BASE_URL", ex.Message);
        Assert.Contains("ollama/gpt-oss:20b", ex.Message);
        // A configuration fault must not spend the crash-loop budget, and must never leave a
        // codex process running against codex's own localhost default.
        Assert.Equal(0, starts);
        Assert.DoesNotContain("3 attempts", ex.Message);
    }

    [Fact]
    public async Task EnsureProcessReady_LocalProviderWithBlankBaseUrl_FailsFast()
    {
        var executor = CreateExecutor(
            model: "ollama/gpt-oss:20b",
            environmentReader: _ => "   ",
            processStarter: _ => null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.EnsureProcessReadyForTestsAsync());

        Assert.Contains("CODEX_OSS_BASE_URL", ex.Message);
    }

    [Fact]
    public async Task ThreadStart_PrefixedModel_SendsSplitModelAndModelProvider()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: "ollama/gpt-oss:20b",
            workDir: workspace.Path,
            environmentReader: key =>
                key == "CODEX_OSS_BASE_URL" ? "http://host.docker.internal:11434/v1" : null,
            processStarter: capture.Start);

        var startParams = await DriveThreadStartAsync(executor, capture);

        // No Agent:CodexOssBaseUrl, so the harness mode is cloud (#460): only its defaults in config.
        Assert.Equal(
            ["model", "modelProvider", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
            startParams.Select(kv => kv.Key));
        Assert.Equal(CloudHarnessConfig, startParams["config"]!.ToJsonString());
        Assert.Equal("gpt-oss:20b", (string?)startParams["model"]);
        Assert.Equal("ollama", (string?)startParams["modelProvider"]);
        Assert.Equal(workspace.Path, (string?)startParams["cwd"]);
        Assert.Equal("never", (string?)startParams["approvalPolicy"]);
        Assert.Equal("danger-full-access", (string?)startParams["sandbox"]);
        Assert.Equal("phleet", (string?)startParams["serviceName"]);
        Assert.False((bool?)startParams["ephemeral"]);
    }

    // The regression that matters most: an agent that did not opt in must send the payload it
    // always sent, key for key and in the same order — no modelProvider key at all — plus only the
    // #460 cloud defaults in config.
    [Fact]
    public async Task ThreadStart_UnprefixedModel_SendsPayloadUnchanged()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: "gpt-5",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start);

        var startParams = await DriveThreadStartAsync(executor, capture);

        Assert.Equal(
            ["model", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
            startParams.Select(kv => kv.Key));
        Assert.Equal(CloudHarnessConfig, startParams["config"]!.ToJsonString());
        Assert.Equal("gpt-5", (string?)startParams["model"]);
        Assert.Equal(workspace.Path, (string?)startParams["cwd"]);
        Assert.Equal("never", (string?)startParams["approvalPolicy"]);
        Assert.Equal("danger-full-access", (string?)startParams["sandbox"]);
        Assert.Equal("phleet", (string?)startParams["serviceName"]);
        Assert.False((bool?)startParams["ephemeral"]);
    }

    // ── #335: hosted providers ──────────────────────────────────────────────

    /// <summary>A real loopback forwarder host, so the executor awaits a genuine endpoint.</summary>
    private static async Task<HostedProviderAdapterHost> StartAdapterHostAsync(string model = "zai/glm-5.3")
    {
        var options = Options.Create(new AgentOptions
        {
            Name = "test", Role = "test", WorkDir = "/workspace", Provider = "codex", Model = model,
            HostedProvider = true,
        });
        var keyStore = new HostedProviderKeyStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"unused-{Guid.NewGuid():N}"));
        var host = new HostedProviderAdapterHost(options, keyStore, NullLoggerFactory.Instance);
        await host.StartAsync(CancellationToken.None);
        return host;
    }

    [Fact]
    public async Task ThreadStart_Zai_SendsTheExactD3Payload_WithTheHostToken()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        await using var adapter = await StartAdapterHostAsync();
        var endpoint = await adapter.Endpoint;
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(
            model: "zai/glm-5.3",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            adapterHost: adapter,
            logger: logger);

        var startParams = await DriveThreadStartAsync(executor, capture, echoedProvider: "phleet_zai");

        Assert.Equal(
            ["model", "modelProvider", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
            startParams.Select(kv => kv.Key));
        Assert.Equal("glm-5.3", (string?)startParams["model"]);
        Assert.Equal("phleet_zai", (string?)startParams["modelProvider"]);

        var expectedConfig = new JsonObject
        {
            ["model_providers.phleet_zai.name"] = "Z.ai GLM Coding Plan (phleet)",
            ["model_providers.phleet_zai.base_url"] = $"http://127.0.0.1:{endpoint.BaseAddress.Port}/zai",
            ["model_providers.phleet_zai.wire_api"] = "responses",
            ["model_providers.phleet_zai.requires_openai_auth"] = false,
            ["model_providers.phleet_zai.supports_websockets"] = false,
            ["model_providers.phleet_zai.stream_idle_timeout_ms"] = 300000,
            ["model_providers.phleet_zai.request_max_retries"] = 2,
            ["model_providers.phleet_zai.stream_max_retries"] = 2,
            ["model_providers.phleet_zai.http_headers"] = new JsonObject
            {
                ["x-phleet-forwarder-token"] = endpoint.Token,
            },
            // #460: the cloud defaults follow and never replace a provider key.
            ["features.apps"] = false,
            ["features.remote_plugin"] = false,
            ["features.skill_mcp_dependency_install"] = false,
        };
        Assert.Equal(expectedConfig.ToJsonString(), startParams["config"]!.ToJsonString());
        var config = startParams["config"]!.ToJsonString();
        Assert.DoesNotContain("env_key", config);
        Assert.DoesNotContain("env_http_headers", config);
        Assert.DoesNotContain("experimental_bearer_token", config);

        Assert.Equal(workspace.Path, (string?)startParams["cwd"]);
        Assert.Equal("never", (string?)startParams["approvalPolicy"]);
        Assert.Equal("phleet", (string?)startParams["serviceName"]);
        Assert.False((bool?)startParams["ephemeral"]);

        // D10: the token reaches codex through thread/start only — not its argv, not its
        // environment, not a log line.
        var psi = capture.LastStartInfo!;
        Assert.DoesNotContain(endpoint.Token, psi.Arguments);
        Assert.DoesNotContain(psi.Environment.Values, v => v is not null && v.Contains(endpoint.Token));
        Assert.DoesNotContain(logger.Messages, m => m.Contains(endpoint.Token));
    }

    /// <summary>
    /// AC2: an unknown prefix is inert — the payload carries no provider, and config holds only the
    /// #460 cloud defaults.
    /// </summary>
    [Fact]
    public async Task ThreadStart_UnknownPrefix_CarriesNoModelProvider_AndOnlyTheCloudDefaults()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: "acme/x",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start);

        var startParams = await DriveThreadStartAsync(executor, capture);

        Assert.Equal(
            ["model", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
            startParams.Select(kv => kv.Key));
        Assert.Equal(CloudHarnessConfig, startParams["config"]!.ToJsonString());
        Assert.Equal("acme/x", (string?)startParams["model"]);
    }

    [Fact]
    public async Task ThreadStart_HostedProviderNotEchoed_FailsStartup()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        await using var adapter = await StartAdapterHostAsync();
        var executor = CreateExecutor(
            model: "zai/glm-5.3",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            adapterHost: adapter);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // Answers every request — initialize and thread/start, on every retry — with a codex that
        // ran the thread on its default provider.
        var responder = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject
                {
                    ["thread"] = SavedThread("thread-1"),
                    ["modelProvider"] = "openai",
                }, cts.Token);
            }
        }, cts.Token);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.EnsureProcessReadyForTestsAsync(cts.Token));
        cts.Cancel();

        Assert.Contains("did not echo modelProvider 'phleet_zai'", ex.Message);
    }

    [Fact]
    public async Task HostedModelWithNoAdapterRegistered_FailsStartup()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: "zai/glm-5.3",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var responder = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
                await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject(), cts.Token);
        }, cts.Token);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.EnsureProcessReadyForTestsAsync(cts.Token));
        cts.Cancel();

        Assert.Contains("no loopback adapter is registered", ex.Message);
    }

    /// <summary>
    /// AC2 / D7: Z.ai gets <c>low</c> and <c>high</c> only. Any other value is omitted, never
    /// remapped, with exactly one Warning naming it. Other models are unaffected.
    /// </summary>
    [Theory]
    [InlineData("zai/glm-5.3", "low", "low")]
    [InlineData("zai/glm-5.3", "high", "high")]
    [InlineData("zai/glm-5.3", "medium", null)]
    [InlineData("zai/glm-5.3", "xhigh", null)]
    [InlineData("zai/glm-5.3", "minimal", null)]
    [InlineData("gpt-5", "xhigh", "xhigh")]
    [InlineData("acme/x", "medium", "medium")]
    public void Effort_IsForwardedOnlyWhenTheProviderAcceptsIt(string model, string codexEffort, string? expected)
    {
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(model: model, logger: logger);

        Assert.Equal(expected, executor.FilterEffortForProvider(codexEffort));
        Assert.Equal(expected is null ? 1 : 0, logger.Messages.Count(m => m.Contains($"effort '{codexEffort}' is not forwarded")));
    }

    [Fact]
    public void Effort_OmittedWarningIsLoggedOnce()
    {
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(model: "zai/glm-5.3", logger: logger);

        executor.FilterEffortForProvider("xhigh");
        executor.FilterEffortForProvider("xhigh");

        Assert.Single(logger.Messages, m => m.Contains("is not forwarded"));
    }

    /// <summary>
    /// AC3: whatever the model, the codex process is started without the key in its environment,
    /// even when the parent process has it.
    /// </summary>
    [Theory]
    [InlineData("gpt-5")]
    [InlineData("ollama/gpt-oss:20b")]
    [InlineData("acme/x")]
    [InlineData("zai/glm-5.3")]
    public async Task StartProcess_StripsEveryHostedKeyFromCodexEnvironment(string model)
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        await using var adapter = await StartAdapterHostAsync();
        var hosted = model.StartsWith("zai/", StringComparison.Ordinal);
        var previous = HostedModelProviders.KeyEnvVars.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in HostedModelProviders.KeyEnvVars)
                Environment.SetEnvironmentVariable(key, "parent-process-value");

            var executor = CreateExecutor(
                model: model,
                workDir: workspace.Path,
                environmentReader: key => key == "CODEX_OSS_BASE_URL" ? "http://127.0.0.1:11434/v1" : null,
                processStarter: capture.Start,
                adapterHost: hosted ? adapter : null);

            await DriveThreadStartAsync(executor, capture, echoedProvider: hosted ? "phleet_zai" : null);

            var psi = capture.LastStartInfo!;
            Assert.NotEmpty(HostedModelProviders.KeyEnvVars);
            foreach (var key in HostedModelProviders.KeyEnvVars)
                Assert.False(psi.Environment.ContainsKey(key), $"{key} reached the codex environment");
            // The rest of the environment is still inherited.
            Assert.True(psi.Environment.ContainsKey("PATH"));
        }
        finally
        {
            foreach (var (key, value) in previous)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    // ── #382: codex local model mode ─────────────────────────────────────────

    private const string ConfigOssBaseUrl = "http://inference-host:11434/v1";
    private const string InheritedOssBaseUrl = "http://other-host:11434/v1";

    private static readonly string[] BaselineThreadStartKeys =
        ["model", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"];

    /// <summary>#460: what every cloud codex thread now carries in <c>config</c>.</summary>
    private const string CloudHarnessConfig =
        """{"features.apps":false,"features.remote_plugin":false,"features.skill_mcp_dependency_install":false}""";

    /// <summary>
    /// AC6: the provisioned agent's <c>thread/start</c> carries the provider, the bare tag and the
    /// window, and the codex child gets the config URL even though the container inherited another.
    /// </summary>
    [Fact]
    public async Task ThreadStart_LocalModelFromAgentConfig_SendsContextWindowAndOverridesTheInheritedUrl()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var logger = new CapturingLogger<CodexExecutor>();
        var previous = Environment.GetEnvironmentVariable("CODEX_OSS_BASE_URL");
        try
        {
            // The real process environment, which ProcessStartInfo copies, and the executor's view of it.
            Environment.SetEnvironmentVariable("CODEX_OSS_BASE_URL", InheritedOssBaseUrl);
            var executor = CreateExecutor(
                model: "ollama/qwen3.8:27b",
                workDir: workspace.Path,
                environmentReader: key => key == "CODEX_OSS_BASE_URL" ? InheritedOssBaseUrl : null,
                processStarter: capture.Start,
                logger: logger,
                codexOssBaseUrl: ConfigOssBaseUrl,
                contextWindow: 131072);

            var startParams = await DriveThreadStartAsync(executor, capture);

            Assert.Equal(
                ["model", "modelProvider", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
                startParams.Select(kv => kv.Key));
            Assert.Equal("qwen3.8:27b", (string?)startParams["model"]);
            Assert.Equal("ollama", (string?)startParams["modelProvider"]);
            // The window first, then the #460 local defaults (tool_output_token_limit = 131072 / 16).
            Assert.Equal(
                """{"model_context_window":131072,"web_search":"disabled","features.view_image":false,"model_reasoning_summary":"none","tool_output_token_limit":8192,"features.apps":false,"features.remote_plugin":false,"features.skill_mcp_dependency_install":false}""",
                startParams["config"]!.ToJsonString());
            Assert.DoesNotContain("model_auto_compact_token_limit", startParams.ToJsonString());

            Assert.Equal(ConfigOssBaseUrl, capture.LastStartInfo!.Environment["CODEX_OSS_BASE_URL"]);

            Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(
                "inherited CODEX_OSS_BASE_URL is superseded by Agent:CodexOssBaseUrl"));
            Assert.DoesNotContain(logger.Messages, m => m.Contains("other-host"));
            Assert.Contains(logger.Messages, m => m.Contains("local inference")
                && m.Contains($"CODEX_OSS_BASE_URL={ConfigOssBaseUrl}")
                && m.Contains("source=agent config")
                && m.Contains("contextWindow=131072"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_OSS_BASE_URL", previous);
        }
    }

    /// <summary>
    /// The override is applied on every start, but a restart loop names the superseded Env Ref once.
    /// </summary>
    [Fact]
    public async Task StartProcess_ConfigUrlOverride_WarnsOncePerExecutor()
    {
        var starts = new List<System.Diagnostics.ProcessStartInfo>();
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(
            model: "ollama/qwen3.8:27b",
            environmentReader: key => key == "CODEX_OSS_BASE_URL" ? InheritedOssBaseUrl : null,
            processStarter: psi => { starts.Add(psi); return null; },
            logger: logger,
            codexOssBaseUrl: ConfigOssBaseUrl);

        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.EnsureProcessReadyForTestsAsync());

        Assert.Equal(3, starts.Count);
        Assert.All(starts, psi => Assert.Equal(ConfigOssBaseUrl, psi.Environment["CODEX_OSS_BASE_URL"]));
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("superseded"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData(ConfigOssBaseUrl)]
    public async Task StartProcess_ConfigUrl_NoWarningWhenNothingDifferentIsInherited(string? inherited)
    {
        var starts = new List<System.Diagnostics.ProcessStartInfo>();
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(
            model: "ollama/qwen3.8:27b",
            environmentReader: key => key == "CODEX_OSS_BASE_URL" ? inherited : null,
            processStarter: psi => { starts.Add(psi); return null; },
            logger: logger,
            codexOssBaseUrl: ConfigOssBaseUrl);

        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.EnsureProcessReadyForTestsAsync());

        Assert.All(starts, psi => Assert.Equal(ConfigOssBaseUrl, psi.Environment["CODEX_OSS_BASE_URL"]));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("superseded"));
    }

    [Fact]
    public async Task ThreadStart_LocalModelWithoutContextWindow_SendsNoWindowAndNoOutputLimit()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: "ollama/qwen3.8:27b",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            codexOssBaseUrl: ConfigOssBaseUrl);

        var startParams = await DriveThreadStartAsync(executor, capture);

        Assert.Equal(
            ["model", "modelProvider", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
            startParams.Select(kv => kv.Key));
        // #460: the local defaults, without the two window-derived values.
        Assert.Equal(
            """{"web_search":"disabled","features.view_image":false,"model_reasoning_summary":"none","features.apps":false,"features.remote_plugin":false,"features.skill_mcp_dependency_install":false}""",
            startParams["config"]!.ToJsonString());
    }

    /// <summary>
    /// AC7, legacy: an Env Ref-only agent sends today's payload and its child inherits the
    /// environment untouched; the source is named in the log.
    /// </summary>
    [Fact]
    public async Task ThreadStart_LegacyEnvOnly_PayloadAndChildEnvironmentUnchanged()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(
            model: "ollama/qwen3.8:27b",
            workDir: workspace.Path,
            environmentReader: key => key == "CODEX_OSS_BASE_URL" ? InheritedOssBaseUrl : null,
            processStarter: capture.Start,
            logger: logger);

        var startParams = await DriveThreadStartAsync(executor, capture);

        // Legacy Env Ref agents are cloud for the harness (#460), as the orchestrator computes them.
        Assert.Equal(
            ["model", "modelProvider", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
            startParams.Select(kv => kv.Key));
        Assert.Equal(CloudHarnessConfig, startParams["config"]!.ToJsonString());
        var psi = capture.LastStartInfo!;
        Assert.Equal(
            Environment.GetEnvironmentVariable("CODEX_OSS_BASE_URL"),
            psi.Environment.TryGetValue("CODEX_OSS_BASE_URL", out var value) ? value : null);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("superseded"));
        Assert.Contains(logger.Messages, m => m.Contains("source=legacy env") && m.Contains("contextWindow=unset"));
    }

    /// <summary>
    /// AC7 and MUST NOT: a window configured on a cloud or unknown-prefix model changes nothing.
    /// </summary>
    [Theory]
    [InlineData("gpt-5")]
    [InlineData("acme/x")]
    public async Task ThreadStart_CloudModel_IgnoresContextWindow(string model)
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: model,
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            contextWindow: 131072);

        var startParams = await DriveThreadStartAsync(executor, capture);

        Assert.Equal(BaselineThreadStartKeys, startParams.Select(kv => kv.Key));
        Assert.Equal(model, (string?)startParams["model"]);
        Assert.DoesNotContain("model_context_window", startParams.ToJsonString());
        Assert.Equal(CloudHarnessConfig, startParams["config"]!.ToJsonString());
    }

    /// <summary>AC7: the hosted config keys are exactly the D3 set, with no window merged in.</summary>
    [Fact]
    public async Task ThreadStart_HostedModel_IgnoresContextWindow()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        await using var adapter = await StartAdapterHostAsync();
        var executor = CreateExecutor(
            model: "zai/glm-5.3",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            adapterHost: adapter,
            contextWindow: 131072);

        var startParams = await DriveThreadStartAsync(executor, capture, echoedProvider: "phleet_zai");

        Assert.Equal(
            ["model", "modelProvider", "config", "cwd", "approvalPolicy", "sandbox", "serviceName", "baseInstructions", "ephemeral"],
            startParams.Select(kv => kv.Key));
        Assert.Equal(
            ["name", "base_url", "wire_api", "requires_openai_auth", "supports_websockets",
             "stream_idle_timeout_ms", "request_max_retries", "stream_max_retries", "http_headers"],
            startParams["config"]!.AsObject().Take(9).Select(kv => kv.Key["model_providers.phleet_zai.".Length..]));
        // Then only the #460 cloud defaults: a hosted provider is cloud mode.
        Assert.Equal(["features.apps", "features.remote_plugin", "features.skill_mcp_dependency_install"],
            startParams["config"]!.AsObject().Skip(9).Select(kv => kv.Key));
        Assert.DoesNotContain("model_context_window", startParams.ToJsonString());
    }

    [Fact]
    public void MergeModelContextWindow_KeepsEveryExistingConfigKey()
    {
        var startParams = new JsonObject
        {
            ["model"] = "m",
            ["config"] = new JsonObject { ["model_providers.p.name"] = "P", ["n"] = 2 },
        };

        CodexExecutor.MergeModelContextWindow(startParams, 131072);

        Assert.Equal(
            """{"model":"m","config":{"model_providers.p.name":"P","n":2,"model_context_window":131072}}""",
            startParams.ToJsonString());
    }

    [Fact]
    public void MergeModelContextWindow_CreatesConfigWhenAbsent()
    {
        var startParams = new JsonObject { ["model"] = "m" };

        CodexExecutor.MergeModelContextWindow(startParams, 131072);

        Assert.Equal("""{"model":"m","config":{"model_context_window":131072}}""", startParams.ToJsonString());
    }

    // ── #460: harness thread config ──────────────────────────────────────────

    /// <summary>AC-U3: a key already in <c>config</c> is never overwritten; the rest are added typed.</summary>
    [Fact]
    public void MergeHarnessThreadConfig_NeverOverwritesAnExistingKey()
    {
        var startParams = new JsonObject
        {
            ["model"] = "m",
            ["config"] = new JsonObject
            {
                ["model_providers.p.name"] = "P",
                ["model_context_window"] = 131072,
                ["web_search"] = "cached",
            },
        };

        CodexExecutor.MergeHarnessThreadConfig(startParams,
        [
            new("model_context_window", 1), new("web_search", "disabled"), new("features.view_image", false),
            new("tool_output_token_limit", 8192),
        ]);

        Assert.Equal(
            """{"model":"m","config":{"model_providers.p.name":"P","model_context_window":131072,"web_search":"cached","features.view_image":false,"tool_output_token_limit":8192}}""",
            startParams.ToJsonString());
    }

    [Fact]
    public void MergeHarnessThreadConfig_CreatesConfigWhenAbsent_AndAddsNothingForAnEmptyList()
    {
        var startParams = new JsonObject { ["model"] = "m" };
        CodexExecutor.MergeHarnessThreadConfig(startParams, []);
        Assert.Equal("""{"model":"m"}""", startParams.ToJsonString());

        CodexExecutor.MergeHarnessThreadConfig(startParams, [new("features.apps", false)]);
        Assert.Equal("""{"model":"m","config":{"features.apps":false}}""", startParams.ToJsonString());
    }

    /// <summary>
    /// AC-X3 (agent side): the real <c>thread/start</c> carries exactly the plan's thread config, after
    /// <c>model_context_window</c>, for a local agent with an extra.
    /// </summary>
    [Fact]
    public async Task ThreadStart_Local_CarriesThePlanThreadConfig_AfterTheWindow()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: "ollama/qwen3.8:27b",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            codexOssBaseUrl: ConfigOssBaseUrl,
            contextWindow: 131072,
            harnessExtra: "tool_output_token_limit = 12000\nmodel_reasoning_summary = \"concise\"");

        var startParams = await DriveThreadStartAsync(executor, capture);

        Assert.Equal(
            """{"model_context_window":131072,"web_search":"disabled","features.view_image":false,"model_reasoning_summary":"concise","tool_output_token_limit":12000,"features.apps":false,"features.remote_plugin":false,"features.skill_mcp_dependency_install":false}""",
            startParams["config"]!.ToJsonString());
        Assert.DoesNotContain("multi_agent", startParams.ToJsonString());
    }

    /// <summary>#460 owner direction: a family alias runs its mapped id; a dated id is sent as stored.</summary>
    [Theory]
    [InlineData("sol", "gpt-6.2-sol")]
    [InlineData("terra", "gpt-5.6-terra")]
    [InlineData("luna", "gpt-6-luna")]
    [InlineData("gpt-5.6-sol", "gpt-5.6-sol")]
    public async Task ThreadStart_CloudModel_SendsTheResolvedAliasOrTheStoredId(string stored, string sent)
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(model: stored, workDir: workspace.Path, environmentReader: _ => null, processStarter: capture.Start);

        var startParams = await DriveThreadStartAsync(executor, capture);

        Assert.Equal(sent, (string?)startParams["model"]);
        Assert.False(startParams.ContainsKey("modelProvider"));
    }

    /// <summary>MUST NOT 3: a hosted thread keeps every provider key; the defaults only add.</summary>
    [Fact]
    public async Task ThreadStart_Hosted_KeepsTheProviderKeys_AndAddsTheCloudDefaults()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        await using var adapter = await StartAdapterHostAsync();
        var executor = CreateExecutor(
            model: "zai/glm-5.3",
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            adapterHost: adapter);

        var startParams = await DriveThreadStartAsync(executor, capture, echoedProvider: "phleet_zai");

        var keys = startParams["config"]!.AsObject().Select(kv => kv.Key).ToList();
        Assert.Equal(9, keys.Count(k => k.StartsWith("model_providers.phleet_zai.", StringComparison.Ordinal)));
        Assert.Equal(["features.apps", "features.remote_plugin", "features.skill_mcp_dependency_install"], keys.Skip(9));
    }

    /// <summary>AC15: none and minimal reach turn/start verbatim, for cloud and local alike.</summary>
    [Theory]
    [InlineData("gpt-5", "none")]
    [InlineData("gpt-5", "minimal")]
    [InlineData("ollama/qwen3.8:27b", "none")]
    [InlineData("ollama/qwen3.8:27b", "minimal")]
    public async Task TurnStart_NoneAndMinimal_AreForwardedVerbatim(string model, string effort)
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            model: model,
            workDir: workspace.Path,
            environmentReader: _ => null,
            processStarter: capture.Start,
            effort: effort,
            codexOssBaseUrl: model.StartsWith("ollama/", StringComparison.Ordinal) ? ConfigOssBaseUrl : null);

        var turnStart = await DriveTurnStartAsync(executor, capture);

        Assert.Equal(effort, (string?)turnStart["effort"]);
    }

    // Round-tripped through the parser, as the stdout reader delivers every frame.
    private static JsonObject TokenUsageWithWindow(string turnId, long modelContextWindow) =>
        JsonNode.Parse(new JsonObject
        {
            ["method"] = "thread/tokenUsage/updated",
            ["params"] = new JsonObject
            {
                ["threadId"] = "thread-1",
                ["turnId"] = turnId,
                ["tokenUsage"] = new JsonObject
                {
                    ["last"] = new JsonObject { ["inputTokens"] = 12, ["outputTokens"] = 7 },
                    ["total"] = new JsonObject { ["inputTokens"] = 12, ["outputTokens"] = 7 },
                    ["modelContextWindow"] = modelContextWindow,
                },
            },
        }.ToJsonString())!.AsObject();

    private static JsonObject ThreadCompacted(string turnId) =>
        new()
        {
            ["method"] = "thread/compacted",
            ["params"] = new JsonObject { ["threadId"] = "thread-1", ["turnId"] = turnId },
        };

    private static JsonObject CompactionItemCompleted(string turnId) =>
        new()
        {
            ["method"] = "item/completed",
            ["params"] = new JsonObject
            {
                ["threadId"] = "thread-1",
                ["turnId"] = turnId,
                ["item"] = new JsonObject { ["type"] = "contextCompaction", ["id"] = "item-1" },
            },
        };

    private static async Task<CapturingLogger<CodexExecutor>> StreamLocalTurnAsync(
        string model, int? contextWindow, params JsonObject[] notifications)
    {
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(model: model, logger: logger, contextWindow: contextWindow);
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        foreach (var notification in notifications)
            await channel.Writer.WriteAsync(notification);
        await channel.Writer.WriteAsync(TurnCompleted("turn-1", "done"));

        await CollectAsync(executor.StreamTurnForTests("turn-1"));
        return logger;
    }

    [Fact]
    public async Task LocalModel_ReportsTheAppliedWindowOncePerThread()
    {
        // The first update belongs to a stale turn: it is observed before the turn filter.
        var logger = await StreamLocalTurnAsync(
            "ollama/qwen3.8:27b", 131072,
            TokenUsageWithWindow("turn-old", 124518), TokenUsageWithWindow("turn-1", 124518));

        var report = Assert.Single(logger.Entries, e => e.Message.Contains("modelContextWindow"));
        Assert.Equal(LogLevel.Information, report.Level);
        Assert.Equal("CodexExecutor: codex reports modelContextWindow 124518 (configured 131072)", report.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("did not apply"));
    }

    [Fact]
    public async Task LocalModel_ReportedWindowAboveConfigured_Warns()
    {
        var logger = await StreamLocalTurnAsync(
            "ollama/qwen3.8:27b", 131072, TokenUsageWithWindow("turn-1", 258400));

        Assert.Contains("CodexExecutor: codex reports modelContextWindow 258400 (configured 131072)", logger.Messages);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal(
            "CodexExecutor: codex did not apply model_context_window (reported 258400, configured 131072)",
            warning.Message);
    }

    [Fact]
    public async Task LocalModel_NoConfiguredWindow_ReportsUnsetAndNeverWarns()
    {
        var logger = await StreamLocalTurnAsync(
            "ollama/qwen3.8:27b", null, TokenUsageWithWindow("turn-1", 258400));

        Assert.Contains("CodexExecutor: codex reports modelContextWindow 258400 (configured unset)", logger.Messages);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task LocalModel_OneCompactionAnnouncedTwice_LogsOnce_AndASecondOneLogsAgain()
    {
        var logger = await StreamLocalTurnAsync(
            "ollama/qwen3.8:27b", 131072,
            CompactionItemCompleted("turn-1"), ThreadCompacted("turn-1"),
            ThreadCompacted("turn-1"), CompactionItemCompleted("turn-1"),
            ThreadCompacted("turn-other"));

        Assert.Equal(3, logger.Messages.Count(m => m == "CodexExecutor: codex compacted the thread context"));
    }

    [Theory]
    [InlineData("gpt-5")]
    [InlineData("zai/glm-5.3")]
    public async Task NonLocalModel_LogsNeitherWindowNorCompaction(string model)
    {
        var logger = await StreamLocalTurnAsync(
            model, 131072,
            TokenUsageWithWindow("turn-1", 258400), ThreadCompacted("turn-1"), CompactionItemCompleted("turn-1"));

        Assert.DoesNotContain(logger.Messages, m => m.Contains("modelContextWindow") || m.Contains("compacted"));
    }

    /// <summary>The interrupted-turn drain reads usage updates too, so it observes them as well.</summary>
    [Fact]
    public async Task LocalModel_InterruptedTurnDrain_ObservesTheWindowAndCompaction()
    {
        var logger = new CapturingLogger<CodexExecutor>();
        var executor = CreateExecutor(model: "ollama/qwen3.8:27b", logger: logger, contextWindow: 131072);
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        executor.SetThreadStateForTests("thread-1", "turn-1");

        await channel.Writer.WriteAsync(TokenUsageWithWindow("turn-1", 124518));
        await channel.Writer.WriteAsync(ThreadCompacted("turn-1"));
        await channel.Writer.WriteAsync(TurnCompleted("turn-1", "", "interrupted"));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in executor.StreamTurnForTests("turn-1", cts.Token))
            {
            }
        });

        Assert.Contains("CodexExecutor: codex reports modelContextWindow 124518 (configured 131072)", logger.Messages);
        Assert.Contains("CodexExecutor: codex compacted the thread context", logger.Messages);
    }

    /// <summary>
    /// Runs the real startup handshake against the stand-in app-server and returns the
    /// <c>thread/start</c> params exactly as they went over the wire.
    /// </summary>
    private static async Task<JsonObject> DriveThreadStartAsync(
        CodexExecutor executor, ThreadStartCapture capture, string? echoedProvider = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // The stand-in writes nothing to stdout, so the responder below is the only thing that can
        // complete a request — no echo can race it.
        var responder = Task.Run(async () =>
        {
            await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject(), cts.Token);
            var threadStart = new JsonObject
            {
                ["thread"] = SavedThread("thread-1"),
            };
            if (echoedProvider is not null)
                threadStart["modelProvider"] = echoedProvider;
            await executor.WaitAndCompleteNextPendingRequestForTests(threadStart, cts.Token);
        }, cts.Token);

        await executor.EnsureProcessReadyForTestsAsync(cts.Token);
        await responder;

        return capture.ReadThreadStartParams();
    }

    /// <summary>
    /// Runs one real turn against the stand-in app-server and returns the <c>turn/start</c> params
    /// exactly as they went over the wire. Closing the capture ends the stand-in, which the executor
    /// reports as an app-server exit, so the turn finishes without a scripted notification.
    /// </summary>
    private static async Task<JsonObject> DriveTurnStartAsync(CodexExecutor executor, ThreadStartCapture capture)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var responder = Task.Run(async () =>
        {
            await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject(), cts.Token);
            await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject
            {
                ["thread"] = SavedThread("thread-1"),
            }, cts.Token);
            await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject
            {
                ["turn"] = new JsonObject { ["id"] = "turn-1" },
            }, cts.Token);
        }, cts.Token);

        var turn = Task.Run(async () =>
        {
            await foreach (var _ in executor.ExecuteAsync("hello", ct: cts.Token)) { }
        }, cts.Token);

        await responder;
        // Set only once turn/start has been written and answered.
        while (executor.ActiveTurnIdForTests is null)
            await Task.Delay(1, cts.Token);

        var turnStart = capture.ReadParams("turn/start");
        await turn;
        return turnStart;
    }

    /// <summary>A throwaway <c>WorkDir</c>, because startup writes <c>system-prompt.md</c> into it.</summary>
    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace() => Directory.CreateDirectory(Path);

        public string Path { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"codex-ws-{Guid.NewGuid():N}");

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* teardown only */ }
        }
    }

    /// <summary>
    /// A stand-in codex app-server: <c>cat</c> redirected into a file, so it swallows every frame
    /// the executor writes and answers nothing. The frames stay on disk to be asserted, and the
    /// test — not an echo of its own request — decides each JSON-RPC response.
    /// </summary>
    /// <remarks>
    /// POSIX-only, like <see cref="StandInProcess"/>: the suite already hard-depends on
    /// <c>/bin/cat</c>, and a skipped provider test is an unmeasured provider reported as green.
    /// </remarks>
    // ── #726: rate-limit snapshots ─────────────────────────────────────────────

    private static JsonObject RateLimitsUpdated(JsonObject snapshot) =>
        new() { ["method"] = "account/rateLimits/updated", ["params"] = new JsonObject { ["rateLimits"] = snapshot } };

    private static JsonObject CodexSnapshot(int primaryUsed, string plan = "plus") => new()
    {
        ["limitId"] = "codex",
        ["planType"] = plan,
        ["primary"] = new JsonObject { ["usedPercent"] = primaryUsed, ["windowDurationMins"] = 300, ["resetsAt"] = 1_900_000_000L },
        ["secondary"] = new JsonObject { ["usedPercent"] = 12, ["windowDurationMins"] = 10080, ["resetsAt"] = null },
    };

    /// <summary>Runs the stdout reader over these app-server lines to their end.</summary>
    private static async Task ReadStdoutAsync(CodexExecutor executor, params JsonObject[] lines)
    {
        var text = string.Concat(lines.Select(l => l.ToJsonString() + "\n"));
        using var stdout = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        await executor.RunStdoutReaderForTests(stdout).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RateLimitsUpdated_BetweenTurns_IsAppliedAsStdoutReceivesIt_AndNotRestampedByTheNextTurn()
    {
        var executor = CreateExecutor();
        var channel = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(channel);
        Assert.Null(executor.Quota);

        var before = DateTimeOffset.UtcNow;
        await ReadStdoutAsync(executor, RateLimitsUpdated(CodexSnapshot(85)));
        var after = DateTimeOffset.UtcNow;

        // No turn ran: the heartbeat has it already, and no turn reader will see it again.
        var quota = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.InRange(quota.ObservedAt, before, after);
        Assert.False(channel.Reader.TryRead(out _));
        Assert.Equal(("codex", "warning", "plus"), (quota.Provider, quota.Status, quota.Plan));
        Assert.Equal(["five_hour", "seven_day"], quota.Windows.Select(w => w.Kind));
        Assert.Equal(85, quota.Windows[0].UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000L), quota.Windows[0].ResetsAt);
        Assert.Null(quota.Windows[1].ResetsAt);

        // The next turn leaves it as it was.
        var turn = Channel.CreateUnbounded<JsonObject>();
        executor.SetNotificationChannelForTests(turn);
        executor.SetThreadStateForTests("thread-1", "turn-1");
        await turn.Writer.WriteAsync(TurnStarted("turn-1"));
        await turn.Writer.WriteAsync(TurnCompleted("turn-1", "done"));
        turn.Writer.TryComplete();
        await CollectAsync(executor.StreamTurnForTests("turn-1"));

        Assert.Same(quota, executor.Quota);
    }

    [Fact]
    public async Task RateLimitsUpdated_APrimaryOnlyUpdate_KeepsTheWeeklyWindowAtItsLimit_AndThePlan()
    {
        var executor = CreateExecutor();
        var full = CodexSnapshot(60, plan: "pro");
        full["secondary"]!["usedPercent"] = 100;

        await ReadStdoutAsync(executor,
            RateLimitsUpdated(full),
            RateLimitsUpdated(new JsonObject { ["primary"] = new JsonObject { ["usedPercent"] = 5 } }));

        var quota = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal(("limited", "pro"), (quota.Status, quota.Plan));
        Assert.Equal([("five_hour", 5.0), ("seven_day", 100.0)], quota.Windows.Select(w => (w.Kind, w.UsedPercent!.Value)));
    }

    [Fact]
    public async Task RateLimitsUpdated_OnAHostedModel_IsNotKept()
    {
        await using var adapter = await StartAdapterHostAsync();
        var executor = CreateExecutor(model: "zai/glm-5.3", adapterHost: adapter);

        await ReadStdoutAsync(executor, RateLimitsUpdated(CodexSnapshot(50)));

        Assert.Null(executor.Quota);
    }

    /// <summary>
    /// A stand-in app-server that answers on stdout, so the startup read's answer and the
    /// notifications travel the real reader in wire order. Each start takes the next read answer.
    /// </summary>
    private sealed class FakeAppServer : IDisposable
    {
        private const string Script = """
            import json, os, sys
            trace = os.environ["FAKE_TRACE"]
            read_result = json.loads(os.environ["FAKE_READ"])
            after = os.environ.get("FAKE_NOTIFY_AFTER_READ")
            def send(o):
                sys.stdout.write(json.dumps(o) + "\n")
                sys.stdout.flush()
            for raw in sys.stdin:
                raw = raw.strip()
                if not raw:
                    continue
                msg = json.loads(raw)
                with open(trace, "a") as f:
                    f.write(json.dumps(msg) + "\n")
                if "id" not in msg:
                    continue
                method, i = msg.get("method"), msg["id"]
                if method == "account/rateLimits/read":
                    send({"jsonrpc": "2.0", "id": i, "result": read_result})
                    if after:
                        send({"jsonrpc": "2.0", "method": "account/rateLimits/updated",
                              "params": {"rateLimits": json.loads(after)}})
                elif method in ("thread/start", "thread/resume"):
                    send({"jsonrpc": "2.0", "id": i, "result": {"thread": {
                        "id": "thread-1", "ephemeral": False, "path": "/tmp/rollout-thread-1.jsonl"}}})
                else:
                    send({"jsonrpc": "2.0", "id": i, "result": {}})
            """;

        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"codex-fake-{Guid.NewGuid():N}");
        private readonly Queue<JsonObject> _reads;
        private readonly JsonObject? _notifyAfterRead;
        private readonly List<System.Diagnostics.Process> _processes = [];

        public FakeAppServer(JsonObject? notifyAfterRead, params JsonObject[] reads)
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "fake_app_server.py"), Script);
            _reads = new Queue<JsonObject>(reads);
            _notifyAfterRead = notifyAfterRead;
        }

        public System.Diagnostics.Process Start(System.Diagnostics.ProcessStartInfo _)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "python3",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(Path.Combine(_dir, "fake_app_server.py"));
            psi.Environment["FAKE_TRACE"] = Path.Combine(_dir, "trace.jsonl");
            psi.Environment["FAKE_READ"] = _reads.Dequeue().ToJsonString();
            psi.Environment["FAKE_NOTIFY_AFTER_READ"] = _notifyAfterRead?.ToJsonString() ?? "";
            var process = System.Diagnostics.Process.Start(psi)!;
            _processes.Add(process);
            return process;
        }

        public List<JsonObject> Trace() =>
            [.. File.ReadAllLines(Path.Combine(_dir, "trace.jsonl")).Select(l => (JsonObject)JsonNode.Parse(l)!)];

        public void Dispose()
        {
            foreach (var p in _processes)
                try { p.Kill(entireProcessTree: true); } catch { }
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Startup_ReadsRateLimitsOnce_AndANotificationAfterItsAnswerWins()
    {
        using var workspace = new TempWorkspace();
        var limited = new JsonObject
        {
            ["limitId"] = "codex",
            ["primary"] = new JsonObject { ["usedPercent"] = 30 },
            ["rateLimitReachedType"] = "rate_limit_reached",
        };
        using var server = new FakeAppServer(limited, new JsonObject
        {
            ["rateLimits"] = CodexSnapshot(10, plan: "plus"),
            ["rateLimitsByLimitId"] = new JsonObject { ["codex"] = CodexSnapshot(20, plan: "pro") },
        });
        var executor = CreateExecutor(
            workDir: workspace.Path, environmentReader: _ => null, processStarter: server.Start, readRateLimitsAtStart: true);
        await using var _ = executor;

        await executor.EnsureProcessReadyForTestsAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);

        var trace = server.Trace();
        Assert.Equal(["initialize", "initialized", "account/rateLimits/read", "thread/start"],
            trace.Select(m => (string?)m["method"]));
        Assert.True((bool?)trace[2]["params"]!["excludeResetCreditDetails"]);
        // The read's codex bucket (plan pro), then the limited notification after it on stdout:
        // the notification wins, whenever the read's continuation runs.
        var quota = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal(("limited", "pro"), (quota.Status, quota.Plan));
        Assert.Equal(30, quota.Windows.Single(w => w.Kind == "five_hour").UsedPercent);
    }

    [Fact]
    public async Task Startup_ARestartsFullRead_ReplacesTheKeptSnapshot()
    {
        using var workspace = new TempWorkspace();
        var weeklyAtLimit = CodexSnapshot(10);
        weeklyAtLimit["secondary"]!["usedPercent"] = 100;
        var primaryOnly = new JsonObject
        {
            ["limitId"] = "codex",
            ["primary"] = new JsonObject { ["usedPercent"] = 15, ["windowDurationMins"] = 300 },
        };
        using var server = new FakeAppServer(null,
            new JsonObject { ["rateLimits"] = weeklyAtLimit }, new JsonObject { ["rateLimits"] = primaryOnly });
        var executor = CreateExecutor(
            workDir: workspace.Path, environmentReader: _ => null, processStarter: server.Start, readRateLimitsAtStart: true);
        await using var _ = executor;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await executor.EnsureProcessReadyForTestsAsync(cts.Token);
        Assert.Equal("limited", executor.Quota!.Status);

        executor.RequestRestart();
        await executor.EnsureProcessReadyForTestsAsync(cts.Token);

        var quota = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal("ok", quota.Status);
        Assert.Equal("five_hour", Assert.Single(quota.Windows).Kind);
    }

    [Fact]
    public async Task Startup_ARateLimitReadThatFails_LeavesNoQuota_AndTheThreadStarts()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        var executor = CreateExecutor(
            workDir: workspace.Path, environmentReader: _ => null, processStarter: capture.Start, readRateLimitsAtStart: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var responder = Task.Run(async () =>
        {
            await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject(), cts.Token);
            await executor.WaitAndFailNextPendingRequestForTests(
                new JsonObject { ["code"] = -32600L, ["message"] = "usage is not available for API key auth" }, cts.Token);
            await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject { ["thread"] = SavedThread("thread-1") }, cts.Token);
        }, cts.Token);

        await executor.EnsureProcessReadyForTestsAsync(cts.Token);
        await responder;

        Assert.Null(executor.Quota);
        Assert.Equal("thread-1", executor.LastSessionId);
        Assert.False(executor.RestartRequestedForTests);
    }

    [Fact]
    public async Task Startup_OnAHostedModel_DoesNotReadRateLimits()
    {
        using var capture = new ThreadStartCapture();
        using var workspace = new TempWorkspace();
        await using var adapter = await StartAdapterHostAsync();
        var executor = CreateExecutor(
            model: "zai/glm-5.3", workDir: workspace.Path, environmentReader: _ => null,
            processStarter: capture.Start, adapterHost: adapter, readRateLimitsAtStart: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var responder = Task.Run(async () =>
        {
            await executor.WaitAndCompleteNextPendingRequestForTests(new JsonObject(), cts.Token);
            await executor.WaitAndCompleteNextPendingRequestForTests(
                new JsonObject { ["thread"] = SavedThread("thread-1"), ["modelProvider"] = "phleet_zai" }, cts.Token);
        }, cts.Token);

        await executor.EnsureProcessReadyForTestsAsync(cts.Token);
        await responder;

        Assert.DoesNotContain(capture.ReadFrames(), f => f.Method == "account/rateLimits/read");
    }

    private sealed class ThreadStartCapture : IDisposable
    {
        private const string ShellPath = "/bin/sh"; // hygiene-ok: OS stand-in binary, not provider data

        private readonly string _capturePath =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"codex-rpc-{Guid.NewGuid():N}.jsonl");

        private System.Diagnostics.Process? _process;

        /// <summary>The start info the executor built, as it would have launched codex.</summary>
        public System.Diagnostics.ProcessStartInfo? LastStartInfo { get; private set; }

        public System.Diagnostics.Process Start(System.Diagnostics.ProcessStartInfo executorStartInfo)
        {
            LastStartInfo = executorStartInfo;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ShellPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            // Appended, so a second stand-in started by a retry adds to what the first one captured.
            psi.ArgumentList.Add($"cat >> '{_capturePath}'");

            _process = System.Diagnostics.Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start the stand-in app-server '{ShellPath}'.");
            return _process;
        }

        /// <summary>Waits until the stand-in has taken a frame of this method from the executor.</summary>
        public async Task WaitForMethodAsync(string method, CancellationToken ct)
        {
            while (!File.Exists(_capturePath)
                || !File.ReadAllText(_capturePath).Contains($"\"method\":\"{method}\"", StringComparison.Ordinal))
            {
                await Task.Delay(5, ct);
            }
        }

        /// <summary>Kills the running stand-in, as an app-server that dies does. What it captured stays.</summary>
        public void KillCurrent() => _process!.Kill(entireProcessTree: true);

        public JsonObject ReadThreadStartParams() => ReadParams("thread/start");

        /// <summary>Every request and notification the executor wrote, in order: method and params.</summary>
        public IReadOnlyList<(string Method, JsonObject? Params)> ReadFrames()
        {
            _process!.StandardInput.BaseStream.Close();
            _process.WaitForExit(milliseconds: 5000);

            return File.ReadAllLines(_capturePath)
                .Select(line => JsonNode.Parse(line) as JsonObject)
                .Where(frame => frame?["method"] is not null)
                .Select(frame => ((string)frame!["method"]!, frame["params"] as JsonObject))
                .ToList();
        }

        public JsonObject ReadParams(string method)
        {
            // Closing the executor's stdin lets cat drain and exit, so the capture file is complete.
            _process!.StandardInput.BaseStream.Close();
            _process.WaitForExit(milliseconds: 5000);

            foreach (var line in File.ReadAllLines(_capturePath))
            {
                if (JsonNode.Parse(line) is JsonObject frame &&
                    (string?)frame["method"] == method &&
                    frame["params"] is JsonObject startParams)
                {
                    return startParams;
                }
            }

            throw new InvalidOperationException($"No {method} frame was captured in {_capturePath}.");
        }

        public void Dispose()
        {
            try
            {
                if (_process is { HasExited: false })
                    _process.Kill(entireProcessTree: true);
            }
            catch { /* teardown only */ }

            _process?.Dispose();
            try { File.Delete(_capturePath); } catch { /* teardown only */ }
        }
    }

    [Fact]
    public async Task AfterCommentaryPhase_InjectionStillSucceeds()
    {
        // After a commentary-phase (or absent-phase) agentMessage, the final-answer flag must NOT
        // be set, so TryInjectMessageAsync must proceed to turn/steer and return Injected.
        using var standIn = new StandInProcess();
        var process = standIn.Process;
        try
        {
            var executor = CreateExecutor();
            executor.SetProcessForTests(process);
            executor.SetStdinForTests(process.StandardInput);
            executor.SetThreadStateForTests("thread-1", "turn-1");
            executor.BuildItemStartedProgressForTests(AgentMessageParams("commentary"));
            Assert.False(executor.TurnHasFinalAnswerPhaseForTests);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // WaitAndCompleteNextPendingSteerForTests polls _pendingRequests until the turn/steer
            // RPC is registered, then resolves it with a successful response.
            var resolveTask = executor.WaitAndCompleteNextPendingRequestForTests(
                new JsonObject { ["turnId"] = "turn-1" }, cts.Token);
            var injectTask = executor.TryInjectMessageAsync("mid-turn injection", null, null, cts.Token);
            await Task.WhenAll(resolveTask, injectTask);

            Assert.Equal(MidTurnInjectionStatus.Injected, (await injectTask).Status);
        }
        finally
        {
            process.Kill();
            process.Dispose();
        }
    }
}
