using Fleet.Shared.Push;

namespace Fleet.PushRelay;

public sealed class PushRelayOptions
{
    public const string Section = "PushRelay";

    public string ApnsKeyBase64 { get; set; } = "";
    public string ApnsKeyId { get; set; } = "";
    public string ApnsTeamId { get; set; } = "";
    public string ApnsTopic { get; set; } = "";

    /// <summary>Apple APNs host. Production by default; sandbox is server-configured only.</summary>
    public string ApnsHost { get; set; } = "api.push.apple.com";

    /// <summary>Opt-in single-hop X-Forwarded-For trust behind a reverse proxy.</summary>
    public bool TrustForwardedHeaders { get; set; }

    public int IpRequestsPerMinute { get; set; } = 60;
    public int IpBurst { get; set; } = 20;
    public int DeviceRequestsPerMinute { get; set; } = 12;
    public int MaxPartitions { get; set; } = 10_000;

    public string? DescribeFault()
    {
        if (string.IsNullOrWhiteSpace(ApnsKeyBase64)) return "push_relay_apns_key_missing";
        if (string.IsNullOrWhiteSpace(ApnsKeyId)) return "push_relay_apns_key_id_missing";
        if (string.IsNullOrWhiteSpace(ApnsTeamId)) return "push_relay_apns_team_id_missing";
        if (string.IsNullOrWhiteSpace(ApnsTopic)) return "push_relay_apns_topic_missing";
        if (string.IsNullOrWhiteSpace(ApnsHost) || ApnsHost.Contains('/') || ApnsHost.Contains(' '))
            return "push_relay_apns_host_invalid";
        try
        {
            using var _ = ApnsProviderToken.ImportKey(ApnsKeyBase64);
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
        return null;
    }

    public int EffectiveIpRequestsPerMinute => Math.Clamp(IpRequestsPerMinute, 1, 10_000);
    public int EffectiveIpBurst => Math.Clamp(IpBurst, 1, EffectiveIpRequestsPerMinute);
    public int EffectiveDeviceRequestsPerMinute => Math.Clamp(DeviceRequestsPerMinute, 1, 1_000);
    public int EffectiveMaxPartitions => Math.Clamp(MaxPartitions, 1, 100_000);
}
