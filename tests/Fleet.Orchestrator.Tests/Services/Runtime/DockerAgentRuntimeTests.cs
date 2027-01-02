using System.Net.Sockets;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Services.Runtime;

/// <summary>The contract over the Docker Engine API, and the order of the calls a launch makes.</summary>
public sealed class DockerAgentRuntimeTests : AgentRuntimeContractTests
{
    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused));
    }

    private readonly FakeDockerEngine _engine = new();

    public DockerAgentRuntimeTests() => Runtime = _engine.Runtime();

    protected override IAgentRuntime Runtime { get; }

    protected override IAgentRuntime Down { get; } = new DockerAgentRuntime(
        new DockerService(NullLogger<DockerService>.Instance, new HttpClient(new Refusing()) { BaseAddress = new Uri("http://localhost") }),
        NullLogger<DockerAgentRuntime>.Instance);

    protected override Task SayAsync(string name, string line) => _engine.SayAsync(name, line);

    private AgentLaunch WithSecrets()
    {
        var launch = Launch("fleet-agent1");
        return launch with
        {
            Spec = launch.Spec with
            {
                Networks = ["fleet-net", "extra-net", SecretProxyNetwork.NetworkName], SecretNetworkAddress = "192.0.2.17",
            },
        };
    }

    [Fact]
    public async Task A_launch_creates_connects_and_starts_in_that_order_and_an_optional_network_may_be_missing()
    {
        Assert.True(await Runtime.EnsureNetworkAsync(SecretProxyNetwork.NetworkName));
        _engine.Calls.Clear();

        var launched = await Runtime.ProvisionAsync(WithSecrets());

        Assert.Null(launched.Fault);
        Assert.Equal(
            [
                "POST /containers/create",
                "POST /networks/extra-net/connect",
                $"POST /networks/{SecretProxyNetwork.NetworkName}/connect",
                "POST /containers/fleet-agent1/start",
            ],
            _engine.Calls);
    }

    [Fact]
    public async Task A_container_is_reached_by_name_on_the_ports_it_always_had_and_by_its_address_alone()
    {
        await Runtime.ProvisionAsync(Launch("fleet-agent1"));

        Assert.Equal("http://fleet-agent1:8080", Runtime.GetControlBaseUrl("fleet-agent1", 18081));
        Assert.Equal("http://127.0.0.1:18081", Runtime.GetControlBaseUrl("", 18081));
        Assert.Equal((8091, 8091), (Runtime.GetJournalFilesPort(18081), Runtime.GetJournalFilesPort(18082)));
        Assert.Null(Runtime.AuthTokenHashes);
    }

    [Fact]
    public async Task The_host_port_and_the_log_limits_reach_Docker()
    {
        await Runtime.ProvisionAsync(Launch("fleet-agent1") with { LogMaxSize = "50m", LogMaxFile = "7" });

        var host = _engine.Created.GetProperty("HostConfig");
        var log = host.GetProperty("LogConfig").GetProperty("Config");
        Assert.Equal("50m", log.GetProperty("max-size").GetString());
        Assert.Equal("7", log.GetProperty("max-file").GetString());
        var port = Assert.Single(host.GetProperty("PortBindings").GetProperty("8080/tcp").EnumerateArray());
        Assert.Equal("18081", port.GetProperty("HostPort").GetString());
    }

    [Fact]
    public async Task Without_its_secret_address_the_container_is_removed_and_never_started()
    {
        var launched = await Runtime.ProvisionAsync(WithSecrets());

        Assert.Equal(AgentLaunchFault.SecretNetworkUnavailable, launched.Fault);
        Assert.Equal("DELETE /containers/fleet-agent1", _engine.Calls[^1]);
        Assert.DoesNotContain(_engine.Calls, c => c.EndsWith("/start", StringComparison.Ordinal));
        Assert.Null(await Runtime.InspectAsync("fleet-agent1"));
    }

    [Fact]
    public async Task A_container_that_does_not_start_is_reported_with_its_id_and_kept()
    {
        _engine.FailsOn = "/start";

        var launched = await Runtime.ProvisionAsync(Launch("fleet-agent1"));

        Assert.Equal(AgentLaunchFault.NotStarted, launched.Fault);
        var kept = (await Runtime.InspectAsync("fleet-agent1"))!;
        Assert.Equal((launched.Id, "created", false, null), (kept.Id, kept.Status, kept.Running, kept.StartedAt));
    }

    /// <summary>It exists, so a provision still refuses; nothing about it is proven, so nothing starts it.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"Id":7,"Name":"no-slash","State":[],"Config":[],"Mounts":{}}""")]
    [InlineData("""{"Id":"a","Config":{"Labels":{"example":1}}}""")]
    [InlineData("""{"Id":"a","Config":{"Env":[1]}}""")]
    public void An_unreadable_inspection_is_an_instance_that_proves_nothing(string inspect) =>
        Assert.Equal(new AgentInstance(null, null, null, false, null, null, null, null, null), DockerAgentRuntime.Read(inspect));

    [Fact]
    public void Labels_are_read_and_none_is_not_the_same_as_unknown()
    {
        Assert.Equal("x", DockerAgentRuntime.Read("""{"Config":{"Labels":{"example":"x"}}}""").Labels!["example"]);
        Assert.Empty(DockerAgentRuntime.Read("""{"Config":{"Labels":null}}""").Labels!);
        Assert.Null(DockerAgentRuntime.Read("{}").Labels);
    }

    [Fact]
    public void A_mount_is_read_only_only_when_Docker_says_so()
    {
        var instance = DockerAgentRuntime.Read(
            """{"Mounts":[{"Destination":"/a","RW":false},{"Destination":"/b","RW":true},{"Destination":"/c"}]}""");

        Assert.Equal([true, false, false], instance.Mounts!.Select(m => m.ReadOnly));
        Assert.Null(instance.Spec);
    }
}
