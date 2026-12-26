using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// The people each agent may know (#891), written beside its skills: the same host directory and the
/// same read-only mount, so a change reaches a running agent without a restart.
/// </summary>
internal static class UserDirectoryFiles
{
    private static readonly SemaphoreSlim Gate = new(1);

    /// <summary>The owner, then the active members this agent is assigned to. Nobody else.</summary>
    internal static async Task<UserDirectoryEntry[]> ForAgentAsync(
        OrchestratorDbContext db, string agentName, CancellationToken ct)
    {
        // One statement, so people and grants are of the same moment: an edit that moves a member to
        // another agent with a note for it must not show that note to this one.
        var active = await db.AuthUsers.AsNoTracking()
            .Where(u => u.RevokedAt == null)
            .Select(u => new
            {
                User = u,
                Grants = db.AuthUserAgents.Where(a => a.UserId == u.UserId && a.AgentName == agentName).ToList(),
            })
            .ToListAsync(ct);

        // Ordinal after the query: the database compares names and ids without regard to case.
        return active
            .Where(row => IsOwner(row.User) || row.Grants.Any(a =>
                string.Equals(a.AgentName, agentName, StringComparison.Ordinal)
                && string.Equals(a.UserId, row.User.UserId, StringComparison.Ordinal)))
            .Select(row => row.User)
            .OrderByDescending(IsOwner).ThenBy(u => u.UserId, StringComparer.Ordinal)
            .Select(u => new UserDirectoryEntry(
                u.UserId, u.DisplayName, IsOwner(u) ? UserRole.Owner : UserRole.Member, u.Notes, u.TelegramUserId))
            .ToArray();
    }

    /// <summary>Writes one agent's file. Its skills directory must exist.</summary>
    internal static async Task SyncAsync(OrchestratorDbContext db, Agent agent, string baseDir, CancellationToken ct)
    {
        var directory = SkillFiles.NoLink(SkillFiles.DirectoryFor(baseDir, agent.ContainerName));
        await Gate.WaitAsync(ct);
        try
        {
            // Read inside the gate, so a delayed writer never puts back an older list.
            var people = await ForAgentAsync(db, agent.Name, ct);
            await SkillFiles.ReplaceAsync(
                Path.Combine(directory, UserDirectoryEntry.FileName), JsonSerializer.Serialize(people), ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Writes the file of every provisioned agent, after a change of a user and at startup. The change
    /// is already committed, so a file that cannot be written is logged and never undoes it; the next
    /// change, a restart of the orchestrator or a reprovision writes it.
    /// </summary>
    internal static async Task SyncAllAsync(IServiceScopeFactory scopes)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetService<OrchestratorDbContext>() is not { } db
            || ProvisioningOptions.From(services.GetRequiredService<IConfiguration>()).BaseDir is not { Length: > 0 } baseDir)
            return;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UserDirectoryFiles));
        try
        {
            foreach (var agent in await db.Agents.AsNoTracking().ToListAsync())
            {
                try
                {
                    if (Directory.Exists(SkillFiles.DirectoryFor(baseDir, agent.ContainerName)))
                        await SyncAsync(db, agent, baseDir, CancellationToken.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogError(ex, "The user directory of '{Agent}' could not be written; it still has the previous one", agent.Name);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The agents' user directories could not be written; they still have the previous ones");
        }
    }

    private static bool IsOwner(AuthUser user) =>
        string.Equals(user.UserId, UserRecord.OwnerId, StringComparison.Ordinal);
}
