using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Fleet.Orchestrator.Services;

/// <summary>Only this installation's Compose services and provisioned agent containers.</summary>
public sealed class ContainerInventory(DockerService docker, IConfiguration configuration,
    IServiceProvider services, IMemoryCache samples)
{
    private static readonly Dictionary<string, string> Groups = new(StringComparer.Ordinal)
    {
        ["fleet-dashboard"] = "Core", ["fleet-orchestrator"] = "Core", ["fleet-bridge"] = "Core",
        ["fleet-memory"] = "Core", ["fleet-comms"] = "Core", ["fleet-temporal-bridge"] = "Core",
        ["rabbitmq"] = "Infrastructure", ["fleet-mysql"] = "Infrastructure", ["qdrant"] = "Infrastructure",
        ["temporal-postgresql"] = "Infrastructure", ["temporal-server"] = "Infrastructure",
        ["comms-mysql"] = "Infrastructure", ["fleet-share"] = "Infrastructure", ["fleet-minio"] = "Infrastructure",
        ["fleet-whisper"] = "Optional", ["fleet-kokoro-tts"] = "Optional", ["fleet-playwright"] = "Optional",
        ["temporal-ui"] = "Optional", ["fleet-telegram"] = "Optional", ["fleet-secrets"] = "Optional",
        ["comms-minio"] = "Optional", ["comms-seaweedfs"] = "Optional",
        ["fleet-minio-init"] = "Setup", ["fleet-share-init"] = "Setup",
        ["comms-minio-init"] = "Setup", ["comms-seaweedfs-init"] = "Setup",
    };

    internal sealed record Target(FleetContainer Row, string? Agent, [property: JsonIgnore] string[] Environment);
    private readonly ProvisioningOptions _options = ProvisioningOptions.From(configuration);

    internal static bool ValidId(string id) => id.Length == 64 && !id.AsSpan().ContainsAnyExcept("0123456789abcdef");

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
        var rows = new ConcurrentBag<FleetContainer>();
        await Parallel.ForEachAsync(Groups.Keys.Union(agents.Keys),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (name, token) =>
            {
                var info = await docker.ReadContainerAsync(name, token);
                if (info?.Name == "/" + name && Verify(info, agents) is { } target)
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

    internal async Task<Target?> FindAgentAsync(string agentName, CancellationToken ct)
    {
        var agents = await AgentsAsync(ct);
        var name = agents.FirstOrDefault(p => p.Value.Equals(agentName, StringComparison.OrdinalIgnoreCase)).Key;
        if (name is null) return null;
        var info = await docker.ReadContainerAsync(name, ct);
        return info?.Name == "/" + name && Verify(info, agents) is { Agent: not null } target ? target : null;
    }

    private Target? Verify(DockerService.Inspection info, Dictionary<string, string> agents)
    {
        var root = _options.BaseDir;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || root == Path.GetPathRoot(root) ||
            info is not { Name: not null, Id: not null, Config: not null, State: not null } ||
            !ValidId(info.Id) || !info.Name.StartsWith('/')) return null;

        var name = info.Name[1..];
        var labels = info.Config.Labels;
        string? agent = null;
        if (Groups.TryGetValue(name, out var group))
        {
            const string prefix = "com.docker.compose.";
            var project = configuration["COMPOSE_PROJECT_NAME"];
            if (string.IsNullOrWhiteSpace(project)) project = _options.ComposeProject;
            var directory = Path.TrimEndingDirectorySeparator(root);
            if (labels is null || string.IsNullOrWhiteSpace(project) ||
                labels.GetValueOrDefault(prefix + "project") != project ||
                labels.GetValueOrDefault(prefix + "service") != name ||
                labels.GetValueOrDefault(prefix + "project.working_dir") != directory ||
                !string.Equals(labels.GetValueOrDefault(prefix + "oneoff"), "false", StringComparison.OrdinalIgnoreCase))
                return null;
            if (labels.TryGetValue(prefix + "project.config_files", out var files) &&
                files.Split(',', StringSplitOptions.TrimEntries).Any(file => Path.GetDirectoryName(file) != directory))
                return null;
        }
        else
        {
            if (labels?.ContainsKey("com.docker.compose.project") == true ||
                !agents.TryGetValue(name, out agent) || info.Mounts is null) return null;
            var workspace = Path.Combine(root, "workspaces", name);
            var settings = Path.Combine(workspace, ".generated", "appsettings.json");
            if (info.Mounts.Where(m => m.Destination == "/workspace").ToArray() is not [{ Type: "bind" } work] ||
                work.Source != workspace ||
                info.Mounts.Where(m => m.Destination == "/app/appsettings.json").ToArray() is not [{ Type: "bind", RW: false } bind] ||
                bind.Source != settings)
                return null;
            group = "Agents";
        }

        var state = info.State.Status;
        var readOnly = group == "Setup" || name is "fleet-dashboard" or "fleet-orchestrator" or "fleet-mysql";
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
