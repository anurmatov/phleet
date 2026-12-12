using System.Text.RegularExpressions;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// One provider's latest decisive AuthTokenRefreshWorkflow outcome (#700). <see cref="Error"/> is set
/// only when that refresh failed, and is a <see cref="TokenRefreshFailure"/> category.
/// </summary>
public sealed record ProviderRefreshOutcome(string Provider, bool Failed, string? Error, DateTime? At, string WorkflowId);

/// <summary>
/// Reads AuthTokenRefreshWorkflow's result. The workflow completes even when a provider's refresh
/// fails (a revoked refresh token, say) and reports every provider in its result, as
/// <c>claude:refreshed and broadcast, codex:failed: &lt;message&gt;</c>, so the result is where a
/// failure shows.
/// </summary>
public static partial class ProviderRefreshOutcomes
{
    [GeneratedRegex(@"(?:^|, )(claude|codex|gemini):")]
    private static partial Regex ProviderPrefix();

    /// <summary>Each provider's outcome text, in result order. A message may itself contain ", ".</summary>
    public static List<(string Provider, string Outcome)> Parse(string? result)
    {
        var parts = new List<(string, string)>();
        if (string.IsNullOrEmpty(result))
            return parts;
        var matches = ProviderPrefix().Matches(result);
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : result.Length;
            parts.Add((matches[i].Groups[1].Value, result[start..end].Trim()));
        }
        return parts;
    }

    /// <summary>
    /// What an outcome says about the provider's health, or null when it says nothing: a no-op
    /// ("token still valid") neither tests the refresh token nor delivers credentials, so an earlier
    /// failure still stands. The error is only ever a <see cref="TokenRefreshFailure"/> category,
    /// whatever text an older run stored.
    /// </summary>
    public static ProviderRefreshOutcome? From(string provider, string outcome, DateTime? at, string workflowId)
    {
        if (outcome.StartsWith("no-op", StringComparison.Ordinal))
            return null;
        if (outcome.Contains("broadcast failed", StringComparison.Ordinal))
            return new ProviderRefreshOutcome(provider, true, TokenRefreshFailure.BroadcastFailed, at, workflowId);
        if (outcome.StartsWith("failed", StringComparison.Ordinal))
        {
            var marker = outcome.IndexOf("failed: ", StringComparison.Ordinal);
            var message = marker >= 0 ? outcome[(marker + "failed: ".Length)..] : outcome;
            return new ProviderRefreshOutcome(provider, true, TokenRefreshFailure.Categorize(message), at, workflowId);
        }
        return new ProviderRefreshOutcome(provider, false, null, at, workflowId);
    }
}
