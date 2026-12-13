using System.Net;
using System.Text.Json;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests;

/// <summary>
/// #726: each provider's latest rate-limit snapshot, as agents report it on their heartbeats:
/// kept in memory, newest observation wins, served to the dashboard and summarised in system_health.
/// </summary>
public sealed class ProviderQuotaTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-13T12:00:00Z");

    private static ProviderQuota Quota(string provider, string status, DateTimeOffset observedAt, params ProviderQuotaWindow[] windows) =>
        new(provider, status, null, windows, observedAt);

    private static AgentRegistry Registry() => new(null!, NullLogger<AgentRegistry>.Instance);

    [Fact]
    public void AHeartbeatAsAnAgentSendsIt_RecordsItsQuota()
    {
        const string json = """
            {"AgentName":"agent1","Status":"idle","Timestamp":"2026-12-13T12:00:00Z",
             "Quota":{"provider":"codex","status":"warning","plan":"plus",
                      "windows":[{"kind":"five_hour","usedPercent":85,"resetsAt":"2026-12-13T14:00:00Z"}],
                      "observedAt":"2026-12-13T11:59:00Z"}}
            """;
        var registry = Registry();

        registry.UpdateAgent(HeartbeatConsumerService.DeserializeHeartbeat(json)!);

        var quota = Assert.Single(registry.Quotas.Snapshot());
        Assert.Equal(("codex", "warning", "plus"), (quota.Provider, quota.Status, quota.Plan));
        Assert.Equal(85, Assert.Single(quota.Windows).UsedPercent);
    }

    [Fact]
    public void AHeartbeatWithoutQuota_IsWrittenWithoutIt_AndChangesNothing()
    {
        var heartbeat = new AgentHeartbeat("agent1", "idle", T0);
        Assert.DoesNotContain("Quota", JsonSerializer.Serialize(heartbeat));

        var registry = Registry();
        registry.Quotas.Record(Quota("claude", "ok", T0));
        registry.UpdateAgent(heartbeat);

        Assert.Equal("ok", Assert.Single(registry.Quotas.Snapshot()).Status);
    }

    [Fact]
    public void TheNewestObservationWins_WhicheverAgentReportsIt()
    {
        var store = new ProviderQuotaStore();
        store.Record(Quota("claude", "warning", T0));
        store.Record(Quota("claude", "ok", T0.AddMinutes(-5)));   // an older snapshot from another agent
        Assert.Equal("warning", Assert.Single(store.Snapshot()).Status);

        store.Record(Quota("claude", "limited", T0.AddMinutes(1)));
        store.Record(Quota("gemini", "ok", T0));
        store.Record(Quota("someone-else", "limited", T0));         // not a cloud provider
        store.Record(null);

        Assert.Equal([("claude", "limited"), ("gemini", "ok")], store.Snapshot().Select(q => (q.Provider, q.Status)));
    }

    [Fact]
    public async Task TheQuotaRoute_ServesEveryProvidersLatestSnapshot_InCamelCase()
    {
        var registry = Registry();
        registry.Quotas.Record(Quota("codex", "limited", T0, new ProviderQuotaWindow("five_hour", 100, T0.AddHours(2))));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(registry);
        // The other setup routes' services: registered so the routes build, never resolved here.
        builder.Services.AddSingleton<SetupService>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<ConfigService>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<TemporalClientRegistry>(_ => throw new NotSupportedException());
        await using var app = builder.Build();
        app.MapSetupEndpoints();
        await app.StartAsync();

        var response = await app.GetTestClient().GetAsync("/api/setup/providers/quota");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var quota = Assert.Single(body.RootElement.EnumerateArray());
        Assert.Equal("codex", quota.GetProperty("provider").GetString());
        Assert.Equal("limited", quota.GetProperty("status").GetString());
        var window = Assert.Single(quota.GetProperty("windows").EnumerateArray());
        Assert.Equal(100, window.GetProperty("usedPercent").GetDouble());
        Assert.Equal(T0.AddHours(2), window.GetProperty("resetsAt").GetDateTimeOffset());
        Assert.Equal(T0, quota.GetProperty("observedAt").GetDateTimeOffset());
    }

    [Fact]
    public void SystemHealth_SummarisesEachProvidersQuota_WithItsAge()
    {
        var registry = Registry();
        var rabbit = NSubstitute.Substitute.For<IRabbitMqStatus>();
        var tool = new SystemHealthTool(registry, rabbit);
        Assert.DoesNotContain("Provider Quota", tool.GetSystemHealth());

        registry.Quotas.Record(Quota("claude", "ok", DateTimeOffset.UtcNow));
        Assert.Contains("### Provider Quota", tool.GetSystemHealth());

        var line = SystemHealthTool.FormatQuota(
            new ProviderQuota("codex", "warning", "plus",
                [new ProviderQuotaWindow("five_hour", 85, T0.AddHours(2).AddMinutes(5)), new ProviderQuotaWindow("seven_day", 40, null)],
                T0.AddMinutes(-3)),
            T0);
        Assert.Equal("- **codex** (plus): warning — five_hour 85% used (15% left), resets in 2h5m; seven_day 40% used (60% left) (as of 3m ago)", line);

        Assert.Equal("- **gemini**: limited — limit, reset time passed (as of 1d2h ago)",
            SystemHealthTool.FormatQuota(
                Quota("gemini", "limited", T0.AddHours(-26), new ProviderQuotaWindow("limit", null, T0.AddMinutes(-1))), T0));
    }
}
