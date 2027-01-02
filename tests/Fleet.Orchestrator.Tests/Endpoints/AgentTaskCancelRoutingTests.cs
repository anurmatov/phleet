using System.Net;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Services;
using Fleet.Orchestrator.Tests.Services.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>Every cancel route reaches the agent where its <see cref="IAgentRuntime"/> says it is.</summary>
public sealed class AgentTaskCancelRoutingTests
{
    private sealed class Agents : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Urls { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    [Theory]
    [InlineData(true, "http://fleet-agent1:8080")]
    [InlineData(false, "http://127.0.0.1:9001")]
    public async Task ACancel_GoesToTheContainerByName_OrToTheAgentsLoopbackPort(bool docker, string baseUrl)
    {
        await using var harness = ProvisioningHarness.Create(runtime: docker ? null : new InMemoryAgentRuntime());
        await harness.SeedAsync(db => db.Agents.Add(new Agent
        {
            Name = "agent1", DisplayName = "agent1", Role = "tester", Model = "sonnet", ContainerName = "fleet-agent1", HostPort = 9001,
        }));
        var agents = new Agents();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(harness.Connection));
        builder.Services.AddSingleton(harness.Service);
        builder.Services.AddSingleton<IHttpClientFactory>(agents);
        await using var app = builder.Build();
        app.MapAgentTaskCancelEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        foreach (var route in new[] { "cancel", "cancel_bg/task-1", "cancel/task-2" })
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/agents/agent1/{route}", null)).StatusCode);

        Assert.Equal([$"{baseUrl}/cancel", $"{baseUrl}/cancel_bg/task-1", $"{baseUrl}/cancel/task-2"], agents.Urls);
    }
}
