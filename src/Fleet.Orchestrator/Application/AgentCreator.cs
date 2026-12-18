using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Helpers;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Application;

/// <summary>A new agent. Only <see cref="Name"/>, <see cref="Role"/> and <see cref="Model"/> are required.</summary>
public sealed record NewAgent
{
    public string? Name { get; init; }
    public string? Role { get; init; }
    public string? Model { get; init; }
    public string? DisplayName { get; init; }
    public string? ContainerName { get; init; }
    public int? MemoryLimitMb { get; init; }
    public bool? IsEnabled { get; init; }
    public string? Image { get; init; }
    public string? PermissionMode { get; init; }
    public int? MaxTurns { get; init; }
    public string? WorkDir { get; init; }
    public int? ProactiveIntervalMinutes { get; init; }
    public string? GroupListenMode { get; init; }
    public int? GroupDebounceSeconds { get; init; }
    public int? WarmupTimeoutSeconds { get; init; }
    public string? ShortName { get; init; }
    public bool? ShowStats { get; init; }
    public bool? PrefixMessages { get; init; }
    public byte? FormattingMode { get; init; }
    public bool? SuppressToolMessages { get; init; }
    public bool? TelegramSendOnly { get; init; }
    /// <summary>#808: operator only when true; omitted or false leaves it off.</summary>
    public bool? AllowWorkflowWrite { get; init; }
    public string? Effort { get; init; }
    public string? JsonSchema { get; init; }
    public string? AgentsJson { get; init; }
    public bool? AutoMemoryEnabled { get; init; }
    public string? Provider { get; init; }
    public string? CodexSandboxMode { get; init; }
    public bool? MountDockerSock { get; init; }
    public string? LocalBaseUrl { get; init; }
    public int? ContextWindow { get; init; }
    public string? HarnessExtra { get; init; }
    public IReadOnlyList<InstructionAssignment>? Instructions { get; init; }
    public IReadOnlyList<string>? Tools { get; init; }
    public IReadOnlyList<string>? Projects { get; init; }
    public IReadOnlyList<McpEndpointSpec>? McpEndpoints { get; init; }
    public IReadOnlyList<string>? Networks { get; init; }
    public IReadOnlyList<string>? EnvRefs { get; init; }
    public IReadOnlyList<long>? TelegramUsers { get; init; }
    public IReadOnlyList<long>? TelegramGroups { get; init; }

    /// <summary>Create the container too. The dashboard does; <c>create_agent</c> leaves it to <c>provision_agent</c>.</summary>
    public bool Provision { get; init; }
}

/// <summary>A stored new agent, and what happened when its container was asked for.</summary>
public sealed record AgentCreated(
    string Name,
    string Role,
    string Model,
    string ContainerName,
    int MemoryLimitMb,
    int HostPort,
    IReadOnlyList<string> Networks,
    IReadOnlyList<string> EnvRefs,
    bool ProvisionRequested,
    string? ProvisionFailure);

