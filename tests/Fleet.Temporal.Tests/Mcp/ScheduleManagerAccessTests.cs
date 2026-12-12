using System.Net;
using System.Text;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Mcp;
using Fleet.Temporal.Services;
using Fleet.Temporal.Tests.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NSubstitute;
using Temporalio.Client;
using Temporalio.Client.Schedules;

namespace Fleet.Temporal.Tests.Mcp;

/// <summary>
/// #670 manageAllSchedules: an opted-in agent still needs the schedule tool grants (checked by the
/// shared MCP filter before the tool runs), and the bridge reads the switch fail-closed.
/// </summary>
public sealed class ScheduleManagerAccessTests(LocalTemporalFixture fixture) : IClassFixture<LocalTemporalFixture>
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private sealed class Grants(params string[] granted) : IAgentGrantSource
    {
        public ValueTask<AgentGrantAnswer> GrantsOfAsync(string agent, CancellationToken ct) =>
            ValueTask.FromResult(new AgentGrantAnswer(true, granted));
    }

    [Fact]
    public async Task OptedInAgent_WithoutTheScheduleToolGrants_IsRefusedBeforeTheTool()
    {
        var id = $"schedule-grants-{Guid.NewGuid():N}";
        await fixture.Client.CreateScheduleAsync(id, new Schedule(
            ScheduleActionStartWorkflow.Create("FireAndForgetTaskWorkflow", [], new WorkflowOptions(id: $"wf-{id}", taskQueue: "schedule-grants-tests")),
            new ScheduleSpec { CronExpressions = ["0 0 1 1 *"] }));
        var lookup = Substitute.For<IScheduleManagerLookup>();
        lookup.ManagesAllSchedulesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var app = await StartAsync(lookup, new Grants("mcp__fleet-temporal__temporal_list_schedules"));
        await using var client = await ConnectAsync(app, "agent1");

        var delete = await client.CallToolAsync("temporal_delete_schedule", new Dictionary<string, object?> { ["schedule_id"] = id });
        var create = await client.CallToolAsync("temporal_create_schedule", new Dictionary<string, object?>
        {
            ["schedule_id"] = $"{id}-new", ["workflow_type"] = "UwePrImplementationWorkflow", ["cron_expression"] = "0 0 1 1 *",
        });

        Assert.True(delete.IsError);
        Assert.Contains(AgentToolAuthorization.NotGrantedCode, Text(delete));
        Assert.True(create.IsError);
        Assert.Contains(AgentToolAuthorization.NotGrantedCode, Text(create));
        await fixture.Client.GetScheduleHandle(id).DescribeAsync();
        await Assert.ThrowsAsync<Temporalio.Exceptions.RpcException>(() => fixture.Client.GetScheduleHandle($"{id}-new").DescribeAsync());
        await lookup.DidNotReceiveWithAnyArgs().ManagesAllSchedulesAsync(default!, default);
        await fixture.Client.GetScheduleHandle(id).DeleteAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"name":"agent1","manageAllSchedules":true}""", true)]
    [InlineData(HttpStatusCode.OK, """{"name":"agent1","manageAllSchedules":false}""", false)]
    [InlineData(HttpStatusCode.OK, """{"name":"agent1","manageAllSchedules":"true"}""", false)]
    [InlineData(HttpStatusCode.OK, """{"name":"agent1"}""", false)]
    [InlineData(HttpStatusCode.OK, "not json", false)]
    [InlineData(HttpStatusCode.NotFound, """{"manageAllSchedules":true}""", false)]
    [InlineData(HttpStatusCode.InternalServerError, """{"manageAllSchedules":true}""", false)]
    public async Task Lookup_IsTrueOnlyForAnExplicitTrueFromTheAgentsConfig(HttpStatusCode status, string body, bool expected)
    {
        var handler = new Stub(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        var result = await Lookup(handler).ManagesAllSchedulesAsync("agent1");

        Assert.Equal(expected, result);
        Assert.Equal("/api/agents/agent1/config", handler.Path);
    }

    [Fact]
    public async Task Lookup_IsFalseWhenTheOrchestratorCannotBeReached()
    {
        var handler = new Stub(_ => throw new HttpRequestException("unreachable"));

        Assert.False(await Lookup(handler).ManagesAllSchedulesAsync("agent1"));
    }

    private static OrchestratorScheduleManagerLookup Lookup(HttpMessageHandler handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("orchestrator").Returns(_ => new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://orchestrator.test/"),
        });
        return new OrchestratorScheduleManagerLookup(factory, NullLogger<OrchestratorScheduleManagerLookup>.Instance);
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public string? Path { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri?.AbsolutePath;
            return Task.FromResult(respond(request));
        }
    }

    private async Task<WebApplication> StartAsync(IScheduleManagerLookup lookup, IAgentGrantSource grants)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentIdentity:Key"] = Convert.ToBase64String(Key).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var clientFactory = Substitute.For<ITemporalClientFactory>();
        clientFactory.GetClientAsync(Arg.Any<string>()).Returns(fixture.Client);
        builder.Services.AddAgentIdentity(builder.Configuration);
        builder.Services.AddSingleton(grants);
        builder.Services.AddSingleton(clientFactory);
        builder.Services.AddSingleton(lookup);
        builder.Services.AddSingleton(Substitute.For<IHttpClientFactory>());
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new TemporalBridgeOptions()));
        builder.Services.AddSingleton<WorkflowTypeRegistry>();
        builder.Services.AddSingleton(Substitute.For<CtoAgentConfigService>());
        builder.Services.AddSingleton(Substitute.For<IWorkflowGateStateReader>());
        builder.Services.AddMcpServer().WithHttpTransport().WithTools<TemporalWorkflowTools>()
            .AddAgentToolAuthorization(BridgeIdentity.ServerName);

        var app = builder.Build();
        app.UseAgentIdentity(context => context.Request.Path.StartsWithSegments("/mcp"));
        app.MapMcp("/mcp");
        await app.StartAsync();
        return app;
    }

    private static Task<McpClient> ConnectAsync(WebApplication app, string agent) =>
        McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(app.Urls.Single().TrimEnd('/') + "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = $"Bearer {AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, agent)}",
                },
            },
            new HttpClient(), loggerFactory: null, ownsHttpClient: true));

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
