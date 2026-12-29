namespace Fleet.Orchestrator.Data;
using System.ComponentModel.DataAnnotations;
using Fleet.Shared;

public class Agent
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required string DisplayName { get; set; }
    public required string Role { get; set; }
    public required string Model { get; set; }
    public string Provider { get; set; } = "claude";
    public int MemoryLimitMb { get; set; }
    public required string ContainerName { get; set; }
    public bool IsEnabled { get; set; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public string? GitHubGrantHash { get; set; }

    /// <summary>
    /// Opt-in (#808): this agent's routed GitHub tokens may include <c>workflows: write</c> when the
    /// installation grants it. Off by default: a pushed workflow change can run before any review.
    /// </summary>
    public bool AllowWorkflowWrite { get; set; }

    /// <summary>
    /// Opt-in (#986): this agent's chat history tools may read every first-party conversation, not
    /// only its own. Off by default, asked for on every use, and it grants no tool.
    /// </summary>
    public bool AllowCrossChatSearch { get; set; }

    /// <summary>
    /// Opt-in (#986): this agent's <c>delete_chat_message</c> may delete a message in any first-party
    /// conversation. Separate from <see cref="AllowCrossChatSearch"/>; off by default, asked for on
    /// every use, and it grants no tool.
    /// </summary>
    public bool AllowCrossChatDelete { get; set; }

    // Behavior
    public string PermissionMode { get; set; } = "acceptEdits";
    public int MaxTurns { get; set; } = 50;
    public string WorkDir { get; set; } = "/workspace";
    public int ProactiveIntervalMinutes { get; set; } = 0;
    public string GroupListenMode { get; set; } = "mention";
    public int GroupDebounceSeconds { get; set; } = 15;

    /// <summary>
    /// Seconds <c>WarmupService</c> may spend pre-spawning the executor before it cancels (#357).
    /// Default <see cref="WarmupTimeout.DefaultSeconds"/> keeps cloud agents unchanged; local-model
    /// agents with cold starts near three minutes opt up per agent. Provision-time configuration:
    /// changing it requires <c>reprovision_agent</c>, not <c>restart_agent</c>. Validated on every
    /// write path via <see cref="WarmupTimeout.DescribeFault"/>; timeout stays non-fatal.
    /// </summary>
    public int WarmupTimeoutSeconds { get; set; } = WarmupTimeout.DefaultSeconds;
    public string ShortName { get; set; } = "";
    public bool ShowStats { get; set; } = true;
    public bool PrefixMessages { get; set; } = false;
    public FormattingMode FormattingMode { get; set; } = FormattingMode.PlainText;
    public bool SuppressToolMessages { get; set; } = false;
    public bool TelegramSendOnly { get; set; } = false;
    public string? Image { get; set; }

    /// <summary>
    /// The named provider credential profile this agent runs on (#817), or <c>null</c> for the
    /// provider's default credential. Never falls back to the default when set.
    /// </summary>
    public string? CredentialProfile { get; set; }
    public string? Effort { get; set; }
    public string? JsonSchema { get; set; }
    public string? AgentsJson { get; set; }
    public int? HostPort { get; set; }
    public bool AutoMemoryEnabled { get; set; } = true;
    /// <summary>
    /// Opts this agent into journaling its human Telegram conversations. Provisioning remains
    /// byte-identical while false; enabling it requires the journal signing key.
    /// </summary>
    public bool JournalEnabled { get; set; } = false;
    public bool JournalCrossChatEnabled { get; set; } = false;
    /// <summary>
    /// #670: lifts the bridge's owner and self-target schedule restrictions for this agent. Operator
    /// only (REST); it grants no tool and widens no namespace.
    /// </summary>
    public bool ManageAllSchedules { get; set; } = false;
    /// <summary>
    /// Lets a signed-in person chat with this agent from the dashboard and the app (#530). On by
    /// default, for new and existing agents; the owner turns it off per agent.
    /// </summary>
    /// <remarks>
    /// It takes effect only where the deployment can carry chat (<see cref="Services.ChatAgents.IsEffective"/>):
    /// provisioning writes the agent's <c>Conversations</c> section then and only then, and never
    /// refuses an agent over chat. The chat service refuses a conversation with an agent for which
    /// it is false.
    /// </remarks>
    public bool ChatEnabled { get; set; } = true;
    [MaxLength(30)]
    public string? CodexSandboxMode { get; set; }

    /// <summary>
    /// Name of the <see cref="Data.OutputStyle"/> row this agent runs with, or <c>null</c> for none.
    /// </summary>
    /// <remarks>
    /// <c>null</c> is the rollout switch and the rollback: an agent with no style is provisioned
    /// byte-for-byte as it was before styles existed — no <c>outputStyle</c> key in
    /// <c>settings.json</c>, no mount, no change to the assembled prompt. Deliberately NOT a
    /// foreign key: a name with no row must be reachable so provisioning can refuse it loudly
    /// rather than emit an unresolvable reference.
    /// </remarks>
    [MaxLength(100)]
    public string? OutputStyle { get; set; }

    /// <summary>
    /// Origin of a local inference server, stored canonical, or <c>null</c> (#340, #382). Set on a
    /// claude or codex agent, it runs that harness against the server — see <see cref="LocalModel"/>.
    /// <c>null</c> is the rollout switch and the rollback.
    /// </summary>
    /// <remarks>
    /// Stored in the <c>AnthropicBaseUrl</c> column (#382 renamed only this property): the rollback
    /// image reads the same column, and the agent-side key and API aliases keep the old name.
    /// </remarks>
    [MaxLength(500)]
    public string? LocalBaseUrl { get; set; }

    /// <summary>
    /// The local server's context size in tokens, or <c>null</c> (#367). Provisioning passes it to
    /// Claude CLI as <see cref="Fleet.Shared.ContextWindow.EnvVar"/> only when the agent is in local
    /// mode; a cloud agent ignores it. <c>null</c> keeps Claude CLI's own behaviour. Validated on
    /// every write path via <see cref="Fleet.Shared.ContextWindow.DescribeFault"/>; changing it
    /// requires <c>reprovision_agent</c>.
    /// </summary>
    public int? ContextWindow { get; set; }


    /// <summary>
    /// The one per-agent harness override (#460), or <c>null</c> for none: Codex <c>key = value</c>
    /// lines or Claude <c>--flag</c>/<c>!--flag</c>/<c>NAME=value</c> lines, merged over the mode
    /// defaults by <see cref="HarnessDefaults.Build"/>. Every write path validates it against the
    /// allowlist through <see cref="Helpers.AgentPatchHelpers.DescribeHarnessExtraFault"/>; claude and
    /// codex only. Stored verbatim (<see cref="Fleet.Shared.HarnessExtra.MaxChars"/> chars,
    /// <see cref="Fleet.Shared.HarnessExtra.MaxLines"/> lines at most). Changing it requires <c>reprovision_agent</c>.
    /// </summary>
    public string? HarnessExtra { get; set; }

    public List<AgentTool> Tools { get; set; } = [];
    public List<AgentProject> Projects { get; set; } = [];
    public List<AgentMcpEndpoint> McpEndpoints { get; set; } = [];
    public List<AgentInstruction> Instructions { get; set; } = [];
    public List<AgentEnvRef> EnvRefs { get; set; } = [];
    public List<AgentTelegramUser> TelegramUsers { get; set; } = [];
    public List<AgentTelegramGroup> TelegramGroups { get; set; } = [];
    public List<AgentNetwork> Networks { get; set; } = [];
    public List<AgentCredentialMount> CredentialMounts { get; set; } = [];

    // ── Container provisioning ────────────────────────────────────────────────

    /// <summary>
    /// When true, /var/run/docker.sock is bind-mounted into the container.
    /// Default false (safe-by-default). Only enable for agents that manage containers.
    /// </summary>
    public bool MountDockerSock { get; set; } = false;

    /// <summary>
    /// Set once when the first-provision welcome DM is dispatched. Acts as the primary
    /// idempotency gate — if non-null, the welcome is never re-sent on reprovision.
    /// </summary>
    public DateTime? WelcomeSentAt { get; set; }

    // ── Access-request flow ──────────────────────────────────────────────────

    /// <summary>
    /// When true, DMs from unknown users trigger an access request routed to
    /// the CTO agent (resolved from FLEET_CTO_AGENT at runtime). Default false (silent drop).
    /// </summary>
    public bool CanReceiveChatRequests { get; set; } = false;

    /// <summary>
    /// Optional reply sent to the requesting user when their access request is queued.
    /// Null → built-in default fallback in the agent.
    /// </summary>
    public string? RequestReceivedMessage { get; set; }
}

