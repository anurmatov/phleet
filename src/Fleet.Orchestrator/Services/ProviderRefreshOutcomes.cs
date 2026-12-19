using System.Text.RegularExpressions;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// One provider's latest decisive AuthTokenRefreshWorkflow outcome (#700). <see cref="Error"/> is set
/// only when that refresh failed, and is a <see cref="TokenRefreshFailure"/> category.
/// </summary>
public sealed record ProviderRefreshOutcome(string Provider, bool Failed, string? Error, DateTime? At, string WorkflowId,
    string? Profile = null);

/// <summary>
/// Reads AuthTokenRefreshWorkflow's result. The workflow completes even when a provider's refresh
/// fails (a revoked refresh token, say) and reports every provider in its result, as
/// <c>claude:refreshed and broadcast, codex:failed: &lt;message&gt;</c>, so the result is where a
/// failure shows.
/// </summary>
public static partial class ProviderRefreshOutcomes
{
    // #817: a named profile's entry reads `codex/work:…`.
    [GeneratedRegex(@"(?:^|, )(claude|codex|gemini)(?:/([a-z0-9][a-z0-9_-]{0,31}))?:")]
    private static partial Regex ProviderPrefix();

    /// <summary>Each default credential's outcome text, in result order. A message may itself contain ", ".</summary>
    public static List<(string Provider, string Outcome)> Parse(string? result) =>
        [.. ParseCredentials(result).Where(p => p.Profile is null).Select(p => (p.Provider, p.Outcome))];

    /// <summary>
    /// Each credential's outcome text, the defaults and named profiles (#817), in result order. A
    /// profile's entry is never read as part of the entry before it.
    /// </summary>
    public static List<(string Provider, string? Profile, string Outcome)> ParseCredentials(string? result)
    {
        var parts = new List<(string, string?, string)>();
        if (string.IsNullOrEmpty(result))
            return parts;
        var matches = ProviderPrefix().Matches(result);
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : result.Length;
            var profile = matches[i].Groups[2].Success ? matches[i].Groups[2].Value : null;
            parts.Add((matches[i].Groups[1].Value, profile, result[start..end].Trim()));
        }
        return parts;
    }

    /// <summary>
    /// What an outcome says about the provider's health, or null when it says nothing: a no-op
    /// ("token still valid") neither tests the refresh token nor delivers credentials, so an earlier
    /// failure still stands. The error is only ever a <see cref="TokenRefreshFailure"/> category,
    /// whatever text an older run stored.
    /// </summary>
    public static ProviderRefreshOutcome? From(string provider, string outcome, DateTime? at, string workflowId,
        string? profile = null)
    {
        if (outcome.StartsWith("no-op", StringComparison.Ordinal))
            return null;
        if (outcome.Contains("broadcast failed", StringComparison.Ordinal))
            return new ProviderRefreshOutcome(provider, true, TokenRefreshFailure.BroadcastFailed, at, workflowId, profile);
        if (outcome.StartsWith("failed", StringComparison.Ordinal))
        {
            var marker = outcome.IndexOf("failed: ", StringComparison.Ordinal);
            var message = marker >= 0 ? outcome[(marker + "failed: ".Length)..] : outcome;
            return new ProviderRefreshOutcome(provider, true, TokenRefreshFailure.Categorize(message), at, workflowId, profile);
        }
        return new ProviderRefreshOutcome(provider, false, null, at, workflowId, profile);
    }
}
