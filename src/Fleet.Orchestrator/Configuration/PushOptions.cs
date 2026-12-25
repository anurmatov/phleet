using Fleet.Shared.Push;

namespace Fleet.Orchestrator.Configuration;

/// <summary>
/// Push notifications to the first-party iOS app (off by default).
/// </summary>
/// <remarks>
/// Supports two mutually exclusive modes when enabled: direct APNs using a <c>.p8</c> key, or
/// stateless relay mode via <see cref="RelayUrl"/> (<c>FLEET_PUSH_RELAY_URL</c>). Secrets are never
/// returned by an endpoint, never logged, and never given to an agent.
/// </remarks>
public sealed class PushOptions
{
    public const string Section = "Push";

    public bool Enabled { get; set; }

    /// <summary>The <c>.p8</c> file Apple issued, as base64 of the file (or the PEM text itself).</summary>
    public string ApnsKeyBase64 { get; set; } = "";

    /// <summary>The key's ten-character identifier.</summary>
    public string ApnsKeyId { get; set; } = "";

    /// <summary>The Apple developer team identifier.</summary>
    public string ApnsTeamId { get; set; } = "";

    /// <summary>The app's bundle identifier.</summary>
    public string ApnsTopic { get; set; } = "";

    /// <summary>
    /// Apple's production host. A key restricted to the sandbox environment needs
    /// <c>api.sandbox.push.apple.com</c> instead; builds distributed through TestFlight or the App
    /// Store use production.
    /// </summary>
    public string ApnsHost { get; set; } = "api.push.apple.com";

    /// <summary>
    /// Base URL of a stateless <c>Fleet.PushRelay</c> instance (e.g. <c>https://push.example.com</c>).
    /// Mutually exclusive with the direct APNs <c>.p8</c> settings.
    /// </summary>
    public string RelayUrl { get; set; } = "";

    /// <summary>How often the fleet is looked at for something worth a notification.</summary>
    public int IntervalSeconds { get; set; } = 30;

    /// <summary>How long an agent must be silent before "down" is worth a notification.</summary>
    public int AgentDownGraceSeconds { get; set; } = 300;

    public bool HasRelayUrl => !string.IsNullOrWhiteSpace(RelayUrl);

    /// <summary>
    /// Whether any direct APNs credential setting is populated. <see cref="ApnsHost"/> is excluded
    /// because it carries a default value.
    /// </summary>
    public bool HasAnyDirectApnsSetting =>
        !string.IsNullOrWhiteSpace(ApnsKeyBase64)
        || !string.IsNullOrWhiteSpace(ApnsKeyId)
        || !string.IsNullOrWhiteSpace(ApnsTeamId)
        || !string.IsNullOrWhiteSpace(ApnsTopic);

    public bool IsRelayMode => HasRelayUrl && !HasAnyDirectApnsSetting;

    /// <summary>
    /// What is missing or invalid, or <c>null</c> when the feature can run. Names the setting, never its value.
    /// </summary>
    public string? DescribeFault()
    {
        if (HasRelayUrl && HasAnyDirectApnsSetting) return "push_mode_ambiguous";

        if (HasRelayUrl)
            return PushRelayContract.TryValidateRelayUrl(RelayUrl, out _) ? null : "push_relay_url_invalid";

        if (string.IsNullOrWhiteSpace(ApnsKeyBase64)) return "push_apns_key_missing";
        if (string.IsNullOrWhiteSpace(ApnsKeyId)) return "push_apns_key_id_missing";
        if (string.IsNullOrWhiteSpace(ApnsTeamId)) return "push_apns_team_id_missing";
        if (string.IsNullOrWhiteSpace(ApnsTopic)) return "push_apns_topic_missing";
        if (string.IsNullOrWhiteSpace(ApnsHost) || ApnsHost.Contains('/') || ApnsHost.Contains(' ')) return "push_apns_host_invalid";
        return null;
    }

    public int EffectiveIntervalSeconds => Math.Clamp(IntervalSeconds, 10, 600);
    public int EffectiveAgentDownGraceSeconds => Math.Clamp(AgentDownGraceSeconds, 90, 86_400);
}
