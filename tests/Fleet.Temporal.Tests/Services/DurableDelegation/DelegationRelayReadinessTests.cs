using System.Reflection;
using Fleet.Shared;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;

namespace Fleet.Temporal.Tests.Services.DurableDelegation;

/// <summary>
/// When the real relay says it is ready: only once the bridge has fetched its configuration from
/// the orchestrator AND there is an escalation target to send a timeout notice to. The durable
/// service sends nothing before that (<see cref="DurableDelegationStartUpTests"/>).
/// </summary>
[Collection("fleet-workflow-config-static")]
public sealed class DelegationRelayReadinessTests : IDisposable
{
    private static void Reset(string? ctoAgent, bool loaded)
    {
        typeof(FleetWorkflowConfig)
            .GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!
            .SetValue(null, ctoAgent is null ? null : new FleetWorkflowOptions { CtoAgent = ctoAgent });
        typeof(FleetWorkflowConfig)
            .GetField("_peerConfigLoaded", BindingFlags.NonPublic | BindingFlags.Static)!
            .SetValue(null, loaded ? 1 : 0);
    }

    public void Dispose() => Reset(null, loaded: false);

    private static IDelegationRelay Relay() => new DelegationRelay(
        Options.Create(new RabbitMqOptions()), Options.Create(new TemporalBridgeOptions()),
        Substitute.For<IConnectionFactory>(), Substitute.For<IHttpClientFactory>(),
        NullLogger<DelegationRelay>.Instance);

    [Fact]
    public async Task CommandLineOnlyLocalBroker_StartsAndReceivesPeerChanges()
    {
        Reset("", loaded: false);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "broker.db");
            var config = new ConfigurationBuilder().AddCommandLine(
                ["--Broker:Backend=local", $"--Broker:LocalPath={path}"]).Build();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var service = new PeerConfigHostedService(NullLogger<PeerConfigHostedService>.Instance, config);
            var client = (PeerConfigClient)typeof(PeerConfigHostedService)
                .GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
            var received = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnKeysChanged = keys => { received.TrySetResult(keys); return Task.CompletedTask; };

            await service.StartAsync(timeout.Token);
            await using var publisher = new SqliteLocalFleetBus(path);
            await publisher.PublishAsync(OrchestratorBroker.Exchange, OrchestratorBroker.ConfigChanged,
                """{"changedKeys":["sample"]}"""u8.ToArray(), mandatory: true);
            Assert.Equal("sample", Assert.Single(await received.Task.WaitAsync(timeout.Token)));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void TheRelayIsNotReady_UntilThePeerConfigurationIsLoaded()
    {
        Reset(null, loaded: false);
        Assert.False(Relay().Ready);

        // A target known from the start-up options alone is not the deployment's configuration.
        Reset("coordinator", loaded: false);
        Assert.False(Relay().Ready);

        FleetWorkflowConfig.MarkPeerConfigLoaded();
        Assert.True(FleetWorkflowConfig.PeerConfigLoaded);
        Assert.True(Relay().Ready);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void TheRelayIsNotReady_WithoutAnEscalationTarget(string ctoAgent)
    {
        Reset(ctoAgent, loaded: true);
        Assert.False(Relay().Ready);

        Reset(null, loaded: true);
        Assert.False(Relay().Ready);
    }

    [Fact]
    public async Task CoordinatorCreatedWhileSubscriptionBinds_IsInTheInitialSnapshot()
    {
        Reset("", loaded: false);
        var logger = NullLogger<PeerConfigHostedService>.Instance;
        var client = new PeerConfigClient("http://localhost", "", "", "", [], [], logger);
        await using var service = new PeerConfigHostedService(logger, client);
        var coordinator = "";

        await service.StartAsync(
            bindAsync: _ =>
            {
                // The config changes before the queue is bound, so no event reaches the bridge.
                coordinator = "coordinator";
                return Task.FromResult<string?>("config-queue");
            },
            bootstrapAsync: _ => client.OnChanged!(new(new() { ["FLEET_CTO_AGENT"] = coordinator }, new())),
            consumeAsync: (_, _) => Task.CompletedTask,
            cancellationToken: CancellationToken.None);

        Assert.Equal("coordinator", FleetWorkflowConfig.Instance.CtoAgent);
        Assert.True(Relay().Ready);
    }

    [Fact]
    public async Task CoordinatorChangeDuringBootstrap_WinsOverTheDelayedInitialSnapshot()
    {
        Reset("", loaded: false);
        var logger = NullLogger<PeerConfigHostedService>.Instance;
        var client = new PeerConfigClient("http://localhost", "", "", "", [], [], logger);
        await using var service = new PeerConfigHostedService(logger, client);
        var bound = false;
        var consuming = false;
        var queuedChange = false;
        Task Apply(string name) => client.OnChanged!(new(new() { ["FLEET_CTO_AGENT"] = name }, new()));

        await service.StartAsync(
            bindAsync: _ =>
            {
                bound = true;
                return Task.FromResult<string?>("config-queue");
            },
            bootstrapAsync: async _ =>
            {
                Assert.True(bound);
                // One change arrives while the initial HTTP response still holds the old value.
                if (consuming) await Apply("new-coordinator");
                else queuedChange = true;
                await Apply("old-coordinator");
            },
            consumeAsync: async (queue, _) =>
            {
                Assert.Equal("config-queue", queue);
                consuming = true;
                if (queuedChange) await Apply("new-coordinator");
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal("new-coordinator", FleetWorkflowConfig.Instance.CtoAgent);
        Assert.True(Relay().Ready);
    }

    [Fact]
    public async Task StartupWithoutACoordinator_HoldsTheRelayUntilAConfigUpdate()
    {
        Reset("", loaded: false);
        var logger = NullLogger<PeerConfigHostedService>.Instance;
        // No external dependencies: skip the fetch and broker connection, then deliver snapshots
        // through the callback used by the real config.changed consumer.
        var client = new PeerConfigClient("http://localhost", "", "", "", [], [], logger);
        await using var service = new PeerConfigHostedService(logger, client);
        await service.StartAsync(CancellationToken.None);
        Assert.False(FleetWorkflowConfig.PeerConfigLoaded);
        Assert.False(Relay().Ready);

        await client.OnChanged!(new(new() { ["FLEET_CTO_AGENT"] = " " }, new()));
        Assert.False(FleetWorkflowConfig.PeerConfigLoaded);

        await client.OnChanged!(new(new() { ["FLEET_CTO_AGENT"] = "coordinator" }, new()));
        Assert.Equal("coordinator", FleetWorkflowConfig.Instance.CtoAgent);
        Assert.True(FleetWorkflowConfig.PeerConfigLoaded);
        Assert.True(Relay().Ready);
    }
}
