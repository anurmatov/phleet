using System.Net.Http.Json;
using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Workflow.V1;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Client;
using Temporalio.Converters;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class WorkflowTitleMemoTests
{
    [Fact]
    public async Task ReadsOptionalTitleWithoutFailingOnMalformedMemo()
    {
        var converter = DataConverter.Default.PayloadConverter;
        Assert.Equal("Client title", await TemporalClientRegistry.ReadTitleAsync(Describe(converter.ToPayload(" Client\n title "))));
        Assert.Null(await TemporalClientRegistry.ReadTitleAsync(Describe(null)));
        Assert.Null(await TemporalClientRegistry.ReadTitleAsync(Describe(converter.ToPayload(22))));
        Assert.Null(await TemporalClientRegistry.ReadTitleAsync(Describe(new Payload())));
    }

    [Theory]
    [InlineData("/api/workflows/start", " Dashboard title ", "Dashboard title")]
    [InlineData("/api/workflows/fleet/start", null, "From input")]
    [InlineData("/api/workflows/fleet/start", " ", null)]
    public async Task RestStartWritesOptionalTitleMemo(string path, string? title, string? expected)
    {
        var client = Substitute.For<ITemporalClient>();
        WorkflowOptions? options = null;
        client.StartWorkflowAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object?>>(),
                Arg.Do<WorkflowOptions>(o => options = o))
            .Returns(new WorkflowHandle(client, "workflow-1", null, "run-1", null));
        var registry = new TemporalClientRegistry(Options.Create(new TemporalOptions { Address = "localhost:7233", Namespaces = ["fleet"] }),
            NullLogger<TemporalClientRegistry>.Instance) { Connect = (_, _) => Task.FromResult(client) };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton<WorkflowStore>();
        await using var app = builder.Build();
        app.MapWorkflowEndpoints();
        await app.StartAsync();
        using var http = app.GetTestClient();

        var body = new Dictionary<string, object> { ["workflowType"] = "example", ["input"] = new Dictionary<string, string> { ["Title"] = "From input" } };
        if (path == "/api/workflows/start") body["namespace"] = "fleet";
        if (title is not null) body["title"] = title;
        using var response = await http.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();

        Assert.NotNull(options);
        if (expected is null) Assert.Null(options.Memo);
        else Assert.Equal(expected, options.Memo!["Title"]);
    }

    [Fact]
    public async Task SummarySerializesTheMemoAsAnOptionalTitle()
    {
        var title = await TemporalClientRegistry.ReadTitleAsync(Describe(DataConverter.Default.PayloadConverter.ToPayload("Example")));
        var run = new WorkflowSummary("wf", "run", "Example", "fleet", null, "Running", DateTimeOffset.UnixEpoch);
        Assert.Null(run.Title);
        var json = JsonSerializer.SerializeToElement(run with { Title = title }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("Example", json.GetProperty("title").GetString());
    }

    private static WorkflowExecutionDescription Describe(Payload? payload)
    {
        var memo = new Memo();
        if (payload is not null) memo.Fields.Add("Title", payload);
        return new Description(new DescribeWorkflowExecutionResponse { WorkflowExecutionInfo = new WorkflowExecutionInfo { Memo = memo } });
    }

    private sealed class Description(DescribeWorkflowExecutionResponse raw)
        : WorkflowExecutionDescription(raw, DataConverter.Default);
}
