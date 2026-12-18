using System.Collections.Frozen;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Fleet.Shared;

/// <summary>Part of the private proxy snapshot. Never sent to an agent or logged.</summary>
public sealed record GitHubRoutes(IReadOnlyDictionary<long, string> Keys, IReadOnlyList<GitHubRoute> Repositories)
{
    // The ceiling of every routed token. GitHub also grants metadata read. Never add organization or
    // administration permissions.
    public static readonly FrozenDictionary<string, string> RepositoryPermissions = new Dictionary<string, string>
    {
        ["contents"] = "write", ["issues"] = "write", ["pull_requests"] = "write",
        ["checks"] = "read", ["statuses"] = "read", ["actions"] = "read",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Added to the ceiling only for a route's <see cref="GitHubRoute.WorkflowAgents"/> (#808): a
    /// pushed workflow change can run before review, so it is a per-agent opt-in.
    /// </summary>
    public const string WorkflowPermission = "workflows";

    /// <summary>What a new app asks for: the ceiling plus workflow write, which opted-in agents can use.</summary>
    public static readonly FrozenDictionary<string, string> ManifestPermissions = RepositoryPermissions
        .Append(new(WorkflowPermission, "write")).ToFrozenDictionary(StringComparer.Ordinal);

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
            (r.WorkflowAgents is null || r.WorkflowAgents.All(a => !string.IsNullOrWhiteSpace(a) &&
                r.Agents.Contains(a, StringComparer.Ordinal))) &&
            names.Add(r.FullName) && ids.Add(r.RepositoryId));
    }
}

/// <param name="WorkflowAgents">
/// The route's agents whose tokens may include <c>workflows: write</c> (#808); null means none. Left
/// out of the file when null, so a state without opted-in agents keeps its exact wire format.
/// </param>
public sealed record GitHubRoute(string FullName, long RepositoryId, long InstallationId, long AppId, IReadOnlyList<string> Agents,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? WorkflowAgents = null);
