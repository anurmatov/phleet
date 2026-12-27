using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// #942: an agent deprovisioned on purpose reads as "not_provisioned", as one that never had a
/// container does, and never as "dead". Every other way to lose a container keeps the live status.
/// </summary>
public class AgentDeprovisionStateTests
{
    private static readonly TimeSpan LongSilent = TimeSpan.FromMinutes(10);

    /// <summary>What an agent in the harness's container reports as its container: Docker's short id.</summary>
    private const string ShortId = "0123456789ab";

    private readonly TaskHistoryStore _history = new();
    private readonly AgentRegistry _registry;

    public AgentDeprovisionStateTests() => _registry = new(_history, NullLogger<AgentRegistry>.Instance);

    private static Agent Stored(string shortName = "agent1") => new()
    {
        Name = "agent1", DisplayName = "agent1", ShortName = shortName, Role = "tester",
        Model = "sonnet", Provider = "claude", ContainerName = "fleet-agent1", MemoryLimitMb = 512, HostPort = 9001,
    };

    /// <summary>A heartbeat of an agent in the middle of a task, with every live field set.</summary>
    private static AgentHeartbeat Busy(TimeSpan ago, string name = "agent1", string container = ShortId) => new(
        name, "busy", DateTimeOffset.UtcNow - ago,
        CurrentTask: "old task", CurrentTaskId: "wf-1/step", Version: "abc123", Endpoint: "http://agent1:8080",
        ContainerName: container, Capabilities: ["reply"], Role: "tester", Model: "sonnet",
        QueuedCount: 2, QueuedMessages: [new QueuedMessageInfo("hi", "usermessage", DateTimeOffset.UtcNow)],
        BackgroundTasks: [new BackgroundTaskSummary("t1", "work", "agent", 5, null)],
        Journal: new JournalHeartbeat(true, 0, 0, 0, 0, 0), PriorityQueuedCount: 1, PlanSha256: "plan");

    // ── The registry entry ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void MarkNotProvisioned_ClearsWhatTheContainerReported_AndKeepsWhoTheAgentIs()
    {
        _registry.PreloadFromDbConfig(Stored());
        _registry.UpdateAgent(Busy(LongSilent, container: "fleet-agent1"));
        _registry.UpdateContainerStartedAt("agent1", DateTimeOffset.UtcNow);
        _registry.SetAvatarVersion("agent1", "v1");
        Assert.Equal("dead", _registry.Get("agent1")!.EffectiveStatus);

        _registry.MarkNotProvisioned("AGENT1");

        var state = _registry.Get("agent1")!;
        Assert.Equal(("not_provisioned", "not_provisioned"), (state.EffectiveStatus, state.ReportedStatus));
        Assert.Equal(DateTimeOffset.MinValue, state.LastSeen);
        Assert.Null(state.CurrentTask);
        Assert.Null(state.CurrentTaskId);
        Assert.Null(state.TaskStartedAt);
        Assert.Null(state.Version);
        Assert.Null(state.Endpoint);
        Assert.Null(state.Capabilities);
        Assert.Null(state.ContainerStartedAt);
        Assert.Equal((0, 0), (state.QueuedCount, state.PriorityQueuedCount));
        Assert.Null(state.QueuedMessages);
        Assert.Null(state.BackgroundTasks);
        Assert.Null(state.Journal);
        Assert.Null(state.StartedPlanSha256);

        Assert.Equal(("agent1", "tester", "sonnet"), (state.AgentName, state.Role, state.Model));
        Assert.Equal(("fleet-agent1", "v1", 9001), (state.ContainerName, state.AvatarVersion, state.HostPort));
    }

    [Fact]
    public void MarkNotProvisioned_OfAnAgentTheRegistryDoesNotKnow_AddsNothing()
    {
        _registry.MarkNotProvisioned("nobody");

        Assert.Empty(_registry.GetAll());
    }

    [Fact]
    public void SystemHealth_IsHealthyAgain_OnceTheDeadAgentIsMarked()
    {
        var health = new SystemHealthTool(_registry, Substitute.For<IRabbitMqStatus>());
        _registry.UpdateAgent(new AgentHeartbeat("agent2", "idle", DateTimeOffset.UtcNow));
        _registry.UpdateAgent(Busy(LongSilent));
        Assert.Contains("— DEGRADED", health.GetSystemHealth());
        Assert.Contains("**Dead (>90s silent)**: 1", health.GetSystemHealth());

        _registry.MarkNotProvisioned("agent1");

        var report = health.GetSystemHealth();
        Assert.Contains("— HEALTHY", report);
        Assert.DoesNotContain("Dead", report);
        Assert.Contains("**agent1**: not_provisioned", report);
    }

    [Fact]
    public void TheNextHeartbeats_MakeItLiveAgain_AndTheInterruptedTaskIsNotRecordedAsFinished()
    {
        _registry.UpdateAgent(Busy(LongSilent));
        _registry.MarkNotProvisioned("agent1");

        _registry.UpdateAgent(new AgentHeartbeat("agent1", "idle", DateTimeOffset.UtcNow));
        Assert.Equal("idle", _registry.Get("agent1")!.EffectiveStatus);

        var started = DateTimeOffset.UtcNow;
        _registry.UpdateAgent(new AgentHeartbeat("agent1", "busy", started, CurrentTask: "new task"));
        var state = _registry.Get("agent1")!;
        Assert.Equal(("busy", "new task", started), (state.EffectiveStatus, state.CurrentTask, state.TaskStartedAt));
        Assert.Empty(_history.GetHistory("agent1"));
    }

