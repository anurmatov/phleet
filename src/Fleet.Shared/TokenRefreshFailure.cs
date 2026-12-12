namespace Fleet.Shared;

/// <summary>
/// A failed provider token refresh as a fixed reason (#700). Upstream text (an OAuth response
/// body, a provider CLI's output) can carry credentials or account data, so it is never stored or
/// shown; only one of these categories is. AuthTokenRefreshWorkflow writes them into its result and
/// the orchestrator applies <see cref="Categorize"/> again to results written before it did.
/// </summary>
public static class TokenRefreshFailure
{
    /// <summary>The refresh token was rejected: expired or revoked. Signing in again is the fix.</summary>
    public const string InvalidGrant = "invalid_grant";
    public const string Unauthorized = "unauthorized";
    public const string RateLimited = "rate_limited";
    public const string Unavailable = "unavailable";
    public const string CredentialsMissing = "credentials_missing";
    /// <summary>Refreshed, but sending it to the agents failed.</summary>
    public const string BroadcastFailed = "broadcast_failed";
    public const string RefreshFailed = "refresh_failed";

    private static readonly string[] All =
        [InvalidGrant, Unauthorized, RateLimited, Unavailable, CredentialsMissing, BroadcastFailed, RefreshFailed];

    /// <summary>The category of a failure message; <see cref="RefreshFailed"/> when none is recognised.</summary>
    public static string Categorize(string? message)
    {
        var text = (message ?? "").Trim().ToLowerInvariant();
        foreach (var category in All)
        {
            if (text == category)
                return category;
        }
        if (text.Contains("invalid_grant") || text.Contains("revoked") || text.Contains("refresh token expired"))
            return InvalidGrant;
        if (text.Contains("401") || text.Contains("unauthorized") || text.Contains("invalid_client") || text.Contains("403") || text.Contains("forbidden"))
            return Unauthorized;
        if (text.Contains("429") || text.Contains("rate limit") || text.Contains("too many requests"))
            return RateLimited;
        if (text.Contains("timed out") || text.Contains("timeout") || text.Contains("connection") || text.Contains("name resolution")
            || text.Contains("no such host") || text.Contains("502") || text.Contains("503") || text.Contains("504"))
            return Unavailable;
        // The credentials file is absent or unusable; a field missing from a provider *response* is not that.
        if (text.Contains("no such file") || text.Contains("not found") || text.Contains("failed to parse")
            || (text.Contains("missing") && !text.Contains("response")))
            return CredentialsMissing;
        return RefreshFailed;
    }
}
