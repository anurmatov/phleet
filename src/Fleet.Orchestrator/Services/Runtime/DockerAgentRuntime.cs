using System.Text.Json;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Each agent in its own Docker container: the default. <see cref="DockerService"/> makes the calls;
/// this class says which ones one agent needs, and reads what <c>docker inspect</c> answers.
/// </summary>
public sealed class DockerAgentRuntime(DockerService docker, ILogger<DockerAgentRuntime> logger) : IAgentRuntime
{
    public async Task<AgentInstance?> InspectAsync(string nameOrId, CancellationToken ct = default) =>
        await docker.InspectContainerAsync(nameOrId, ct) is { } inspect ? Read(inspect) : null;

    public Task<string?> GetStatusAsync(string nameOrId, CancellationToken ct = default) =>
        docker.GetContainerStatusAsync(nameOrId, ct);

    public Task<DateTimeOffset?> GetStartedAtAsync(string nameOrId) => docker.GetContainerStartedAtAsync(nameOrId);

    public async Task<AgentLaunchResult> ProvisionAsync(AgentLaunch launch, CancellationToken ct = default)
    {
        var (name, spec) = (launch.Name, launch.Spec);
        var id = await docker.CreateContainerAsync(
            name,
            spec.Image,
            spec.MemoryBytes,
            spec.Env,
            spec.Binds,
            spec.Networks[0],
            launch.HostPort,
            ct,
            launch.LogMaxSize,
            launch.LogMaxFile,
            spec.ExtraHosts);
        if (id is null)
            return new AgentLaunchResult(null, AgentLaunchFault.NotCreated);

        foreach (var network in spec.Networks.Skip(1))
        {
            if (network == SecretProxyNetwork.NetworkName && spec.SecretNetworkAddress is { } secretAddress)
            {
                // Not optional: without its fixed address here the agent cannot use any bound secret.
                if (await docker.ConnectToNetworkAsync(network, id, ct, secretAddress))
                    continue;
                await docker.RemoveContainerAsync(name, ct);
                return new AgentLaunchResult(id, AgentLaunchFault.SecretNetworkUnavailable);
            }

            if (!await docker.ConnectToNetworkAsync(network, id, ct))
                logger.LogWarning(
                    "Failed to connect '{Container}' to network '{Network}' — continuing", name, network);
        }

        return new AgentLaunchResult(id, await docker.StartContainerAsync(name) ? null : AgentLaunchFault.NotStarted);
    }

    public Task<bool> StartAsync(string nameOrId) => docker.StartContainerAsync(nameOrId);

    public Task<bool> StopAsync(string nameOrId) => docker.StopContainerAsync(nameOrId);

    public Task<bool> RestartAsync(string nameOrId) => docker.RestartContainerAsync(nameOrId);

    public Task<bool> RemoveAsync(string nameOrId, CancellationToken ct = default) =>
        docker.RemoveContainerAsync(nameOrId, ct);

    public Task<string?> ReadLogsAsync(string nameOrId, int tail) => docker.GetContainerLogsAsync(nameOrId, tail);

    public IAsyncEnumerable<string> FollowLogsAsync(string nameOrId, int tail, CancellationToken ct = default) =>
        docker.StreamContainerLogsAsync(nameOrId, tail, ct);

    public async Task<IReadOnlySet<string>?> ListRunningAsync(CancellationToken ct = default) =>
        await docker.ListRunningContainerNamesAsync(ct);

    public Task<bool> EnsureNetworkAsync(string name, CancellationToken ct = default) =>
        docker.CreateNetworkIfMissingAsync(name, ct);

    /// <summary>
    /// Container-name routing on the Docker network. Falls back to host-port routing for an agent
    /// without a container name (e.g. not yet provisioned).
    /// </summary>
    public string GetControlBaseUrl(string name, int hostPort)
    {
        if (!string.IsNullOrWhiteSpace(name))
            return $"http://{name}:8080";

        logger.LogWarning(
            "An agent has no container name — falling back to host port {Port}. " +
            "This path will fail in containerized context; agent must be provisioned with a container name.",
            hostPort);
        return $"http://127.0.0.1:{hostPort}";
    }

    /// <summary>The same for all: each container has a loopback of its own.</summary>
    public int GetJournalFilesPort(int hostPort) => AgentConfigFiles.DefaultJournalFilesPort;

    /// <summary>None: each container has its own address on the secrets network.</summary>
    public IReadOnlyDictionary<string, string>? AuthTokenHashes => null;

    /// <summary>
    /// One <c>docker inspect</c> document. A container whose document cannot be read is still there, so
    /// this never answers null: it answers an instance that proves nothing.
    /// </summary>
    internal static AgentInstance Read(string inspect)
    {
        try
        {
            using var document = JsonDocument.Parse(inspect);
            var root = document.RootElement;
            var state = Get(root, "State");
            return new AgentInstance(
                Text(root, "Id"),
                // Docker writes it with a slash in front.
                Text(root, "Name") is ['/', .. var name] ? name : null,
                Text(state, "Status"),
                Get(state, "Running")?.ValueKind == JsonValueKind.True,
                // Docker writes year 1 for a container that was never started.
                DateTimeOffset.TryParse(Text(state, "StartedAt"), out var started) && started.Year > 1 ? started : null,
                Items(Get(root, "Config"), "Env")?.Select(e => e.GetString()).ToArray(),
                Items(root, "Mounts")?.Select(m => new AgentMount(
                    Text(m, "Type"), Text(m, "Source"), Text(m, "Destination"),
                    ReadOnly: Get(m, "RW")?.ValueKind == JsonValueKind.False)).ToArray(),
                Labels(Get(root, "Config")),
                ReadSpec(root));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new AgentInstance(null, null, null, false, null, null, null, null, null);
        }
    }

    /// <summary>Docker writes null for a container that has none.</summary>
    private static Dictionary<string, string?>? Labels(JsonElement? config)
    {
        if (config is not { ValueKind: JsonValueKind.Object }) return null;
        var labels = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (Get(config, "Labels") is { ValueKind: not JsonValueKind.Null } given)
            foreach (var label in given.EnumerateObject()) labels[label.Name] = label.Value.GetString();
        return labels;
    }

    private static ContainerSpec? ReadSpec(JsonElement root)
    {
        try
        {
            return ContainerSpecDiff.FromInspect(root);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static JsonElement? Get(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? parent, string name) =>
        Get(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static IEnumerable<JsonElement>? Items(JsonElement? parent, string name) =>
        Get(parent, name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : null;
}
