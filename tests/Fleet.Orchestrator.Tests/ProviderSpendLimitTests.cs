extern alias FleetAgent;

using System.Text.Json.Nodes;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Logging.Abstractions;
using FleetAgent::Fleet.Agent.Services;

namespace Fleet.Orchestrator.Tests;

/// <summary>
/// #820: a usage-based Codex account's spend control, from the agent's reader through the
/// orchestrator's quota store, and the login an agent stands for before its first heartbeat.
/// </summary>
public sealed class ProviderSpendLimitTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-20T12:00:00Z");

    private static JsonObject Unlimited(bool? spendReached) => new()
    {
        ["planType"] = "enterprise_cbp_usage_based",
        ["primary"] = null,
        ["secondary"] = null,
        ["individualLimit"] = new JsonObject
        {
            ["limit"] = "unlimited", ["remainingPercent"] = 100, ["used"] = "0", ["resetsAt"] = 1_900_000_000L,
        },
        ["spendControlReached"] = spendReached,
    };

    /// <summary>What the Codex executor does on each update: merge, read, and send the result.</summary>
    private static (JsonObject Kept, ProviderQuotaStore Store) Apply(JsonObject? kept, ProviderQuotaStore store, JsonObject update, int minute)
    {
        var merged = kept is null ? (JsonObject)update.DeepClone() : ProviderQuotaReader.MergeCodex(kept, update);
        store.Record(ProviderQuotaReader.FromCodex(merged, T0.AddMinutes(minute)));
        return (merged, store);
    }

    [Fact]
    public void A_recovered_spend_control_on_an_unlimited_cap_clears_the_limit_and_null_says_nothing()
    {
        var store = new ProviderQuotaStore();
        var (kept, _) = Apply(null, store, Unlimited(spendReached: true), 0);
        Assert.Equal("limited", Assert.Single(store.Snapshot()).Status);

        // A turn notification with spend control unavailable keeps the limit.
        (kept, _) = Apply(kept, store, new JsonObject { ["spendControlReached"] = null, ["individualLimit"] = null }, 1);
        Assert.Equal("limited", Assert.Single(store.Snapshot()).Status);

        // The explicit recovery replaces it with an ok snapshot that has no window.
        Apply(kept, store, Unlimited(spendReached: false), 2);
        var quota = Assert.Single(store.Snapshot());
        Assert.Equal(("ok", T0.AddMinutes(2)), (quota.Status, quota.ObservedAt));
        Assert.Empty(quota.Windows);
    }

    [Fact]
    public void After_a_restart_an_agent_stands_for_its_saved_login_until_its_heartbeat_says_otherwise()
    {
        var registry = new AgentRegistry(new TaskHistoryStore(), NullLogger<AgentRegistry>.Instance);
        registry.PreloadFromDbConfig(new Agent
        {
            Name = "agent1", DisplayName = "agent1", Role = "developer", Model = "gpt-5", Provider = "codex",
            ContainerName = "fleet-agent1", MemoryLimitMb = 512, CredentialProfile = "work",
        });
        registry.PreloadFromDbConfig(new Agent
        {
            Name = "agent2", DisplayName = "agent2", Role = "developer", Model = "gpt-5", Provider = "codex",
            ContainerName = "fleet-agent2", MemoryLimitMb = 512,
        });
        AgentStateOf(registry, "agent1", ("work", "codex"));
        AgentStateOf(registry, "agent2", (null, null));

        // The running agent is authoritative: here it still runs on the default login.
        registry.UpdateAgent(new Fleet.Contracts.AgentHeartbeat("agent1", "idle", T0));
        AgentStateOf(registry, "agent1", (null, null));
        // A later preload never overrides what a heartbeat said.
        registry.PreloadFromDbConfig(new Agent
        {
            Name = "agent1", DisplayName = "agent1", Role = "developer", Model = "gpt-5", Provider = "codex",
            ContainerName = "fleet-agent1", MemoryLimitMb = 512, CredentialProfile = "work",
        });
        AgentStateOf(registry, "agent1", (null, null));
        registry.UpdateAgent(new Fleet.Contracts.AgentHeartbeat("agent1", "idle", T0, CredentialProfile: "work", CredentialProvider: "codex"));
        AgentStateOf(registry, "agent1", ("work", "codex"));
    }

    private static void AgentStateOf(AgentRegistry registry, string name, (string? Profile, string? Provider) expected)
    {
        var state = registry.GetAll().Single(a => a.AgentName == name);
        Assert.Equal(expected, (state.CredentialProfile, state.CredentialProvider));
    }
}