public class AgentNetwork
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public required string NetworkName { get; set; }

    public Agent Agent { get; set; } = null!;
}

public class AgentTelegramUser
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public long UserId { get; set; }

    public Agent Agent { get; set; } = null!;
}

public class AgentTelegramGroup
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public long GroupId { get; set; }

    public Agent Agent { get; set; } = null!;
}

public class AgentTool
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public required string ToolName { get; set; }
    public bool IsEnabled { get; set; } = true;

    public Agent Agent { get; set; } = null!;
}

public class AgentProject
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public required string ProjectName { get; set; }

    public Agent Agent { get; set; } = null!;
}

public class AgentMcpEndpoint
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public required string McpName { get; set; }
    public required string Url { get; set; }
    public required string TransportType { get; set; }

    /// <summary>
    /// The headers this endpoint is sent with, as a JSON array of <c>{ headerName, envRefName }</c>
    /// (#593): names only, never a value. Null is none. Read and written only through
    /// <see cref="Application.McpHeaderMappings"/>, which refuses a malformed value instead of
    /// reading it as none.
    /// </summary>
    public string? HeaderEnvRefsJson { get; set; }

    public Agent Agent { get; set; } = null!;
}

public class Instruction
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public int CurrentVersion { get; set; } = 1;
    public bool IsActive { get; set; } = true;

    public List<InstructionVersion> Versions { get; set; } = [];
    public List<AgentInstruction> AgentInstructions { get; set; } = [];
}

