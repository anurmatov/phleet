using Fleet.Contracts;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;

namespace Fleet.Temporal.Activities;

/// <summary>
/// Refreshes one provider credential and publishes the new token in one activity (#817), so token
/// bytes never enter Temporal history: the workflow passes provider, profile and a flag, and gets
/// back only an outcome line.
/// </summary>
/// <remarks>
/// A broadcast failure is retried here and then reported, never thrown: a Temporal retry of this
/// activity would find the token just refreshed and do nothing. A retry after a failure before that
/// point forces the refresh, so a run that wrote the credential and stopped before publishing still
/// publishes a token.
/// </remarks>
public sealed class RefreshAndBroadcastTokenActivity(
    RefreshAuthTokenActivity refresh,
    BroadcastTokenUpdateActivity broadcast,
    ILogger<RefreshAndBroadcastTokenActivity> logger)
{
    internal TimeSpan[] BroadcastRetryDelays { get; init; } =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    [Activity]
    public async Task<string> RefreshAndBroadcastAsync(string provider, string? profile, bool forceRefresh)
    {
        var context = ActivityExecutionContext.Current;
        var ct = context.CancellationToken;
        var result = await refresh.RefreshForAsync(provider, profile, forceRefresh || context.Info.Attempt > 1, ct);
        if (!result.Refreshed)
            return "no-op: token still valid";
        if (result.AccessToken is null || result.RefreshToken is null || result.ExpiresAt is null)
            return "failed: token fields missing in refresh response";

        var payload = new TokenUpdatePayload(result.Provider, result.AccessToken, result.RefreshToken,
            result.ExpiresAt.Value, result.Scopes, result.SubscriptionType, result.RateLimitTier,
            result.IdToken, result.AccountId, result.Generation, profile);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await broadcast.PublishAsync(payload);
                return "refreshed and broadcast";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("{Provider} token broadcast attempt {Attempt} failed: {Type}",
                    provider, attempt + 1, ex.GetType().Name);
                if (attempt >= BroadcastRetryDelays.Length)
                    return $"refreshed but broadcast failed: {TokenRefreshFailure.BroadcastFailed}";
                await Task.Delay(BroadcastRetryDelays[attempt], ct);
            }
        }
    }
}
