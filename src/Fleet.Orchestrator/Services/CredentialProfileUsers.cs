using Fleet.Orchestrator.Data;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// #817: who still uses a named credential profile — any saved agent config naming it, and any
/// agent whose latest heartbeat (not dead) says it is running on it. A profile in use is not deleted.
/// </summary>
public static class CredentialProfileUsers
{
    public static async Task<List<string>> FindAsync(
        OrchestratorDbContext? db, AgentRegistry registry, string provider, string profile, CancellationToken ct)
    {
        var users = new SortedSet<string>(StringComparer.Ordinal);
        var providers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (db is not null)
        {
            var rows = await db.Agents.AsNoTracking()
                .Select(a => new { a.Name, a.Provider, a.CredentialProfile })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                providers[row.Name] = AgentProviders.Normalize(row.Provider);
                if (row.CredentialProfile == profile && AgentProviders.Normalize(row.Provider) == provider)
                    users.Add(row.Name);
            }
        }
        foreach (var live in registry.GetAll())
        {
            if (live.CredentialProfile != profile || live.EffectiveStatus == "dead")
                continue;
            // An agent the database does not know is counted: its provider cannot be ruled out.
            if (!providers.TryGetValue(live.AgentName, out var liveProvider) || liveProvider == provider)
                users.Add(live.AgentName);
        }
        return [.. users];
    }
}
