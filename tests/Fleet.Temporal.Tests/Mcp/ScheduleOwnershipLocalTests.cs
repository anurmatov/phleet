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
    public async Task Agent_CreatesAndDeletesItsOwnSchedule(string workflowType)
    {
        var id = NewId();

        var created = await Tool(Agent1).CreateScheduleAsync(id, workflowType, Cron, Input("agent1"));

        Assert.Equal("created", Status(created));
        Assert.Equal("agent1", await OwnerOf(id));

        var deleted = await Tool(Agent1).DeleteScheduleAsync(id);

        Assert.Equal("deleted", Status(deleted));
        Assert.False(await Exists(id));
    }

    [Fact]
    public async Task Agent_CannotDeleteAnotherAgentsSchedule()
    {
        var id = NewId();
        await Tool(Agent1).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent1"));

        var result = await Tool(Agent2).DeleteScheduleAsync(id);

        Assert.StartsWith("Error:", result);
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task Agent_CannotSpoofTheOwner()
    {
        var id = NewId();
        var input = "{\"TargetAgent\":\"agent1\",\"FleetScheduleOwner\":\"agent2\",\"Owner\":\"agent2\"}";

        var created = await Tool(Agent1).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, input, note: "owner: agent2");

        Assert.Equal("created", Status(created));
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
        Assert.False(await Exists(id));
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
        Assert.False(await Exists(id));
    }

    [Fact]
    public async Task Agent_CannotDeleteALegacyUnownedSchedule()
    {
        var id = NewId();
        await CreateDirect(id, memo: null);

        var result = await Tool(Agent1).DeleteScheduleAsync(id);

        Assert.StartsWith("Error:", result);
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Theory]
    [InlineData(42)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Agent_CannotDeleteAScheduleWithAMalformedOwner(object owner)
    {
        var id = NewId();
        await CreateDirect(id, memo: owner);

        var result = await Tool(Agent1).DeleteScheduleAsync(id);

        Assert.StartsWith("Error:", result);
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task Agent_DeleteOfAMissingSchedule_FailsWithoutMutation()
    {
        var result = await Tool(Agent1).DeleteScheduleAsync(NewId());

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task Operator_CreatesAnyScheduleUnownedAndDeletesAnySchedule()
    {
        var operatorId = NewId();
        var legacyId = NewId();
        var agentId = NewId();
        await CreateDirect(legacyId, memo: null);
        await Tool(Agent1).CreateScheduleAsync(agentId, "TaskDelegationWorkflow", Cron, Input("agent1"));

        var created = await Tool(Operator).CreateScheduleAsync(operatorId, "UwePrImplementationWorkflow", Cron, "{\"TargetAgent\":\"agent2\"}");

        Assert.Equal("created", Status(created));
        Assert.Null(await OwnerOf(operatorId));
        Assert.StartsWith("Error:", await Tool(Agent1).DeleteScheduleAsync(operatorId));
        foreach (var id in new[] { operatorId, legacyId, agentId })
        {
            Assert.Equal("deleted", Status(await Tool(Operator).DeleteScheduleAsync(id)));
            Assert.False(await Exists(id));
        }
    }

    [Fact]
    public async Task UnresolvedCaller_CannotCreateOrDelete()
    {
        var id = NewId();
        await CreateDirect(id, memo: null);

        Assert.StartsWith("Error:", await Tool(AgentCaller.None).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("agent1")));
        Assert.StartsWith("Error:", await Tool(AgentCaller.None).DeleteScheduleAsync(id));
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task OptedInAgent_CreatesAnyTypeAndTarget_RecordedAsItsOwn()
    {
        var id = NewId();

        var created = await Tool(Agent1, manageAll: true)
            .CreateScheduleAsync(id, "UwePrImplementationWorkflow", Cron, "{\"TargetAgent\":\"agent2\"}");

        Assert.Equal("created", Status(created));
        Assert.Equal("agent1", await OwnerOf(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task OptedInAgent_DeletesOtherOwnersAndUnownedSchedules()
    {
        var otherOwner = NewId();
        var legacy = NewId();
        await Tool(Agent2).CreateScheduleAsync(otherOwner, "FireAndForgetTaskWorkflow", Cron, Input("agent2"));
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
        var other = NewId();
        var created = NewId();
        await Tool(Agent2).CreateScheduleAsync(other, "FireAndForgetTaskWorkflow", Cron, Input("agent2"));
        var lookup = Lookup(manageAll: false);
        var tool = Tool(Agent1, lookup, Factory(fixture.Client));

        Assert.StartsWith("Error:", await tool.CreateScheduleAsync(created, "FireAndForgetTaskWorkflow", Cron, Input("agent2")));
        Assert.StartsWith("Error:", await tool.DeleteScheduleAsync(other));

        Assert.False(await Exists(created));
        Assert.True(await Exists(other));
        await lookup.Received(2).ManagesAllSchedulesAsync("agent1", Arg.Any<CancellationToken>());
        await Cleanup(other);
    }

    [Fact]
    public async Task OwnSchedule_NeverAsksForTheSwitch()
    {
        var id = NewId();
        var lookup = Lookup(manageAll: false);
        var tool = Tool(Agent1, lookup, Factory(fixture.Client));

        Assert.Equal("created", Status(await tool.CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent1"))));
        Assert.Equal("deleted", Status(await tool.DeleteScheduleAsync(id)));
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
    /// Finding 2 on PR #671: between a delete's owner check and the delete, the id is freed and
    /// another agent re-creates it. The replacement must survive the first owner's delete.
    /// </summary>
    [Fact]
    public async Task Delete_DoesNotRemoveAReplacementCreatedAfterTheOwnerCheck()
    {
        var id = NewId();
        await Tool(Agent1).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent1"));
        Task<string>? replacement = null;
        var interceptor = new AfterDescribe(async () =>
        {
            // The checked instance goes (a parallel call, an operator), then another agent asks for the id.
            await fixture.Client.GetScheduleHandle(id).DeleteAsync();
            replacement = Tool(Agent2).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("agent2"));
            await Task.WhenAny(replacement, Task.Delay(TimeSpan.FromSeconds(2)));
        });
        var intercepted = new TemporalClient(fixture.Client.Connection,
            new TemporalClientOptions { Namespace = fixture.Client.Options.Namespace, Interceptors = [interceptor] });

        var deleted = await Tool(Agent1, client: intercepted).DeleteScheduleAsync(id);

        Assert.StartsWith("Error", deleted);
        Assert.Equal("created", Status(await replacement!));
        Assert.True(await Exists(id));
        Assert.Equal("agent2", await OwnerOf(id));
        await Cleanup(id);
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
}
