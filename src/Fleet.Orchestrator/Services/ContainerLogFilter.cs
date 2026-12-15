using System.Text.RegularExpressions;

namespace Fleet.Orchestrator.Services;

/// <summary>Suppress sensitive lines before sending Docker output to the browser.</summary>
internal sealed partial class ContainerLogFilter
{
    private readonly string[] _values;
    private bool _insideKey;

    public ContainerLogFilter(IEnumerable<string> environment)
    {
        _values = environment.Select(variable => variable.Split('=', 2))
            .Where(parts => parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]) &&
                (ConfigService.IsSensitiveKey(parts[0]) || Sensitive().IsMatch(parts[0]) || parts[1].Length >= 8))
            .SelectMany(parts => parts[1].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    [GeneratedRegex(@"password|passwd|pwd\s*=|credential|secret|token|authorization|bearer|cookie|api[-_]?key|private[-_ ]?key|signature|[?&](?:key|code|auth|sig)=|x-[\w-]+\s*:|fleet_placeholder_|fleet_session|\b(?:fa1|cj1)\.|://[^/\s]+@|\b\d{5,}:[\w-]+|[\w+/=-]{32,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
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
            _values.Any(value => line.Contains(value, StringComparison.Ordinal)))
            return hidden;
        return line;
    }
}
