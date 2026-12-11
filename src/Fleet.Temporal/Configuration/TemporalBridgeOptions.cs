using Fleet.Shared;

namespace Fleet.Temporal.Configuration;

public sealed class TemporalBridgeOptions
{
    public const string Section = "TemporalBridge";

    /// <summary><see cref="BearerToken"/> as configuration and refusal messages name it.</summary>
    public const string BearerTokenSetting = Section + ":" + TemporalBearerToken.SettingName;

    /// <summary>Temporal server address (host:port).</summary>
    public string TemporalAddress { get; set; } = "temporal-server:7233";

    /// <summary>
    /// Optional bearer token for a Temporal that checks one (<c>TemporalBridge:BearerToken</c>).
    /// Empty (the default): no credential is sent, as before. The token alone, without "Bearer ".
    /// Used only by <c>TemporalConnect</c>, the one place this service constructs a client or
    /// registers a worker; read once, so a replaced token takes a restart.
    /// </summary>
    public string BearerToken { get; set; } = "";

    /// <summary>Temporal namespaces to create on startup and register workers for.</summary>
    public List<string> Namespaces { get; set; } = [];

    /// <summary>Default timeout in seconds to wait for an agent response before failing the activity.</summary>
    public int AgentTimeoutSeconds { get; set; } = 600; // 10 min

    /// <summary>Telegram group chat ID to use as the ChatId in workflow-delegated directives.</summary>
    public long GroupChatId { get; set; }

    /// <summary>
    /// Base URL of the Fleet Orchestrator REST API (e.g. http://host.docker.internal:3600).
    /// Used by DelegateToAgentActivity to cancel tasks via POST /api/agents/{name}/cancel.
    /// When empty, targeted cancellation falls back to the RabbitMQ /cancel broadcast.
    /// </summary>
    public string OrchestratorUrl { get; set; } = "";

    /// <summary>
    /// Bearer token for the Fleet Orchestrator REST API (matches Orchestrator:AuthToken on the orchestrator).
    /// Must be set when OrchestratorUrl is configured — POST endpoints require auth.
    /// Set via TEMPORALBRIDGE__ORCHESTRATORAUTHTOKEN env var (same value as ORCHESTRATOR_AUTH_TOKEN).
    /// </summary>
    public string OrchestratorAuthToken { get; set; } = "";

    /// <summary>
    /// Optional GitHub token used by <see cref="Activities.GitHubPrActivity"/> for deterministic
    /// PR status, CI check, issue hash, and head-pinned merge operations. Falls back to the
    /// <c>GITHUB_TOKEN</c> environment variable when unset.
    /// </summary>
    public string GitHubToken { get; set; } = "";
}
