using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Only this installation's Compose services and provisioned agent containers. The container page reads
/// them from Docker; one agent on its own is read from the <see cref="IAgentRuntime"/>.
/// </summary>
public sealed class ContainerInventory(DockerService docker, IAgentRuntime runtime, IConfiguration configuration,
    IServiceProvider services, IMemoryCache samples)
{
    private static readonly Dictionary<string, string> Groups = new(StringComparer.Ordinal)
    {
        ["fleet-dashboard"] = "Core", ["fleet-orchestrator"] = "Core", ["fleet-consultation"] = "Core",
        ["fleet-memory"] = "Core", ["fleet-comms"] = "Core", ["fleet-temporal-bridge"] = "Core",
        ["rabbitmq"] = "Infrastructure", ["fleet-mysql"] = "Infrastructure", ["qdrant"] = "Infrastructure",
        ["temporal-postgresql"] = "Infrastructure", ["temporal-server"] = "Infrastructure",
        ["comms-mysql"] = "Infrastructure", ["fleet-share"] = "Infrastructure", ["fleet-minio"] = "Infrastructure",
        ["fleet-whisper"] = "Optional", ["fleet-kokoro-tts"] = "Optional", ["fleet-playwright"] = "Optional",
        ["temporal-ui"] = "Optional", ["fleet-telegram"] = "Optional", ["fleet-secrets"] = "Core",
        ["comms-minio"] = "Optional", ["comms-seaweedfs"] = "Optional",
        ["fleet-minio-init"] = "Setup", ["fleet-share-init"] = "Setup",
        ["comms-minio-init"] = "Setup", ["comms-seaweedfs-init"] = "Setup",
    };

    internal sealed record Target(FleetContainer Row, string? Agent, [property: JsonIgnore] string[] Environment);
    private const string ComposePrefix = "com.docker.compose.";
    private readonly ProvisioningOptions _options = ProvisioningOptions.From(configuration);

    private string Project => string.IsNullOrWhiteSpace(configuration["COMPOSE_PROJECT_NAME"])
        ? _options.ComposeProject : configuration["COMPOSE_PROJECT_NAME"]!;

    internal static bool ValidId(string? id) => id is { Length: 64 } && !id.AsSpan().ContainsAnyExcept("0123456789abcdef");

    private async Task<Dictionary<string, string>> AgentsAsync(CancellationToken ct)
    {
        var db = services.GetService<OrchestratorDbContext>();
        if (db is null) return [];
        var agents = await db.Agents.AsNoTracking().Select(a => new { a.ContainerName, a.Name }).ToListAsync(ct);
        return agents.Where(a => a.ContainerName.Length > 0 && char.IsAsciiLetterOrDigit(a.ContainerName[0])
                && a.ContainerName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            .GroupBy(a => a.ContainerName).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().Name, StringComparer.Ordinal);
    }

    internal async Task<FleetContainer[]> ListAsync(CancellationToken ct)
    {
        var agents = await AgentsAsync(ct);
        if (string.IsNullOrWhiteSpace(Project)) return [];
        var composeIds = await docker.ListComposeIdsAsync(Project, ct);
        var candidates = composeIds.Select(id => (Key: id, Compose: true))
            .Concat(agents.Keys.Select(name => (Key: name, Compose: false)));
        var rows = new ConcurrentBag<FleetContainer>();
        await Parallel.ForEachAsync(candidates,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (candidate, token) =>
            {
                var info = await docker.ReadContainerAsync(candidate.Key, token);
                if (info is null || (candidate.Compose ? info.Id != candidate.Key : info.Name != "/" + candidate.Key))
                    return;
                if (Verify(info, agents) is { } target && candidate.Compose == (target.Agent is null))
                    rows.Add(await docker.WithStatsAsync(target.Row, samples, token));
            });
        return rows.OrderBy(row => row.Name, StringComparer.Ordinal).ToArray();
    }

    // Resolve again on every action and log request. The browser never selects a Docker name.
    internal async Task<Target?> FindAsync(string id, CancellationToken ct)
    {
        if (!ValidId(id)) return null;
        var info = await docker.ReadContainerAsync(id, ct);
        return info?.Id == id ? Verify(info, await AgentsAsync(ct)) : null;
    }

    /// <summary>The instance of a configured agent, or null unless it is proven to be the one provisioned here.</summary>
    internal async Task<AgentInstance?> FindAgentAsync(string agentName, CancellationToken ct)
    {
        var agents = await AgentsAsync(ct);
        var name = agents.FirstOrDefault(p => p.Value.Equals(agentName, StringComparison.OrdinalIgnoreCase)).Key;
        if (name is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        // Without its environment the log filter could not know what to hide.
        return await runtime.InspectAsync(name, timeout.Token) is { Env: not null, Labels: { } labels, Mounts: { } mounts } instance
            && instance.Name == name && ValidId(instance.Id) && !IsCompose(labels.Keys) && IsProvisioned(name, mounts)
            ? instance : null;
    }

    private static bool IsCompose(IEnumerable<string> labels) =>
        labels.Any(label => label.StartsWith(ComposePrefix, StringComparison.Ordinal));

    /// <summary>It runs on the workspace and the generated settings that provisioning wrote for this name.</summary>
    private bool IsProvisioned(string name, IReadOnlyList<AgentMount> mounts)
    {
        if (Root is not { } root) return false;
        var workspace = Path.Combine(root, "workspaces", name);
        var settings = Path.Combine(workspace, ".generated", "appsettings.json");
        return mounts.Where(m => m.Destination == "/workspace").ToArray() is [{ Type: "bind" } work] &&
            work.Source == workspace &&
            mounts.Where(m => m.Destination == "/app/appsettings.json").ToArray() is [{ Type: "bind", ReadOnly: true } bind] &&
            bind.Source == settings;
    }

    /// <summary>The installation directory, or null when it is not one that can prove anything.</summary>
    private string? Root => _options.BaseDir is { } root && Path.IsPathFullyQualified(root) && root != Path.GetPathRoot(root)
        ? root : null;

    private Target? Verify(DockerService.Inspection info, Dictionary<string, string> agents)
    {
        if (Root is not { } root ||
            info is not { Name: not null, Id: not null, Config: not null, State: not null } ||
            !ValidId(info.Id) || !info.Name.StartsWith('/')) return null;

        var name = info.Name[1..];
        var labels = info.Config.Labels;
        string? agent = null;
        string group;
        const string prefix = ComposePrefix;
        var service = labels?.GetValueOrDefault(prefix + "service");
        if (labels is not null && IsCompose(labels.Keys))
        {
            // Inspect is authoritative even after a project-filtered list. Actions and log
            // streams reach this same check directly by ID, without going through ListAsync.
            var directory = Path.TrimEndingDirectorySeparator(root);
            if (string.IsNullOrWhiteSpace(Project) || labels.GetValueOrDefault(prefix + "project") != Project ||
                service is null || !Groups.TryGetValue(service, out var category) ||
                labels.GetValueOrDefault(prefix + "project.working_dir") != directory ||
                !string.Equals(labels.GetValueOrDefault(prefix + "oneoff"), "false", StringComparison.OrdinalIgnoreCase) ||
                !labels.TryGetValue(prefix + "project.config_files", out var files) || string.IsNullOrWhiteSpace(files) ||
                files.Split(',', StringSplitOptions.TrimEntries).Any(file => Path.GetDirectoryName(file) != directory))
                return null;
            group = category;
        }
        else
        {
            if (!agents.TryGetValue(name, out agent) || info.Mounts is null ||
                !IsProvisioned(name, info.Mounts.Select(m => new AgentMount(m.Type, m.Source, m.Destination, m.RW == false)).ToArray()))
                return null;
            group = "Agents";
        }

        var state = info.State.Status;
        var readOnly = group == "Setup" || service is "fleet-dashboard" or "fleet-orchestrator" or "fleet-mysql";
        string[] actions = readOnly ? [] : state switch
        {
            "running" => ["restart", "stop"],
            "exited" or "created" => ["start"],
            _ => [],
        };
        var row = new FleetContainer(info.Id, name, group, info.Config.Image, state, info.State.Health?.Status,
            state == "running" ? info.State.StartedAt : null, info.RestartCount, null, null, actions);
        return new(row, agent, info.Config.Env ?? []);
    }
}