/// <summary>
/// The one implementation of "create an agent". <c>POST /api/agents</c> and <c>create_agent</c> are
/// adapters over it.
/// </summary>
/// <remarks>
/// Every refusal happens before anything is written. The agent row and its related rows are saved
/// in one <c>SaveChanges</c>: there is no window in which an agent exists without its network, its
/// bot-token reference or its owner on the allowlist.
/// </remarks>
public sealed class AgentCreator(
    IServiceScopeFactory scopes,
    ITelegramSetup telegram,
    IAclChangeNotifier aclNotifier,
    IConfigWriter configWriter,
    AgentRegistry registry,
    ContainerProvisioningService provisioning,
    TemporalClientRegistry temporal,
    IConfiguration configuration,
    AgentHostPorts hostPorts,
    ILogger<AgentCreator> logger)
{
    /// <summary>The bot-token reference an agent gets when the caller names none; without one its transport never starts.</summary>
    public const string DefaultBotTokenRef = "TELEGRAM_NOTIFIER_BOT_TOKEN";

    public async Task<WriteOutcome<AgentCreated>> CreateAsync(
        NewAgent request, WriteCaller caller, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        if (db is null) return WriteFaults.NoDatabase;

        if (string.IsNullOrWhiteSpace(request.Name))
            return WriteFaults.Invalid("name_required", caller.Name("name is required", "agent_name is required."));
        if (string.IsNullOrWhiteSpace(request.Model))
            return WriteFaults.Invalid("model_required", caller.Name("model is required", "model is required."));
        if (string.IsNullOrWhiteSpace(request.Role))
            return WriteFaults.Invalid("role_required", caller.Name("role is required", "role is required."));

        // PV1 (#386): refused before anything is written. Omitted or "" stays claude.
        if (AgentProviders.DescribeFault(request.Provider) is { } providerFault)
            return WriteFaults.Invalid("provider_invalid", providerFault);

        // #808: no agent creates another with workflow write.
        if (request.AllowWorkflowWrite == true && caller.Authority != WriteAuthority.Operator)
            return WriteFaults.Invalid("operator_only", AgentPatchHelpers.WorkflowWriteOperatorOnly);

        var name = request.Name.Trim().ToLowerInvariant();
        var role = request.Role.Trim();
        var model = request.Model.Trim();

        // The local server URL and context window are checked like an update, before the row is written.
        var agent = new Agent
        {
            Name = name,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? name : request.DisplayName.Trim(),
            Role = role,
            Model = model,
            ContainerName = string.IsNullOrWhiteSpace(request.ContainerName) ? $"fleet-{name}" : request.ContainerName.Trim(),
            MemoryLimitMb = request.MemoryLimitMb ?? 4096,
            IsEnabled = request.IsEnabled ?? true,
            Image = string.IsNullOrEmpty(request.Image) ? null : request.Image,
            PermissionMode = request.PermissionMode ?? "acceptEdits",
            MaxTurns = request.MaxTurns ?? 50,
            WorkDir = request.WorkDir ?? "/workspace",
            ProactiveIntervalMinutes = request.ProactiveIntervalMinutes ?? 0,
            GroupListenMode = request.GroupListenMode ?? "mention",
            GroupDebounceSeconds = request.GroupDebounceSeconds ?? 15,
            WarmupTimeoutSeconds = request.WarmupTimeoutSeconds ?? WarmupTimeout.DefaultSeconds,
            ShortName = string.IsNullOrWhiteSpace(request.ShortName) ? name : request.ShortName.Trim(),
            ShowStats = request.ShowStats ?? true,
            PrefixMessages = request.PrefixMessages ?? false,
            FormattingMode = (FormattingMode)(request.FormattingMode ?? 0),
            SuppressToolMessages = request.SuppressToolMessages ?? false,
            TelegramSendOnly = request.TelegramSendOnly ?? false,
            AllowWorkflowWrite = request.AllowWorkflowWrite ?? false,
            Effort = string.IsNullOrEmpty(request.Effort) ? null : request.Effort,
            JsonSchema = string.IsNullOrEmpty(request.JsonSchema) ? null : request.JsonSchema,
            AgentsJson = string.IsNullOrEmpty(request.AgentsJson) ? null : request.AgentsJson,
            AutoMemoryEnabled = request.AutoMemoryEnabled ?? true,
            Provider = request.Provider ?? "claude",
            CodexSandboxMode = string.IsNullOrEmpty(request.CodexSandboxMode) ? null : request.CodexSandboxMode,
            MountDockerSock = request.MountDockerSock ?? false,
            HarnessExtra = string.IsNullOrEmpty(request.HarnessExtra) ? null : request.HarnessExtra,
        };
        if (AgentPatchHelpers.ApplyLocalModelOnCreate(agent, request.LocalBaseUrl, request.ContextWindow) is { } localModelFault)
            return WriteFaults.Invalid("local_model_invalid", localModelFault);
        // #460: the same allowlist as an update, against the new agent's provider and mode.
        if (AgentPatchHelpers.DescribeHarnessExtraFault(agent) is { } harnessExtraFault)
            return WriteFaults.Invalid("harness_extra_invalid", harnessExtraFault.Message, harnessExtraFault);

        // Agents need at least one interactive channel: Telegram or first-party web chat (Fleet.Comms).
        var chatAvailable = scope.ServiceProvider.GetService<JournalTokenService>() is { } journalTokens
            && ChatAgents.IsAvailable(journalTokens);
        if (!telegram.IsConfigured && !chatAvailable)
            return WriteFaults.Conflict("telegram_not_configured",
                "Cannot provision agent: Telegram bot token is not configured. Configure Telegram first using the setup banner.");

        // From here to the commit below, one create at a time, and no other writer of a host port
        // (AgentHostPorts). Everything this create decides from the agents already stored (the
        // first-agent rule, the name, the port) is decided and saved before another create or a
        // host_port update reads them: two creates never take the same port, and a second create
        // of one name is refused here, not by the database.
        using var hostPortGate = await hostPorts.EnterAsync(ct);
        using var membershipGate = await AgentProjectAccessSync.EnterAsync(name, ct);

        // First agent must be a co-cto — specialists are provisioned by it on demand.
        var isFirstAgent = !await db.Agents.AnyAsync(ct);
        var isCoCto = string.Equals(role, "co-cto", StringComparison.OrdinalIgnoreCase);
        if (isFirstAgent && !isCoCto)
            return WriteFaults.Conflict("cto_required_first", "Your first agent must be a co-cto.");

        if (await db.Agents.AnyAsync(a => a.Name == name, ct))
            return WriteFaults.Conflict("agent_exists",
                caller.Name($"Agent '{name}' already exists", $"Agent '{name}' already exists in DB."));

        if (request.WarmupTimeoutSeconds is { } warmup && WarmupTimeout.DescribeFault(warmup) is { } warmupFault)
            return WriteFaults.Invalid("warmup_timeout_invalid", warmupFault);

        // A host port no other agent uses. An agent without a stored port answers on 8080 + its id
        // (ContainerProvisioningService.GetEffectiveHostPort), so the highest port in use is taken
        // over both kinds, and the new agent's port is stored: it never depends on an id it does
        // not have yet. Read under the gate, which is held until this agent is committed.
        agent.HostPort = await AgentHostPorts.NextFreeAsync(db, ct);

        foreach (var tool in Clean(request.Tools))
            agent.Tools.Add(new AgentTool { ToolName = tool, IsEnabled = true });

        var projects = Clean(request.Projects);
        foreach (var project in projects)
            agent.Projects.Add(new AgentProject { ProjectName = project });

        // #593: a new endpoint maps only Env Refs this request itself supplies; never the default bot
        // token added below, a global key or another agent's reference.
        var suppliedRefs = Clean(request.EnvRefs);
        // The key that signs agent identities is attached by nobody, the operator's create included.
        if (suppliedRefs.FirstOrDefault(ContainerSpecBuilder.IsNeverDelivered) is { } reserved)
            return WriteFaults.Invalid("env_ref_reserved",
                $"Env ref '{reserved}' {ContainerSpecBuilder.ReservedReason(reserved)} and is never given to an agent. Nothing was changed.");
        foreach (var endpoint in (request.McpEndpoints ?? []).DistinctBy(e => e.McpName, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<McpHeaderEnvRef?> mappings = endpoint.HeaderEnvRefs ?? [];
            if (McpHeaderMappings.Check(endpoint.McpName, endpoint.Url, endpoint.TransportType, agent.Provider, mappings, [], suppliedRefs) is { } mappingFault)
                return mappingFault;
            agent.McpEndpoints.Add(new AgentMcpEndpoint
            {
                McpName = endpoint.McpName, Url = endpoint.Url, TransportType = endpoint.TransportType,
                HeaderEnvRefsJson = McpHeaderMappings.Serialize([.. mappings.Select(m => m!)]),
            });
        }

        // Every agent needs the fleet network to reach RabbitMQ, fleet-memory and the other fleet
        // services, so an agent created without one gets the default (Provisioning:DefaultNetwork).
        var networks = Clean(request.Networks);
        if (networks.Count == 0)
            networks.Add(ProvisioningOptions.From(configuration).DefaultNetwork);
        foreach (var network in networks)
            agent.Networks.Add(new AgentNetwork { NetworkName = network });

        // When Telegram is configured, seed the default notifier bot token ref if the caller named
        // no *_BOT_TOKEN-shaped key so the Telegram transport starts. On chat-only deployments
        // without Telegram, omit it so AgentTransport stays cleanly unconfigured.
        var envRefs = Clean(request.EnvRefs);
        if (telegram.IsConfigured
            && !envRefs.Any(k => k.StartsWith("TELEGRAM_", StringComparison.OrdinalIgnoreCase)
                              && k.EndsWith("_BOT_TOKEN", StringComparison.OrdinalIgnoreCase)))
            envRefs.Add(DefaultBotTokenRef);
        foreach (var key in envRefs)
            agent.EnvRefs.Add(new AgentEnvRef { EnvKeyName = key });

        // The owner is on every allowlist from the start.
        var users = new HashSet<long>(request.TelegramUsers ?? []);
        if (telegram.OwnerUserId is { } ownerId) users.Add(ownerId);
        foreach (var user in users)
            agent.TelegramUsers.Add(new AgentTelegramUser { UserId = user });

        foreach (var group in (request.TelegramGroups ?? []).Distinct())
            agent.TelegramGroups.Add(new AgentTelegramGroup { GroupId = group });

        if (request.Instructions is { Count: > 0 } assignments)
        {
            if (assignments.Any(i => string.IsNullOrWhiteSpace(i.InstructionName)))
                return WriteFaults.Invalid("instruction_name_required", "Instruction names are required.");

            var names = assignments.Select(i => i.InstructionName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var instructions = await db.Instructions.Where(i => names.Contains(i.Name)).ToListAsync(ct);
            foreach (var assignment in assignments.DistinctBy(i => i.InstructionName, StringComparer.OrdinalIgnoreCase))
            {
                var instruction = instructions.FirstOrDefault(i =>
                    i.Name.Equals(assignment.InstructionName, StringComparison.OrdinalIgnoreCase));
                if (instruction is null)
                    return WriteFaults.Invalid("instruction_not_found", $"Instruction not found: {assignment.InstructionName}");

                agent.Instructions.Add(new AgentInstruction
                {
                    InstructionId = instruction.Id, LoadOrder = assignment.LoadOrder,
                });
            }
        }

        // A co-cto created while no other exists becomes the fleet's CTO agent.
        var isFirstCoCto = isCoCto && !await db.Agents.AnyAsync(a => a.Role.ToLower() == "co-cto", ct);

        // The last refusal, and the only one that changes anything: a deleted agent's workspace
        // stays on disk, and a new agent given the same container name takes it over, session file
        // included. The file goes before the row exists, so no provision of this agent, now or
        // later through provision_agent, can resume the deleted agent's conversation. If it
        // cannot be removed, the agent is not created.
        if (await DescribeInheritedSessionFaultAsync(db, agent, ct) is { } sessionFault)
            return WriteFaults.Failed(SessionFileRemoval.FaultCode, sessionFault);

        db.Agents.Add(agent);
        var grantsChanged = await AgentProjectAccessSync.StageAssignmentsAsync(db, agent.Name, projects, ct);
        await db.SaveChangesAsync(ct);
        membershipGate.Dispose();
        hostPortGate.Dispose();

        if (grantsChanged) await aclNotifier.PublishAclChangedAsync(ct);

        // Visible in GET /api/agents and list_agents before provisioning or a first heartbeat.
        registry.PreloadFromDbConfig(agent);

        // FLEET_CTO_AGENT goes to .env and config.changed is broadcast, so peers (fleet-bridge,
        // fleet-temporal-bridge) route to the new CTO without a restart.
        if (isFirstCoCto)
        {
            try
            {
                await configWriter.PutValuesAsync(new Dictionary<string, string> { ["FLEET_CTO_AGENT"] = name }, CancellationToken.None);
                logger.LogInformation("FLEET_CTO_AGENT set to '{Agent}' and config.changed broadcast", name);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not write FLEET_CTO_AGENT for new co-cto agent '{Agent}'", name);
            }
        }

        string? provisionFailure = null;
        if (request.Provision)
        {
            var result = await provisioning.ProvisionAsync(name);
            if (!result.Success)
                provisionFailure = result.Message;
            else if (isCoCto)
                await SendWelcomeAsync(db, agent);
        }

        return WriteOutcome<AgentCreated>.Ok(new AgentCreated(
            name, role, model, agent.ContainerName, agent.MemoryLimitMb, agent.HostPort!.Value,
            networks, envRefs, request.Provision, provisionFailure));
    }

    /// <summary>
    /// Removes the session file left in the workspace <paramref name="agent"/> is about to take
    /// over, and returns the fault when it is there and cannot be removed.
    /// </summary>
    /// <remarks>
    /// Here and not in <c>ProvisionAsync</c>: a provision cannot tell a new agent's first container
    /// from <c>provision_agent</c> after <c>deprovision_agent</c>, which must keep the session. A
    /// workspace another stored agent uses (the same container name) is that agent's, not a deleted
    /// one's, and is left alone. Without a base directory there is no workspace to look in, and no
    /// provision either.
    /// </remarks>
    private async Task<string?> DescribeInheritedSessionFaultAsync(OrchestratorDbContext db, Agent agent, CancellationToken ct)
    {
        if (ProvisioningOptions.From(configuration).BaseDir is not { } baseDir || string.IsNullOrWhiteSpace(baseDir))
            return null;
        if (await db.Agents.AnyAsync(a => a.ContainerName == agent.ContainerName, ct))
            return null;

        return SessionFileRemoval.Remove(agent, baseDir, logger) is { } fault
            ? $"{fault} Agent '{agent.Name}' was not created: that file is the session a deleted agent left in this workspace, "
              + "and the new agent would resume it. Remove the file under the fleet base directory and create the agent again."
            : null;
    }

    /// <summary>
    /// The welcome DM: a fire-and-forget workflow, so nothing waits for its result. The 15 s delay
    /// gives the agent process time to start consuming RabbitMQ.
    /// </summary>
    private async Task SendWelcomeAsync(OrchestratorDbContext db, Agent agent)
    {
        var ownerId = telegram.OwnerUserId;
        if (!await WelcomeDmHelper.ShouldTriggerAsync(agent, true, ownerId,
                () => telegram.IsServiceRunningAsync(CancellationToken.None)))
        {
            if (agent.WelcomeSentAt is null)
            {
                if (!telegram.IsConfigured)
                    logger.LogDebug("Welcome DM skipped: Telegram is not configured.");
                else if (ownerId is null)
                    logger.LogWarning("Welcome DM skipped: CEO Telegram user ID not configured.");
                else
                    logger.LogWarning("Welcome DM skipped: fleet-telegram is not running (phleet enable telegram, then phleet up).");
            }
            return;
        }

        var welcomeInput = JsonSerializer.Serialize(new
        {
            TargetAgent = agent.Name,
            TaskDescription = WelcomeDmHelper.BuildWelcomeDirective(agent.Name, ownerId!.Value),
            TimeoutMinutes = 1,
        });
        var workflowId = $"welcome-{agent.Id}";
        await WelcomeDmHelper.TriggerAsync(
            agent,
            saveWelcomeSentAt: async () => await db.SaveChangesAsync(CancellationToken.None),
            startWorkflow: async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(15));
                await temporal.StartWorkflowAsync("FireAndForgetTaskWorkflow", workflowId, "fleet", "fleet", welcomeInput);
            },
            logger);
    }

    private static List<string> Clean(IEnumerable<string>? names) =>
        (names ?? []).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