public class InstructionVersion
{
    public int Id { get; set; }
    public int InstructionId { get; set; }
    public int VersionNumber { get; set; }
    public required string Content { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
    public string? Reason { get; set; }

    public Instruction Instruction { get; set; } = null!;
}

public class AgentInstruction
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public int InstructionId { get; set; }
    public int LoadOrder { get; set; }

    public Agent Agent { get; set; } = null!;
    public Instruction Instruction { get; set; } = null!;
}

public class AgentEnvRef
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public required string EnvKeyName { get; set; }

    /// <summary>
    /// Lowercase hex SHA-256 of the placeholder the agent's container holds for this key, when the key
    /// has a <see cref="SecretBinding"/>. Minted on every provision and cleared on deprovision; null
    /// means no running container holds a placeholder for it. The placeholder itself is never stored.
    /// </summary>
    public string? PlaceholderSha256 { get; set; }

    public Agent Agent { get; set; } = null!;
}

// ─── Secret bindings ──────────────────────────────────────────────────────────

/// <summary>
/// A <c>.env</c> key that agents hold only as a placeholder. <c>fleet-secrets</c> swaps the placeholder
/// for the real value on a request to one of <see cref="Hosts"/>, in <see cref="HeaderName"/>, and
/// nowhere else. A key without a row here is delivered to the container as before.
/// </summary>
public class SecretBinding
{
    public int Id { get; set; }

    /// <summary>The <c>.env</c> key; agents reference it as an Env Ref.</summary>
    public required string EnvKeyName { get; set; }

    /// <summary><c>static</c>, <c>github_app</c> or <c>ssh_key</c> (<see cref="Fleet.Shared.SecretBindingRules"/>).</summary>
    public string Kind { get; set; } = Fleet.Shared.SecretBindingRules.KindStatic;

    /// <summary>
    /// Exact lowercase host names, comma-separated. For an SSH key, the <c>user@host</c> destinations
    /// it may sign for.
    /// </summary>
    public required string Hosts { get; set; }

    /// <summary>
    /// SSH key only: the host keys of the destinations, one <c>host keytype key</c> line each. Public
    /// keys, not secrets. Null for every other kind.
    /// </summary>
    public string? SshKnownHosts { get; set; }

    /// <summary>The one request header the secret may be injected into.</summary>
    public string HeaderName { get; set; } = Fleet.Shared.SecretBindingRules.DefaultHeader;

    /// <summary>
    /// Environment variable names that carry the placeholder in the container, comma-separated. Null
    /// means <see cref="EnvKeyName"/> itself.
    /// </summary>
    public string? ExposeAs { get; set; }

