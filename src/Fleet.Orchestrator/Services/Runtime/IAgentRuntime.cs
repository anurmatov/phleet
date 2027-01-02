namespace Fleet.Orchestrator.Services;

/// <summary>
/// What runs the agents. Everything that starts, stops, reads or removes an agent goes through here
/// and cannot name what is behind it; <see cref="AgentRuntimeRegistration"/> decides that.
/// </summary>
/// <remarks>
/// <para>
/// An instance is addressed by its name or by its <see cref="AgentInstance.Id"/>. The id is never
/// reused: one that belonged to a removed instance finds nothing, whatever runs under its name now.
/// </para>
/// <para>
/// No member throws because the runtime cannot be reached. A read then answers null and an action
/// false, and the runtime logs why.
/// </para>
/// <para>
/// Only agents: the container page, the connection services and the provider sign-in container are
/// Docker's own, and stay on <see cref="DockerService"/>.
/// </para>
/// </remarks>
public interface IAgentRuntime
{
    /// <summary>The instance as it is now, running or not, or null when there is none.</summary>
    Task<AgentInstance?> InspectAsync(string nameOrId, CancellationToken ct = default);

    /// <summary><see cref="AgentInstance.Status"/> alone.</summary>
    Task<string?> GetStatusAsync(string nameOrId, CancellationToken ct = default);

    /// <summary><see cref="AgentInstance.StartedAt"/> alone.</summary>
    Task<DateTimeOffset?> GetStartedAtAsync(string nameOrId);

    /// <summary>
    /// Creates the instance and starts it. A name that is taken is <see cref="AgentLaunchFault.NotCreated"/>
    /// and leaves its holder as it was.
    /// </summary>
    Task<AgentLaunchResult> ProvisionAsync(AgentLaunch launch, CancellationToken ct = default);

    /// <summary>Starts a stopped instance. One that already runs is a success.</summary>
    Task<bool> StartAsync(string nameOrId);

    /// <summary>Stops the instance and keeps it. One that is already stopped is a success.</summary>
    Task<bool> StopAsync(string nameOrId);

    Task<bool> RestartAsync(string nameOrId);

    /// <summary>Removes the instance, running or not. One that is already gone is a success.</summary>
    Task<bool> RemoveAsync(string nameOrId, CancellationToken ct = default);

    /// <summary>The last <paramref name="tail"/> log lines, or null when there is no such instance.</summary>
    Task<string?> ReadLogsAsync(string nameOrId, int tail);

    /// <summary>The last <paramref name="tail"/> log lines, then each new one, until cancelled.</summary>
    IAsyncEnumerable<string> FollowLogsAsync(string nameOrId, int tail, CancellationToken ct = default);

    /// <summary>The names of the running instances, or null when the runtime cannot say.</summary>
    Task<IReadOnlySet<string>?> ListRunningAsync(CancellationToken ct = default);

    /// <summary>
    /// Creates the network when it is missing. False when that failed; a runtime that has no networks
    /// has nothing to create and answers true.
    /// </summary>
    Task<bool> EnsureNetworkAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Where the orchestrator reaches the agent's own HTTP endpoints, without a trailing slash.
    /// </summary>
    /// <param name="name">The instance's name.</param>
    /// <param name="hostPort">The agent's port on the host's loopback (<see cref="AgentLaunch.HostPort"/>).</param>
    string GetControlBaseUrl(string name, int hostPort);

    /// <summary>
    /// The loopback port of the agent's <c>fleet-journal-files</c> server. Provisioning writes it into
    /// the agent's settings and its MCP config, so agents that share one loopback need one each.
    /// </summary>
    /// <param name="hostPort">The agent's port on the host's loopback (<see cref="AgentLaunch.HostPort"/>).</param>
    int GetJournalFilesPort(int hostPort);

    /// <summary>
    /// How <c>fleet-secrets</c> tells the agents apart. Null when each has an address of its own there.
    /// Otherwise the lowercase hex SHA-256 of the token of each instance that starts or runs, by
    /// instance name: an instance that is not in it holds no grant.
    /// </summary>
    /// <remarks>
    /// <see cref="SecretProxyStateWriter"/> asks on every write, so a token is granted and revoked by
    /// writing the state again, and is stored nowhere. A runtime that hands out tokens mints one for
    /// every start and has the state written (<see cref="SecretProxyStateWriter.WriteAsync"/>) before the
    /// instance that holds it runs, and again once the instance has stopped.
    /// </remarks>
    IReadOnlyDictionary<string, string>? AuthTokenHashes { get; }
}

/// <summary>What to run.</summary>
/// <param name="Name">The instance's name, free until now.</param>
/// <param name="Spec">What provisioning decided, with absolute host paths in its binds and at least one network.</param>
/// <param name="HostPort">The port on the host's loopback where the agent's own HTTP listener answers.</param>
/// <param name="LogMaxSize">The size one log file is rotated at, or null for the runtime's default.</param>
/// <param name="LogMaxFile">How many log files are kept, or null for the runtime's default.</param>
public sealed record AgentLaunch(
    string Name, ContainerSpec Spec, int HostPort, string? LogMaxSize = null, string? LogMaxFile = null);

/// <param name="Id">The new instance's id, or null when none was created.</param>
/// <param name="Fault">What went wrong, or null when the instance runs.</param>
public sealed record AgentLaunchResult(string? Id, AgentLaunchFault? Fault = null);

public enum AgentLaunchFault
{
    /// <summary>There is no new instance.</summary>
    NotCreated,

    /// <summary>
    /// The instance could not be given the address its bound secrets are released to, so it was
    /// removed again.
    /// </summary>
    SecretNetworkUnavailable,

    /// <summary>The instance exists and does not run.</summary>
    NotStarted,
}

/// <summary>
/// One agent instance. A value the runtime did not report, or reported in a form that cannot be read,
/// is null: a caller that relies on it then refuses.
/// </summary>
/// <param name="Id">64 hex digits, chosen by the runtime when the instance was created.</param>
/// <param name="Name">The name it was launched under.</param>
/// <param name="Status">The state in the runtime's words: <c>running</c>, <c>exited</c>, <c>created</c>, …</param>
/// <param name="StartedAt">When it was last started, or null when it never was.</param>
/// <param name="Env">The applied environment, <c>NAME=value</c>. Holds secrets.</param>
/// <param name="Mounts">What is mounted in it.</param>
/// <param name="Labels">The labels on it: empty when it has none, or when the runtime has no labels.</param>
/// <param name="Spec">The applied spec, to compare with the one provisioning would create. Holds secrets.</param>
public sealed record AgentInstance(
    string? Id, string? Name, string? Status, bool Running, DateTimeOffset? StartedAt,
    IReadOnlyList<string?>? Env, IReadOnlyList<AgentMount>? Mounts, IReadOnlyDictionary<string, string?>? Labels,
    ContainerSpec? Spec);

/// <param name="Type"><c>bind</c> for a path of the host.</param>
/// <param name="Source">The path on the host.</param>
/// <param name="Destination">The path the agent sees.</param>
public sealed record AgentMount(string? Type, string? Source, string? Destination, bool ReadOnly);
