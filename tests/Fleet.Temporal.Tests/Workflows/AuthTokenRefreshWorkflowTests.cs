using System.Collections.Concurrent;
using Fleet.Temporal.Models;
using Fleet.Temporal.Workflows.Fleet;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Exceptions;
using Temporalio.Testing;
using Temporalio.Worker;

namespace Fleet.Temporal.Tests.Workflows;

/// <summary>
/// #700: `phleet auth` and the dashboard's "Sync to agents" start AuthTokenRefreshWorkflow with
/// ForceRefresh. Every provider is refreshed regardless of expiry and broadcast; a provider whose
/// refresh fails is reported in the result with its cause, and the others still go out.
/// </summary>
public sealed class AuthTokenRefreshWorkflowTests
{
    private const string Secret = "SYNTHETIC-TOKEN-0123456789abcdef";

    public sealed class StubTokenActivities
    {
        public string? FailProvider { get; init; }
        public string? FailBroadcastProvider { get; init; }
        public string[] Profiles { get; init; } = [];
        public ConcurrentQueue<(string Provider, string? Profile, bool Force)> Checks { get; } = new();

        [Activity("ListCredentialProfiles")]
        public string[] ListCredentialProfiles(string provider) => Profiles;

        /// <summary>The #817 activity: refreshes and publishes inside, returns only an outcome line.</summary>
        [Activity("RefreshAndBroadcast")]
        public string RefreshAndBroadcast(string provider, string? profile, bool forceRefresh)
        {
            Checks.Enqueue((provider, profile, forceRefresh));
            if (provider == FailProvider)
                throw new ApplicationFailureException($"refresh rejected (400): {{\"error\":\"invalid_grant\",\"token\":\"{Secret}\"}}", nonRetryable: true);
            if (!forceRefresh) return "no-op: token still valid";
            return provider == FailBroadcastProvider ? "refreshed but broadcast failed: broadcast_failed" : "refreshed and broadcast";
        }
    }

    private static async Task<string> RunAsync(StubTokenActivities activities, AuthTokenRefreshWorkflowInput input)
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var taskQueue = $"auth-refresh-{Guid.NewGuid():N}";
        using var worker = new TemporalWorker(env.Client, new TemporalWorkerOptions(taskQueue)
            .AddWorkflow<AuthTokenRefreshWorkflow>()
            .AddAllActivities(activities));
        return await worker.ExecuteAsync(() => env.Client.ExecuteWorkflowAsync(
            (AuthTokenRefreshWorkflow w) => w.RunAsync(input),
            new WorkflowOptions($"auth-refresh-{Guid.NewGuid():N}", taskQueue)));
    }

    [Fact]
    public async Task ForceRefresh_RefreshesAndBroadcastsEveryProvider()
    {
        var activities = new StubTokenActivities();
        var result = await RunAsync(activities, new AuthTokenRefreshWorkflowInput(["claude", "codex", "gemini"], ForceRefresh: true));

        Assert.Equal("claude:refreshed and broadcast, codex:refreshed and broadcast, gemini:refreshed and broadcast", result);
        Assert.Equal([("claude", (string?)null, true), ("codex", null, true), ("gemini", null, true)], activities.Checks);
    }

    [Fact]
    public async Task AFailedProvider_IsReportedByCategory_AndTheOthersStillGoOut()
    {
        var activities = new StubTokenActivities { FailProvider = "codex", FailBroadcastProvider = "gemini" };
        var result = await RunAsync(activities, new AuthTokenRefreshWorkflowInput(["claude", "codex", "gemini"], ForceRefresh: true));

        // Only categories reach the result: the upstream text may carry credentials.
        Assert.Equal(
            "claude:refreshed and broadcast, codex:failed: invalid_grant, gemini:refreshed but broadcast failed: broadcast_failed", result);
        Assert.DoesNotContain(Secret, result);
    }

    [Fact]
    public async Task A_scheduled_run_refreshes_the_default_then_every_listed_profile()
    {
        var activities = new StubTokenActivities { Profiles = ["team-a", "work"] };
        var result = await RunAsync(activities, new AuthTokenRefreshWorkflowInput(["codex"], ForceRefresh: true));

        Assert.Equal("codex:refreshed and broadcast, codex/team-a:refreshed and broadcast, codex/work:refreshed and broadcast", result);
        Assert.Equal([("codex", (string?)null, true), ("codex", "team-a", true), ("codex", "work", true)], activities.Checks);
    }

    [Theory]
    [InlineData("work", "codex/work:refreshed and broadcast")]
    [InlineData("default", "codex:refreshed and broadcast")]
    public async Task A_relogin_refreshes_only_the_credential_it_saved(string profile, string expected)
    {
        var activities = new StubTokenActivities { Profiles = ["team-a", "work"] };
        var result = await RunAsync(activities, new AuthTokenRefreshWorkflowInput(["codex"], ForceRefresh: true, Profiles: [profile]));

        Assert.Equal(expected, result);
        Assert.Single(activities.Checks);
    }
}