    /// <summary>GitHub App only: the <c>.env</c> key that holds the App id.</summary>
    public string? AppIdEnvKey { get; set; }

    /// <summary>
    /// False (the default): only the operator, through REST or the dashboard, may attach this key to an
    /// agent. True: the <c>manage_agent_env_refs</c> MCP tool may attach it too.
    /// </summary>
    public bool AgentAttachable { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public IReadOnlyList<string> HostList =>
        Hosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Empty for an SSH key: it is used through a socket and never exposed as a variable.</summary>
    public IReadOnlyList<string> ExposeAsList => Kind == Fleet.Shared.SecretBindingRules.KindSshKey
        ? []
        : string.IsNullOrWhiteSpace(ExposeAs)
            ? [EnvKeyName]
            : ExposeAs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Null unless this is an SSH key.</summary>
    public IReadOnlyList<string>? KnownHostList => Kind == Fleet.Shared.SecretBindingRules.KindSshKey
        ? (SshKnownHosts ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : null;
}

// ─── Project Contexts ─────────────────────────────────────────────────────────

// A project retains its original context identity, history and name-based agent assignments.
public class ProjectContext
{
    public string? Description { get; set; }
    public int Id { get; set; }
    public required string Name { get; set; }
    public int CurrentVersion { get; set; } = 1;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public List<ProjectContextVersion> Versions { get; set; } = [];
}

public class ProjectContextVersion
{
    public int Id { get; set; }
    public int ProjectContextId { get; set; }
    public int VersionNumber { get; set; }
    public required string Content { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
    public string? Reason { get; set; }

    public ProjectContext ProjectContext { get; set; } = null!;
}

// ─── Repositories ─────────────────────────────────────────────────────────────

/// <summary>Projects and locally registered repositories have a many-to-many relationship.</summary>
public class ProjectRepository
{
    public int ProjectId { get; set; }
    public int RepositoryId { get; set; }
    public ProjectContext Project { get; set; } = null!;
    public Repository Repository { get; set; } = null!;
}

public class Repository
{
    // Verified installation identity for project-based GitHub access. Manual entries leave these null.
    public long? GitHubAppId { get; set; }
    public long? GitHubInstallationId { get; set; }
    public long? GitHubRepositoryId { get; set; }

    public void ChangeFullName(string fullName)
    {
        if (!FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase))
            GitHubAppId = GitHubInstallationId = GitHubRepositoryId = null;
        FullName = fullName;
    }

    public int Id { get; set; }

    /// <summary>Short name used as a key (e.g. "fleet").</summary>
    public required string Name { get; set; }

    /// <summary>Full GitHub org/repo string (e.g. "your-org/your-repo").</summary>
    public required string FullName { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

// ─── Universal Workflow Engine ────────────────────────────────────────────────

/// <summary>
/// A workflow definition stored in the DB and interpreted by the universal workflow engine.
/// Replaces (or co-exists with) a statically-compiled C# workflow class.
/// </summary>
public class WorkflowDefinition
{
    public int Id { get; set; }

    /// <summary>Temporal workflow type name (e.g. "TaskDelegationWorkflow").</summary>
    public required string Name { get; set; }

    public required string Namespace { get; set; }
    public required string TaskQueue { get; set; }
    public string? Description { get; set; }

    /// <summary>JSON step tree (root StepDefinition). Stored as MySQL JSON column.</summary>
    [System.ComponentModel.DataAnnotations.Schema.Column(TypeName = "json")]
    public required string Definition { get; set; }

    public int Version { get; set; } = 1;
    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }

    public List<WorkflowDefinitionVersion> Versions { get; set; } = [];
}

/// <summary>Version history for a workflow definition (enables rollback).</summary>
public class WorkflowDefinitionVersion
{
    public int Id { get; set; }
    public int WorkflowDefinitionId { get; set; }
    public int Version { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.Column(TypeName = "json")]
    public required string Definition { get; set; }

    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }

    public WorkflowDefinition WorkflowDefinition { get; set; } = null!;
}

// ─── Credential Files ─────────────────────────────────────────────────────────

public class CredentialFile
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string Type { get; set; } = "generic"; // "ssh-private-key" | "certificate" | "generic"
    public required string FileName { get; set; }  // actual filename on disk
    public required string FilePath { get; set; }  // absolute path
    public long SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public List<AgentCredentialMount> Mounts { get; set; } = [];
}

public class AgentCredentialMount
{
    public int Id { get; set; }
    public int AgentId { get; set; }
    public int CredentialFileId { get; set; }
    public required string MountPath { get; set; }   // e.g. /workspace/.ssh/server.key
    public string Mode { get; set; } = "ro";          // "ro" | "rw"

