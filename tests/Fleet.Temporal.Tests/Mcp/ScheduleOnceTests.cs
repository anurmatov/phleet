using System.Text.Json;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Engine;
using Fleet.Temporal.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Temporalio.Client;
using Temporalio.Converters;

namespace Fleet.Temporal.Tests.Mcp;

/// <summary>
/// #736: <c>temporal_schedule_once</c> starts one delayed run under the caller rules of
/// <c>temporal_create_schedule</c>, and refuses everything else before contacting Temporal.
/// </summary>
public sealed class ScheduleOnceTests
{
    private static readonly AgentCaller Agent1 = new("agent1", AgentCallerKind.Agent);
    private static readonly AgentCaller Operator = new("operator", AgentCallerKind.Service);

    private static string Input(string target) => $$"""{"TargetAgent":"{{target}}","Task":"check the PR"}""";

    [Fact]
    public async Task SelfTargetingAgent_StartsOnce_InItsOwnIdSpace_WithTheOwnerMemoAndTheExactDelay()
    {
        var rig = new Rig(Agent1);

        var raw = await rig.Tool.ScheduleOnceAsync("remind-pr-42", "TaskDelegationWorkflow", 5400, Input("agent1"));

        var (type, args, options) = Assert.Single(rig.Starts);
        Assert.Equal("TaskDelegationWorkflow", type);
        Assert.Equal("agent1", Assert.IsType<JsonElement>(Assert.Single(args)).GetProperty("TargetAgent").GetString());
        Assert.Equal(AgentSchedules.IdFor("agent1", "remind-pr-42"), options.Id);
        Assert.Equal("agent:agent1:remind-pr-42", options.Id);
        Assert.Equal("fleet", options.TaskQueue);
        Assert.Equal(TimeSpan.FromSeconds(5400), options.StartDelay);
        Assert.Equal("agent1", options.Memo![TemporalWorkflowTools.ScheduleOwnerMemo]);
        await rig.Client.DidNotReceiveWithAnyArgs().CreateScheduleAsync(default!, default!, default);

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        Assert.Equal("agent:agent1:remind-pr-42", root.GetProperty("workflowId").GetString());
        Assert.Equal("run-1", root.GetProperty("runId").GetString());
        Assert.Equal("TaskDelegationWorkflow", root.GetProperty("workflowType").GetString());
        Assert.Equal("fleet", root.GetProperty("namespace").GetString());
        Assert.Equal("started", root.GetProperty("status").GetString());
        Assert.Equal(5400, root.GetProperty("startDelaySeconds").GetInt32());
    }

