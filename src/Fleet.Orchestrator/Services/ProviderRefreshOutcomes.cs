using System.Text.RegularExpressions;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// One provider's latest AuthTokenRefreshWorkflow outcome (#700). <see cref="Error"/> is set only
/// when that refresh failed.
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
    private const int MaxErrorLength = 300;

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

    public static ProviderRefreshOutcome From(string provider, string outcome, DateTime? at, string workflowId)
    {
        var failed = outcome.StartsWith("failed", StringComparison.Ordinal)
            || outcome.Contains("broadcast failed", StringComparison.Ordinal);
        string? error = null;
        if (failed)
        {
            var marker = outcome.IndexOf("failed: ", StringComparison.Ordinal);
            error = marker >= 0 ? outcome[(marker + "failed: ".Length)..].Trim() : outcome;
            if (outcome.Contains("broadcast failed", StringComparison.Ordinal))
                error = $"refreshed, but sending it to agents failed: {error}";
            if (error.Length > MaxErrorLength)
                error = error[..MaxErrorLength] + "…";
        }
        return new ProviderRefreshOutcome(provider, failed, error, at, workflowId);
    }
}
