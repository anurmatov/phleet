using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Temporalio.Client;
using Temporalio.Testing;
using Temporalio.Worker;
using Temporalio.Workflows;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>#700: a provider's failed token refresh, read from AuthTokenRefreshWorkflow's result.</summary>
public sealed class ProviderRefreshOutcomesTests
{
    [Fact]
    public void EachProvidersOutcome_IsReadFromTheResult_EvenWhenAMessageHoldsCommas()
    {
        var parts = ProviderRefreshOutcomes.Parse(
            "claude:refreshed and broadcast, codex:failed: HTTP 400, invalid_grant: token revoked, gemini:no-op: token still valid");

        Assert.Equal(
            [("claude", "refreshed and broadcast"), ("codex", "failed: HTTP 400, invalid_grant: token revoked"), ("gemini", "no-op: token still valid")],
            parts);
        Assert.Empty(ProviderRefreshOutcomes.Parse(null));
        Assert.Empty(ProviderRefreshOutcomes.Parse(""));
    }

    [Theory]
    [InlineData("refreshed and broadcast", false, null)]
    [InlineData("no-op: token still valid", false, null)]
    [InlineData("failed: HTTP 400, invalid_grant", true, "HTTP 400, invalid_grant")]
    [InlineData("failed: token fields missing in refresh response", true, "token fields missing in refresh response")]
    [InlineData("refreshed but broadcast failed: broker unreachable", true, "refreshed, but sending it to agents failed: broker unreachable")]
    public void AnOutcome_IsAFailureOnlyWhenTheRefreshOrItsBroadcastFailed(string outcome, bool failed, string? error)
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        Assert.Equal(new ProviderRefreshOutcome("claude", failed, error, at, "wf-1"),
            ProviderRefreshOutcomes.From("claude", outcome, at, "wf-1"));
    }

    [Fact]
    public void ALongError_IsCut()
    {
        var error = ProviderRefreshOutcomes.From("codex", "failed: " + new string('x', 1000), null, "wf-1").Error!;
        Assert.Equal(301, error.Length);
        Assert.EndsWith("…", error);
    }
}

/// <summary>#700: the latest outcome per provider, from real completed runs on a local Temporal.</summary>
public sealed class ProviderRefreshOutcomesTemporalTests : IAsyncLifetime
{
    private const string TaskQueue = "provider-refresh-test";
    private WorkflowEnvironment _env = null!;
    private TemporalClient _fleet = null!;
    private TemporalClientRegistry _registry = null!;

    /// <summary>Stands in for AuthTokenRefreshWorkflow: returns the result it is given.</summary>
    [Workflow("AuthTokenRefreshWorkflow")]
    public sealed class StubRefreshWorkflow
    {
        [WorkflowRun]
        public Task<string> RunAsync(string result) => Task.FromResult(result);
    }

    public async Task InitializeAsync()
    {
        // The registry reads the fleet namespace, where AuthTokenRefreshWorkflow runs.
        _env = await WorkflowEnvironment.StartLocalAsync(new() { DevServerOptions = new() { ExtraArgs = ["--namespace", "fleet"] } });
        _fleet = new TemporalClient(_env.Client.Connection, new TemporalClientOptions { Namespace = "fleet" });
        _registry = new TemporalClientRegistry(
            Options.Create(new TemporalOptions { Address = "local.test:7233", Namespaces = ["fleet"] }),
            NullLogger<TemporalClientRegistry>.Instance)
        {
            Connect = (_, _) => Task.FromResult<ITemporalClient>(_fleet),
        };
    }

    public async Task DisposeAsync() => await _env.DisposeAsync();

    [Fact]
    public async Task TheLatestRunDecides_PerProvider()
    {
        using var worker = new TemporalWorker(_fleet, new TemporalWorkerOptions(TaskQueue).AddWorkflow<StubRefreshWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            // Older run: claude's refresh token was revoked; codex was fine.
            await Run("claude:failed: HTTP 400, invalid_grant, codex:no-op: token still valid");
            // Newer run: claude after a fresh login.
            await Run("claude:refreshed and broadcast");
            await Run("gemini:failed: agy exited 1");

            var deadline = DateTime.UtcNow.AddSeconds(15);
            List<ProviderRefreshOutcome> outcomes;
            do
            {
                outcomes = await _registry.ListProviderRefreshOutcomesAsync(TimeSpan.FromHours(2));
                if (outcomes.Count == 3)
                    break;
                await Task.Delay(200);
            }
            while (DateTime.UtcNow < deadline);

            Assert.Equal(["claude", "codex", "gemini"], outcomes.Select(o => o.Provider));
            Assert.False(outcomes[0].Failed);
            Assert.False(outcomes[1].Failed);
            Assert.True(outcomes[2].Failed);
            Assert.Equal("agy exited 1", outcomes[2].Error);
            Assert.All(outcomes, o => Assert.NotNull(o.At));
        });
    }

    private async Task Run(string result)
    {
        var handle = await _fleet.StartWorkflowAsync(
            (StubRefreshWorkflow w) => w.RunAsync(result),
            new WorkflowOptions($"refresh-{Guid.NewGuid():N}", TaskQueue));
        await handle.GetResultAsync();
        await Task.Delay(50);
    }
}
