using System.Text.Json;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// The contents of the files a provision writes for an agent: <c>appsettings.json</c>,
/// <c>.mcp.json</c> and <c>settings.json</c>, with the rules they share. Pure: an agent row in, text
/// out, so every one of them is tested without Docker or a database.
/// </summary>
internal static class AgentConfigFiles
{
    internal const string JournalMcpServerName = "fleet-comms-journal";
    internal const string JournalFilesServerName = "fleet-journal-files";
    internal const string JournalFilesGrant = "mcp__fleet-journal-files__fetch_attachment";
    internal static bool HasFilesGrant(Agent agent) => agent.Tools.Any(t => t.IsEnabled && string.Equals(t.ToolName, JournalFilesGrant, StringComparison.OrdinalIgnoreCase));

    internal const string LocalMediaServerName = "local-media";
    internal const string LocalMediaGrant = "mcp__local-media__send_media";
    internal const string LocalMediaEndpointFault = "local_media_endpoint_reserved";
    internal static bool IsLocalMediaEndpoint(string name) =>
        string.Equals(name, LocalMediaServerName, StringComparison.OrdinalIgnoreCase);
    internal static bool HasLocalMediaGrant(Agent agent) => agent.Tools.Any(t => t.IsEnabled && IsLocalMediaGrant(t.ToolName));
    private static bool IsLocalMediaGrant(string name) =>
        string.Equals(name, LocalMediaGrant, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Header support is a property of the pinned provider CLI, not something provisioning probes
    /// at runtime. Flip a false value only with a pinned-CLI tools/list transcript in the PR.
    /// A provider that is not listed sends none. Gemini is the Antigravity CLI (<c>agy</c>), which
    /// sends an endpoint's configured headers on every MCP request.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, bool> McpHeaderSupport =
        new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] = true,
            ["codex"] = true,
            ["gemini"] = true,
        };

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>
    /// Whether this agent resolves its style as a Claude Code style FILE, as opposed to having the
    /// same text inlined into its prompt.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Output styles are a Claude Code feature: only a claude agent has anything that reads the
    /// file or the <c>settings.json</c> key. Codex and gemini carry the identical text in
    /// <c>Agent.OutputStyleBody</c> instead — see <see cref="GenerateAppsettingsJson"/>. The split
    /// is here, in one predicate, so no path can give a provider the file and forget the prompt.
    /// </para>
    /// <para>
    /// A claude agent in local-model mode takes the inlined path too (#365). Claude Code
    /// re-asserts an active style by appending a system-role message every turn, and a local
    /// server that folds every system message into the top block then changes the prompt prefix
    /// on every turn, so its KV cache never matches and each message re-prefills the whole prompt.
    /// </para>
    /// </remarks>
    internal static bool HasStyleFile(Agent agent) =>
        !string.IsNullOrWhiteSpace(agent.OutputStyle) &&
        string.Equals(agent.Provider, "claude", StringComparison.OrdinalIgnoreCase) &&
        !ClaudeLocalModel.IsEnabled(agent.Provider, agent.LocalBaseUrl);

    /// <summary>
    /// The agent's assigned instructions in load order, with the tiebreak applied.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ <b>One definition, used by both generators.</b> The files under <c>.generated/roles/</c>
    /// and the <c>InstructionOrder</c> list in <c>appsettings.json</c> describe the same set, and
    /// the agent inlines the files in the order that list gives. Two sort expressions would be two
    /// answers to one question, and the disagreement would surface as an instruction that is on
    /// disk and never assembled — which is the defect #309 exists to close.
    /// </para>
    /// <para>
    /// <c>LoadOrder</c> is not unique, so it is not a total order on its own. The name is the
    /// tiebreak, ordinal, so two instructions sharing a load order have a defined position rather
    /// than whatever the database happened to return.
    /// </para>
    /// </remarks>
    internal static List<AgentInstruction> OrderedInstructions(Agent agent) =>
        agent.Instructions
            .OrderBy(ai => ai.LoadOrder)
            .ThenBy(ai => ai.Instruction.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The <c>roles/</c> subdirectory an instruction is written to.
    /// </summary>
    /// <remarks>
    /// The <c>base</c> → <c>_base</c> rename lives here and nowhere else. The agent is handed the
    /// resulting directory names rather than the instruction names, so it never has to re-implement
    /// this mapping — a second copy of it is a second thing that can drift.
    /// </remarks>
    internal static string InstructionDirectoryName(string instructionName) =>
        instructionName == "base" ? "_base" : instructionName;

    /// <summary>The generated <c>Agent.AllowedTools</c> list, which the agent reads as its own.</summary>
    internal static List<string> AllowedToolsFor(Agent agent, string ctoAgentName)
    {
        var tools = agent.Tools.Where(t => t.IsEnabled).OrderBy(t => t.ToolName)
            .Select(t => JournalGrants.IsSendGrant(t.ToolName) ? JournalGrants.SendGrant : string.Equals(t.ToolName, JournalFilesGrant, StringComparison.OrdinalIgnoreCase) ? JournalFilesGrant : IsLocalMediaGrant(t.ToolName) ? LocalMediaGrant : t.ToolName).ToList();

        // Codex derives config.toml enabled_tools from AllowedTools (entrypoint.sh). Auto-grant
        // the same baseline tools that GenerateSettingsJson grants for claude/gemini, but only
        // for codex: other providers do not read AllowedTools this way.
        if (string.Equals(agent.Provider, "codex", StringComparison.OrdinalIgnoreCase))
        {
            if (!tools.Contains("mcp__fleet-memory__memory_get", StringComparer.OrdinalIgnoreCase))
                tools.Add("mcp__fleet-memory__memory_get");

            if (!string.IsNullOrWhiteSpace(ctoAgentName) &&
                !string.Equals(agent.Name, ctoAgentName, StringComparison.OrdinalIgnoreCase) &&
                !tools.Contains("mcp__fleet-temporal__notify_cto", StringComparer.OrdinalIgnoreCase))
            {
                tools.Add("mcp__fleet-temporal__notify_cto");
            }

            tools.Sort(StringComparer.OrdinalIgnoreCase);
        }

        return tools;
    }

    /// <summary>
    /// The <see cref="HarnessDefaults.Build"/> input for a claude or codex agent (#460): the values the
    /// agent itself reads from its generated config. Provisioning and the effective-settings view both
    /// call this, so the view and the generated <c>codex-root.toml</c> come from one plan.
    /// </summary>
    /// <remarks>
    /// <c>AllowedTools</c> is the list the agent ends up with: the generated list bound onto the agent's
    /// own six-tool default (<see cref="HarnessDefaults.AgentDefaultAllowedTools"/>), which the binder
    /// appends to rather than replaces. It is built without the CTO name: the plan reads only built-in
    /// names, and the CTO auto-grant is an <c>mcp__</c> entry.
    /// </remarks>
    internal static HarnessInput HarnessInputFor(Agent agent)
    {
        var local = LocalModel.IsEnabled(agent.Provider, agent.LocalBaseUrl);
        return new HarnessInput
        {
            Provider = agent.Provider,
            Local = local,
            ContextWindow = local ? agent.ContextWindow : null,
            AllowedTools = [.. HarnessDefaults.AgentDefaultAllowedTools, .. AllowedToolsFor(agent, ctoAgentName: "")],
            HarnessExtra = agent.HarnessExtra,
            LocalBaseUrl = local ? LocalModel.CanonicalizeBaseUrl(agent.LocalBaseUrl!) : null,
            Model = agent.Model,
            Effort = agent.Effort,
        };
    }

    /// <param name="media">
    /// #648: the media service a bot agent is given, only when media is configured for it (approved
    /// URL and an established protected anchor). Null writes neither key.
    /// </param>
    internal static string GenerateAppsettingsJson(
        Agent agent,
        string ctoAgentName,
        OutputStyle? style = null,
        JournalProvisioning? journal = null, string? primaryHumanUserId = null,
        ChatProvisioning? chat = null, bool mappedMcpHeaders = false,
        TelegramMediaProvisioning? media = null)
    {
        var primaryId = ParsePrimaryHumanUserId(primaryHumanUserId);
        if (!string.IsNullOrWhiteSpace(agent.OutputStyle) && style is null)
            throw new InvalidOperationException(
                $"Agent '{agent.Name}' names output style '{agent.OutputStyle}', which has no row in " +
                "output_styles — refusing to generate config that drops the style silently.");

        // #340 D1 point 2: a row edited by hand into an invalid state stops here, and provisioning
        // refuses with the named fault instead of starting the agent misconfigured. A reprovision
        // renders before it removes anything, so the old container keeps running.
        if (ProvisioningFaults.DescribeLocalModelFault(agent) is { } localFault)
            throw new InvalidOperationException($"Agent '{agent.Name}' cannot be provisioned: {localFault}");

        var tools = AllowedToolsFor(agent, ctoAgentName);
        var projects   = agent.Projects.Select(p => p.ProjectName).ToList();
        var hosted     = HostedModelProviders.TryResolve(agent.Provider, agent.Model, out var hostedProvider, out _);

        var obj = new
        {
            Agent = new
            {
                agent.Name,
                agent.ContainerName,
                agent.Role,
                agent.Model,
                agent.Provider,
                Projects     = projects,
                AllowedTools = tools,
                agent.PermissionMode,
                agent.MaxTurns,
                agent.WorkDir,
                agent.ProactiveIntervalMinutes,
                agent.GroupListenMode,
                agent.GroupDebounceSeconds,
                agent.WarmupTimeoutSeconds,
                agent.ShortName,
                agent.ShowStats,
                agent.PrefixMessages,
                agent.FormattingMode,
                agent.SuppressToolMessages,
                agent.Effort,
                agent.JsonSchema,
                agent.AgentsJson,
                agent.CodexSandboxMode,

                // #335 D5. Computed from the shared registry so entrypoint.sh can decide the key
                // handoff without a prefix list of its own, and the agent can check parity (D8).
                HostedProvider       = hosted,
                HostedProviderKeyEnv = hosted ? hostedProvider.KeyEnvVar : null,

                // #340. Always canonical, so the agent's startup gate can treat any other form as
                // version skew or a hand edit. null for every agent not in local mode.
                AnthropicBaseUrl = ClaudeLocalModel.IsEnabled(agent.Provider, agent.LocalBaseUrl)
                    ? ClaudeLocalModel.CanonicalizeBaseUrl(agent.LocalBaseUrl!)
                    : null,

                // #309. Every assigned instruction, as roles/ directory names, in load order.
                //
                // Before this the agent read two fixed paths — roles/_base and roles/{Role} — so
                // every other assigned instruction was written to disk and never read, with no
                // error and no log line. The agent cannot derive this list itself: a directory
                // listing has no load order, and it cannot distinguish an assigned instruction
                // from a stale directory left by one that was unassigned.
                InstructionOrder = OrderedInstructions(agent)
                    .Select(ai => InstructionDirectoryName(ai.Instruction.Name))
                    .ToList(),
            },
            Telegram = new
            {
                AllowedUserIds  = agent.TelegramUsers.Select(u => u.UserId).ToList(),
                AllowedGroupIds = agent.TelegramGroups.Select(g => g.GroupId).ToList(),
                SendOnly = agent.TelegramSendOnly,
                CanReceiveChatRequests = agent.CanReceiveChatRequests,
                RequestReceivedMessage = agent.RequestReceivedMessage,
            },
        };

        var json = JsonSerializer.Serialize(obj, IndentedJson);

        // Inlined for codex, gemini and local-model claude (#365). Cloud claude reads the style file
        // instead, and putting the text in both places would assert the same rules twice.
        //
        // Added by editing the serialized document rather than by a nullable property on the
        // anonymous type above, because a null property still SERIALIZES — and an agent with no
        // style must produce the same bytes it produced before this existed.
        var codexLocal = LocalModel.IsCodexEnabled(agent.Provider, agent.LocalBaseUrl);
        if ((style is null || HasStyleFile(agent))
            && journal?.IngestToken is null
            && journal?.ReadToken is null
            && !codexLocal
            && !HasTelegramBot(agent)
            && (agent.HarnessExtra is null || HarnessExtra.IsNative(agent.HarnessExtra))
            && chat is null
            && !mappedMcpHeaders)
            return json;

        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        if (HasTelegramBot(agent))
        {
            node["Agent"]!.AsObject()["ReplyLookup"] = ReplyLookupState(agent, journal);
            if (primaryId is { } primary) node["Telegram"]!.AsObject()["PrimaryHumanUserId"] = primary;
            // #648: both keys or neither. The agent trusts only the protected anchor for the origin;
            // these say where to send and with which bearer (its own identity, as on its MCP headers).
            if (media is not null)
            {
                node["Telegram"]!.AsObject()[TelegramMediaServiceUrlKey] = media.ServiceUrl;
                node["Telegram"]!.AsObject()[TelegramMediaServiceTokenKey] = media.ServiceToken;
            }
        }
        if (style is not null && !HasStyleFile(agent))
            node["Agent"]!.AsObject()["OutputStyleBody"] = OutputStyleRenderer.ForPrompt(style);
        // #593: mapped headers are resolved only for a provider that sends them, so the flag follows
        // them without the journal too.
        if ((journal?.ReadToken is not null && SupportsMcpHeaders(agent.Provider)
                && agent.McpEndpoints.Any(e => string.Equals(e.McpName, JournalMcpServerName, StringComparison.OrdinalIgnoreCase)))
            || mappedMcpHeaders)
            node["Agent"]!.AsObject()["McpHeaderSupport"] = true;

        // #382: codex local mode only, so every other agent keeps its bytes. The agent sets the URL
        // as CODEX_OSS_BASE_URL on the codex child and sends the window as model_context_window.
        if (codexLocal)
        {
            var agentNode = node["Agent"]!.AsObject();
            agentNode["CodexOssBaseUrl"] = LocalModel.CodexOssBaseUrl(LocalModel.CanonicalizeBaseUrl(agent.LocalBaseUrl!));
            if (agent.ContextWindow is int window)
                agentNode["ContextWindow"] = window;
        }

        // #460: written only when set, so every agent without the field keeps its bytes and an older
        // agent image ignores the unknown key.
        if (agent.HarnessExtra is not null && !HarnessExtra.IsNative(agent.HarnessExtra))
            node["Agent"]!.AsObject()["HarnessExtra"] = agent.HarnessExtra;
        if (journal?.IngestToken is not null)
        {
            node["Journal"] = new System.Text.Json.Nodes.JsonObject
            {
                ["IngestToken"] = journal.IngestToken,
                ["ExcludedChatIds"] = string.Join(',', journal.ExcludedChatIds),
            };

            // Written only when true, so an agent in a deployment with no bucket produces the exact
            // bytes it produced before media existed. Absent means false on the agent side, which is
            // the safe default and keeps this a one-write rollback.
            if (journal.FilesEnabled || journal.SendEnabled)
            {
                node["Journal"]!.AsObject()["ReadToken"] = journal.ReadToken;
                if (journal.FilesEnabled) node["Journal"]!.AsObject()["FilesEnabled"] = true;
                if (journal.SendEnabled) node["Journal"]!.AsObject()["SendEnabled"] = true;
            }
            if (journal.CrossChatToken is not null)
            {
                node["Journal"]!.AsObject()["CrossChatEnabled"] = true;
                node["Journal"]!.AsObject()["CrossChatToken"] = journal.CrossChatToken;
            }
            if (journal.MediaEnabled)
                node["Journal"]!.AsObject()["MediaEnabled"] = true;
        }

        // #530. Written only for an agent chat applies to (ChatAgents.IsEffective), so every other
        // agent — chat off, or no chat service on this deployment — keeps its bytes. The
        // section's presence is what turns the agent's chat path on; it names no agent and no
        // broker, because the agent already holds both.
        if (chat is not null)
        {
            var conversations = new System.Text.Json.Nodes.JsonObject
            {
                ["SouthBaseUrl"] = chat.SouthBaseUrl,
                ["SouthBearerToken"] = chat.SouthToken,
            };
            if (chat.PrimaryHumanPrincipalId is not null)
                conversations["PrimaryHumanPrincipalId"] = chat.PrimaryHumanPrincipalId;
            node["Conversations"] = conversations;
        }
        return node.ToJsonString(IndentedJson);
    }

    /// <summary>Removes only obsolete built-in caller attribution, preserving other query options.</summary>
    internal static string WithAgentParam(string url, string agentName)
    {
        var fragment = url.IndexOf('#');
        var suffix = fragment >= 0 ? url[fragment..] : "";
        var target = fragment >= 0 ? url[..fragment] : url;
        var at = target.IndexOf('?');
        if (at < 0) return target.TrimEnd('/') + suffix;
        var kept = target[(at + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => !Uri.UnescapeDataString(pair.Split('=')[0]).Equals("agent", StringComparison.OrdinalIgnoreCase));
        var query = string.Join("&", kept);
        return target[..at].TrimEnd('/') + (query.Length == 0 ? "" : "?" + query) + suffix;
    }

    internal static string WithAgentTelegramParams(string url, string agentName, byte formattingMode)
    {
        var clean = WithAgentParam(url, agentName);
        var uri = new UriBuilder(clean);
        var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !Uri.UnescapeDataString(p.Split('=')[0]).Equals("formatting_mode", StringComparison.OrdinalIgnoreCase));
        uri.Query = string.Join("&", parts.Append($"formatting_mode={formattingMode}"));
        return uri.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Normalizes the FleetMemory:McpUrl config value for use in the auto-inject path.
    /// Strips a pure trailing /mcp segment (case-insensitive) and any leftover trailing slash.
    /// Falls back to the hardcoded default when the value is empty, null, or not a valid URI.
    /// Must only be applied to the auto-inject fallback URL, never to explicit DB rows.
    /// </summary>
    internal static string NormalizeFleetMemoryMcpUrl(string? rawUrl)
    {
        const string DefaultUrl = "http://fleet-memory:3100";

        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out _))
            return DefaultUrl;

        var builder = new UriBuilder(rawUrl);
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        builder.Path = path;
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>
    /// The address an agent is given for one of its endpoints. Also what the tool listing asks, so
    /// the page shows the tools of the server the agent will reach.
    /// </summary>
    internal static string AgentMcpUrl(Agent agent, AgentMcpEndpoint e) =>
        e.McpName.Equals("fleet-telegram", StringComparison.OrdinalIgnoreCase)
            ? WithAgentTelegramParams(e.Url, agent.Name, (byte)agent.FormattingMode)
            : IsIdentityServer(e.McpName) ? WithAgentParam(e.Url, agent.Name) : e.Url;

    internal static bool IsIdentityServer(string name) => IdentityServerNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The fleet's own MCP servers, by the name every agent knows them under. These are the
    /// endpoints an agent proves its identity to, and the names its grants for them carry.
    /// </summary>
    internal static readonly IReadOnlyList<string> IdentityServerNames =
        ["fleet-memory", "fleet-orchestrator", "fleet-telegram", "fleet-temporal"];

    /// <summary>Mandatory agent identity after capability, subject and destination preflight.</summary>
    internal static string IdentityTokenFor(Agent agent, IReadOnlyList<byte[]> keys) =>
        AgentIdentityTokens.Mint(keys[0], AgentIdentityTokens.PurposeAgent, agent.Name);

    /// <summary>Where the fleet's own servers answer when the deployment does not say: the compose service names.</summary>
    internal static readonly IReadOnlyList<string> DefaultIdentityOrigins =
        ["http://fleet-orchestrator:3600", "http://fleet-telegram:3800", "http://fleet-temporal-bridge:3001"];

    /// <summary>
    /// The origins (scheme, host, port) an identity or service token may be sent to: the fleet's own
    /// servers. <c>AgentIdentity:TrustedOrigins</c> (comma-separated) replaces
    /// <see cref="DefaultIdentityOrigins"/>; fleet-memory's configured address is always one of them.
    /// A token follows the address, never an endpoint's name: whoever can edit an endpoint must not
    /// be able to point a fleet server's name somewhere else and collect what is sent to it.
    /// </summary>
    internal static IReadOnlyCollection<string> IdentityOrigins(IConfiguration config)
    {
        var configured = (config["AgentIdentity:TrustedOrigins"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var origins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var url in (configured.Length > 0 ? configured : DefaultIdentityOrigins)
                     .Append(NormalizeFleetMemoryMcpUrl(config["FleetMemory:McpUrl"])))
            if (OriginOf(url) is { } origin) origins.Add(origin);
        return origins;
    }

    /// <summary>Whether <paramref name="url"/> is at one of <paramref name="origins"/>, exactly.</summary>
    internal static bool IsIdentityDestination(string? url, IReadOnlyCollection<string> origins) =>
        OriginOf(url) is { } origin && origins.Contains(origin);

    /// <summary>The generated <c>Telegram</c> keys of a bot agent with media configured (#648).</summary>
    internal const string TelegramMediaServiceUrlKey = "MediaServiceUrl";
    internal const string TelegramMediaServiceTokenKey = "MediaServiceToken";

    /// <summary>
    /// <paramref name="appsettings"/> as <see cref="GenerateAppsettingsJson"/> renders it without
    /// <c>media</c>: for a provision whose protected anchor could not be written after all. A bot
    /// agent's file is always the edited-document form, so the bytes are the same.
    /// </summary>
    internal static string WithoutTelegramMedia(string appsettings)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(appsettings)!.AsObject();
        if (node["Telegram"] is System.Text.Json.Nodes.JsonObject telegram)
        {
            telegram.Remove(TelegramMediaServiceUrlKey);
            telegram.Remove(TelegramMediaServiceTokenKey);
        }
        return node.ToJsonString(IndentedJson);
    }

    /// <summary>Where a bot agent sends media (#648): the orchestrator setting, read at each use.</summary>
    internal const string TelegramMediaUrlSetting = "Provisioning:TelegramMediaUrl";

    /// <summary>fleet-telegram's compose address, used while <see cref="TelegramMediaUrlSetting"/> is unset or blank.</summary>
    internal const string DefaultTelegramMediaUrl = "http://fleet-telegram:3800";

    /// <summary>The configured media service URL, or the default; trimmed, otherwise as configured.</summary>
    internal static string TelegramMediaUrl(IConfiguration config) =>
        config[TelegramMediaUrlSetting] is { } raw && !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : DefaultTelegramMediaUrl;

    /// <summary>
    /// Whether <paramref name="url"/> may receive an agent's identity token as its media service: at
    /// one of <paramref name="origins"/> exactly (<see cref="IsIdentityDestination"/>), and nothing but
    /// an origin — no path beyond <c>/</c>, no query, fragment, user info or whitespace — because the
    /// agent binds its request to that origin plus a fixed route.
    /// </summary>
    internal static bool IsApprovedTelegramMediaUrl(string? url, IReadOnlyCollection<string> origins) =>
        url is { Length: > 0 }
        && !url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '?' or '#' or '@' or '\\')
        && IsIdentityDestination(url, origins)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    /// <summary>
    /// The refusal for a bot agent whose media service URL is not a trusted fleet origin, or null.
    /// Part of the identity preflight: found before any file is written or the old container touched,
    /// and reported by a preview. The message names the setting, never its value.
    /// </summary>
    internal static string? DescribeTelegramMediaOriginFault(Agent agent, IConfiguration config) =>
        HasTelegramBot(agent) && !IsApprovedTelegramMediaUrl(TelegramMediaUrl(config), IdentityOrigins(config))
            ? $"agent_identity_origin_untrusted: {TelegramMediaUrlSetting} is not a trusted fleet origin, so this bot agent's media identity has no destination"
            : null;

    /// <summary>
    /// The media service URL a bot agent is given, or null: an agent without its own bot, or a URL
    /// that is not approved (which the preflight refuses before this is asked). Whether the protected
    /// anchor can be mounted is decided separately, from the container's binds.
    /// </summary>
    internal static string? ApprovedTelegramMediaUrl(Agent agent, IConfiguration config) =>
        HasTelegramBot(agent) && TelegramMediaUrl(config) is var url && IsApprovedTelegramMediaUrl(url, IdentityOrigins(config))
            ? url
            : null;

    /// <summary>The scheme, host and port of an <c>http(s)</c> address without user info; null for anything else.</summary>
    private static string? OriginOf(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
            : null;

    /// <summary>
    /// <paramref name="mappedHeaders"/> with the agent's identity added to each of the fleet's own
    /// servers it reaches at a trusted address (<paramref name="origins"/>), fleet-memory always
    /// among them. The identity is the <c>Authorization</c> header and wins over a mapping of that
    /// name: who an agent is cannot be configured per endpoint. Other mapped headers stay, such as
    /// the config token <c>set_config_values</c> reads. Identity is mandatory.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> WithIdentityHeaders(
        Agent agent, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? mappedHeaders, string identityToken,
        IReadOnlyCollection<string> origins, string fleetMemoryMcpUrl)
    {
        ArgumentException.ThrowIfNullOrEmpty(identityToken);

        var merged = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, headers) in mappedHeaders ?? new Dictionary<string, IReadOnlyDictionary<string, string>>())
            merged[name] = headers;

        // A row's own address decides; fleet-memory without a row is at the configured address.
        var reached = agent.McpEndpoints
            .Where(e => IsIdentityServer(e.McpName) && IsIdentityDestination(e.Url, origins))
            .Select(e => e.McpName)
            .Concat(agent.McpEndpoints.Any(e => e.McpName.Equals("fleet-memory", StringComparison.OrdinalIgnoreCase)) || !IsIdentityDestination(fleetMemoryMcpUrl, origins)
                ? [] : ["fleet-memory"])
            .Distinct(StringComparer.Ordinal);
        foreach (var name in reached)
        {
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (merged.TryGetValue(name, out var mapped))
                foreach (var (header, value) in mapped)
                    if (!string.Equals(header, "Authorization", StringComparison.OrdinalIgnoreCase))
                        headers[header] = value;
            headers["Authorization"] = $"{AgentIdentityTokens.Scheme} {identityToken}";
            merged[name] = headers;
        }
        return merged;
    }

    /// <summary>
    /// What an agent may call on the fleet's own MCP servers: its enabled tools, and the two every
    /// agent is given whether or not they are listed (<c>memory_get</c>, and <c>notify_cto</c> for
    /// every agent but the CTO). The same list the generated allow-lists carry, so a server that
    /// checks grants agrees with the agent's own CLI.
    /// </summary>
    internal static List<string> EffectiveMcpGrants(Agent agent, string? ctoAgentName)
    {
        var grants = agent.Tools.Where(t => t.IsEnabled).Select(t => t.ToolName)
            .Where(name => IdentityServerNames.Any(server =>
                name.StartsWith($"{AgentToolGrants.Prefix}{server}__", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, AgentToolGrants.Prefix + server, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (!grants.Contains("mcp__fleet-memory__memory_get", StringComparer.OrdinalIgnoreCase))
            grants.Add("mcp__fleet-memory__memory_get");
        if (!string.IsNullOrWhiteSpace(ctoAgentName)
            && !string.Equals(agent.Name, ctoAgentName, StringComparison.OrdinalIgnoreCase)
            && !grants.Contains("mcp__fleet-temporal__notify_cto", StringComparer.OrdinalIgnoreCase))
            grants.Add("mcp__fleet-temporal__notify_cto");

        grants.Sort(StringComparer.OrdinalIgnoreCase);
        return grants;
    }

    /// <param name="mappedHeaders">
    /// #593: each mapped endpoint's resolved headers (<see cref="ResolveMcpHeaders"/>), by endpoint name.
    /// An endpoint without an entry is written as it always was.
    /// </param>
    internal static string GenerateMcpJson(
        Agent agent,
        string fleetMemoryMcpUrl,
        string? journalReadToken = null, bool filesEnabled = false,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? mappedHeaders = null)
    {
        if (agent.McpEndpoints.Any(e => string.Equals(e.McpName, JournalFilesServerName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("journal_files_endpoint_reserved");
        if (agent.McpEndpoints.Any(e => IsLocalMediaEndpoint(e.McpName)))
            throw new InvalidOperationException(LocalMediaEndpointFault);
        var mcpServers = agent.McpEndpoints
            .OrderBy(e => e.McpName)
            .ToDictionary(
                e => e.McpName,
                e =>
                {
                    if (string.Equals(e.McpName, JournalMcpServerName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!SupportsMcpHeaders(agent.Provider))
                            throw new InvalidOperationException("journal_headers_unsupported");
                        if (string.IsNullOrWhiteSpace(journalReadToken))
                            throw new InvalidOperationException("journal_key_missing");

                        return (object)new
                        {
                            type = e.TransportType,
                            url = WithoutQuery(e.Url),
                            headers = new Dictionary<string, string>
                            {
                                ["Authorization"] = $"Bearer {journalReadToken}",
                            },
                        };
                    }

                    var url = AgentMcpUrl(agent, e);
                    return mappedHeaders is not null && mappedHeaders.TryGetValue(e.McpName, out var headers)
                        ? new { type = e.TransportType, url, headers }
                        : (object)new { type = e.TransportType, url };
                });

        // Every agent gets fleet-memory access for memory_get, even if not in DB.
        // This is the provisioning-time enforcement point for mandatory read access.
        if (!mcpServers.Keys.Any(k => k.Equals("fleet-memory", StringComparison.OrdinalIgnoreCase)))
        {
            var url = WithAgentParam(fleetMemoryMcpUrl, agent.Name);
            // The agent's identity header goes to the memory server it is given, row or no row.
            mcpServers["fleet-memory"] = mappedHeaders is not null && mappedHeaders.TryGetValue("fleet-memory", out var headers)
                ? new { type = "http", url, headers }
                : new { type = "http", url };
        }

        if (filesEnabled && (HasFilesGrant(agent) || JournalGrants.HasSendGrant(agent)) && agent.JournalEnabled && HasTelegramBot(agent)
            && !string.IsNullOrWhiteSpace(journalReadToken))
            mcpServers[JournalFilesServerName] = new { type = "http", url = "http://127.0.0.1:8091/journal-files/v1/mcp" };
        return JsonSerializer.Serialize(new { mcpServers }, IndentedJson);
    }

    /// <summary>
    /// Every mapped endpoint's header values (#593), from the env-file values and the secret plan this
    /// provision already captured: no second read, and no placeholder minted here. Returns the fault
    /// instead, before anything is written or any container removed. A fault names names, never a value.
    /// </summary>
    /// <remarks>
    /// A bound reference resolves to its placeholder in <paramref name="plan"/>, by its original Env Ref
    /// name whatever the binding exposes it as; its real value is never read. The endpoint must be the
    /// HTTPS (port 443) address of one of the binding's hosts, and the header the binding's header,
    /// or the forwarder would refuse every request. An unbound reference resolves to its env-file
    /// value, exactly as the container's own variable would be. The value is the entire header value.
    /// </remarks>
    internal static (Dictionary<string, IReadOnlyDictionary<string, string>> Headers, string? Fault) ResolveMcpHeaders(
        Agent agent, IReadOnlyDictionary<string, string> envValues, IReadOnlyCollection<SecretBinding> bindings, SecretPlan plan)
    {
        var resolved = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var endpoint in agent.McpEndpoints.OrderBy(e => e.McpName, StringComparer.Ordinal))
        {
            if (!McpHeaderMappings.TryRead(endpoint, out var mappings, out var readFault))
                return (resolved, readFault);
            if (mappings.Count == 0)
                continue;
            // A row edited by hand is held to the rules every write path applies.
            if (McpHeaderMappings.DescribeShapeFault(mappings) is { } shapeFault)
                return (resolved, $"{shapeFault} (MCP endpoint '{endpoint.McpName}')");
            if (McpHeaderMappings.DescribeEndpointFault(endpoint.McpName, endpoint.Url, endpoint.TransportType, agent.Provider) is { } endpointFault)
                return (resolved, endpointFault.Message);

            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var mapping in mappings)
            {
                var where = $"MCP endpoint '{endpoint.McpName}' header {mapping.HeaderName}";
                // Never written into an agent's files, whatever a stored row says (ContainerSpecBuilder.BuildEnv).
                if (ContainerSpecBuilder.IsNeverDelivered(mapping.EnvRefName))
                    return (resolved, $"env_ref_reserved: {where} maps {mapping.EnvRefName}, which signs agent identities "
                        + "and is never given to an agent. Remove the mapping (it blocks every provision of this agent until then).");
                if (!agent.EnvRefs.Any(r => string.Equals(r.EnvKeyName, mapping.EnvRefName, StringComparison.Ordinal)))
                    return (resolved, $"{McpHeaderMappings.RefMissing}: {where} maps {mapping.EnvRefName}, which is not an Env Ref "
                        + "of this agent. Correct or remove the mapping (it blocks every provision of this agent until then).");

                string value;
                if (bindings.FirstOrDefault(b => string.Equals(b.EnvKeyName, mapping.EnvRefName, StringComparison.Ordinal)) is { } binding)
                {
                    if (DescribeBindingMismatch(endpoint.Url, mapping.HeaderName, binding) is { } mismatch)
                        return (resolved, $"{McpHeaderMappings.BindingMismatch}: {where} maps bound secret {mapping.EnvRefName}, but {mismatch}.");
                    if (plan.Grants.FirstOrDefault(g => string.Equals(g.EnvKeyName, mapping.EnvRefName, StringComparison.Ordinal)) is not { } grant)
                        return (resolved, $"{McpHeaderMappings.BindingMismatch}: {where} maps bound secret {mapping.EnvRefName}, "
                            + "which has no placeholder in this provision.");
                    value = grant.Placeholder;
                }
                else
                {
                    // "<secret>" is what a container variable gets when .env has no value: never a header.
                    if (!envValues.TryGetValue(mapping.EnvRefName, out var raw) || raw.Length == 0 || raw == "<secret>"
                        || raw.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
                        return (resolved, $"{McpHeaderMappings.ValueMissing}: {where} maps {mapping.EnvRefName}, which has no usable "
                            + "value in .env (missing, empty, or containing a line break or NUL).");
                    value = raw;
                }
                headers[mapping.HeaderName] = value;
            }
            resolved[endpoint.McpName] = headers;
        }
        return (resolved, null);
    }

    /// <summary>Why the forwarder would refuse this binding's placeholder at this endpoint, or null.</summary>
    internal static string? DescribeBindingMismatch(string url, string headerName, SecretBinding binding)
    {
        if (binding.Kind == SecretBindingRules.KindSshKey)
            return "an SSH key is never sent as a header";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443
            || uri.UserInfo.Length != 0)
            return "the endpoint is not an https:// address on port 443";
        if (!binding.HostList.Contains(uri.Host, StringComparer.Ordinal))
            return "the endpoint's host is not one of the binding's hosts";
        if (!string.Equals(binding.HeaderName, headerName, StringComparison.OrdinalIgnoreCase))
            return "the binding injects it only in its own header";
        return null;
    }

    internal static long? ParsePrimaryHumanUserId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!long.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new InvalidOperationException("primary_human_invalid");
        return id;
    }

    internal static bool HasTelegramBot(Agent agent) => agent.EnvRefs.Any(e =>
        e.EnvKeyName.StartsWith("TELEGRAM_", StringComparison.OrdinalIgnoreCase)
        && e.EnvKeyName.EndsWith("_BOT_TOKEN", StringComparison.OrdinalIgnoreCase));

    internal static string ReplyLookupState(Agent agent, JournalProvisioning? journal)
    {
        if (!agent.JournalEnabled || journal?.IngestToken is null) return "journal_capture_off";
        if (!SupportsMcpHeaders(agent.Provider)) return "provider_headers_unsupported";
        if (!agent.McpEndpoints.Any(e => string.Equals(e.McpName, JournalMcpServerName, StringComparison.OrdinalIgnoreCase))
            || !agent.Tools.Any(t => t.IsEnabled && string.Equals(t.ToolName, "mcp__fleet-comms-journal__get_message", StringComparison.OrdinalIgnoreCase)))
            return "tool_not_granted";
        return "available";
    }

    internal static bool SupportsMcpHeaders(string? provider) =>
        McpHeaderSupport.TryGetValue(AgentProviders.Normalize(provider), out var supported) && supported;

    internal static string WithoutQuery(string url)
    {
        var trimmed = url.TrimEnd('/');
        var question = trimmed.IndexOf('?');
        return (question >= 0 ? trimmed[..question] : trimmed).TrimEnd('/');
    }

    /// <summary>
    /// The user-level <c>~/.claude/settings.json</c>. Carries <c>outputStyle</c> only for an agent
    /// that has one; a styleless agent's file is byte-identical to what it was before styles
    /// existed, which is what makes the column a per-agent rollout switch and a one-write rollback.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The agent names a style with no row, so no file was generated for it. Refusing here is the
    /// point: naming an unresolvable style would leave the agent silently on <c>default</c> with
    /// nothing to show for it, which is indistinguishable from the style not working.
    /// </exception>
    internal static string GenerateSettingsJson(Agent agent, string ctoAgentName, OutputStyle? style = null)
    {
        if (!string.IsNullOrWhiteSpace(agent.OutputStyle) && style is null)
            throw new InvalidOperationException(
                $"Agent '{agent.Name}' names output style '{agent.OutputStyle}', which has no row in " +
                "output_styles — refusing to write settings.json with an unresolvable reference.");

        var allow = agent.Tools
            .Where(t => t.IsEnabled)
            .OrderBy(t => t.ToolName)
            .Select(t => JournalGrants.IsSendGrant(t.ToolName) ? JournalGrants.SendGrant : string.Equals(t.ToolName, JournalFilesGrant, StringComparison.OrdinalIgnoreCase) ? JournalFilesGrant : IsLocalMediaGrant(t.ToolName) ? LocalMediaGrant : t.ToolName)
            .ToList();

        // Every agent gets memory_get — provisioning-time enforcement of mandatory read access.
        // Use the fully-qualified MCP name so Claude CLI matches the permission without prompting.
        if (!allow.Contains("mcp__fleet-memory__memory_get", StringComparer.OrdinalIgnoreCase))
            allow.Add("mcp__fleet-memory__memory_get");

        // Auto-grant notify_cto to every agent except the CTO agent itself.
        // If FLEET_CTO_AGENT is unset (empty ctoAgentName), skip the grant entirely — fail-safe
        // over fail-open: a misconfigured CTO name must not silently create a self-loop.
        // Use the fully-qualified MCP name so Claude CLI matches the permission without prompting.
        if (!string.IsNullOrWhiteSpace(ctoAgentName) &&
            !string.Equals(agent.Name, ctoAgentName, StringComparison.OrdinalIgnoreCase) &&
            !allow.Contains("mcp__fleet-temporal__notify_cto", StringComparer.OrdinalIgnoreCase))
        {
            allow.Add("mcp__fleet-temporal__notify_cto");
        }

        allow.Sort(StringComparer.OrdinalIgnoreCase);

        // Two shapes rather than one with a null: the key must be ABSENT, not null, for an agent
        // with no style — Claude Code would resolve a null to nothing useful and the byte-identity
        // guarantee would be gone either way.
        return HasStyleFile(agent) && style is not null
            ? JsonSerializer.Serialize(new { permissions = new { allow }, outputStyle = style.Name }, IndentedJson)
            : JsonSerializer.Serialize(new { permissions = new { allow } }, IndentedJson);
    }
}