    // ── Which operations reset it ────────────────────────────────────────────────────────────────

    /// <summary>An agent whose container runs and whose last heartbeat is long past.</summary>
    private static async Task<ProvisioningHarness> RunningAsync(string shortName = "agent1", string container = ShortId)
    {
        var harness = ProvisioningHarness.Create();
        await harness.SeedAsync(db => db.Agents.Add(Stored(shortName)));
        harness.ContainerExists = true;
        harness.Registry.PreloadFromDbConfig(Stored(shortName));
        harness.Registry.UpdateAgent(Busy(LongSilent, shortName, container));
        return harness;
    }

    [Theory]
    [InlineData("agent1", ShortId)]
    [InlineData("a1", ShortId)] // heartbeats carry the short name, so the live entry is under that one
    [InlineData("a1", "fleet-agent1")] // CONTAINER_NAME is set in the container
    public async Task Deprovision_LeavesNoDeadEntry(string shortName, string container)
    {
        await using var harness = await RunningAsync(shortName, container);
        Assert.Equal("dead", harness.Registry.Get(shortName)!.EffectiveStatus);

        var result = await harness.Service.DeprovisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        Assert.All(harness.Registry.GetAll(), a =>
            Assert.Equal(("not_provisioned", "fleet-agent1"), (a.EffectiveStatus, a.ContainerName)));
    }

    [Fact]
    public async Task Deprovision_AfterTheShortNameWasChanged_ResetsTheRemovedContainersEntry_AndNoOther()
    {
        await using var harness = await RunningAsync("old-build");
        // Saved but not reprovisioned, so the container went on as old-build. Another agent's
        // container runs under the new name, and a third agent reports no container at all.
        await harness.MutateAsync(async db => (await db.Agents.SingleAsync()).ShortName = "new-build");
        harness.Registry.UpdateAgent(Busy(TimeSpan.Zero, "new-build", container: "fedcba987654"));
        harness.Registry.UpdateAgent(new AgentHeartbeat("agent2", "idle", DateTimeOffset.UtcNow));
        var health = new SystemHealthTool(harness.Registry, Substitute.For<IRabbitMqStatus>());
        Assert.Contains("**Dead (>90s silent)**: 1", health.GetSystemHealth());

        var result = await harness.Service.DeprovisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            [("agent1", "not_provisioned"), ("agent2", "idle"), ("new-build", "busy"), ("old-build", "not_provisioned")],
            harness.Registry.GetAll().Select(a => (a.AgentName, a.EffectiveStatus)));
        var other = harness.Registry.Get("new-build")!;
        Assert.Equal(("fedcba987654", "old task", 2), (other.ContainerName, other.CurrentTask, other.QueuedCount));
        Assert.Contains("— HEALTHY", health.GetSystemHealth());
        Assert.DoesNotContain("Dead", health.GetSystemHealth());
    }

    [Fact]
    public async Task Deprovision_OfAReplacementThatNeverReported_StillFindsTheEntry()
    {
        await using var harness = await RunningAsync("a1", container: "aaaaaaaaaaaa");
        // The entry is the previous container's: its id is not the one Docker now has.
        harness.Registry.ContainerRemoved("fleet-agent1", "aaaaaaaaaaaabbbbbbbb", replacing: true);
        Assert.Equal("dead", harness.Registry.Get("a1")!.EffectiveStatus);

        var result = await harness.Service.DeprovisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        Assert.Equal("not_provisioned", harness.Registry.Get("a1")!.EffectiveStatus);
    }

    [Fact]
    public async Task Deprovision_ThatCouldNotRemoveTheContainer_LeavesTheEntryAlone()
    {
        await using var harness = await RunningAsync();
        harness.OnDockerRequest = call => call.StartsWith("DELETE ", StringComparison.Ordinal)
            ? throw new HttpRequestException("docker is not answering")
            : Task.CompletedTask;

        var result = await harness.Service.DeprovisionAsync("agent1");

        Assert.False(result.Success);
        var state = harness.Registry.Get("agent1")!;
        Assert.Equal(("dead", "busy", "old task"), (state.EffectiveStatus, state.ReportedStatus, state.CurrentTask));
    }

    [Fact]
    public async Task Reprovision_KeepsTheLiveEntry()
    {
        await using var harness = await RunningAsync();
        harness.Registry.UpdateAgent(Busy(TimeSpan.Zero));

        var result = await harness.Service.ReprovisionAsync("agent1");

        Assert.True(result.Success, result.Message);
        Assert.Contains(harness.DockerRequests, r => r.StartsWith("DELETE ", StringComparison.Ordinal));
        // Only a heartbeat ends "not_provisioned" and none came, so it was never marked on the way.
        var state = harness.Registry.Get("agent1")!;
        Assert.Equal(("busy", "fleet-agent1"), (state.EffectiveStatus, state.ContainerName));
    }

    [Fact]
    public async Task Reprovision_WhoseNewContainerNeverCameUp_LeavesTheAgentDown_NotDeprovisioned()
    {
        await using var harness = await RunningAsync();
        harness.OnDockerRequest = call => call.EndsWith("/containers/create", StringComparison.Ordinal)
            ? throw new HttpRequestException("docker is not answering")
            : Task.CompletedTask;

        var result = await harness.Service.ReprovisionAsync("agent1");

        Assert.False(result.Success);
        Assert.StartsWith("deprovision succeeded but provision failed", result.Message);
        Assert.Equal("dead", harness.Registry.Get("agent1")!.EffectiveStatus);
    }
}
