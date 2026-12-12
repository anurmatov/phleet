using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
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
    private const string Secret = "SYNTHETIC-TOKEN-0123456789abcdef";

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
    [InlineData("failed: invalid_grant", true, "invalid_grant")]
    [InlineData("failed: refresh_failed", true, "refresh_failed")]
    [InlineData("refreshed but broadcast failed: broadcast_failed", true, "broadcast_failed")]
    // Results stored before the workflow wrote categories: raw text is categorized at the boundary.
    [InlineData("failed: Claude token refresh failed (400): {\"error\":\"invalid_grant\",\"access_token\":\"" + Secret + "\"}", true, "invalid_grant")]
    [InlineData("failed: HTTP 401 Unauthorized " + Secret, true, "unauthorized")]
    [InlineData("failed: The request timed out after 100 seconds", true, "unavailable")]
    [InlineData("failed: Credentials file not found at /home/fleet/.claude/.credentials.json", true, "credentials_missing")]
    [InlineData("failed: Missing access_token in Claude refresh response", true, "refresh_failed")]
    [InlineData("failed: agy refresh exited 1: " + Secret, true, "refresh_failed")]
    [InlineData("refreshed but broadcast failed: broker unreachable at amqp://user:" + Secret + "@host", true, "broadcast_failed")]
    public void AnOutcome_IsAFailureWithACategory_NeverTheUpstreamText(string outcome, bool failed, string? error)
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var decided = ProviderRefreshOutcomes.From("claude", outcome, at, "wf-1");

        Assert.Equal(new ProviderRefreshOutcome("claude", failed, error, at, "wf-1"), decided);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(decided));
    }

    [Fact]
    public void ANoOp_DecidesNothing() =>
        Assert.Null(ProviderRefreshOutcomes.From("claude", "no-op: token still valid", null, "wf-1"));

    [Theory]
    [InlineData("invalid_grant")]
    [InlineData("unauthorized")]
    [InlineData("rate_limited")]
    [InlineData("unavailable")]
    [InlineData("credentials_missing")]
    [InlineData("broadcast_failed")]
    [InlineData("refresh_failed")]
    public void ACategory_CategorizesAsItself(string category) =>
        Assert.Equal(category, TokenRefreshFailure.Categorize(category));
}

/// <summary>#700: each provider's latest decisive outcome, from real completed runs on a local Temporal.</summary>
public sealed class ProviderRefreshOutcomesTemporalTests : IAsyncLifetime
{
    private const string TaskQueue = "provider-refresh-test";
    private const string Secret = "SYNTHETIC-TOKEN-0123456789abcdef";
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
    public async Task AFailureStandsThroughNoOps_UntilARefreshAndBroadcastSupersedesIt()
    {
        using var worker = new TemporalWorker(_fleet, new TemporalWorkerOptions(TaskQueue).AddWorkflow<StubRefreshWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            // A result stored before categories, with upstream text, then scheduled no-ops.
            await Run($"claude:failed: Claude token refresh failed (400): invalid_grant {Secret}, codex:no-op: token still valid");
            await Run("claude:no-op: token still valid");
            await Run("gemini:refreshed but broadcast failed: broadcast_failed, codex:no-op: token still valid");

            var outcomes = await Outcomes(2);
            Assert.Equal(["claude", "gemini"], outcomes.Select(o => o.Provider));
            Assert.Equal((true, "invalid_grant"), (outcomes[0].Failed, outcomes[0].Error));
            Assert.Equal((true, "broadcast_failed"), (outcomes[1].Failed, outcomes[1].Error));
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(outcomes));

            // A fresh login synced: the failure is superseded.
            await Run("claude:refreshed and broadcast");
            outcomes = await Outcomes(2, o => !o[0].Failed);
            Assert.Equal(("claude", false, (string?)null), (outcomes[0].Provider, outcomes[0].Failed, outcomes[0].Error));
        });
    }

    private async Task<List<ProviderRefreshOutcome>> Outcomes(int count, Func<List<ProviderRefreshOutcome>, bool>? until = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var outcomes = await _registry.ListProviderRefreshOutcomesAsync(TimeSpan.FromDays(7));
            if (outcomes.Count == count && (until is null || until(outcomes)) || DateTime.UtcNow > deadline)
                return outcomes;
            await Task.Delay(200);
        }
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
