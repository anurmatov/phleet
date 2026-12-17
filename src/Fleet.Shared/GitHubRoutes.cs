using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Fleet.Shared;

/// <summary>Part of the private proxy snapshot. Never sent to an agent or logged.</summary>
public sealed record GitHubRoutes(IReadOnlyDictionary<long, string> Keys, IReadOnlyList<GitHubRoute> Repositories)
{
    // The app manifest and the proxy share the same ceiling. GitHub also grants metadata read.
    // workflows: write lets a pushed branch change .github/workflows/* (#802); an installation that
    // does not grant it still yields a token without it. Never add organization or administration.
    public static readonly FrozenDictionary<string, string> RepositoryPermissions = new Dictionary<string, string>
    {
        ["contents"] = "write", ["issues"] = "write", ["pull_requests"] = "write", ["workflows"] = "write",
        ["checks"] = "read", ["statuses"] = "read", ["actions"] = "read",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public const string Grant = "PHLEET_GITHUB_ROUTING";
    public const string Hosts = "api.github.com,github.com,uploads.github.com";
    public static bool IsRepository(string? name) => name is not null &&
        Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z", RegexOptions.CultureInvariant)
        && !name.EndsWith("/.", StringComparison.Ordinal) && !name.EndsWith("/..", StringComparison.Ordinal);

    internal bool Valid()
    {
        if (Keys is null || Repositories is null ||
            Keys.Any(k => k.Key <= 0 || string.IsNullOrWhiteSpace(k.Value))) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<long>();
        return Repositories.All(r => r is not null && IsRepository(r.FullName) &&
            r.RepositoryId > 0 && r.InstallationId > 0 && Keys.ContainsKey(r.AppId) &&
            r.Agents is { Count: > 0 } && r.Agents.All(a => !string.IsNullOrWhiteSpace(a)) &&
            names.Add(r.FullName) && ids.Add(r.RepositoryId));
    }
}

public sealed record GitHubRoute(string FullName, long RepositoryId, long InstallationId, long AppId, IReadOnlyList<string> Agents);
