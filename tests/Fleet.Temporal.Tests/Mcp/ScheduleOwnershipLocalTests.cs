using System.Text.Json;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Mcp;
using Fleet.Temporal.Tests.Workflows;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Temporalio.Client;
using Temporalio.Client.Schedules;

namespace Fleet.Temporal.Tests.Mcp;

/// <summary>
/// #670: agent-managed schedules are scoped to their owner, against a real local Temporal server
/// so the owner memo is what Temporal actually stores and returns. Nothing here touches a
/// deployed server, schedule or grant.
/// </summary>
public sealed class ScheduleOwnershipLocalTests(LocalTemporalFixture fixture) : IClassFixture<LocalTemporalFixture>
{
    // Once a year, and no worker polls the queue, so nothing a test creates ever runs.
    private const string Cron = "0 0 1 1 *";

    private static readonly AgentCaller Agent1 = new("agent1", AgentCallerKind.Agent);
    private static readonly AgentCaller Agent2 = new("agent2", AgentCallerKind.Agent);
    private static readonly AgentCaller Operator = new("operator", AgentCallerKind.Service);

    [Theory]
    [InlineData("FireAndForgetTaskWorkflow")]
    [InlineData("TaskDelegationWorkflow")]
    public async Task Agent_CreatesAndDeletesItsOwnSchedule_InItsOwnIdSpace(string workflowType)
    {
        var id = NewId();

        var created = await Tool(Agent1).CreateScheduleAsync(id, workflowType, Cron, Input("agent1"));

        Assert.Equal("created", Status(created));
        Assert.Equal($"agent:agent1:{id}", CreatedId(created));
        Assert.False(await Exists(id));
        Assert.Equal("agent1", await OwnerOf(CreatedId(created)));

        var deleted = await Tool(Agent1).DeleteScheduleAsync(CreatedId(created));

        Assert.Equal("deleted", Status(deleted));
        Assert.False(await Exists(CreatedId(created)));
    }

    [Fact]
    public async Task Agent_PassingItsOwnScopedId_IsNotScopedTwice()
    {
        var id = Scoped("agent1", NewId());

        var created = await Tool(Agent1).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent1"));

        Assert.Equal(id, CreatedId(created));
        await Cleanup(id);
    }

    [Fact]
    public async Task Agent_CannotCreateInAnotherAgentsIdSpace()
    {
        var target = Scoped("agent2", NewId());

        var created = await Tool(Agent1, manageAll: true).CreateScheduleAsync(target, "FireAndForgetTaskWorkflow", Cron, Input("agent1"));

        Assert.Equal(Scoped("agent1", target), CreatedId(created));
        Assert.False(await Exists(target));
        await Cleanup(CreatedId(created));
    }

    [Fact]
    public async Task Agent_CannotDeleteAnotherAgentsSchedule()
    {
        var id = CreatedId(await Tool(Agent1).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("agent1")));

        var result = await Tool(Agent2).DeleteScheduleAsync(id);

        Assert.StartsWith("Error:", result);
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task Agent_CannotSpoofTheOwner()
    {
        var input = "{\"TargetAgent\":\"agent1\",\"FleetScheduleOwner\":\"agent2\",\"Owner\":\"agent2\"}";

        var created = await Tool(Agent1).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, input, note: "owner: agent2");
        var id = CreatedId(created);