    public Agent Agent { get; set; } = null!;
    public CredentialFile CredentialFile { get; set; } = null!;
}




// ─── Agent Project Access (memory ACL) ───────────────────────────────────────

/// <summary>
/// Maps an agent to the memory projects it is allowed to read.
/// A row with Project = "*" grants wildcard access (all projects).
/// Agent names and project names are stored lowercase, whitespace-trimmed.
/// </summary>
public class AgentProjectAccess
{
    public required string AgentName { get; set; }
    public required string Project { get; set; }

    /// <summary>
    /// Provenance of this grant. <see cref="AgentProjectAccessSource.Assignment"/> rows are owned by
    /// the project-assignment hook and are the only rows it may remove;
    /// <see cref="AgentProjectAccessSource.Manual"/> rows were created by an operator and survive
    /// unassignment. See <see cref="Services.AgentProjectAccessSync"/>.
    /// </summary>
    public string Source { get; set; } = AgentProjectAccessSource.Manual;
}

/// <summary>Valid values for <see cref="AgentProjectAccess.Source"/>.</summary>
public static class AgentProjectAccessSource
{
    /// <summary>Written and removed by the project-assignment hook.</summary>
    public const string Assignment = "assignment";

    /// <summary>Created by an operator; never removed by the assignment hook.</summary>
    public const string Manual = "manual";
}

// ─── Output Styles ────────────────────────────────────────────────────────────

/// <summary>
/// A named Claude Code output style, stored once and rendered per provider.
/// </summary>
/// <remarks>
/// <para>
/// Tone and register carried in the appended system prompt lose to Claude Code's own
/// <c>Tone and style</c> and <c>Text output</c> guidance, because the model picks arbitrarily
/// between two rules that contradict. An output style is re-asserted during the conversation,
/// near the point of generation, which is why the identical text wins from here and loses from
/// there.
/// </para>
/// <para>
/// Styles are a Claude Code feature, so this row is the single source for every provider:
/// claude resolves it as a style file, codex and gemini get the same text inlined into their
/// prompt. A style that applied to one provider and vanished for the others would be worse than
/// no style at all.
/// </para>
/// </remarks>
public class OutputStyle
{
    /// <summary>Style name — the value an agent's <see cref="Agent.OutputStyle"/> holds.</summary>
    [MaxLength(100)]
    public required string Name { get; set; }

    /// <summary>
    /// The full style file, YAML frontmatter included. Written verbatim for claude; the
    /// frontmatter is stripped before the body is inlined for the other providers.
    /// </summary>
    public required string Body { get; set; }

    /// <summary>One line describing what the style is for. Operator-facing only.</summary>
    [MaxLength(500)]
    public string? Description { get; set; }
}

// ─── Epic Grants (#436) ───────────────────────────────────────────────────────

// ─── Credentials Audit ────────────────────────────────────────────────────────

/// <summary>
/// Audit trail for credential saves. Records which key changed and when.
/// The value itself is NEVER stored — audit rows record only the fact of a change.
/// </summary>
public class CredentialsAudit
{
    public long Id { get; set; }

    [MaxLength(255)]
    public required string KeyName { get; set; }

    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;

