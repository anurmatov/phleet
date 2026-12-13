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
        public long? Generation { get; init; }
        public ConcurrentQueue<AgentTokenResult> Versioned { get; } = new();
        public string? FailProvider { get; init; }
        public string? FailBroadcastProvider { get; init; }
        public ConcurrentQueue<(string Provider, bool Force)> Checks { get; } = new();
        public ConcurrentQueue<(string Provider, string AccessToken, string RefreshToken)> Broadcasts { get; } = new();

        [Activity("CheckAndRefresh")]
        public Task<AgentTokenResult> CheckAndRefreshAsync(string provider, bool forceRefresh)
        {
            Checks.Enqueue((provider, forceRefresh));
            if (provider == FailProvider)
                throw new ApplicationFailureException($"refresh rejected (400): {{\"error\":\"invalid_grant\",\"token\":\"{Secret}\"}}", nonRetryable: true);
            return Task.FromResult(forceRefresh
                ? new AgentTokenResult(true, provider, $"access-{provider}", $"refresh-{provider}", 1_900_000_000_000, Generation: Generation)
                : new AgentTokenResult(false, provider));
        }

        [Activity("BroadcastVersioned")]
        public void BroadcastVersioned(AgentTokenResult result) => Versioned.Enqueue(result);

        [Activity("Broadcast")]
        public Task BroadcastAsync(string provider, string accessToken, string refreshToken, long expiresAt,
            string[]? scopes, string? subscriptionType, string? rateLimitTier, string? idToken, string? accountId)
        {
            if (provider == FailBroadcastProvider)
                throw new ApplicationFailureException($"broker refused amqp://user:{Secret}@broker", nonRetryable: true);
            Broadcasts.Enqueue((provider, accessToken, refreshToken));
            return Task.CompletedTask;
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
        Assert.Equal([("claude", true), ("codex", true), ("gemini", true)], activities.Checks);
        Assert.Equal(
            [("claude", "access-claude", "refresh-claude"), ("codex", "access-codex", "refresh-codex"), ("gemini", "access-gemini", "refresh-gemini")],
            activities.Broadcasts);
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
        Assert.Equal(["claude"], activities.Broadcasts.Select(b => b.Provider));
    }

    [Fact]
    public async Task VersionedBroadcastCarriesTheGenerationReturnedByRefresh()
    {
        var activities = new StubTokenActivities { Generation = 47 };
        var result = await RunAsync(activities, new AuthTokenRefreshWorkflowInput(["codex"], ForceRefresh: true));
        Assert.Equal("codex:refreshed and broadcast", result);
        Assert.Empty(activities.Broadcasts);
        var message = Assert.Single(activities.Versioned);
        Assert.Equal(47L, message.Generation);
        Assert.Equal("codex", message.Provider);
    }

}
