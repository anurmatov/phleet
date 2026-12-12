using System.Net;
using System.Net.Http.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Testing;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// #670 / PR #671: the agent schedule id space (<see cref="AgentSchedules"/>) is closed to the
/// orchestrator's create paths, against a real local Temporal server. This is the window an
/// owner-only delete depends on: once the bridge has checked an owner's schedule, REST cannot put
/// another schedule under that id before the delete runs.
/// </summary>
public sealed class ScheduleReservedIdTests : IAsyncLifetime
{
    private const string Cron = "0 0 1 1 *";
    private WorkflowEnvironment _env = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private TemporalClientRegistry _registry = null!;

    public async Task InitializeAsync()
    {
        _env = await WorkflowEnvironment.StartLocalAsync();
        _registry = new TemporalClientRegistry(
            Options.Create(new TemporalOptions { Address = "local.test:7233", Namespaces = [_env.Client.Options.Namespace] }),
            NullLogger<TemporalClientRegistry>.Instance)
        {
            Connect = (_, _) => Task.FromResult(_env.Client),
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_registry);
        _app = builder.Build();
        _app.MapScheduleEndpoints();
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        await _env.DisposeAsync();
    }

    [Fact]
    public async Task Rest_CannotReplaceAnAgentScheduleIdAfterTheOwnerCheck()
    {
        var ns = _env.Client.Options.Namespace;
        var id = AgentSchedules.IdFor("agent1", $"nightly-{Guid.NewGuid():N}");
        // What the bridge writes for agent1: the owner's id space and the owner memo.
        await _env.Client.CreateScheduleAsync(id, Schedule("FireAndForgetTaskWorkflow", id),
            new ScheduleOptions { Memo = new Dictionary<string, object> { [AgentSchedules.OwnerMemo] = "agent1" } });

        // The owner check an agent delete makes: agent1's scope and agent1's memo.
        var checkedInstance = await _env.Client.GetScheduleHandle(id).DescribeAsync();
        Assert.True(AgentSchedules.IsInScope(id, "agent1"));
        Assert.Equal("agent1", await checkedInstance.Memo[AgentSchedules.OwnerMemo].ToValueAsync<string>());

        // The window: the checked instance goes, and REST asks for the same id.
        await _env.Client.GetScheduleHandle(id).DeleteAsync();
        var replace = await _http.PostAsJsonAsync("/api/schedules", new
        {
            scheduleId = id, @namespace = ns, workflowType = "UwePrImplementationWorkflow", cronExpression = Cron,
        });

        Assert.Equal(HttpStatusCode.BadRequest, replace.StatusCode);
        Assert.Contains(AgentSchedules.IdPrefix, await replace.Content.ReadAsStringAsync());
        // Nothing was put under the id, so the delete that follows cannot remove an operator schedule.
        var missing = await Assert.ThrowsAsync<Temporalio.Exceptions.RpcException>(() => _env.Client.GetScheduleHandle(id).DescribeAsync());
        Assert.Equal(Temporalio.Exceptions.RpcException.StatusCode.NotFound, missing.Code);
    }

    [Theory]
    [InlineData("agent:agent1:nightly")]
    [InlineData("AGENT:agent1:nightly")]
    [InlineData("agent:")]
    public async Task Rest_AndTheSeedPath_RefuseTheAgentIdSpace(string id)
    {
        var ns = _env.Client.Options.Namespace;

        var rest = await _http.PostAsJsonAsync("/api/schedules", new
        {
            scheduleId = id, @namespace = ns, workflowType = "FireAndForgetTaskWorkflow", cronExpression = Cron,
        });
        // DbSeeder creates through the registry, which refuses the same ids.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _registry.CreateScheduleAsync(ns, id, "FireAndForgetTaskWorkflow", ns, Cron, null, null, false));

        Assert.Equal(HttpStatusCode.BadRequest, rest.StatusCode);
        await Assert.ThrowsAsync<Temporalio.Exceptions.RpcException>(() => _env.Client.GetScheduleHandle(id).DescribeAsync());
    }

    [Fact]
    public async Task Rest_StillCreatesOutsideTheAgentIdSpace()
    {
        var ns = _env.Client.Options.Namespace;
        var id = $"operator-{Guid.NewGuid():N}";

        var created = await _http.PostAsJsonAsync("/api/schedules", new
        {
            scheduleId = id, @namespace = ns, workflowType = "FireAndForgetTaskWorkflow", cronExpression = Cron,
        });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await _env.Client.GetScheduleHandle(id).DescribeAsync();
        await _env.Client.GetScheduleHandle(id).DeleteAsync();
    }

    private static Schedule Schedule(string workflowType, string id) => new(
        ScheduleActionStartWorkflow.Create(workflowType, [], new WorkflowOptions(id: $"{workflowType}-{id}", taskQueue: "schedule-reserved-tests")),
        new ScheduleSpec { CronExpressions = [Cron] });
}
