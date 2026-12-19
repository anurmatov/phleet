using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>Reads an image's labels; null when the image cannot be inspected.</summary>
public interface IAgentImageInspector
{
    Task<IReadOnlyDictionary<string, string>?> GetImageLabelsAsync(string image, CancellationToken ct);
}

/// <summary>
/// #817: the fail-closed rules for a named credential profile, checked when an agent's config is
/// saved and before every provision or reprovision (single or bulk, with or without an image
/// override). An agent with a profile never runs on the default credential.
/// </summary>
public sealed class CredentialProfileGuard(IAgentImageInspector images, IConfiguration config)
{
    /// <summary>The fault code of every refusal here.</summary>
    public const string Unavailable = "credential_profile_unavailable";

    private readonly ProvisioningOptions _options = ProvisioningOptions.From(config);

    /// <summary>The image an agent would run on, before any provisioning override.</summary>
    public string EffectiveImage(Agent agent) => agent.Image ?? _options.AgentImage;

    /// <summary>
    /// Why <paramref name="agent"/>'s profile cannot be used on <paramref name="image"/>, or null.
    /// Null as well for an agent on the default credential.
    /// </summary>
    public async Task<string?> DescribeFaultAsync(Agent agent, string image, CancellationToken ct)
    {
        if (agent.CredentialProfile is not { } profile)
            return null;
        var provider = AgentProviders.Normalize(agent.Provider);
        if (!CredentialProfiles.IsValid(profile))
            return $"'{profile}' is not a valid credential profile name (lowercase letters, digits, '-' and '_', at most 32; not default, global, none or host).";
        if (!UsesSubscriptionLogin(agent))
            return "A credential profile needs a subscription login; this agent uses a local or hosted model.";
        if (string.IsNullOrWhiteSpace(_options.BaseDir))
            return "Credential profiles need Provisioning:BaseDir.";
        if (DescribeFileFault(_options.BaseDir, provider, profile) is { } fileFault)
            return fileFault;

        IReadOnlyDictionary<string, string>? labels;
        try { labels = await images.GetImageLabelsAsync(image, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { labels = null; }
        if (labels is null || !labels.TryGetValue(CredentialProfiles.ImageLabel, out var value) || value != "1")
            return $"Image '{image}' does not support credential profiles (label {CredentialProfiles.ImageLabel}=1 missing or the image cannot be inspected).";
        return null;
    }

    /// <summary>Why switching back to the default credential would leave the agent without a login, or null.</summary>
    public string? DescribeDefaultFault(Agent agent)
    {
        if (!UsesSubscriptionLogin(agent) || string.IsNullOrWhiteSpace(_options.BaseDir))
            return null;
        var status = ProviderCredentialsInspector.Inspect(_options.BaseDir);
        var current = AgentProviders.Normalize(agent.Provider) switch
        {
            AgentProviders.Codex => status.Codex,
            AgentProviders.Gemini => status.Gemini,
            _ => status.Claude,
        };
        // Expired means past its expiry with no refresh token: nothing can bring it back.
        return current.Connected && !current.Expired
            ? null
            : "The default credential for this provider is not connected; log it in before switching this agent back to Default.";
    }

    /// <summary>Claude without a local model, Codex without a hosted or local model, and Gemini.</summary>
    public static bool UsesSubscriptionLogin(Agent agent) => AgentProviders.Normalize(agent.Provider) switch
    {
        AgentProviders.Claude => !ClaudeLocalModel.IsEnabled(agent.Provider, agent.LocalBaseUrl),
        AgentProviders.Codex => !ContainerSpecBuilder.IsHostedProvider(agent) && !LocalModel.IsCodexEnabled(agent.Provider, agent.LocalBaseUrl),
        AgentProviders.Gemini => true,
        _ => false,
    };

    /// <summary>The profile file must be a regular file (no symlink on the way) holding a valid login.</summary>
    public static string? DescribeFileFault(string baseDir, string provider, string profile)
    {
        var root = Path.Combine(baseDir, CredentialProfiles.DirectoryName);
        var path = CredentialProfiles.PathUnder(root, provider, profile);
        if (IsLink(root) || IsLink(Path.GetDirectoryName(path)!) || IsLink(path))
            return $"Credential profile '{provider}/{profile}' is a symlink.";
        if (!File.Exists(path))
            return $"Credential profile '{provider}/{profile}' has no login; add it under Credentials → AI Providers.";
        var status = ProviderCredentialsInspector.InspectFile(provider, path, DateTime.UtcNow);
        if (!status.Connected)
            return $"Credential profile '{provider}/{profile}' is not a valid {provider} login.";
        return status.Expired
            ? $"Credential profile '{provider}/{profile}' has expired and cannot be refreshed; log it in again."
            : null;
    }

    private static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && new FileInfo(path).LinkTarget is not null;
}
