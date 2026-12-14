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
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Converters;

namespace Fleet.Temporal.Tests.Mcp;

public sealed class StartWorkflowDelayTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Start_NullOrZeroDelay_LeavesStartDelayNullAndOmitsResponseField(int? delaySeconds)
    {
        var (tool, _, client) = Create();
        WorkflowOptions? captured = null;
        client.StartWorkflowAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object?>>(), Arg.Do<WorkflowOptions>(o => captured = o))
            .Returns(new WorkflowHandle(client, "wf-1", null, "run-1", null));

        var raw = await tool.StartWorkflowAsync("TaskDelegationWorkflow", "wf-1", "{}", start_delay_seconds: delaySeconds);

        Assert.NotNull(captured);
        Assert.Null(captured.StartDelay);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("started", doc.RootElement.GetProperty("status").GetString());
        Assert.False(doc.RootElement.TryGetProperty("startDelaySeconds", out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(90)]
    [InlineData(TemporalWorkflowTools.MaxStartDelaySeconds)]
    public async Task Start_PositiveDelay_SetsWorkflowOptionAndIncludesResponseField(int delaySeconds)
    {
        var (tool, _, client) = Create();
        WorkflowOptions? captured = null;
        client.StartWorkflowAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object?>>(), Arg.Do<WorkflowOptions>(o => captured = o))
            .Returns(new WorkflowHandle(client, "wf-1", null, "run-1", null));

        var raw = await tool.StartWorkflowAsync(
            "TaskDelegationWorkflow",
            "wf-1",
            "{}",
            id_reuse_policy: "reject_duplicate",
            start_delay_seconds: delaySeconds);

        Assert.NotNull(captured);
        Assert.Equal(TimeSpan.FromSeconds(delaySeconds), captured.StartDelay);
        Assert.Equal(WorkflowIdReusePolicy.RejectDuplicate, captured.IdReusePolicy);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("started", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(delaySeconds, doc.RootElement.GetProperty("startDelaySeconds").GetInt32());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(TemporalWorkflowTools.MaxStartDelaySeconds + 1)]
    [InlineData(int.MaxValue)]
    public async Task Start_OutOfBoundsDelay_RejectsBeforeCallingTemporal(int delaySeconds)
    {
        var (tool, factory, client) = Create();

        var raw = await tool.StartWorkflowAsync("TaskDelegationWorkflow", "wf-1", "{}", start_delay_seconds: delaySeconds);

        Assert.StartsWith("Error:", raw);
        Assert.Contains("start_delay_seconds", raw);
        await factory.DidNotReceiveWithAnyArgs().GetClientAsync(default!);
        await client.DidNotReceiveWithAnyArgs().StartWorkflowAsync(default!, default!, default!);
    }

    [Fact]
    public async Task Start_HumanInputWorkflowWithPositiveDelay_PreservesIdentityAndPolicyChecks()
    {
        const string id = "human-input-123e4567-e89b-42d3-a456-426614174000";
        const string json = "{\"Question\":\"proceed?\",\"Context\":\"ctx\",\"AnswerMode\":\"approve-reject\"}";
        var (tool, _, client) = Create(caller: "agent1");
        WorkflowOptions? captured = null;
        client.StartWorkflowAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object?>>(), Arg.Do<WorkflowOptions>(o => captured = o))
            .Returns(new WorkflowHandle(client, id, null, "run-1", null));

        var raw = await tool.StartWorkflowAsync(HumanInputRequestContract.WorkflowType, id, json, start_delay_seconds: 120);

        Assert.NotNull(captured);
        Assert.Equal(TimeSpan.FromSeconds(120), captured.StartDelay);
        Assert.Equal(WorkflowIdReusePolicy.RejectDuplicate, captured.IdReusePolicy);
        Assert.NotNull(captured.Memo);
        Assert.Equal("agent1", Assert.IsType<JsonElement>(captured.Memo[HumanInputRequestContract.OriginMemo]).GetProperty("RequesterAgent").GetString());
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal(120, doc.RootElement.GetProperty("startDelaySeconds").GetInt32());
        Assert.Contains("End this initiating turn", doc.RootElement.GetProperty("instruction").GetString());
    }

    [Theory]
    [InlineData(" Explicit\n title ", "Explicit title")]
    [InlineData(null, "Input title")]
    [InlineData(" ", null)]
    public async Task Start_WritesOptionalTitleMemo(string? title, string? expected)
    {
        var (tool, _, client) = Create();
        WorkflowOptions? captured = null;
        client.StartWorkflowAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object?>>(), Arg.Do<WorkflowOptions>(o => captured = o))
            .Returns(new WorkflowHandle(client, "wf-1", null, "run-1", null));

        await tool.StartWorkflowAsync("TaskDelegationWorkflow", "wf-1", """{"Title":" Input title "}""", title: title);

        Assert.NotNull(captured);
        if (expected is null) Assert.Null(captured.Memo);
        else Assert.Equal(expected, captured.Memo!["Title"]);
    }

    private static (TemporalWorkflowTools Tool, ITemporalClientFactory Factory, ITemporalClient Client) Create(string? caller = null)
    {
        var client = Substitute.For<ITemporalClient>();
        client.Options.Returns(new TemporalClientOptions { DataConverter = DataConverter.Default });
        var factory = Substitute.For<ITemporalClientFactory>();
        factory.GetClientAsync(Arg.Any<string>()).Returns(client);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient("orchestrator").Returns(new HttpClient());
        var registry = new WorkflowTypeRegistry(http, Options.Create(new TemporalBridgeOptions()), NullLogger<WorkflowTypeRegistry>.Instance);
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        if (caller is not null)
            AgentCallerHttp.Set(accessor.HttpContext, new AgentCaller(caller, AgentCallerKind.Agent));
        var tool = new TemporalWorkflowTools(
            factory,
            registry,
            Substitute.For<CtoAgentConfigService>(),
            Substitute.For<IWorkflowGateStateReader>(),
            accessor,
            NullLogger<TemporalWorkflowTools>.Instance,
            Substitute.For<IScheduleManagerLookup>());
        return (tool, factory, client);
    }
}
