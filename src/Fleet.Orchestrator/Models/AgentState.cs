namespace Fleet.Orchestrator.Models;

/// <summary>
/// In-memory snapshot of a known agent's last heartbeat, with computed staleness state.
/// </summary>
public sealed class AgentState
{
    private static readonly TimeSpan StaleThreshold = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DeadThreshold  = TimeSpan.FromSeconds(90);

    public required string AgentName     { get; init; }
    public string  ReportedStatus        { get; set; } = "unknown";
    public string? CurrentTask           { get; set; }
    /// <summary>Bridge taskId (format: {workflowId}/{step}) when executing a Temporal-delegated task.</summary>
    public string? CurrentTaskId         { get; set; }
    public string? Version               { get; set; }
    public string? Endpoint              { get; set; }
    public string? Role                  { get; set; }
    public string? Model                 { get; set; }
    public string? ContainerName         { get; set; }
    public string[]? Capabilities        { get; set; }
    /// <summary>The credential profile the running agent reports (#817); null for the default login.</summary>
    public string? CredentialProfile     { get; set; }
    /// <summary>The provider of <see cref="CredentialProfile"/>, as the running agent reports it (#817).</summary>
    public string? CredentialProvider    { get; set; }
    public DateTimeOffset LastSeen       { get; set; }
    public DateTimeOffset RegisteredAt   { get; set; }
    /// <summary>When the current task started (set on task transition).</summary>
    public DateTimeOffset? TaskStartedAt { get; set; }
    /// <summary>When the agent's container was started (from Docker API State.StartedAt).</summary>
    public DateTimeOffset? ContainerStartedAt { get; set; }
    /// <summary>Number of messages waiting in the agent's two-lane queue.</summary>
    public int QueuedCount               { get; set; }
    public int PriorityQueuedCount       { get; set; }
    /// <summary>Preview of up to 5 queued messages (priority lane, then routine lane).</summary>
    public QueuedMessageInfo[]? QueuedMessages { get; set; }
    /// <summary>Active background subagent tasks spawned via the Agent tool with run_in_background=true.</summary>
    public BackgroundTaskSummary[]? BackgroundTasks { get; set; }
    /// <summary>Latest durable-spool health, or null for an old agent heartbeat.</summary>
    public JournalHeartbeat? Journal { get; set; }
    /// <summary>
    /// The harness plan sha the running agent reported it started with (#460), or null until a report
    /// arrives. Runtime state, not config: compared with the computed plan to flag a pending reprovision.
    /// </summary>
    public string? StartedPlanSha256 { get; set; }

    /// <summary>The version of the agent's picture (#878), or null when it has none. Not from a heartbeat.</summary>
    public string? AvatarVersion { get; set; }

    /// <summary>
    /// True when this entry stands for an agent with no container: synthesized from DB config with
    /// no heartbeat yet, or deprovisioned since its last one.
    /// </summary>
    public bool IsDbOnly { get; set; }

    /// <summary>Host port allocated to this agent for cancel-request proxying (127.0.0.1:{HostPort}:8080).</summary>
    public int? HostPort { get; set; }

    /// <summary>Effective status factoring in last-seen time for stale/dead detection.</summary>
    public string EffectiveStatus
    {
        get
        {
            if (IsDbOnly) return "not_provisioned";
            var age = DateTimeOffset.UtcNow - LastSeen;
            return age > DeadThreshold  ? "dead"
                 : age > StaleThreshold ? "stale"
                 : ReportedStatus;
        }
    }
}
