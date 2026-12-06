using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Application;

/// <summary>The container a lifecycle request acted on.</summary>
public sealed record ContainerAction(string ContainerName);

/// <summary>
/// A reprovision with one instruction held at a chosen version. <c>PreviousCurrentVersion</c> is
/// the version the instruction pointed at before this call.
/// </summary>
public sealed record VersionedRestart(
    string InstructionName,
    int VersionNumber,
    bool Pinned,
    int PreviousCurrentVersion,
    ProvisionResult Reprovision);

/// <summary>A deleted agent, and whether a container was there to remove.</summary>
public sealed record AgentDeleted(string Name, bool ContainerRemoved);

/// <summary>
/// The one implementation of what can be done to an agent's container and row: stop, start,
/// restart, restart with a chosen instruction version, and delete. The REST routes and the MCP
/// tools are adapters over it. Provision, deprovision and reprovision already have one
/// implementation, <see cref="ContainerProvisioningService"/>, which both surfaces call directly.
/// </summary>
public sealed class AgentLifecycle(
    IServiceScopeFactory scopes,
    AgentRegistry registry,
    DockerService docker,
    ContainerProvisioningService provisioning,
    OperatorStops operatorStops,
    IAclChangeNotifier aclNotifier)
{
    /// <summary>
    /// Stops the agent's container. A stop someone asked for is not an agent going down, so it is
    /// recorded for the push notifier whichever surface asked.
    /// </summary>
    public async Task<WriteOutcome<ContainerAction>> StopAsync(string agentName)
    {
        var agent = registry.Get(agentName);
        if (agent is null)
            return WriteFaults.NotFound("agent_not_registered", $"Agent '{agentName}' not found in registry");

        var containerName = agent.ContainerName ?? agentName;
        if (!await docker.StopContainerAsync(containerName))
            return WriteFaults.Failed("docker_failed", $"Failed to stop container '{containerName}' — check orchestrator logs");

        operatorStops.MarkStopped(agentName);
        registry.InvalidateReply(agentName);
        return WriteOutcome<ContainerAction>.Ok(new ContainerAction(containerName));
    }

    public async Task<WriteOutcome<ContainerAction>> StartAsync(string agentName)
    {
        var agent = registry.Get(agentName);
        if (agent is null)
            return WriteFaults.NotFound("agent_not_registered", $"Agent '{agentName}' not found in registry");

        return await ResumeContainerAsync(agentName, restart: false);
    }

    /// <summary>Restart only the registered container whose applied provider still matches storage.</summary>
    public Task<WriteOutcome<ContainerAction>> RestartAsync(string agentName) =>
        ResumeContainerAsync(agentName, restart: true);

    private async Task<WriteOutcome<ContainerAction>> ResumeContainerAsync(string agentName, bool restart)
    {
        var stored = await ReadStoredAgentAsync(agentName);
        if (stored is null)
            return WriteFaults.NotFound("agent_not_found", $"Agent '{agentName}' not found in registry or DB");
        if (stored.Provider == AgentProviders.Gemini)
            return AntigravityBlocked();

        // Neither the mutable agent row nor a heartbeat proves what the stopped container will run.
        var containerName = stored.ContainerName;
        var (id, appliedProvider) = await ReadAppliedProviderAsync(containerName);
        if (appliedProvider == AgentProviders.Gemini)
            return AntigravityBlocked();
        if (id is null || appliedProvider != AgentProviders.Normalize(stored.Provider))
            return WriteFaults.Invalid("applied_provider_unverified",
                "The container's applied provider could not be verified against its saved provider; reprovision before starting it.");

        // Address the inspected container by immutable ID, not a name that may have been reused.
        var succeeded = restart ? await docker.RestartContainerAsync(id) : await docker.StartContainerAsync(id);
        if (!succeeded)
            return WriteFaults.Failed("docker_failed", $"Failed to {(restart ? "restart" : "start")} container '{containerName}' — check orchestrator logs");

        registry.InvalidateReply(agentName);
        return WriteOutcome<ContainerAction>.Ok(new ContainerAction(containerName));
    }

    private async Task<(string? Id, string? Provider)> ReadAppliedProviderAsync(string containerName)
    {
        using var scope = scopes.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var baseDir = ProvisioningOptions.From(config).BaseDir;
        if (string.IsNullOrWhiteSpace(baseDir))
            return default;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var inspect = await docker.InspectContainerAsync(containerName, deadline.Token);
        if (inspect is null)
            return default;

        var path = Path.Combine(baseDir, "workspaces", containerName, ".generated", "appsettings.json");
        try
        {
            using var document = JsonDocument.Parse(inspect);
            var root = document.RootElement;
            var id = root.GetProperty("Id").GetString();
            if (id is not { Length: 64 } || !id.All(Uri.IsHexDigit))
                return default;

            var configMounts = 0;
            foreach (var mount in root.GetProperty("Mounts").EnumerateArray())
            {
                var destination = mount.GetProperty("Destination").GetString();
                if (destination == ContainerSpecBuilder.GeminiHome)
                    return (id, AgentProviders.Gemini);
                if (destination == "/app/appsettings.json")
                {
                    if (++configMounts != 1 || mount.GetProperty("Type").GetString() != "bind" ||
                        mount.GetProperty("Source").GetString() != path ||
                        mount.GetProperty("RW").ValueKind != JsonValueKind.False)
                        return default;
                }
                else if (destination is "/app" || destination?.StartsWith("/app/appsettings.", StringComparison.Ordinal) == true)
                    return default;
            }

            if (configMounts != 1)
                return default;
            foreach (var variable in root.GetProperty("Config").GetProperty("Env").EnumerateArray())
            {
                var key = variable.GetString()?.Split('=', 2)[0].Replace("__", ":", StringComparison.Ordinal);
                if (key is null || key.Equals("Agent:Provider", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("DOTNET_Agent:Provider", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("ASPNETCORE_Agent:Provider", StringComparison.OrdinalIgnoreCase))
                    return default;
            }

            // Read only the known provisioning bind; never follow a path supplied by Docker.
            using var applied = JsonDocument.Parse(await File.ReadAllTextAsync(path, deadline.Token));
            var provider = applied.RootElement.GetProperty("Agent").GetProperty("Provider").GetString();
            return AgentProviders.IsKnown(provider) ? (id, AgentProviders.Normalize(provider)) : default;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return default;
        }
    }

    private async Task<Agent?> ReadStoredAgentAsync(string agentName)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        return db is null ? null : await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Name == agentName);
    }

    private static WriteFault AntigravityBlocked() =>
        WriteFaults.Invalid("antigravity_subscription_unqualified", AgentProviders.AntigravityUnavailable);

    /// <summary>What Docker says about a container now. Read-only; null when it cannot say.</summary>
    public Task<string?> DescribeContainerAsync(string containerName) => docker.GetContainerStatusAsync(containerName);

    /// <summary>
    /// Reprovisions an agent with one instruction at a chosen version. Pinned, the instruction's
    /// current version is changed first and every later reprovision uses it; otherwise the stored
    /// version is untouched and only this container gets the override.
    /// </summary>
    public async Task<WriteOutcome<VersionedRestart>> RestartWithInstructionVersionAsync(
        string agentName, string instructionName, int versionNumber, bool pin)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        if (db is null) return WriteFaults.NoDatabase;

        if (string.IsNullOrWhiteSpace(instructionName))
            return WriteFaults.Invalid("instruction_name_required", "instructionName is required");

        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Name == agentName);
        if (agent is null)
            return WriteFaults.AgentNotFound(agentName);
        if (agent.Provider == AgentProviders.Gemini)
            return AntigravityBlocked();

        var instruction = await db.Instructions.Include(i => i.Versions).FirstOrDefaultAsync(i => i.Name == instructionName);
        if (instruction is null)
            return WriteFaults.NotFound("instruction_not_found", $"Instruction '{instructionName}' not found");

        if (instruction.Versions.All(v => v.VersionNumber != versionNumber))
            return new WriteFault(WriteFaultKind.NotFound, "instruction_version_not_found",
                $"Version {versionNumber} not found for instruction '{instructionName}'")
            {
                Detail = instruction.Versions.OrderByDescending(v => v.VersionNumber).Select(v => v.VersionNumber).ToList(),
            };

        var previous = instruction.CurrentVersion;
        ProvisionResult result;
        if (pin)
        {
            instruction.CurrentVersion = versionNumber;
            await db.SaveChangesAsync();
            result = await provisioning.ReprovisionAsync(agentName);
        }
        else
        {
            result = await provisioning.ReprovisionAsync(agentName,
                instructionVersionOverrides: new Dictionary<string, int> { [instructionName] = versionNumber });
        }

        return WriteOutcome<VersionedRestart>.Ok(new VersionedRestart(instructionName, versionNumber, pin, previous, result));
    }

    /// <summary>
    /// Deletes an agent: its container (best effort — none is fine), its row with every related
    /// row, the memory access its project assignments granted, and its registry entry.
    /// </summary>
    public async Task<WriteOutcome<AgentDeleted>> DeleteAsync(string agentName)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        if (db is null) return WriteFaults.NoDatabase;

        var agent = await db.Agents
            .Include(a => a.Tools)
            .Include(a => a.Projects)
            .Include(a => a.McpEndpoints)
            .Include(a => a.Networks)
            .Include(a => a.EnvRefs)
            .Include(a => a.TelegramUsers)
            .Include(a => a.TelegramGroups)
            .Include(a => a.Instructions)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Name == agentName);

        if (agent is null)
            return WriteFaults.AgentNotFound(agentName);

        var deprovision = await provisioning.DeprovisionAsync(agentName);

        db.Agents.Remove(agent);
        await db.SaveChangesAsync();

        // agent_project_access is keyed by name, not by a foreign key, so deleting the agent leaves
        // its rows behind. Deleting an agent unassigns every project, so the same hook applies: the
        // rows it created go, an operator's manual rows and any wildcard stay.
        await AgentProjectAccessSync.SyncAndBroadcastAsync(db, aclNotifier, agent.Name, []);

        // No ghost in the dashboard.
        registry.Remove(agentName);

        return WriteOutcome<AgentDeleted>.Ok(new AgentDeleted(agentName, deprovision.Success));
    }
}