    [MaxLength(255)]
    public string Actor { get; set; } = "CEO";
}

/// <summary>
/// A phone registered for push notifications: the iOS app's control-plane connection on one device.
/// </summary>
/// <remarks>
/// <see cref="DeviceId"/> is chosen by the app and stable for one install, so a token that changes
/// replaces the old one instead of piling up beside it. <see cref="Token"/> is Apple's device token.
/// It is not a credential on its own — it is useless without the team's signing key — but it is
/// never returned by an endpoint or written to a log either.
/// </remarks>
public class PushDevice
{
    public int Id { get; set; }
    public required string DeviceId { get; set; }
    /// <summary>Server-derived sign-in device. Null only for legacy service registrations.</summary>
    public string? AuthDeviceId { get; set; }
    public required string Token { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A person who can sign in. See <see cref="Fleet.Orchestrator.Auth.UserRecord"/>.</summary>
public class AuthUser
{
    public required string UserId { get; set; }
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = Auth.UserRole.Owner;
    public long? TelegramUserId { get; set; }

    /// <summary>What the owner wrote about this person for the agents (#891). Never shown to a member.</summary>
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>An agent a member user is allowed to chat with.</summary>
public class AuthUserAgent
{
    public required string UserId { get; set; }
    public AuthUser? User { get; set; }
    public required string AgentName { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// A signed-in browser or an enrolled app. See <see cref="Fleet.Orchestrator.Auth.DeviceRecord"/>.
/// </summary>
/// <remarks>
/// <see cref="SecretHash"/> is a salted Argon2id hash, never a secret. No endpoint returns it and
/// nothing logs it.
/// </remarks>
public class AuthDevice
{
    public required string DeviceId { get; set; }
    public required string UserId { get; set; }
    public AuthUser? User { get; set; }

    /// <summary><c>app</c> or <c>browser</c>.</summary>
    public required string Kind { get; set; }
    public string Name { get; set; } = "";
    public string SecretHash { get; set; } = "";
    public string? EnrollmentId { get; set; }
    public DateTime RegisteredAt { get; set; }
    public DateTime? FirstTokenMintedAt { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>A one-time enrollment code, stored as a hash. See <see cref="Fleet.Orchestrator.Auth.EnrollmentRecord"/>.</summary>
public class AuthEnrollment
{
    public required string EnrollmentId { get; set; }
    public required string CodeHash { get; set; }
    public required string UserId { get; set; }
    public string DeviceName { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public DateTime? ConsumedAt { get; set; }
    public string? DeviceId { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>An access or session token, stored as a hash. See <see cref="Fleet.Orchestrator.Auth.TokenRecord"/>.</summary>
public class AuthToken
{
    public required string TokenId { get; set; }
    public required string TokenHash { get; set; }
    public required string DeviceId { get; set; }

    /// <summary><c>access</c> or <c>session</c>.</summary>
    public required string Kind { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>
/// One card of the owner's activity feed (#876): an agent turn or a workflow run. Written only by
/// <see cref="Fleet.Orchestrator.Services.ActivityFeedService"/>, and deleted 14 days after it ended.
/// </summary>
public class ActivityItem
{
    /// <summary>Also the feed's cursor: a newer card always has a higher id.</summary>
    public long Id { get; set; }

    /// <summary><c>turn:{cardId}</c> or <c>run:{namespace}:{runId}</c>. Unique, so nothing is recorded twice.</summary>
    public required string ItemKey { get; set; }

    /// <summary><c>turn</c> or <c>run</c>.</summary>
    public required string Kind { get; set; }

    /// <summary>One of <see cref="AgentActivityOrigin"/>.</summary>
    public required string Origin { get; set; }

    /// <summary>The agent whose turn it is. Null for a run.</summary>
    public string? Agent { get; set; }
    public string? Sender { get; set; }
    public string? Title { get; set; }

    /// <summary>One of <see cref="ActivityStatus"/>.</summary>
    public required string Status { get; set; }

    /// <summary>The latest tool's name or the run's phase. Never a message's text.</summary>
    public string? LastStep { get; set; }

    /// <summary>How many steps there were, stored or not.</summary>
    public int StepCount { get; set; }

    /// <summary>One more on every change, so a client can tell the newer of two copies.</summary>
    public int Rev { get; set; }

    // The workflow run: a run's own, or the one a turn was delegated by.
    public string? Namespace { get; set; }
    public string? WorkflowId { get; set; }
    public string? RunId { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>Null while the card is open.</summary>
    public DateTime? EndedAt { get; set; }

    public List<ActivityStep> Steps { get; set; } = [];
}

/// <summary>One step of an <see cref="ActivityItem"/>. Goes with its card.</summary>
public class ActivityStep
{
    public long ItemId { get; set; }
    public ActivityItem? Item { get; set; }
    public int Seq { get; set; }

    /// <summary><c>request</c>, <c>tool</c>, <c>message</c>, <c>notice</c>, <c>phase</c> or <c>result</c>.</summary>
    public required string Kind { get; set; }
    public required string Text { get; set; }
    public bool Truncated { get; set; }
    public DateTime At { get; set; }
}
