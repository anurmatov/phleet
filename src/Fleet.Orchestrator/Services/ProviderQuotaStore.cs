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
    private readonly ConcurrentDictionary<string, ProviderQuota> _latest = new(StringComparer.Ordinal);

    /// <summary>Keeps <paramref name="quota"/> unless a snapshot observed later is already held.</summary>
    public void Record(ProviderQuota? quota)
    {
        if (quota is null || !AgentProviders.All.Contains(quota.Provider))
            return;
        _latest.AddOrUpdate(quota.Provider, quota,
            (_, held) => quota.ObservedAt > held.ObservedAt ? quota : held);
    }

    /// <summary>Every provider's latest snapshot, by provider name.</summary>
    public IReadOnlyList<ProviderQuota> Snapshot() =>
        [.. _latest.Values.OrderBy(q => q.Provider, StringComparer.Ordinal)];
}