        Assert.Equal("agent1", await OwnerOf(id));
        Assert.StartsWith("Error:", await Tool(Agent2).DeleteScheduleAsync(id));
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Theory]
    [InlineData("{\"TargetAgent\":\"agent2\"}")]
    [InlineData("{\"TargetAgent\":\"AGENT1\"}")]
    [InlineData("{\"TargetAgent\":\"agent1\",\"TargetAgent\":\"agent2\"}")]
    [InlineData("{\"TargetAgent\":\"agent1\",\"targetAgent\":\"agent2\"}")]
    [InlineData("{\"TargetAgent\":[\"agent1\"]}")]
    [InlineData("{\"TaskDescription\":\"no target\"}")]
    [InlineData("[\"agent1\"]")]
    [InlineData(null)]
    public async Task Agent_CannotScheduleAnotherTarget(string? input)
    {
        var id = NewId();

        var result = await Tool(Agent1).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, input);

        Assert.StartsWith("Error:", result);
        Assert.False(await Exists(Scoped("agent1", id)));
    }

    [Theory]
    [InlineData("UwePrImplementationWorkflow")]
    [InlineData("ContinuationWorkflow")]
    [InlineData("fireandforgettaskworkflow")]
    public async Task Agent_CannotScheduleAnotherWorkflowType(string workflowType)
    {
        var id = NewId();

        var result = await Tool(Agent1).CreateScheduleAsync(id, workflowType, Cron, Input("agent1"));

        Assert.StartsWith("Error:", result);
        Assert.False(await Exists(Scoped("agent1", id)));
    }

    /// <summary>
    /// Owner-only delete needs both the caller's id space and the trusted memo: a legacy schedule,
    /// an in-scope id with no or a malformed memo, and an out-of-scope id whose memo names the
    /// caller all stay operator-managed.
    /// </summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, 42)]
    [InlineData(true, "")]
    [InlineData(true, "  ")]
    [InlineData(true, "agent2")]
    [InlineData(false, "agent1")]
    public async Task Agent_CannotDeleteWithoutItsScopeAndATrustedOwner(bool inScope, object? owner)
    {
        var id = inScope ? Scoped("agent1", NewId()) : NewId();
        await CreateDirect(id, memo: owner);

        var result = await Tool(Agent1).DeleteScheduleAsync(id);

        Assert.StartsWith("Error:", result);
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task Agent_DeleteOfAMissingSchedule_FailsWithoutMutation()
    {
        var result = await Tool(Agent1).DeleteScheduleAsync(Scoped("agent1", NewId()));

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task Operator_CreatesOutsideTheAgentIdSpaceAndDeletesAnySchedule()
    {
        var operatorId = NewId();
        var legacyId = NewId();
        await CreateDirect(legacyId, memo: null);
        var agentId = CreatedId(await Tool(Agent1).CreateScheduleAsync(NewId(), "TaskDelegationWorkflow", Cron, Input("agent1")));

        var created = await Tool(Operator).CreateScheduleAsync(operatorId, "UwePrImplementationWorkflow", Cron, "{\"TargetAgent\":\"agent2\"}");

        Assert.Equal(operatorId, CreatedId(created));
        Assert.Null(await OwnerOf(operatorId));
        Assert.StartsWith("Error:", await Tool(Agent1).DeleteScheduleAsync(operatorId));
        foreach (var id in new[] { operatorId, legacyId, agentId })
        {
            Assert.Equal("deleted", Status(await Tool(Operator).DeleteScheduleAsync(id)));
            Assert.False(await Exists(id));
        }
    }

    [Theory]
    [InlineData("agent:agent1:nightly")]
    [InlineData("AGENT:agent1:nightly")]
    [InlineData("agent:anything")]
    public async Task Operator_CannotCreateInTheAgentIdSpace(string id)
    {
        var result = await Tool(Operator).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent1"));

        Assert.StartsWith("Error:", result);
        Assert.False(await Exists(id));
    }

    [Fact]
    public async Task UnresolvedCaller_CannotCreateOrDelete()
    {
        var id = Scoped("agent1", NewId());
        await CreateDirect(id, memo: "agent1");

        Assert.StartsWith("Error:", await Tool(AgentCaller.None).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("agent1")));
        Assert.StartsWith("Error:", await Tool(AgentCaller.None).DeleteScheduleAsync(id));
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task OptedInAgent_CreatesAnyTypeAndTarget_InItsOwnIdSpace()
    {
        var created = await Tool(Agent1, manageAll: true)
            .CreateScheduleAsync(NewId(), "UwePrImplementationWorkflow", Cron, "{\"TargetAgent\":\"agent2\"}");

        Assert.Equal("created", Status(created));
        Assert.StartsWith("agent:agent1:", CreatedId(created));
        Assert.Equal("agent1", await OwnerOf(CreatedId(created)));
        await Cleanup(CreatedId(created));
    }

    [Fact]
    public async Task OptedInAgent_DeletesOtherOwnersAndUnownedSchedules()
    {
        var otherOwner = CreatedId(await Tool(Agent2).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("agent2")));
        var legacy = NewId();
        await CreateDirect(legacy, memo: null);

        foreach (var id in new[] { otherOwner, legacy })
        {
            Assert.Equal("deleted", Status(await Tool(Agent1, manageAll: true).DeleteScheduleAsync(id)));
            Assert.False(await Exists(id));
        }
    }

    [Fact]
    public async Task OptedOutAgent_IsHeldToOwnerAndSelfTarget_AndTheSwitchIsReadForTheCaller()
    {
        var other = CreatedId(await Tool(Agent2).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("agent2")));
        var refused = NewId();
        var lookup = Lookup(manageAll: false);
        var tool = Tool(Agent1, lookup, Factory(fixture.Client));

        Assert.StartsWith("Error:", await tool.CreateScheduleAsync(refused, "FireAndForgetTaskWorkflow", Cron, Input("agent2")));
        Assert.StartsWith("Error:", await tool.DeleteScheduleAsync(other));

        Assert.False(await Exists(Scoped("agent1", refused)));
        Assert.True(await Exists(other));
        await lookup.Received(2).ManagesAllSchedulesAsync("agent1", Arg.Any<CancellationToken>());
        await Cleanup(other);
    }

    [Fact]
    public async Task OwnSchedule_NeverAsksForTheSwitch()
    {
        var lookup = Lookup(manageAll: false);
        var tool = Tool(Agent1, lookup, Factory(fixture.Client));

        var created = await tool.CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("agent1"));
        Assert.Equal("deleted", Status(await tool.DeleteScheduleAsync(CreatedId(created))));
        await lookup.DidNotReceiveWithAnyArgs().ManagesAllSchedulesAsync(default!, default);
    }

    /// <summary>The switch lifts ownership, not namespaces: the call still goes to the requested namespace's client.</summary>
    [Fact]
    public async Task OptedInAgent_CannotReachAnotherNamespace()
    {
        var id = NewId();
        await CreateDirect(id, memo: null);
        var options = (TemporalClientOptions)fixture.Client.Options.Clone();
        options.Namespace = $"no-such-namespace-{Guid.NewGuid():N}";
        var elsewhere = new TemporalClient(fixture.Client.Connection, options);
        var clientFactory = Factory(elsewhere);
        var tool = Tool(Agent1, Lookup(manageAll: true), clientFactory);

        Assert.StartsWith("Error", await tool.DeleteScheduleAsync(id, @namespace: options.Namespace));
        Assert.StartsWith("Error", await tool.CreateScheduleAsync(NewId(), "UwePrImplementationWorkflow", Cron, Input("agent2"), @namespace: options.Namespace));

        Assert.True(await Exists(id));
        await clientFactory.Received().GetClientAsync(options.Namespace);
        await Cleanup(id);
    }

    /// <summary>
    /// The owner-check window (#671): after agent1's delete has checked its schedule, the instance
    /// goes and every other bridge create path asks for the same id. None may land on it, so the
    /// delete that follows can only find nothing. The REST path is covered in the orchestrator's
    /// ScheduleReservedIdTests.
    /// </summary>
    [Fact]
    public async Task Delete_AfterTheOwnerCheck_NoOtherCallerCanReplaceTheId()
    {
        var id = CreatedId(await Tool(Agent1).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("agent1")));
        var attempts = new List<string>();
        var interceptor = new AfterDescribe(async () =>
        {
            await fixture.Client.GetScheduleHandle(id).DeleteAsync();
            attempts.Add(await Tool(Operator).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent1")));
            // The most privileged agent path: an opted-in agent.
            attempts.Add(await Tool(Agent2, manageAll: true).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent2")));
        });
        var intercepted = new TemporalClient(fixture.Client.Connection,
            new TemporalClientOptions { Namespace = fixture.Client.Options.Namespace, Interceptors = [interceptor] });

        var deleted = await Tool(Agent1, client: intercepted).DeleteScheduleAsync(id);

        Assert.StartsWith("Error", deleted);
        Assert.Equal(2, attempts.Count);
        Assert.StartsWith("Error:", attempts[0]);
        Assert.Equal(Scoped("agent2", id), CreatedId(attempts[1]));
        Assert.False(await Exists(id));
        Assert.True(await Exists(Scoped("agent2", id)));
        await Cleanup(Scoped("agent2", id));
    }

    private sealed class AfterDescribe(Func<Task> action) : Temporalio.Client.Interceptors.IClientInterceptor
    {
        private readonly Func<Task> _action = action;
        private int _fired;

        public Temporalio.Client.Interceptors.ClientOutboundInterceptor InterceptClient(
            Temporalio.Client.Interceptors.ClientOutboundInterceptor nextInterceptor) => new Outbound(nextInterceptor, this);

        private sealed class Outbound(Temporalio.Client.Interceptors.ClientOutboundInterceptor next, AfterDescribe owner)
            : Temporalio.Client.Interceptors.ClientOutboundInterceptor(next)
        {
            public override async Task<ScheduleDescription> DescribeScheduleAsync(
                Temporalio.Client.Interceptors.DescribeScheduleInput input)
            {
                var description = await base.DescribeScheduleAsync(input);
                if (Interlocked.Exchange(ref owner._fired, 1) == 0)
                    await owner._action();
                return description;
            }
        }
    }

    private TemporalWorkflowTools Tool(AgentCaller caller, bool manageAll = false, ITemporalClient? client = null) =>
        Tool(caller, Lookup(manageAll), Factory(client ?? fixture.Client));

    private static TemporalWorkflowTools Tool(AgentCaller caller, IScheduleManagerLookup lookup, ITemporalClientFactory clientFactory)
    {
        var httpContext = new DefaultHttpContext();
        AgentCallerHttp.Set(httpContext, caller);
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        return new TemporalWorkflowTools(
            clientFactory, Registry(), Substitute.For<CtoAgentConfigService>(),
            Substitute.For<IWorkflowGateStateReader>(), accessor, NullLogger<TemporalWorkflowTools>.Instance, lookup);
    }

    private static WorkflowTypeRegistry Registry() => new(
        Substitute.For<IHttpClientFactory>(), Options.Create(new TemporalBridgeOptions()), NullLogger<WorkflowTypeRegistry>.Instance);

    private static ITemporalClientFactory Factory(ITemporalClient client)
    {
        var clientFactory = Substitute.For<ITemporalClientFactory>();
        clientFactory.GetClientAsync(Arg.Any<string>()).Returns(client);
        return clientFactory;
    }

    private static IScheduleManagerLookup Lookup(bool manageAll)
    {
        var lookup = Substitute.For<IScheduleManagerLookup>();
        lookup.ManagesAllSchedulesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(manageAll);
        return lookup;
    }

    /// <summary>A schedule made the way an operator or an older bridge made one, optionally with a forged memo.</summary>
    private Task CreateDirect(string id, object? memo) =>
        fixture.Client.CreateScheduleAsync(
            id,
            new Schedule(
                ScheduleActionStartWorkflow.Create(
                    "FireAndForgetTaskWorkflow",
                    [JsonSerializer.Deserialize<JsonElement>(Input("agent1"))],
                    new WorkflowOptions(id: $"FireAndForgetTaskWorkflow-{id}", taskQueue: "schedule-ownership-tests")),
                new ScheduleSpec { CronExpressions = [Cron] }),
            memo is null ? null : new ScheduleOptions
            {
                Memo = new Dictionary<string, object> { [TemporalWorkflowTools.ScheduleOwnerMemo] = memo }
            });

    private async Task<string?> OwnerOf(string id)
    {
        var description = await fixture.Client.GetScheduleHandle(id).DescribeAsync();
        return description.Memo.TryGetValue(TemporalWorkflowTools.ScheduleOwnerMemo, out var raw)
            ? await raw.ToValueAsync<string>()
            : null;
    }

    private async Task<bool> Exists(string id)
    {
        try
        {
            await fixture.Client.GetScheduleHandle(id).DescribeAsync();
            return true;
        }
        catch (Temporalio.Exceptions.RpcException ex) when (ex.Code == Temporalio.Exceptions.RpcException.StatusCode.NotFound)
        {
            return false;
        }
    }

    private Task Cleanup(string id) => fixture.Client.GetScheduleHandle(id).DeleteAsync();

    private static string NewId() => $"schedule-ownership-{Guid.NewGuid():N}";

    private static string Input(string target) =>
        JsonSerializer.Serialize(new { TargetAgent = target, TaskDescription = "check something" });

    private static string? Status(string result) =>
        JsonDocument.Parse(result).RootElement.GetProperty("status").GetString();

    private static string CreatedId(string result) =>
        JsonDocument.Parse(result).RootElement.GetProperty("scheduleId").GetString()!;

    private static string Scoped(string owner, string id) => AgentSchedules.IdFor(owner, id);
}
