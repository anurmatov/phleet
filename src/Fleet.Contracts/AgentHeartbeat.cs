using System.Text.Json.Serialization;

namespace Fleet.Contracts;

/// <summary>
/// What an agent publishes on <see cref="OrchestratorBroker.Exchange"/> once at start-up
/// (<see cref="OrchestratorBroker.Registration"/>) and every 30 seconds and on each state change
/// after that (<see cref="OrchestratorBroker.Heartbeat"/>).
/// </summary>
/// <remarks>
/// <para>
/// PascalCase, with nulls written, except where a member says otherwise. The orchestrator reads it
/// case-insensitively, because <see cref="JournalHeartbeat"/> is camelCase inside it.
/// </para>
/// <para>
/// The members an agent leaves out are the ones an older image never sent: <see cref="Journal"/>
/// when the journal is off (#377), and <see cref="PlanSha256"/> for a provider with no harness plan
/// (#460). <see cref="Endpoint"/> is read by the orchestrator but not sent here.
/// <see cref="Capabilities"/> advertises the running image's optional chat support.
/// <see cref="Quota"/> is left out until the provider reported a rate-limit snapshot (#726).
/// <see cref="CredentialProfile"/> is the named credential profile the running agent uses and
/// <see cref="CredentialProvider"/> the provider it belongs to, both left out for the default
/// credential (#817).
/// </para>
/// </remarks>
public sealed record AgentHeartbeat(
    string AgentName,
    string Status,
    DateTimeOffset Timestamp,
    string? CurrentTask = null,
    string? CurrentTaskId = null,
    string? Version = null,
    string? ContainerName = null,
    string? Role = null,
    string? Model = null,
    List<string>? Projects = null,
    long UptimeSeconds = 0,
    int QueuedCount = 0,
    QueuedMessageInfo[]? QueuedMessages = null,
    BackgroundTaskSummary[]? BackgroundTasks = null,
    // null = an agent that predates the field; false = headless; true = connected.
    bool? TelegramConnected = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JournalHeartbeat? Journal = null,
    int PriorityQueuedCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? PlanSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Endpoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string[]? Capabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ProviderQuota? Quota = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CredentialProfile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CredentialProvider = null);

/// <summary>
/// The latest subscription rate-limit snapshot the agent's provider CLI reported during its own
/// turns (#726). Passive: never fetched for this. Null on a heartbeat means the agent saw none yet,
/// runs a local or hosted model, or predates the field. camelCase inside the heartbeat.
/// </summary>
/// <param name="Provider"><c>claude</c>, <c>codex</c> or <c>gemini</c>.</param>
/// <param name="Status"><c>ok</c>, <c>warning</c> (near a limit) or <c>limited</c> (a limit was hit).</param>
/// <param name="Plan">The subscription plan when the provider names it (Codex <c>planType</c>).</param>
/// <param name="Windows">Each limit window the provider reported; empty when it reported none.</param>
/// <param name="ObservedAt">When the agent received it, UTC.</param>
public sealed record ProviderQuota(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("plan")] string? Plan,
    [property: JsonPropertyName("windows")] ProviderQuotaWindow[] Windows,
    [property: JsonPropertyName("observedAt")] DateTimeOffset ObservedAt)
{
    public const string Ok = "ok";
    public const string Warning = "warning";
    public const string Limited = "limited";
}

/// <summary>One rate-limit window, such as <c>five_hour</c> or <c>seven_day</c>.</summary>
/// <param name="UsedPercent">Share of the window used, 0–100; null when the provider did not say.</param>
/// <param name="ResetsAt">When the window resets; null when the provider did not say.</param>
/// <param name="Used">For a spend limit (Codex <c>individual_limit</c>, #820): the amount used.</param>
/// <param name="Limit">For a spend limit: the cap, in <see cref="Unit"/>.</param>
/// <param name="Unit">For a spend limit: <c>credit</c> or <c>usd</c>. All three are left out otherwise.</param>
public sealed record ProviderQuotaWindow(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("usedPercent")] double? UsedPercent,
    [property: JsonPropertyName("resetsAt")] DateTimeOffset? ResetsAt,
    [property: JsonPropertyName("used"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Used = null,
    [property: JsonPropertyName("limit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Limit = null,
    [property: JsonPropertyName("unit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit = null);

/// <summary>
/// The conversation journal on an agent (#377): counts and ages only. Null on a heartbeat means the
/// journal is off or the agent predates it.
/// </summary>
/// <param name="AuthFailed">1 while the listener refuses the token, 0 otherwise.</param>
public sealed record JournalHeartbeat(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("spoolDepth")] int SpoolDepth,
    [property: JsonPropertyName("oldestAgeSeconds")] long? OldestAgeSeconds,
    [property: JsonPropertyName("dropped")] long Dropped,
    [property: JsonPropertyName("dead")] int Dead,
    [property: JsonPropertyName("authFailed")] int AuthFailed,
    [property: JsonPropertyName("bindingFailed")] int BindingFailed = 0);

/// <summary>A message waiting in an agent's queue. No chat or message identifier.</summary>
public sealed record QueuedMessageInfo(string Preview, string Source, DateTimeOffset QueuedAt, bool Priority = false);

/// <summary>An active background subagent task on an agent.</summary>
public sealed record BackgroundTaskSummary(
    string TaskId,
    string Description,
    string TaskType,
    int ElapsedSeconds,
    string? Summary);
