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

    private static readonly AgentCaller Adev = new("adev", AgentCallerKind.Agent);
    private static readonly AgentCaller Acto = new("acto", AgentCallerKind.Agent);
    private static readonly AgentCaller Operator = new("operator", AgentCallerKind.Service);

    [Theory]
    [InlineData("FireAndForgetTaskWorkflow")]
    [InlineData("TaskDelegationWorkflow")]
    public async Task Agent_CreatesAndDeletesItsOwnSchedule(string workflowType)
    {
        var id = NewId();

        var created = await Tool(Adev).CreateScheduleAsync(id, workflowType, Cron, Input("adev"));

        Assert.Equal("created", Status(created));
        Assert.Equal("adev", await OwnerOf(id));

        var deleted = await Tool(Adev).DeleteScheduleAsync(id);

        Assert.Equal("deleted", Status(deleted));
        Assert.False(await Exists(id));
    }

    [Fact]
    public async Task Agent_CannotDeleteAnotherAgentsSchedule()
    {
        var id = NewId();
        await Tool(Adev).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, Input("adev"));

        var result = await Tool(Acto).DeleteScheduleAsync(id);

        Assert.StartsWith("Error:", result);
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task Agent_CannotSpoofTheOwner()
    {
        var id = NewId();
        var input = "{\"TargetAgent\":\"adev\",\"FleetScheduleOwner\":\"acto\",\"Owner\":\"acto\"}";

        var created = await Tool(Adev).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, input, note: "owner: acto");

        Assert.Equal("created", Status(created));
        Assert.Equal("adev", await OwnerOf(id));
        Assert.StartsWith("Error:", await Tool(Acto).DeleteScheduleAsync(id));
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Theory]
    [InlineData("{\"TargetAgent\":\"acto\"}")]
    [InlineData("{\"TargetAgent\":\"ADEV\"}")]
    [InlineData("{\"TargetAgent\":\"adev\",\"TargetAgent\":\"acto\"}")]
    [InlineData("{\"TargetAgent\":\"adev\",\"targetAgent\":\"acto\"}")]
    [InlineData("{\"TargetAgent\":[\"adev\"]}")]
    [InlineData("{\"TaskDescription\":\"no target\"}")]
    [InlineData("[\"adev\"]")]
    [InlineData(null)]
    public async Task Agent_CannotScheduleAnotherTarget(string? input)
    {
        var id = NewId();

        var result = await Tool(Adev).CreateScheduleAsync(id, "FireAndForgetTaskWorkflow", Cron, input);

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

        var result = await Tool(Adev).CreateScheduleAsync(id, workflowType, Cron, Input("adev"));

        Assert.StartsWith("Error:", result);
        Assert.False(await Exists(id));
    }

    [Fact]
    public async Task Agent_CannotDeleteALegacyUnownedSchedule()
    {
        var id = NewId();
        await CreateDirect(id, memo: null);

        var result = await Tool(Adev).DeleteScheduleAsync(id);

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

        var result = await Tool(Adev).DeleteScheduleAsync(id);

        Assert.StartsWith("Error:", result);
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    [Fact]
    public async Task Agent_DeleteOfAMissingSchedule_FailsWithoutMutation()
    {
        var result = await Tool(Adev).DeleteScheduleAsync(NewId());

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task Operator_CreatesAnyScheduleUnownedAndDeletesAnySchedule()
    {
        var operatorId = NewId();
        var legacyId = NewId();
        var agentId = NewId();
        await CreateDirect(legacyId, memo: null);
        await Tool(Adev).CreateScheduleAsync(agentId, "TaskDelegationWorkflow", Cron, Input("adev"));

        var created = await Tool(Operator).CreateScheduleAsync(operatorId, "UwePrImplementationWorkflow", Cron, "{\"TargetAgent\":\"acto\"}");

        Assert.Equal("created", Status(created));
        Assert.Null(await OwnerOf(operatorId));
        Assert.StartsWith("Error:", await Tool(Adev).DeleteScheduleAsync(operatorId));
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

        Assert.StartsWith("Error:", await Tool(AgentCaller.None).CreateScheduleAsync(NewId(), "FireAndForgetTaskWorkflow", Cron, Input("adev")));
        Assert.StartsWith("Error:", await Tool(AgentCaller.None).DeleteScheduleAsync(id));
        Assert.True(await Exists(id));
        await Cleanup(id);
    }

    private TemporalWorkflowTools Tool(AgentCaller caller)
    {
        var clientFactory = Substitute.For<ITemporalClientFactory>();
        clientFactory.GetClientAsync(Arg.Any<string>()).Returns(fixture.Client);

        var httpContext = new DefaultHttpContext();
        AgentCallerHttp.Set(httpContext, caller);
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        var registry = new WorkflowTypeRegistry(
            httpClientFactory, Options.Create(new TemporalBridgeOptions()), NullLogger<WorkflowTypeRegistry>.Instance);

        return new TemporalWorkflowTools(
            clientFactory, registry, Substitute.For<CtoAgentConfigService>(),
            Substitute.For<IWorkflowGateStateReader>(), accessor, NullLogger<TemporalWorkflowTools>.Instance);
    }

    /// <summary>A schedule made the way an operator or an older bridge made one, optionally with a forged memo.</summary>
    private Task CreateDirect(string id, object? memo) =>
        fixture.Client.CreateScheduleAsync(
            id,
            new Schedule(
                ScheduleActionStartWorkflow.Create(
                    "FireAndForgetTaskWorkflow",
                    [JsonSerializer.Deserialize<JsonElement>(Input("adev"))],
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
