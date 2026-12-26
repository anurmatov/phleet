using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Each agent's own picture (#899), written beside its skills: the same host directory and the
/// same read-only mount, so uploads, format changes and deletes reach a running agent without a
/// restart. Never writes user avatars or another agent's avatar.
/// </summary>
internal static class AgentAvatarFiles
{
    private static readonly SemaphoreSlim Gate = new(1);

    /// <summary>This agent's own avatar row, or null. Never returns a user's or another agent's avatar.</summary>
    internal static async Task<Avatar?> ForAgentAsync(
        OrchestratorDbContext db, string agentName, CancellationToken ct)
    {
        var matches = await db.Avatars.AsNoTracking()
            .Where(a => a.OwnerKind == Avatars.Agent && a.OwnerId == agentName)
            .ToListAsync(ct);
        return matches.FirstOrDefault(a =>
            string.Equals(a.OwnerKind, Avatars.Agent, StringComparison.Ordinal)
            && string.Equals(a.OwnerId, agentName, StringComparison.Ordinal));
    }

    /// <summary>Writes or removes one agent's avatar file. Its skills directory must exist.</summary>
    internal static async Task SyncAsync(OrchestratorDbContext db, Agent agent, string baseDir, CancellationToken ct)
    {
        var directory = SkillFiles.DirectoryFor(baseDir, agent.ContainerName);
        SkillFiles.NoLink(Path.GetDirectoryName(directory)!);
        SkillFiles.NoLink(directory);
        await Gate.WaitAsync(ct);
        try
        {
            // Read inside the gate, so a delayed writer never puts back an older picture.
            var avatar = await ForAgentAsync(db, agent.Name, ct);
            var targetName = avatar is null ? null : Avatars.FileNameFor(avatar.ContentType);
            if (avatar is not null && targetName is not null)
                await SkillFiles.ReplaceAsync(Path.Combine(directory, targetName), avatar.Data, ct);

            foreach (var fileName in Avatars.FileNames)
            {
                if (string.Equals(fileName, targetName, StringComparison.Ordinal))
                    continue;
                File.Delete(SkillFiles.NoLink(Path.Combine(directory, fileName)));
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Writes or removes one provisioned agent's avatar file after an upload or delete. The change
    /// is already committed, so a disk failure is logged and never undoes it.
    /// </summary>
    internal static async Task SyncAgentAsync(IServiceScopeFactory scopes, string agentName)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetService<OrchestratorDbContext>() is not { } db
            || ProvisioningOptions.From(services.GetRequiredService<IConfiguration>()).BaseDir is not { Length: > 0 } baseDir)
            return;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AgentAvatarFiles));
        try
        {
            var agent = (await db.Agents.AsNoTracking().Where(a => a.Name == agentName).ToListAsync())
                .FirstOrDefault(a => string.Equals(a.Name, agentName, StringComparison.Ordinal));
            if (agent is null)
                return;

            if (Directory.Exists(SkillFiles.DirectoryFor(baseDir, agent.ContainerName)))
                await SyncAsync(db, agent, baseDir, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The avatar file of '{Agent}' could not be synced; it still has the previous one", agentName);
        }
    }

    /// <summary>
    /// Syncs the avatar file of every provisioned agent at startup. A file that cannot be synced
    /// is logged and never aborts startup or blocks other agents.
    /// </summary>
    internal static async Task SyncAllAsync(IServiceScopeFactory scopes)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetService<OrchestratorDbContext>() is not { } db
            || ProvisioningOptions.From(services.GetRequiredService<IConfiguration>()).BaseDir is not { Length: > 0 } baseDir)
            return;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AgentAvatarFiles));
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
                    logger.LogError(ex, "The avatar file of '{Agent}' could not be synced; it still has the previous one", agent.Name);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The agents' avatar files could not be synced; they still have the previous ones");
        }
    }
}
