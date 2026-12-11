using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Media;
using Fleet.Telegram.Services;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Models;
using Fleet.Temporal.Services;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;
using Telegram.Bot;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Common;
using Temporalio.Testing;
using Temporalio.Worker;
using Temporalio.Workflows;
using AgentRabbitMqOptions = Fleet.Agent.Configuration.RabbitMqOptions;
using BridgeRabbitMqOptions = Fleet.Temporal.Configuration.RabbitMqOptions;
using TemporalClientFactory = Fleet.Temporal.Mcp.ITemporalClientFactory;

namespace Fleet.Temporal.Tests.Workflows;

/// <summary>
/// #648 AC2, "Scheduled post": a local Temporal schedule starts a workflow that delegates to an agent
/// through the real <see cref="DelegateToAgentActivity"/>, carrying the bridge's allowlisted group as
/// the directive's chat. The real agent runtime answers <c>synthetic caption [FILE:sample.pdf]</c>,
/// staged in its private outbox; its media client posts the file to the real <c>fleet-telegram</c>
/// route (identity middleware, destination check, own-bot upload), which makes one <c>sendDocument</c>
/// on a fake Bot API. The relay answer goes back through the real completion publisher and the real
/// bridge listener, and the workflow history keeps neither the caption nor the marker, the path or the
/// bytes.
/// </summary>
/// <remarks>
/// Faked: the broker (one in-memory direct exchange behind the RabbitMQ client interfaces every end
/// already uses), the Bot API, the orchestrator's destination answer, and the model (an executor that
/// returns the answer). Needs the Temporal dev server (downloaded by the SDK, as the other local
/// environments in this project do) and Linux with a separate tmpfs at <c>/dev/shm</c>, as an agent
/// container has. Synthetic data only.
/// </remarks>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ScheduledMediaRelayTests
{
    private const string TaskQueue = "scheduled-media-relay";
    private const string AgentName = "agent1";
    private const long Group = -1001000000001;
    private const string AgentBotToken = "111111:synthetic-agent-bot-token";
    private const string NotifierToken = "999999:synthetic-notifier-token";
    private const string Caption = "synthetic caption";
    private const string FileName = "sample.pdf";
    private const string Answer = Caption + " [FILE:" + FileName + "]";
    private const string Instruction = "Post the weekly report to the team chat.";
    private const string PdfMarker = "synthetic-pdf-marker-2b7e";

    private static readonly byte[] Pdf =
        Encoding.ASCII.GetBytes($"%PDF-1.4\n% {PdfMarker}\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task A_scheduled_delegation_posts_its_file_once_and_its_history_holds_no_caption_marker_path_or_bytes()
    {
        var root = Directory.CreateTempSubdirectory("scheduled-media-relay-").FullName;
        var outboxChild = "media-outbox-" + Guid.NewGuid().ToString("N");
        var outboxDirectory = "/dev/shm/" + outboxChild;
        var botApi = await FakeBotApi.StartAsync();
        var orchestrator = await StubOrchestrator.StartAsync();
        var route = await StartMediaRouteAsync(botApi.Url, orchestrator.Url);
        var broker = new InMemoryBroker();
        AgentRuntime? agent = null;
        TemporalRelayListener? listener = null;
        try
        {
            // ── fleet-telegram's route, and the agent that posts to it ──────────────────────────
            var routeOrigin = route.Urls.Single();
            var anchor = Path.Combine(root, "telegram-media-origin");
            await File.WriteAllTextAsync(anchor, routeOrigin);
            agent = await AgentRuntime.StartAsync(root, outboxChild, anchor, routeOrigin, botApi.Url, broker);
            agent.Stage(FileName, Pdf);

            // ── the bridge: the listener for agent answers, and the activity it completes ──────
            var registry = new TaskCompletionRegistry(NullLogger<TaskCompletionRegistry>.Instance);
            listener = new TemporalRelayListener(
                Options.Create(new BridgeRabbitMqOptions { Host = "broker.invalid" }), registry,
                Substitute.For<TemporalClientFactory>(), NullLogger<TemporalRelayListener>.Instance)
            {
                ConnectAsync = _ => Task.FromResult(broker.Connect()),
            };
            await listener.StartAsync(CancellationToken.None);
            Assert.Equal("consuming", listener.State);

            var activity = new DelegateToAgentActivity(
                Options.Create(new BridgeRabbitMqOptions()),
                Options.Create(new TemporalBridgeOptions { GroupChatId = Group, AgentTimeoutSeconds = 60 }),
                registry, broker.ConnectionFactory, Substitute.For<IHttpClientFactory>(),
                NullLogger<DelegateToAgentActivity>.Instance);
            Assert.Equal(0, FleetWorkflowConfig.GroupChatId); // the configured group is the bridge's own

            // ── Temporal: a schedule whose one action starts the delegating workflow ───────────
            await using var env = await WorkflowEnvironment.StartLocalAsync(new() { Namespace = "fleet" });
            using var worker = new TemporalWorker(env.Client, new TemporalWorkerOptions(TaskQueue)
                .AddWorkflow<ScheduledPostWorkflow>()
                .AddAllActivities(activity));

            await worker.ExecuteAsync(async () =>
            {
                var scheduleId = "scheduled-post-" + Guid.NewGuid().ToString("N");
                var schedule = await env.Client.CreateScheduleAsync(scheduleId, new Schedule(
                    Action: ScheduleActionStartWorkflow.Create(
                        ScheduledPostWorkflow.Name,
                        new object?[] { new ScheduledPostInput(AgentName, Instruction) },
                        new WorkflowOptions(scheduleId + "-run", TaskQueue)),
                    Spec: new ScheduleSpec())
                {
                    // Nothing in the spec fires it; the one action is the trigger below.
                    State = new ScheduleState { Paused = true, Note = "#648 AC2" },
                });
                try
                {
                    await schedule.TriggerAsync();
                    var started = await StartedRunAsync(schedule);
                    var run = env.Client.GetWorkflowHandle(started.WorkflowId, started.FirstExecutionRunId);

                    var result = await run.GetResultAsync<AgentTaskResult>().WaitAsync(TimeSpan.FromSeconds(90));
                    var history = await run.FetchHistoryAsync();

                    // A second completion or a second upload, if there were one, would have come by now.
                    await Task.Delay(500);
                    Assert.Equal(1, (await schedule.DescribeAsync()).Info.NumActions);

                    AssertScheduleStartedTheRun(history, scheduleId);
                    AssertOneDirectiveToTheGroupAndOneAnswer(broker, agent, started.WorkflowId);
                    AssertOneDocumentThroughTheRoute(botApi, orchestrator);
                    AssertTheRelayCarriesNothingOfTheFile(result, broker, outboxDirectory, outboxChild);
                    AssertTheHistoryHoldsNothingOfTheFile(history, outboxDirectory, outboxChild);
                }
                finally
                {
                    await schedule.DeleteAsync();
                }
            });

            Assert.Empty(broker.Faults);
        }
        finally
        {
            if (listener is not null) await listener.StopAsync(CancellationToken.None);
            if (agent is not null) await agent.DisposeAsync();
            await route.DisposeAsync();
            await orchestrator.DisposeAsync();
            await botApi.DisposeAsync();
            try { Directory.Delete(outboxDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ── assertions ───────────────────────────────────────────────────────────────

    /// <summary>The run is the schedule's: the server marks a run it started with the schedule's id.</summary>
    private static void AssertScheduleStartedTheRun(WorkflowHistory history, string scheduleId)
    {
        var started = history.Events.First().WorkflowExecutionStartedEventAttributes;
        Assert.NotNull(started);
        Assert.Equal(ScheduledPostWorkflow.Name, started.WorkflowType.Name);
        Assert.NotNull(started.SearchAttributes);
        Assert.True(started.SearchAttributes.IndexedFields.TryGetValue("TemporalScheduledById", out var by),
            "the run was not started by a schedule");
        Assert.Equal(scheduleId, JsonSerializer.Deserialize<string>(by.Data.Span));

        // One real delegation, completed, and nothing else scheduled.
        var scheduled = Assert.Single(history.Events, e => e.EventType == EventType.ActivityTaskScheduled);
        Assert.Equal(DelegateToAgentActivity.ActivityName, scheduled.ActivityTaskScheduledEventAttributes.ActivityType.Name);
        Assert.Single(history.Events, e => e.EventType == EventType.ActivityTaskCompleted);
        Assert.Equal(EventType.WorkflowExecutionCompleted, history.Events.Last().EventType);
    }

    private static void AssertOneDirectiveToTheGroupAndOneAnswer(InMemoryBroker broker, AgentRuntime agent, string workflowId)
    {
        var taskId = workflowId + "/post";

        // The activity's directive: the bridge's group is the chat, and it is the only one sent.
        var directive = Assert.Single(broker.Published, m => m.RoutingKey == AgentName);
        Assert.Equal(RelayBroker.Exchange, directive.Exchange);
        var sent = JsonSerializer.Deserialize<RelayMessage>(directive.Body)!;
        Assert.Equal((Group, RelaySender.TemporalBridge, RelayMessageType.Directive, taskId),
            (sent.ChatId, sent.Sender, sent.Type, sent.TaskId));
        Assert.StartsWith($"[fleet-wf:{ScheduledPostWorkflow.Name}:{workflowId}]\n{Instruction}", sent.Text);

        // The agent's model got the directive, once, and the turn completed once with an empty relay text.
        Assert.Contains(Instruction, Assert.Single(agent.Prompts));
        Assert.Equal(
            new Completion(Group, "", RelaySender.TemporalBridge, TaskSource.Relay, false, taskId, CompletionKind.Completed),
            Assert.Single(agent.Completions));

        // Its answer: one response for the task, accepted by the bridge (acked, not an orphan).
        var answer = Assert.Single(broker.Published, m => m.RoutingKey == RelayBroker.TemporalBridgeKey);
        Assert.Equal(RelayBroker.Exchange, answer.Exchange);
        var reply = JsonSerializer.Deserialize<RelayMessage>(answer.Body)!;
        Assert.Equal((Group, AgentName, RelayMessageType.Response, taskId), (reply.ChatId, reply.Sender, reply.Type, reply.TaskId));
        Assert.Equal("[status: completed]\n", reply.Text);
        Assert.Equal(new[] { (RelayBroker.TemporalBridgeQueue, "ack") }, broker.Settlements.ToArray());
        Assert.Equal(2, broker.Published.Count);
    }

    private static void AssertOneDocumentThroughTheRoute(FakeBotApi botApi, StubOrchestrator orchestrator)
    {
        var calls = botApi.Calls.ToArray();
        var media = Assert.Single(calls, c => c.Method is "sendPhoto" or "sendVideo" or "sendAudio" or "sendDocument");
        Assert.Equal("sendDocument", media.Method);
        Assert.Equal(AgentBotToken, media.Token);
        Assert.Equal(Group.ToString(CultureInfo.InvariantCulture), media.Fields["chat_id"]);
        Assert.Equal(Caption, media.Fields["caption"]);
        Assert.Equal(("document", FileName), (media.FileField, media.FileName));
        Assert.Equal(Pdf, media.File);
        Assert.DoesNotContain(calls, c => c.Token == NotifierToken);

        // The adjacent-text caption rule: the agent's own bot also says the caption, as text, in the group.
        Assert.Contains(calls, c => c.Method == "sendMessage" && c.Token == AgentBotToken
            && c.Fields["chat_id"] == Group.ToString(CultureInfo.InvariantCulture) && c.Fields["text"] == Caption);

        // The live allowlist was asked twice for this agent and the group, by fleet-telegram itself.
        var checks = orchestrator.Requests.ToArray();
        Assert.Equal(2, checks.Length);
        Assert.All(checks, check =>
        {
            Assert.Equal($"{{\"agent\":\"{AgentName}\",\"chat_id\":{Group}}}", check.Body);
            Assert.Equal(("service", "fleet-telegram"), check.Caller);
        });
    }

    private static void AssertTheRelayCarriesNothingOfTheFile(
        AgentTaskResult result, InMemoryBroker broker, string outboxDirectory, string outboxChild)
    {
        Assert.Equal(new AgentTaskResult("", "completed"), result);
        foreach (var message in broker.Published)
            AssertNoTraceOfTheFile(Encoding.UTF8.GetString(message.Body), outboxDirectory, outboxChild);
    }

    /// <summary>
    /// Every payload anywhere in the history (workflow input and result, the activity's input and
    /// result, memo, search attributes, headers, failures) decoded, plus the history as text.
    /// </summary>
    private static void AssertTheHistoryHoldsNothingOfTheFile(WorkflowHistory history, string outboxDirectory, string outboxChild)
    {
        var payloads = new List<Payload>();
        foreach (var e in history.Events)
            CollectPayloads(e, payloads);
        var decoded = string.Join("\n", payloads.Select(p =>
            p.Data.ToStringUtf8() + "\n" + string.Join("\n", p.Metadata.Values.Select(v => v.ToStringUtf8()))));

        // The scan sees what it should: the delegation's arguments and the agent's result are in it.
        Assert.Contains(Instruction, decoded);
        Assert.Contains("\"Status\":\"completed\"", decoded);
        Assert.Contains("\"" + AgentName + "\"", decoded);

        AssertNoTraceOfTheFile(decoded, outboxDirectory, outboxChild);
        AssertNoTraceOfTheFile(history.ToJson(), outboxDirectory, outboxChild);
    }

    private static void AssertNoTraceOfTheFile(string text, string outboxDirectory, string outboxChild)
    {
        foreach (var secret in new[]
                 {
                     Caption, "[FILE:", "[IMAGE:", FileName, outboxDirectory, outboxChild, "/dev/shm", "agent-media-outbox",
                     PdfMarker, "%PDF", Encoding.ASCII.GetString(Pdf), Convert.ToBase64String(Pdf),
                     Convert.ToBase64String(Encoding.UTF8.GetBytes(Caption)),
                 })
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
    }

    private static void CollectPayloads(IMessage message, List<Payload> found)
    {
        if (message is Payload payload)
        {
            found.Add(payload);
            return;
        }
        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            switch (field.Accessor.GetValue(message))
            {
                case IDictionary map when field.IsMap:
                    foreach (DictionaryEntry entry in map)
                        if (entry.Value is IMessage value) CollectPayloads(value, found);
                    break;
                case IList list when field.IsRepeated:
                    foreach (var item in list)
                        if (item is IMessage element) CollectPayloads(element, found);
                    break;
                case IMessage nested:
                    CollectPayloads(nested, found);
                    break;
            }
        }
    }

    // ── Temporal ─────────────────────────────────────────────────────────────────

    /// <summary>The run the schedule's trigger started.</summary>
    private static async Task<ScheduleActionExecutionStartWorkflow> StartedRunAsync(ScheduleHandle schedule)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var info = (await schedule.DescribeAsync()).Info;
            var started = info.RecentActions.Select(a => a.Action).OfType<ScheduleActionExecutionStartWorkflow>().FirstOrDefault()
                ?? info.RunningActions.OfType<ScheduleActionExecutionStartWorkflow>().FirstOrDefault();
            if (started is not null) return started;
            Assert.True(DateTime.UtcNow < deadline, "the schedule started no run within 30 s");
            await Task.Delay(100);
        }
    }

    public sealed record ScheduledPostInput(string Agent, string Instruction);

    /// <summary>
    /// A scheduled post: one delegation, scheduled by name with the argument list spelled out as the
    /// compiled production workflows do (see <c>NotifyCtoWorkflow</c>), and its result returned.
    /// </summary>
    [Workflow(Name)]
    public sealed class ScheduledPostWorkflow
    {
        public const string Name = "ScheduledMediaPost";

        private static readonly ActivityOptions Delegate = new()
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(2),
            HeartbeatTimeout = TimeSpan.FromMinutes(1),
            RetryPolicy = new Temporalio.Common.RetryPolicy { MaximumAttempts = 1 },
        };

        [WorkflowRun]
        public Task<AgentTaskResult> RunAsync(ScheduledPostInput input) =>
            Workflow.ExecuteActivityAsync<AgentTaskResult>(
                DelegateToAgentActivity.ActivityName,
                new object?[]
                {
                    input.Agent,
                    input.Instruction,
                    $"{Workflow.Info.WorkflowId}/post",
                    true,  // retryOnIncomplete
                    3,     // maxIncompleteRetries
                    0,     // agentBudgetSeconds: the bridge's configured budget
                },
                Delegate);
    }

    // ── fleet-telegram ───────────────────────────────────────────────────────────

    private static string KeyText => Convert.ToBase64String(Key).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary><c>POST /v1/media</c> as <c>Program.cs</c> wires it, with the agent's own bot on the fake Bot API.</summary>
    private static async Task<WebApplication> StartMediaRouteAsync(string botApiUrl, string orchestratorUrl)
    {
        var bots = new BotClientFactory(NullLogger<BotClientFactory>.Instance,
            token => new TelegramBotClient(new TelegramBotClientOptions(token, botApiUrl)));
        bots.ApplyAgentTokens(new Dictionary<string, string> { [AgentName] = AgentBotToken });
        bots.ApplyNotifierToken(NotifierToken);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = "Fleet.Telegram",
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentIdentity:Key"] = KeyText,
            ["AgentIdentity:OrchestratorUrl"] = orchestratorUrl,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddSingleton(bots);
        builder.Services.AddToolSendReceipts(builder.Configuration);
        builder.Services.AddAgentIdentity(builder.Configuration);
        builder.Services.AddTelegramMedia(builder.Configuration);

        var app = builder.Build();
        app.UseAgentIdentity(c => !c.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase));
        app.MapTelegramMedia();
        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> StartLoopbackAsync(RequestDelegate handle)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(handle);
        await app.StartAsync();
        return app;
    }

    private sealed record BotCall(
        string Token, string Method, IReadOnlyDictionary<string, string> Fields,
        string? FileField, string? FileName, byte[]? File);

    /// <summary>A Bot API on loopback: records every request and answers as Telegram would.</summary>
    private sealed class FakeBotApi : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private long _nextId = 700;

        public ConcurrentQueue<BotCall> Calls { get; } = new();
        public string Url => _app.Urls.Single();

        public static async Task<FakeBotApi> StartAsync()
        {
            var fake = new FakeBotApi();
            fake._app = await StartLoopbackAsync(fake.HandleAsync);
            return fake;
        }

        private async Task HandleAsync(HttpContext context)
        {
            var segments = context.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var token = segments[0]["bot".Length..];
            var method = segments[^1];
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            string? fileField = null, fileName = null;
            byte[]? file = null;

            var type = Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var parsed)
                ? parsed.MediaType.Value : null;
            if (string.Equals(type, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                var reader = new MultipartReader(
                    Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(parsed!.Boundary).Value!, context.Request.Body);
                while (await reader.ReadNextSectionAsync() is { } section)
                {
                    Microsoft.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition);
                    using var buffer = new MemoryStream();
                    await section.Body.CopyToAsync(buffer);
                    var name = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(disposition!.Name).Value!;
                    if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                    {
                        fileField = name;
                        fileName = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                        file = buffer.ToArray();
                    }
                    else
                    {
                        fields[name] = Encoding.UTF8.GetString(buffer.ToArray());
                    }
                }
            }
            else if (string.Equals(type, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                using var json = await JsonDocument.ParseAsync(context.Request.Body);
                foreach (var property in json.RootElement.EnumerateObject())
                    fields[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()!
                        : property.Value.GetRawText();
            }
            else
            {
                await context.Request.Body.CopyToAsync(Stream.Null);
            }

            Calls.Enqueue(new BotCall(token, method, fields, fileField, fileName, file));
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(Reply(method, fields));
        }

        private string Reply(string method, Dictionary<string, string> fields)
        {
            if (method is not ("sendMessage" or "sendPhoto" or "sendVideo" or "sendAudio" or "sendDocument"))
                return """{"ok":true,"result":true}""";

            var chat = long.Parse(fields["chat_id"], CultureInfo.InvariantCulture);
            var message = new JsonObject
            {
                ["message_id"] = Interlocked.Increment(ref _nextId),
                ["date"] = 1767225600,
                ["chat"] = new JsonObject { ["id"] = chat, ["type"] = chat > 0 ? "private" : "supergroup", ["title"] = "Team" },
                ["from"] = new JsonObject { ["id"] = 111111, ["is_bot"] = true, ["first_name"] = "Agent" },
            };
            if (fields.TryGetValue("text", out var text)) message["text"] = text;
            if (fields.TryGetValue("caption", out var caption)) message["caption"] = caption;
            if (method != "sendMessage")
            {
                var kind = method["send".Length..].ToLowerInvariant();
                var media = new JsonObject
                {
                    ["file_id"] = kind + "-id", ["file_unique_id"] = kind + "-unique",
                    ["width"] = 1, ["height"] = 1, ["duration"] = 1,
                };
                message[kind] = kind == "photo" ? new JsonArray(media) : media;
            }
            return new JsonObject { ["ok"] = true, ["result"] = message }.ToJsonString();
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private sealed record DestinationCheck(string Body, (string Purpose, string Subject) Caller);

    /// <summary>
    /// The orchestrator's <c>POST /internal/telegram-media/destination</c>: the agent's live allowlist
    /// holds the group, for this agent only, asked by <c>fleet-telegram</c> with its service token.
    /// </summary>
    private sealed class StubOrchestrator : IAsyncDisposable
    {
        private WebApplication _app = null!;

        public ConcurrentQueue<DestinationCheck> Requests { get; } = new();
        public string Url => _app.Urls.Single();

        public static async Task<StubOrchestrator> StartAsync()
        {
            var stub = new StubOrchestrator();
            stub._app = await StartLoopbackAsync(stub.HandleAsync);
            return stub;
        }

        private async Task HandleAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var verified = AgentIdentityTokens.TryVerify(
                AgentIdentityTokens.BearerOf(context.Request.Headers.Authorization.ToString()), [Key],
                out var purpose, out var subject);
            Requests.Enqueue(new DestinationCheck(body, verified ? (purpose, subject) : ("", "")));

            using var json = JsonDocument.Parse(body);
            var allowed = verified && purpose == AgentIdentityTokens.PurposeService && subject == "fleet-telegram"
                && context.Request.Path == MediaDestinationClient.RoutePath
                && json.RootElement.GetProperty("agent").GetString() == AgentName
                && json.RootElement.GetProperty("chat_id").GetInt64() == Group;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(allowed ? """{"allowed":true}""" : """{"allowed":false}""");
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    // ── the agent ────────────────────────────────────────────────────────────────

    private sealed record Completion(
        long ChatId, string Result, string? RelaySender, TaskSource Source, bool IsPartial, string? TaskId, CompletionKind Kind);

    /// <summary>
    /// The agent runtime as its host wires it for a bot agent with media: the relay consumer, the
    /// directive intake, the task manager and turn, the Telegram transport with the media client and
    /// the private outbox, the completion publisher and the runtime wiring that starts them. The
    /// model is an executor that returns <see cref="Answer"/>; the broker is the in-memory one.
    /// </summary>
    private sealed class AgentRuntime : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        private RuntimeWiringService _wiring = null!;
        private GroupRelayService _relay = null!;
        private TelegramMediaClient _media = null!;
        private TelegramMediaOutbox _outbox = null!;

        public ConcurrentQueue<string> Prompts { get; } = new();
        public ConcurrentQueue<Completion> Completions { get; } = new();

        public static async Task<AgentRuntime> StartAsync(
            string root, string outboxChild, string anchorPath, string routeOrigin, string botApiUrl, InMemoryBroker broker)
        {
            var runtime = new AgentRuntime();
            var agentOptions = Options.Create(new AgentOptions
            {
                Name = AgentName,
                ShortName = AgentName,
                Role = "generic-role",
                WorkDir = root,
                FormattingMode = FormattingMode.PlainText,
            });
            var telegramOptions = Options.Create(new TelegramOptions
            {
                BotToken = AgentBotToken,
                AllowedGroupIds = [Group],
                PersistAttachments = false,
                AttachmentDir = Path.Combine(root, "attachments"),
                MediaServiceUrl = routeOrigin,
                MediaServiceToken = AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, AgentName),
            });

            var executor = Substitute.For<IAgentExecutor>();
            executor
                .ExecuteAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<MessageImage>?>(),
                    Arg.Any<IReadOnlyList<MessageDocument>?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    runtime.Prompts.Enqueue(call.ArgAt<string>(0));
                    return Yield(new AgentProgress { Summary = Answer, EventType = "result", FinalResult = Answer });
                });

            var holder = new MessageSinkHolder();
            var httpFactory = Substitute.For<IHttpClientFactory>();
            var allowlist = new AllowlistHolder(telegramOptions);
            runtime._relay = new GroupRelayService(agentOptions,
                Options.Create(new AgentRabbitMqOptions { Host = "broker.invalid" }), NullLogger<GroupRelayService>.Instance)
            {
                Connect = (_, _) => Task.FromResult(broker.Connect()),
            };
            var tasks = new TaskManager(agentOptions, executor, new SessionManager(), NullLogger<TaskManager>.Instance,
                telegramConfig: telegramOptions, sink: holder);
            tasks.OnTaskCompleted += (chatId, result, relaySender, source, isPartial, _, taskId, kind) =>
                runtime.Completions.Enqueue(new Completion(chatId, result, relaySender, source, isPartial, taskId, kind));
            var prompts = new PromptAssembler(executor);
            var commands = new CommandDispatcher(tasks, executor, agentOptions, NullLogger<CommandDispatcher>.Instance, sink: holder);
            var group = new GroupBehavior(agentOptions, telegramOptions, allowlist, executor, runtime._relay, tasks, commands,
                prompts, NullLogger<GroupBehavior>.Instance, holder);
            var router = new MessageRouter(agentOptions, telegramOptions, allowlist, tasks, group, runtime._relay, commands,
                NullLogger<MessageRouter>.Instance, sink: holder);
            var voice = new VoiceTranscriptionService(httpFactory, Options.Create(new WhisperOptions()), NullLogger<VoiceTranscriptionService>.Instance);
            var tts = new TtsService(httpFactory, Options.Create(new TtsOptions()), NullLogger<TtsService>.Instance);

            runtime._media = new TelegramMediaClient(telegramOptions.Value, anchorPath, handler: null);
            runtime._outbox = new TelegramMediaOutbox(enabled: true, outboxChild);
            var transport = new AgentTransport(
                agentOptions, telegramOptions, allowlist, runtime._relay, tasks, group, router, commands, voice, tts,
                Substitute.For<IFleetConnectionState>(), NullLogger<AgentTransport>.Instance, holder,
                media: runtime._media, mediaOutbox: runtime._outbox);
            // The agent's own SDK client, on the same fake Bot API as fleet-telegram's client for this bot.
            transport.BotForTesting = new TelegramBotClient(new TelegramBotClientOptions(AgentBotToken, botApiUrl));

            var completions = new RelayCompletionPublisher(tasks, runtime._relay, NullLogger<RelayCompletionPublisher>.Instance);
            var context = new CompletionContextBuffer(tasks, group, holder);
            var lifetime = Substitute.For<IHostApplicationLifetime>();
            lifetime.ApplicationStopping.Returns(runtime._stopping.Token);
            runtime._wiring = new RuntimeWiringService(runtime._relay, group, router, completions, context, lifetime,
                NullLogger<RuntimeWiringService>.Instance);

            await runtime._wiring.StartAsync(CancellationToken.None);
            Assert.Equal(GroupRelayService.States.Connected, runtime._relay.State);
            return runtime;
        }

        /// <summary>Stages a file in the private outbox, where the model writes the files it marks.</summary>
        public void Stage(string name, byte[] bytes)
        {
            Assert.True(_outbox.TryPrepare(), "the outbox needs Linux with a separate tmpfs at /dev/shm");
            File.WriteAllBytes(Path.Combine(_outbox.Prefix, name), bytes);
        }

        private static async IAsyncEnumerable<AgentProgress> Yield(AgentProgress step)
        {
            yield return step;
            await Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            await _wiring.StopAsync(CancellationToken.None);
            await _stopping.CancelAsync();
            await _relay.DisposeAsync();
            _media.Dispose();
            _stopping.Dispose();
        }
    }

    // ── the broker ───────────────────────────────────────────────────────────────

    private sealed record BrokerMessage(string Exchange, string RoutingKey, byte[] Body);

    private sealed record Delivery(ulong Tag, string Exchange, string RoutingKey, byte[] Body);

    /// <summary>
    /// Direct-exchange routing behind the RabbitMQ client's own interfaces: a queue gets what is
    /// published under a key it is bound to, in order, through the consumer its owner registered; what
    /// arrives before the consumer is held for it, and what no queue is bound to is dropped, as a broker
    /// drops it. Every publish and every acknowledgement is recorded.
    /// </summary>
    private sealed class InMemoryBroker
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<(string Exchange, string RoutingKey), HashSet<string>> _bindings = [];
        private readonly Dictionary<string, IAsyncBasicConsumer> _consumers = [];
        private readonly Dictionary<string, List<Delivery>> _held = [];
        private readonly Dictionary<string, Task> _tails = [];
        private readonly Dictionary<ulong, string> _queueOf = [];
        private ulong _lastTag;

        public ConcurrentQueue<BrokerMessage> Published { get; } = new();
        public ConcurrentQueue<(string Queue, string Settlement)> Settlements { get; } = new();
        public ConcurrentQueue<Exception> Faults { get; } = new();
        public IConnectionFactory ConnectionFactory { get; }

        public InMemoryBroker()
        {
            ConnectionFactory = Substitute.For<IConnectionFactory>();
            ConnectionFactory.CreateConnectionAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Connect()));
        }

        public IConnection Connect()
        {
            var connection = Substitute.For<IConnection>();
            connection.CreateChannelAsync(default, default).ReturnsForAnyArgs(_ => Task.FromResult(Channel()));
            return connection;
        }

        private IChannel Channel()
        {
            var channel = Substitute.For<IChannel>();
            channel.IsOpen.Returns(true);
            channel.QueueBindAsync(default!, default!, default!, default, default, default)
                .ReturnsForAnyArgs(call =>
                {
                    Bind(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<string>(2));
                    return Task.CompletedTask;
                });
            channel.BasicConsumeAsync(default!, default, default!, default, default, default, default!, default)
                .ReturnsForAnyArgs(call =>
                {
                    Consume(call.ArgAt<string>(0), call.ArgAt<IAsyncBasicConsumer>(6));
                    return "consumer";
                });
            channel.BasicPublishAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                    Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Publish(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<ReadOnlyMemory<byte>>(4).ToArray());
                    return ValueTask.CompletedTask;
                });
            channel.BasicAckAsync(default, default, default)
                .ReturnsForAnyArgs(call => Settle(call.ArgAt<ulong>(0), "ack"));
            channel.BasicNackAsync(default, default, default, default)
                .ReturnsForAnyArgs(call => Settle(call.ArgAt<ulong>(0), call.ArgAt<bool>(2) ? "nack-requeue" : "nack"));
            return channel;
        }

        private void Bind(string queue, string exchange, string routingKey)
        {
            lock (_gate)
            {
                if (!_bindings.TryGetValue((exchange, routingKey), out var queues))
                    _bindings[(exchange, routingKey)] = queues = [];
                queues.Add(queue);
            }
        }

        private void Consume(string queue, IAsyncBasicConsumer consumer)
        {
            lock (_gate)
            {
                _consumers[queue] = consumer;
                if (_held.Remove(queue, out var held))
                    foreach (var delivery in held) Deliver(queue, consumer, delivery);
            }
        }

        private void Publish(string exchange, string routingKey, byte[] body)
        {
            lock (_gate)
            {
                Published.Enqueue(new BrokerMessage(exchange, routingKey, body));
                if (!_bindings.TryGetValue((exchange, routingKey), out var queues)) return;
                foreach (var queue in queues)
                {
                    var delivery = new Delivery(++_lastTag, exchange, routingKey, body);
                    _queueOf[delivery.Tag] = queue;
                    if (_consumers.TryGetValue(queue, out var consumer))
                        Deliver(queue, consumer, delivery);
                    else if (_held.TryGetValue(queue, out var held))
                        held.Add(delivery);
                    else
                        _held[queue] = [delivery];
                }
            }
        }

        /// <summary>After the queue's previous delivery, off the publisher's thread, as a broker would.</summary>
        private void Deliver(string queue, IAsyncBasicConsumer consumer, Delivery delivery)
        {
            var previous = _tails.GetValueOrDefault(queue, Task.CompletedTask);
            _tails[queue] = previous.ContinueWith(async _ =>
            {
                try
                {
                    await consumer.HandleBasicDeliverAsync("consumer", delivery.Tag, false, delivery.Exchange,
                        delivery.RoutingKey, new BasicProperties(), delivery.Body, CancellationToken.None);
                }
                catch (Exception e)
                {
                    Faults.Enqueue(e);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }

        private ValueTask Settle(ulong tag, string settlement)
        {
            lock (_gate) Settlements.Enqueue((_queueOf.GetValueOrDefault(tag, "?"), settlement));
            return ValueTask.CompletedTask;
        }
    }
}
