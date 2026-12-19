using Fleet.Shared;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Models;
using Microsoft.Extensions.Logging;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace Fleet.Temporal.Workflows.Fleet;

/// <summary>
/// Scheduled workflow that centrally manages OAuth token refresh for all configured providers.
///
/// Runs every 30 minutes. Iterates over each provider (default: ["claude"]), checks token
/// expiry and refreshes directly via the OAuth endpoint — no agent delegation needed.
/// On successful refresh, broadcasts the new tokens to all running agents and to the orchestrator.
///
/// If one provider fails, the others still run. Per-provider failures are caught and logged.
/// </summary>
[Workflow]
public class AuthTokenRefreshWorkflow
{
    private static readonly ActivityOptions RefreshOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromMinutes(2),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    private static readonly ActivityOptions BroadcastOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromMinutes(2),
        HeartbeatTimeout = TimeSpan.FromSeconds(60),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    internal const string CredentialProfilesPatch = "credential-profiles-817";

    private static readonly ActivityOptions RefreshAndBroadcastOptions = new()
    {
        // The refresh, then up to three broadcast retries with their backoff.
        StartToCloseTimeout = TimeSpan.FromMinutes(4),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    private static readonly ActivityOptions ListOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    [WorkflowRun]
    public async Task<string> RunAsync(AuthTokenRefreshWorkflowInput? input = null)
    {
        var workflowId = Workflow.Info.WorkflowId;

        Workflow.Logger.LogInformation(
            "AuthTokenRefreshWorkflow starting (workflowId={WorkflowId})", workflowId);

        var providers = input?.Providers is { Length: > 0 }
            ? input.Providers
            : ["claude"];
        var forceRefresh = input?.ForceRefresh ?? false;

        var results = new List<string>();

        // #817: one activity refreshes and publishes, so no token enters history, and named profiles
        // are refreshed beside the default. Runs recorded before this replay the legacy path below.
        if (Workflow.Patched(CredentialProfilesPatch))
        {
            foreach (var provider in providers)
                results.AddRange(await RefreshCredentialsAsync(provider, input?.Profiles, forceRefresh));
            return string.Join(", ", results);
        }

        foreach (var provider in providers)
        {
            var result = await RefreshProviderAsync(provider, forceRefresh);
            results.Add($"{provider}:{result}");
        }

        return string.Join(", ", results);
    }

    private async Task<List<string>> RefreshCredentialsAsync(string provider, string[]? profiles, bool forceRefresh)
    {
        var results = new List<string>();
        List<string?> targets;
        if (profiles is { Length: > 0 })
        {
            targets = [];
            foreach (var name in profiles)
            {
                if (name == CredentialProfiles.Default) targets.Add(null);
                else if (CredentialProfiles.IsValid(name)) targets.Add(name);
                else Workflow.Logger.LogWarning("{Provider}: ignoring an invalid credential profile name", provider);
            }
        }
        else
        {
            string[] named;
            try
            {
                named = await Workflow.ExecuteActivityAsync(
                    (RefreshAuthTokenActivity a) => a.ListCredentialProfilesAsync(provider), ListOptions);
            }
            catch (Exception)
            {
                Workflow.Logger.LogError("{Provider}: listing credential profiles failed", provider);
                named = [];
            }
            targets = [null, .. named];
        }

        foreach (var profile in targets)
        {
            string outcome;
            try
            {
                outcome = await Workflow.ExecuteActivityAsync(
                    (RefreshAndBroadcastTokenActivity a) => a.RefreshAndBroadcastAsync(provider, profile, forceRefresh),
                    RefreshAndBroadcastOptions);
            }
            catch (Exception ex)
            {
                var category = TokenRefreshFailure.Categorize(Cause(ex));
                Workflow.Logger.LogError("{Provider} token check/refresh failed: {Category}", provider, category);
                outcome = $"failed: {category}";
            }
            results.Add(profile is null ? $"{provider}:{outcome}" : $"{provider}/{profile}:{outcome}");
        }
        return results;
    }

    private async Task<string> RefreshProviderAsync(string provider, bool forceRefresh)
    {
        AgentTokenResult tokenResult;
        try
        {
            tokenResult = await Workflow.ExecuteActivityAsync(
                (RefreshAuthTokenActivity a) => a.CheckAndRefreshAsync(provider, forceRefresh),
                RefreshOptions);
        }
        catch (Exception ex)
        {
            var category = TokenRefreshFailure.Categorize(Cause(ex));
            Workflow.Logger.LogError("{Provider} token check/refresh failed: {Category}", provider, category);
            return $"failed: {category}";
        }

        if (!tokenResult.Refreshed)
        {
            Workflow.Logger.LogInformation("{Provider} token does not need refresh", provider);
            return "no-op: token still valid";
        }

        Workflow.Logger.LogInformation("{Provider} token was refreshed, broadcasting", provider);

        if (tokenResult.AccessToken is null || tokenResult.RefreshToken is null || tokenResult.ExpiresAt is null)
        {
            Workflow.Logger.LogError(
                "{Provider} token marked as refreshed but token fields are missing", provider);
            return "failed: token fields missing in refresh response";
        }

        try
        {
            if (tokenResult.Generation.HasValue)
                await Workflow.ExecuteActivityAsync(
                    (BroadcastTokenUpdateActivity a) => a.BroadcastVersionedAsync(tokenResult),
                    BroadcastOptions);
            else
                await Workflow.ExecuteActivityAsync(
                    (BroadcastTokenUpdateActivity a) => a.BroadcastAsync(
                        provider,
                        tokenResult.AccessToken,
                        tokenResult.RefreshToken,
                        tokenResult.ExpiresAt.Value,
                        tokenResult.Scopes,
                        tokenResult.SubscriptionType,
                        tokenResult.RateLimitTier,
                        tokenResult.IdToken,
                        tokenResult.AccountId),
                    BroadcastOptions);
        }
        catch (Exception)
        {
            Workflow.Logger.LogError("{Provider} token broadcast failed", provider);
            return $"refreshed but broadcast failed: {TokenRefreshFailure.BroadcastFailed}";
        }

        return "refreshed and broadcast";
    }

    /// <summary>
    /// The activity's own failure, not the "Activity task failed" wrapper around it, to categorize.
    /// Only the category reaches the result, which the dashboard shows (#700): the message itself
    /// may hold an OAuth response body or provider CLI output.
    /// </summary>
    private static string Cause(Exception ex) =>
        (ex is ActivityFailureException { InnerException: { } inner } ? inner : ex).Message;
}
