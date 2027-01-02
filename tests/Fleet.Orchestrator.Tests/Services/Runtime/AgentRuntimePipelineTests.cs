using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Services.Runtime;

/// <summary>
/// Provisioning and the lifecycle over a runtime that is not Docker: the same answers, and not one
/// Docker call. What they send Docker is pinned by the provisioning tests beside these.
/// </summary>
public sealed class AgentRuntimePipelineTests : IAsyncLifetime
{
    private const string Container = "fleet-agent1";

    private readonly InMemoryAgentRuntime _runtime = new();
    private readonly ProvisioningHarness _harness;

    public AgentRuntimePipelineTests() => _harness = ProvisioningHarness.Create(runtime: _runtime);

    public Task InitializeAsync() => _harness.SeedAsync(db => db.Agents.Add(new Agent
    {
        Name = "agent1", DisplayName = "agent1", ShortName = "agent1", Role = "tester", Model = "sonnet",
        Provider = "claude", ContainerName = Container, MemoryLimitMb = 512, HostPort = 9001,
    }));

    public async Task DisposeAsync()
    {
        Assert.Equal(0, _harness.DockerRequestCount);
        await _harness.DisposeAsync();
    }

    private async Task<AgentInstance> InstanceAsync() => (await _runtime.InspectAsync(Container))!;

    [Fact]
    public async Task An_agent_is_previewed_provisioned_reprovisioned_and_deprovisioned()
    {
        var service = _harness.Service;
        Assert.Equal(["container not found — not running"], (await service.PreviewAsync("agent1")).Diffs);

        var provisioned = await service.ProvisionAsync("agent1");
        Assert.True(provisioned.Success, provisioned.Message);
        var first = await InstanceAsync();
        Assert.StartsWith($"container '{Container}' created and started (id={first.Id![..12]}, networks=[", provisioned.Message);
        Assert.Empty((await service.PreviewAsync("agent1")).Diffs);
        Assert.Contains("already exists", (await service.ProvisionAsync("agent1")).Message);

        var all = Assert.Single(await service.ReprovisionRunningAsync());
        Assert.True(all.Success, all.Message);
        var second = await InstanceAsync();
        Assert.NotEqual(first.Id, second.Id);

        Assert.True((await service.DeprovisionAsync("agent1")).Success);
        Assert.Null(await _runtime.InspectAsync(Container));
        Assert.Equal(ProvisionFailure.ContainerNotFound, (await service.DeprovisionAsync("agent1")).Failure);
        Assert.Empty(await service.ReprovisionRunningAsync());
    }

    [Theory]
    [InlineData(AgentLaunchFault.NotCreated, "Docker API failed to create container — check orchestrator logs")]
    [InlineData(AgentLaunchFault.NotStarted, "but failed to start — check Docker logs")]
    [InlineData(AgentLaunchFault.SecretNetworkUnavailable, "secret_proxy_network_unavailable: could not attach")]
    public async Task A_launch_that_fails_is_never_reported_as_a_running_agent(AgentLaunchFault fault, string message)
    {
        _runtime.LaunchFault = fault;

        var result = await _harness.Service.ProvisionAsync("agent1");

        Assert.False(result.Success);
        Assert.Contains(message, result.Message);
        Assert.Empty((await _runtime.ListRunningAsync())!);
    }

    [Fact]
    public async Task The_lifecycle_stops_starts_and_restarts_the_verified_instance_and_no_other()
    {
        Assert.True((await _harness.Service.ProvisionAsync("agent1")).Success);
        _harness.Registry.PreloadFromDbConfig(new Agent
        {
            Name = "agent1", DisplayName = "agent1", ShortName = "agent1", Role = "tester", Model = "sonnet", ContainerName = Container,
        });
        var lifecycle = new AgentLifecycle(
            _harness.Services.GetRequiredService<IServiceScopeFactory>(), _harness.Registry, _runtime, _harness.Service,
            new OperatorStops(), null!);
        var old = await InstanceAsync();

        Assert.True((await lifecycle.StopAsync("agent1", old.Id)).Saved);
        Assert.Equal("exited", await lifecycle.DescribeContainerAsync(Container));
        Assert.True((await lifecycle.StartAsync("agent1", old.Id)).Saved);
        Assert.True((await lifecycle.RestartAsync("agent1", old.Id)).Saved);
        Assert.Equal((old.Id, true), ((await InstanceAsync()).Id, (await InstanceAsync()).Running));

        Assert.True((await _harness.Service.ReprovisionAsync("agent1")).Success);
        var current = await InstanceAsync();

        Assert.False((await lifecycle.StopAsync("agent1", old.Id)).Saved);
        Assert.Equal("container_changed", (await lifecycle.RestartAsync("agent1", old.Id)).Fault!.Code);
        var untouched = await InstanceAsync();
        Assert.Equal((current.Id, true, current.StartedAt), (untouched.Id, untouched.Running, untouched.StartedAt));
    }
}