    public static TheoryData<string, string, int, string?, string> Refused => new()
    {
        { "x", "TaskDelegationWorkflow", 60, Input("agent2"), "TargetAgent is not the calling agent" },
        { "x", "ConsensusReviewWorkflow", 60, Input("agent1"), "is not a self-delegation type" },
        { "x", "TaskDelegationWorkflow", 60, null, "input must be a JSON object" },
        { "x", "UweHumanInputWorkflow", 60, Input("agent1"), "temporal_start_workflow" },
        { " ", "TaskDelegationWorkflow", 60, Input("agent1"), "schedule_id is required" },
        { "x", "TaskDelegationWorkflow", 0, Input("agent1"), "start_delay_seconds" },
        { "x", "TaskDelegationWorkflow", -5, Input("agent1"), "start_delay_seconds" },
        { "x", "TaskDelegationWorkflow", TemporalWorkflowTools.MaxStartDelaySeconds + 1, Input("agent1"), "start_delay_seconds" },
        { "x", "TaskDelegationWorkflow", 60, "{not json", "invalid JSON" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Agent_IsRefused_BeforeContactingTemporal(string id, string type, int delay, string? input, string reason)
    {
        var rig = new Rig(Agent1);

        var raw = await rig.Tool.ScheduleOnceAsync(id, type, delay, input);

        Assert.StartsWith("Error:", raw);
        Assert.Contains(reason, raw);
        await rig.Factory.DidNotReceiveWithAnyArgs().GetClientAsync(default!);
    }

    [Fact]
    public async Task UnresolvedCaller_IsRefused_BeforeContactingTemporal()
    {
        var rig = new Rig(AgentCaller.None);

        var raw = await rig.Tool.ScheduleOnceAsync("x", "TaskDelegationWorkflow", 60, Input("agent1"));

        Assert.Equal("Error: workflow not scheduled because the caller identity is unresolved.", raw);
        await rig.Factory.DidNotReceiveWithAnyArgs().GetClientAsync(default!);
    }

    [Fact]
    public async Task ManageAllSchedulesAgent_MayTargetAnother_AndStillStartsInItsOwnSpace()
    {
        var rig = new Rig(Agent1, manageAll: true);

        await rig.Tool.ScheduleOnceAsync("for-agent2", "ConsensusReviewWorkflow", 60, Input("agent2"));

        var (type, _, options) = Assert.Single(rig.Starts);
        Assert.Equal("ConsensusReviewWorkflow", type);
        Assert.Equal("agent:agent1:for-agent2", options.Id);
        Assert.Equal("agent1", options.Memo![TemporalWorkflowTools.ScheduleOwnerMemo]);
        await rig.Lookup.Received(1).ManagesAllSchedulesAsync("agent1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ManageAllSchedulesAgent_StillCannotScheduleHumanInput()
    {
        var rig = new Rig(Agent1, manageAll: true);

        var raw = await rig.Tool.ScheduleOnceAsync("ask", "UweHumanInputWorkflow", 60, "{}");

        Assert.StartsWith("Error:", raw);
        await rig.Factory.DidNotReceiveWithAnyArgs().GetClientAsync(default!);
    }

    [Fact]
    public async Task SelfTargetingAgent_DoesNotNeedTheManageAllSwitch()
    {
        var rig = new Rig(Agent1);

        await rig.Tool.ScheduleOnceAsync("mine", "FireAndForgetTaskWorkflow", 60, Input("agent1"));

        Assert.Single(rig.Starts);
        await rig.Lookup.DidNotReceiveWithAnyArgs().ManagesAllSchedulesAsync(default!, default);
    }

    [Fact]
    public async Task ServiceCaller_StartsUnderItsId_WithoutAMemo_InTheGivenQueue()
    {
        var rig = new Rig(Operator);

        await rig.Tool.ScheduleOnceAsync("nightly-once", "ConsensusReviewWorkflow", 30, "{}", task_queue: "reviews", @namespace: "fleet");

        var (_, _, options) = Assert.Single(rig.Starts);
        Assert.Equal("nightly-once", options.Id);
        Assert.Equal("reviews", options.TaskQueue);
        Assert.Null(options.Memo);
        Assert.Equal(TimeSpan.FromSeconds(30), options.StartDelay);
    }

    [Theory]
    [InlineData("agent:agent1:x")]
    [InlineData("AGENT:anything")]
    public async Task ServiceCaller_CannotUseTheReservedAgentIdSpace(string id)
    {
        var rig = new Rig(Operator);

        var raw = await rig.Tool.ScheduleOnceAsync(id, "ConsensusReviewWorkflow", 30, "{}");

        Assert.StartsWith("Error:", raw);
        Assert.Contains("reserved", raw);
        await rig.Factory.DidNotReceiveWithAnyArgs().GetClientAsync(default!);
    }

    private sealed class Rig
    {
        public ITemporalClient Client { get; } = Substitute.For<ITemporalClient>();
        public ITemporalClientFactory Factory { get; } = Substitute.For<ITemporalClientFactory>();
        public IScheduleManagerLookup Lookup { get; } = Substitute.For<IScheduleManagerLookup>();
        public List<(string Type, IReadOnlyCollection<object?> Args, WorkflowOptions Options)> Starts { get; } = [];
        public TemporalWorkflowTools Tool { get; }

        public Rig(AgentCaller caller, bool manageAll = false)
        {
            Client.Options.Returns(new TemporalClientOptions { DataConverter = DataConverter.Default });
            Client.StartWorkflowAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object?>>(), Arg.Any<WorkflowOptions>())
                .Returns(call =>
                {
                    var options = call.ArgAt<WorkflowOptions>(2);
                    Starts.Add((call.ArgAt<string>(0), call.ArgAt<IReadOnlyCollection<object?>>(1), options));
                    return new WorkflowHandle(Client, options.Id!, null, "run-1", null);
                });
            Factory.GetClientAsync(Arg.Any<string>()).Returns(Client);
            Lookup.ManagesAllSchedulesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(manageAll);
            var http = Substitute.For<IHttpClientFactory>();
            http.CreateClient("orchestrator").Returns(new HttpClient());
            var registry = new WorkflowTypeRegistry(http, Options.Create(new TemporalBridgeOptions()), NullLogger<WorkflowTypeRegistry>.Instance);
            var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            AgentCallerHttp.Set(accessor.HttpContext, caller);
            Tool = new TemporalWorkflowTools(
                Factory, registry, Substitute.For<CtoAgentConfigService>(), Substitute.For<IWorkflowGateStateReader>(),
                accessor, NullLogger<TemporalWorkflowTools>.Instance, Lookup);
        }
    }
}
