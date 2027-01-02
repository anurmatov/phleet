using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// What the deployment's own settings decide for an agent: who the primary human is, and what the
/// journal gives the agent (its tokens, its switches, and the faults that refuse it).
/// </summary>
internal sealed class ProvisioningPolicy(IConfiguration config, JournalTokenService journalTokens)
{
    internal string? PrimaryHumanRawValue() =>
        EnvFile.Read(ProvisioningOptions.From(config).EnvFilePath).GetValueOrDefault("FLEET_PRIMARY_HUMAN_USER_ID");

    /// <summary>
    /// The deployment's primary human on Telegram, or null when it is blank or not a valid id.
    /// For startup, which must not fail on a value provisioning already refuses by name.
    /// </summary>
    public long? PrimaryHumanUserIdOrNull()
    {
        try { return AgentConfigFiles.ParsePrimaryHumanUserId(PrimaryHumanRawValue()); }
        catch (InvalidOperationException) { return null; }
    }

    internal string? DescribePrimaryHumanFault()
    {
        try { AgentConfigFiles.ParsePrimaryHumanUserId(PrimaryHumanRawValue()); return null; }
        catch (InvalidOperationException) { return "primary_human_invalid"; }
    }

    internal string? DescribeJournalProvisioningFault(Agent agent)
    {
        if (agent.McpEndpoints.Any(e => string.Equals(e.McpName, AgentConfigFiles.JournalFilesServerName, StringComparison.OrdinalIgnoreCase)))
            return "journal_files_endpoint_reserved";
        if (agent.McpEndpoints.Any(e => AgentConfigFiles.IsLocalMediaEndpoint(e.McpName)))
            return AgentConfigFiles.LocalMediaEndpointFault;
        var hasJournalEndpoint = agent.McpEndpoints.Any(e =>
            string.Equals(e.McpName, AgentConfigFiles.JournalMcpServerName, StringComparison.OrdinalIgnoreCase));
        if (!agent.JournalEnabled && !hasJournalEndpoint) return null;

        var keyFault = journalTokens.DescribeKeyFault();
        if (keyFault is not null) return keyFault;
        if (hasJournalEndpoint && !AgentConfigFiles.SupportsMcpHeaders(agent.Provider))
            return "journal_headers_unsupported";
        return null;
    }

    internal JournalProvisioning BuildJournalProvisioning(Agent agent)
    {
        if (DescribeJournalProvisioningFault(agent) is { } fault)
            throw new InvalidOperationException(fault);

        var hasBotToken = agent.EnvRefs.Any(e =>
            e.EnvKeyName.StartsWith("TELEGRAM_", StringComparison.OrdinalIgnoreCase)
            && e.EnvKeyName.EndsWith("_BOT_TOKEN", StringComparison.OrdinalIgnoreCase));
        var hasJournalEndpoint = agent.McpEndpoints.Any(e =>
            string.Equals(e.McpName, AgentConfigFiles.JournalMcpServerName, StringComparison.OrdinalIgnoreCase));

        var filesEnabled = AgentConfigFiles.HasFilesGrant(agent) && agent.JournalEnabled && hasBotToken;
        var sendEnabled = JournalGrants.SendEffective(agent);
        return new JournalProvisioning(
            agent.JournalEnabled && hasBotToken
                ? journalTokens.Mint(JournalTokenService.PurposeIngest, agent.Name)
                : null,
            agent.JournalEnabled ? journalTokens.ExcludedChatIds() : [],
            (hasJournalEndpoint || filesEnabled || sendEnabled)
                ? journalTokens.Mint(JournalTokenService.PurposeRead, agent.Name)
                : null,
            // ⚠️ Derived, never configured per agent. `Journal:MediaEnabled` is the agent's opt-in
            //    for archived media, and nothing else on the agent side can know whether a store
            //    exists. Without this key the flag is unreachable from a provisioned deployment:
            //    the agent journals every attachment as `not_archived(media_disabled)` forever and
            //    the media plane never runs, while Comms happily accepts uploads.
            //
            //    For a bucket the gate is the ENDPOINT ALONE, which is the same key the compose
            //    file uses to enable media (`Comms__Media__Endpoint=${FLEET_COMMS_MEDIA_ENDPOINT:-}`)
            //    and the key the Phleet CLI uses to resolve the media profile when Comms is enabled.
            //    Don't also require `FLEET_COMMS_MEDIA_BUCKET`: Compose supplies a default when
            //    older deployments record only the endpoint.
            //
            //    The bucket name and the scoped credential pair are deliberately NOT part of the
            //    gate: an agent must not read a secret to decide a boolean, and a half-provisioned
            //    bucket is Comms' startup failure to raise, not the agent's to guess at.
            //
            //    Comms can also keep media in a local directory, which has no endpoint. Then the
            //    gate is the backend and its directory (#1040).
            MediaEnabled: MediaIsConfigured(), FilesEnabled: filesEnabled,
            SendEnabled: sendEnabled,
            CrossChatToken: JournalGrants.CrossChatEffective(agent)
                ? journalTokens.Mint(JournalTokenService.PurposeReadCrossChat, agent.Name) : null);
    }

    /// <summary>
    /// Whether the deployment's media switch is on, read from the same <c>.env</c> the orchestrator
    /// reads the Codex server URL from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read from the provisioning env file the same way <c>DescribeCodexServerUrlFault</c> reads the
    /// Codex URL — these values are deployment-scoped, and the orchestrator's own process environment
    /// is not where the Comms media settings live. <c>EnvFile.Read</c> keeps <c>KEY=</c> as an empty
    /// value and skips a commented <c>#KEY=…</c>. Both a blank endpoint (written by
    /// <c>phleet disable comms-media</c>) and an unset endpoint read as off.
    /// </para>
    /// <para>
    /// The endpoint alone, with no <c>FLEET_COMMS_MEDIA_BUCKET</c> condition: see the caller for why
    /// that second condition was the bug.
    /// </para>
    /// <para>
    /// Or <c>FLEET_COMMS_MEDIA_BACKEND=local</c>, read as Comms reads its own setting, with a
    /// <c>FLEET_COMMS_MEDIA_ROOT_PATH</c>. Whether that directory exists is for Comms to check: the
    /// path is one in its container.
    /// </para>
    /// </remarks>
    internal bool MediaIsConfigured()
    {
        var env = EnvFile.Read(ProvisioningOptions.From(config).EnvFilePath);
        return HasMeaningfulValue(env, "FLEET_COMMS_MEDIA_ENDPOINT")
            || (string.Equals(env.GetValueOrDefault("FLEET_COMMS_MEDIA_BACKEND")?.Trim(), "local", StringComparison.OrdinalIgnoreCase)
                && HasMeaningfulValue(env, "FLEET_COMMS_MEDIA_ROOT_PATH"));
    }

    private static bool HasMeaningfulValue(IReadOnlyDictionary<string, string> env, string key) =>
        env.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value);
}
