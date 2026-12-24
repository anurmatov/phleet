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
        if (db is not null)
        {
            var rows = await db.Agents.AsNoTracking()
                .Select(a => new { a.Name, a.Provider, a.CredentialProfile })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                if (row.CredentialProfile == profile && AgentProviders.Normalize(row.Provider) == provider)
                    users.Add(row.Name);
            }
        }
        foreach (var live in registry.GetAll())
        {
            // A row only preloaded from the database is no running agent: its saved config counts above.
            if (live.IsDbOnly || live.CredentialProfile != profile || live.EffectiveStatus == "dead")
                continue;
            // What the running agent reports, not its saved config: a saved provider change does not
            // move a container that still runs on the old one. Unreported is counted (fail closed).
            if (live.CredentialProvider is null || live.CredentialProvider == provider)
                users.Add(live.AgentName);
        }
        return [.. users];
    }
}
