using System.Collections.Concurrent;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// The latest rate-limit snapshot per cloud provider, from agent heartbeats (#726). Agents on one
/// provider share its subscription, so the newest snapshot from any of them stands for all. In
/// memory only: after a restart the next heartbeats fill it again.
/// </summary>
public sealed class ProviderQuotaStore
{
    private readonly ConcurrentDictionary<(string Provider, string? Profile), ProviderQuota> _latest = new();

    /// <summary>Keeps <paramref name="quota"/> unless a snapshot observed later is already held.</summary>
    /// <remarks>
    /// #817: kept per credential, by <paramref name="profile"/> as the reporting agent's heartbeat
    /// states it (the profile it is running on, not its saved configuration), so a named profile's
    /// snapshot never stands for the default login or another profile.
    /// </remarks>
    public void Record(ProviderQuota? quota, string? profile = null)
    {
        if (quota is null || !AgentProviders.All.Contains(quota.Provider))
            return;
        if (profile is not null && !CredentialProfiles.IsValid(profile))
            return;
        _latest.AddOrUpdate((quota.Provider, profile), quota,
            (_, held) => quota.ObservedAt > held.ObservedAt ? quota : held);
    }

    /// <summary>Every provider's latest snapshot, by provider name.</summary>
    public IReadOnlyList<ProviderQuota> Snapshot() =>
        [.. _latest.Where(e => e.Key.Profile is null).Select(e => e.Value).OrderBy(q => q.Provider, StringComparer.Ordinal)];

    /// <summary>Every credential's latest snapshot: the defaults, then each named profile (#817).</summary>
    public IReadOnlyList<(string? Profile, ProviderQuota Quota)> SnapshotWithProfiles() =>
        [.. _latest.OrderBy(e => e.Key.Provider, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Profile ?? "", StringComparer.Ordinal)
            .Select(e => (e.Key.Profile, e.Value))];
}
