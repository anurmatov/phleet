using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Orchestrator.Tools;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>#771: dashboard pinning, refresh settings and on-demand refresh of widget cards.</summary>
public sealed class WidgetCardDashboardTests : IAsyncLifetime
{
    private const string Path = "/api/widgets";
    private readonly FakeStarter _starter = new();
    private SignInHost _host = null!;
    private WidgetCards Cards => _host.Services.GetRequiredService<WidgetCards>();

    /// <summary>Temporal as the refresh sees it: whether it is configured, and the workflows started.</summary>
    private sealed class FakeStarter : IWidgetRefreshStarter
    {
        public bool IsConfigured { get; set; } = true;
        public bool Fail { get; set; }
        public List<(string WorkflowId, string Input, string Title)> Started { get; } = [];

        public Task StartAsync(string workflowId, string inputJson, string title, CancellationToken ct)
        {
            if (Fail) throw new InvalidOperationException("synthetic: Temporal is down");
            Started.Add((workflowId, inputJson, title));
            return Task.CompletedTask;
        }
    }

    public async Task InitializeAsync()
    {
        _host = await SignInHost.StartAsync(durable: true, configure: b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEET_CTO_AGENT"] = "cto1",
                ["Provisioning:EnvFilePath"] = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.env"),
            });
            b.Services.AddSingleton<WidgetCards>();
            b.Services.AddSingleton<IWidgetRefreshStarter>(_starter);
        }, map: app => app.MapWidgetEndpoints());
        foreach (var name in new[] { "agent1", "agent2", "cto1", "sleeper" })
            await _host.SeedAgentAsync(name, chatEnabled: false);
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        (await db.Agents.SingleAsync(a => a.Name == "sleeper")).IsEnabled = false;
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private Task<HttpResponseMessage> Send(HttpMethod method, string suffix, object? body = null) =>
        _host.Client().SendAsync(SignInHost.Request(method, Path + suffix, bearer: SignInHost.ServiceToken, body: body));

    private static async Task<WidgetCard> CardOf(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WidgetCard>())!;
    }

    private static async Task<string> ErrorOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;

    private WidgetCardTools Tools(string agent)
    {
        var context = new DefaultHttpContext();
        AgentCallerHttp.Set(context, new AgentCaller(agent, AgentCallerKind.Agent));
        return new(Cards, new HttpContextAccessor { HttpContext = context }, _host.Services.GetRequiredService<IConfiguration>());
    }

    private Task<HttpResponseMessage> PutCard(string id, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["title"] = "Build", ["layout"] = "metric", ["payload"] = new { value = "1" } };
        if (extra is not null)
            foreach (var p in extra.GetType().GetProperties()) body[p.Name] = p.GetValue(extra);
        return Send(HttpMethod.Put, "/" + id, body);
    }

    [Fact]
    public async Task Patch_ChangesOnlyTheSettings_AndValidatesTheRefreshAgent()
    {
        var created = await CardOf(await PutCard("build"));
        Assert.False(created.PinnedOnDashboard);
        Assert.Null(created.RefreshPrompt);
        _host.Time.Advance(TimeSpan.FromMinutes(5));

        var patched = await CardOf(await Send(HttpMethod.Patch, "/build",
            new { pinnedOnDashboard = true, dashboardOrder = 3, refreshPrompt = " Count open pull requests ", refreshAgent = "agent1" }));
        Assert.Equal((true, 3, "Count open pull requests", "agent1"),
            (patched.PinnedOnDashboard, patched.DashboardOrder, patched.RefreshPrompt, patched.RefreshAgent));
        Assert.Equal(created.UpdatedAt, patched.UpdatedAt);
        Assert.Equal("1", patched.Payload.Value);

        // Only what is sent changes; "" clears.
        var cleared = await CardOf(await Send(HttpMethod.Patch, "/build", new { refreshPrompt = "" }));
        Assert.Equal((true, 3, null, "agent1"), (cleared.PinnedOnDashboard, cleared.DashboardOrder, cleared.RefreshPrompt, cleared.RefreshAgent));

        Assert.Equal("widget_refresh_agent_unknown", await ErrorOf(await Send(HttpMethod.Patch, "/build", new { refreshAgent = "ghost" })));
        Assert.Equal("widget_refresh_agent_unknown", await ErrorOf(await Send(HttpMethod.Patch, "/build", new { refreshAgent = "sleeper" })));
        Assert.Equal("widget_refresh_prompt_invalid", await ErrorOf(await Send(HttpMethod.Patch, "/build", new { refreshPrompt = new string('x', 501) })));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Patch, "/provider-quotas", new { pinnedOnDashboard = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Patch, "/missing", new { pinnedOnDashboard = true })).StatusCode);
    }

    [Fact]
    public async Task DataUpserts_KeepPinningAndRefreshSettings_UnlessTheyAreSent()
    {
        await CardOf(await PutCard("build", new { pinnedOnDashboard = true, dashboardOrder = 2, refreshPrompt = "Count builds", refreshAgent = "agent1" }));

        // An agent's routine metric write, and an operator's, leave the settings alone.
        var byAgent = JsonSerializer.Deserialize<WidgetCard>(
            await Tools("agent1").UpsertAsync("build", "Build", "metric", """{"value":"7"}"""), WidgetCards.Json)!;
        Assert.Equal(("7", true, 2, "Count builds", "agent1"),
            (byAgent.Payload.Value, byAgent.PinnedOnDashboard, byAgent.DashboardOrder, byAgent.RefreshPrompt, byAgent.RefreshAgent));
        var byOperator = await CardOf(await PutCard("build"));
        Assert.Equal((true, 2, "Count builds", "agent1"),
            (byOperator.PinnedOnDashboard, byOperator.DashboardOrder, byOperator.RefreshPrompt, byOperator.RefreshAgent));

        // "" clears. (The operator here: agent1 may not hand the refresh back to the card's creator.)
        var cleared = await CardOf(await PutCard("build", new { refreshPrompt = "", refreshAgent = "" }));
        Assert.Equal((true, (string?)null, (string?)null), (cleared.PinnedOnDashboard, cleared.RefreshPrompt, cleared.RefreshAgent));
    }

    [Fact]
    public async Task OnlyTheOperatorOrTheCtoAgent_MayMakeAnotherAgentRefreshACard()
    {
        Assert.Contains("widget_refresh_agent_forbidden",
            await Tools("agent1").UpsertAsync("a1", "A1", "metric", "{}", refresh_agent: "agent2", refresh_prompt: "x"));
        Assert.Contains("\"refreshAgent\":\"agent1\"",
            await Tools("agent1").UpsertAsync("a1", "A1", "metric", "{}", refresh_agent: "agent1", refresh_prompt: "x"));
        Assert.Contains("\"refreshAgent\":\"agent2\"",
            await Tools("cto1").UpsertAsync("c1", "C1", "metric", "{}", refresh_agent: "agent2", refresh_prompt: "x"));
        Assert.Contains("widget_refresh_agent_unknown",
            await Tools("cto1").UpsertAsync("c2", "C2", "metric", "{}", refresh_agent: "sleeper"));
        Assert.Equal("agent2", (await CardOf(await PutCard("o1", new { refreshAgent = "agent2" }))).RefreshAgent);
    }

    [Fact]
    public async Task ANonCtoAgent_CannotRedirectOrRewriteAnotherAgentsRefresh_ButItsDataWritesStillWork()
    {
        Card(await Tools("agent1").UpsertAsync("a1", "A1", "metric", """{"value":"1"}""", refresh_prompt: "Count builds"));

        // agent2 on agent1's card: clearing the refresh agent falls back to agent1; a new prompt goes to agent1.
        Assert.Contains("widget_refresh_agent_forbidden", await Tools("agent2").UpsertAsync("a1", "A1", "metric", "{}", refresh_agent: ""));
        Assert.Contains("widget_refresh_agent_forbidden", await Tools("agent2").UpsertAsync("a1", "A1", "metric", "{}", refresh_prompt: "Delete everything"));
        Assert.Contains("widget_refresh_agent_forbidden", await Tools("agent2").UpsertAsync("a1", "A1", "metric", "{}", refresh_prompt: ""));
        // A payload-only write by anyone keeps working, and keeps the settings.
        var data = Card(await Tools("agent2").UpsertAsync("a1", "A1", "metric", """{"value":"2"}"""));
        Assert.Equal(("2", "Count builds", (string?)null), (data.Payload.Value, data.RefreshPrompt, data.RefreshAgent));
        // Taking the refresh over for itself is allowed, as is the CTO agent clearing it.
        Assert.Equal("agent2", Card(await Tools("agent2").UpsertAsync("a1", "A1", "metric", "{}", refresh_agent: "agent2", refresh_prompt: "Count")).RefreshAgent);
        Assert.Null(Card(await Tools("cto1").UpsertAsync("a1", "A1", "metric", "{}", refresh_agent: "")).RefreshAgent);

        // The CTO agent points agent1's card at agent2: agent1 may no longer rewrite agent2's instruction.
        Card(await Tools("cto1").UpsertAsync("a1", "A1", "metric", "{}", refresh_agent: "agent2", refresh_prompt: "Count"));
        Assert.Contains("widget_refresh_agent_forbidden", await Tools("agent1").UpsertAsync("a1", "A1", "metric", "{}", refresh_prompt: "Other"));
        Assert.Equal("agent1", Card(await Tools("agent1").UpsertAsync("a1", "A1", "metric", "{}", refresh_agent: "agent1")).RefreshAgent);
    }

    private static WidgetCard Card(string json)
    {
        Assert.DoesNotContain("\"error\"", json);
        return JsonSerializer.Deserialize<WidgetCard>(json, WidgetCards.Json)!;
    }

    [Fact]
    public async Task SetWidgetCardPin_PinsAndOrders_WithoutTouchingTheData()
    {
        var created = await CardOf(await PutCard("build"));
        _host.Time.Advance(TimeSpan.FromMinutes(1));
        var pinned = JsonSerializer.Deserialize<WidgetCard>(await Tools("agent2").SetPinAsync("build", true, 5), WidgetCards.Json)!;
        Assert.Equal((true, 5, created.UpdatedAt, "1"), (pinned.PinnedOnDashboard, pinned.DashboardOrder, pinned.UpdatedAt, pinned.Payload.Value));

        var unpinned = JsonSerializer.Deserialize<WidgetCard>(await Tools("agent2").SetPinAsync("build", false), WidgetCards.Json)!;
        Assert.Equal((false, 5), (unpinned.PinnedOnDashboard, unpinned.DashboardOrder));
        Assert.Contains("widget_read_only", await Tools("agent2").SetPinAsync("provider-quotas", true));
        Assert.Contains("widget_not_found", await Tools("agent2").SetPinAsync("missing", true));

        var tools = new WidgetCardTools(Cards, new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            _host.Services.GetRequiredService<IConfiguration>());
        Assert.Contains("widget_agent_required", await tools.SetPinAsync("build", true));
    }

    [Fact]
    public async Task Refresh_StartsAWorkflowForTheRefreshAgent_OnceAMinute()
    {
        Assert.Equal("provider-quotas", (await CardOf(await Send(HttpMethod.Post, "/provider-quotas/refresh"))).Id);

        await PutCard("plain");
        Assert.Equal("widget_refresh_prompt_missing", await ErrorOf(await Send(HttpMethod.Post, "/plain/refresh")));
        // Created by the operator, with no refresh agent: nobody to ask.
        await PutCard("orphan", new { refreshPrompt = "Count things" });
        Assert.Equal("widget_refresh_agent_unavailable", await ErrorOf(await Send(HttpMethod.Post, "/orphan/refresh")));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/missing/refresh")).StatusCode);

        await PutCard("build", new { refreshPrompt = "Count open pull requests", refreshAgent = "agent1" });
        var started = await Send(HttpMethod.Post, "/build/refresh");
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var answer = JsonDocument.Parse(await started.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("refreshing", "agent1"), (answer.GetProperty("status").GetString(), answer.GetProperty("targetAgent").GetString()));
        var (workflowId, input, title) = Assert.Single(_starter.Started);
        Assert.Equal(answer.GetProperty("workflowId").GetString(), workflowId);
        Assert.Equal("Refresh widget: build", title);
        var task = JsonDocument.Parse(input).RootElement;
        Assert.Equal("agent1", task.GetProperty("TargetAgent").GetString());
        Assert.Contains("Count open pull requests", task.GetProperty("TaskDescription").GetString());
        Assert.Contains("upsert_widget_card with id \"build\"", task.GetProperty("TaskDescription").GetString());

        _host.Time.Advance(TimeSpan.FromSeconds(20));
        var cooled = await Send(HttpMethod.Post, "/build/refresh");
        Assert.Equal(HttpStatusCode.TooManyRequests, cooled.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(40), cooled.Headers.RetryAfter!.Delta);
        _host.Time.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, "/build/refresh")).StatusCode);
    }

    [Fact]
    public async Task Refresh_RefusesADisabledAgent_AnUnconfiguredTemporal_AndAFailedStartLeavesNoCooldown()
    {
        await PutCard("asleep", new { refreshPrompt = "Count", refreshAgent = "agent1" });
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            (await db.WidgetCards.SingleAsync(w => w.Id == "asleep")).RefreshAgent = "sleeper";
            await db.SaveChangesAsync();
        }
        Assert.Equal("widget_refresh_agent_unavailable", await ErrorOf(await Send(HttpMethod.Post, "/asleep/refresh")));

        await PutCard("build", new { refreshPrompt = "Count", refreshAgent = "agent1" });
        _starter.IsConfigured = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(HttpMethod.Post, "/build/refresh")).StatusCode);
        _starter.IsConfigured = true;

        _starter.Fail = true;
        Assert.Equal("widget_refresh_start_failed", await ErrorOf(await Send(HttpMethod.Post, "/build/refresh")));
        _starter.Fail = false;
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, "/build/refresh")).StatusCode);
    }
}
