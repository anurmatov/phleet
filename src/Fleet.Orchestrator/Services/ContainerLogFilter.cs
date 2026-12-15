using System.Text.RegularExpressions;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <summary>Suppress sensitive lines before sending Docker output to the browser.</summary>
internal sealed partial class ContainerLogFilter
{
    private readonly string[] _values;
    private bool _insideKey;

    // A custom Env Ref can supply an MCP header even when its name has no credential suffix.
    // Resolve names once per log connection. Only values present in this container are matched.
    internal static async Task<ContainerLogFilter> CreateAsync(IEnumerable<string> environment,
        OrchestratorDbContext? db, CancellationToken ct)
    {
        if (db is null) return new(environment);
        var keys = await db.AgentEnvRefs.Select(e => e.EnvKeyName)
            .Union(db.SecretBindings.Select(b => b.EnvKeyName)).ToListAsync(ct);
        return new(environment, keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    internal ContainerLogFilter(IEnumerable<string> environment, ISet<string>? secretNames = null)
    {
        _values = environment.Select(variable => variable.Split('=', 2))
            .Where(parts => parts.Length == 2 && (secretNames?.Contains(parts[0]) == true ||
                ConfigService.IsSensitiveKey(parts[0]) || SensitiveName().IsMatch(parts[0])))
            .SelectMany(parts => parts[1].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private const string SecretField = @"password|passwd|pwd|credential[s]?|secret|token|authorization|bearer|cookie|api[-_]?key|private[-_ ]?key|signature|fleet_session";

    [GeneratedRegex("(?:" + SecretField + @"|__key|_pem|connectionstring[s]?)$", Options)]
    private static partial Regex SensitiveName();

    // A reference to a token or a long identifier is routine diagnostic text. Look for
    // assignments, credentials with a recognizable format, and actual header lines.
    [GeneratedRegex(@"(?:" + SecretField + @")[\x22']?\s*[:=]\s*\S|\bbearer\s+\S+|[?&](?:key|code|auth|sig)=|://[^/\s]+@|" +
        @"^(?:\d{4}-\d\d-\d\dT\S+\s+)?\s*x-[\w-]+:\s*\S|fleet_placeholder_|\b(?:fa1|cj1)\.|\d{5,}:[\w-]{8,}|" +
        @"\b(?:gh[pousr]_|github_pat_|sk-)[\w-]{12,}|eyJ[\w-]+\.[\w-]+\.[\w-]+|[\w-]{16}\.[\w-]{43}\b", Options)]
    private static partial Regex Sensitive();

    public string Filter(string line)
    {
        const string hidden = "[sensitive log entry hidden]";
        if (line.Contains("-----BEGIN ", StringComparison.Ordinal)) _insideKey = true;
        if (line.Contains("-----END ", StringComparison.Ordinal))
        {
            _insideKey = false;
            return hidden;
        }
        if (_insideKey || line.Length > 8192 || Sensitive().IsMatch(line) ||
            _values.Any(value => ContainsValue(line, value)))
            return hidden;
        return line;
    }

    private static bool ContainsValue(string line, string value)
    {
        if (value.Length >= 8) return line.Contains(value, StringComparison.Ordinal);
        // Match short secrets as whole fields. A hyphenated UUID is a single identifier.
        static bool IdentifierChar(char c) => char.IsLetterOrDigit(c) || c is '-' or '_';
        for (var start = 0; start < line.Length;)
        {
            var index = line.IndexOf(value, start, StringComparison.Ordinal);
            if (index < 0) break;
            var end = index + value.Length;
            if ((index == 0 || !IdentifierChar(line[index - 1])) &&
                (end == line.Length || !IdentifierChar(line[end]))) return true;
            start = index + 1;
        }
        return false;
    }
}
