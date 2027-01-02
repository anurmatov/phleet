using System.Net.WebSockets;
using System.Text;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Orchestrator.Tests.Services.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary><c>/ws/logs/{agent}</c> finds the agent and its log through the <see cref="IAgentRuntime"/> alone.</summary>
public sealed class AgentLogSocketTests : IAsyncLifetime
{
    private const string Container = "fleet-agent1";
    private const string Hidden = "[sensitive log entry hidden]";

    private static readonly AgentLaunch Launch = new(
        Container,
        new ContainerSpec(
            "example/agent:1", 512L << 20, ["EXAMPLE_SECRET=hidden-value"],
            [$"/state/workspaces/{Container}:/workspace", $"/state/workspaces/{Container}/.generated/appsettings.json:/app/appsettings.json:ro"],
            ["fleet-net"]),
        HostPort: 18081);

    private readonly FakeDockerEngine _docker = new();
    private readonly InMemoryAgentRuntime _memory = new();
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _deadline.Dispose();
        return Task.CompletedTask;
    }

    private async Task<SignInHost> HostAsync(IAgentRuntime runtime)
    {
        var host = await SignInHost.StartAsync(durable: true, configure: builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Provisioning:BaseDir"] = "/state" });
            builder.Services.AddSingleton(new DockerService(
                NullLogger<DockerService>.Instance, new HttpClient(_docker) { BaseAddress = new Uri("http://localhost") }));
            builder.Services.AddSingleton(runtime);
            builder.Services.AddMemoryCache();
            builder.Services.AddScoped<ContainerInventory>();
        }, map: app => app.MapLiveSocketEndpoints());
        await host.SeedAgentAsync("agent1", false);
        return host;
    }

    private async Task<WebSocket> ConnectAsync(SignInHost host, string agent)
    {
        var cookie = await host.SignInBrowserAsync();
        var client = host.SocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers["Cookie"] = CallerAuthenticator.SessionCookie + "=" + cookie;
            request.Headers["Origin"] = "http://localhost";
        };
        return await client.ConnectAsync(new Uri($"ws://localhost/ws/logs/{agent}"), _deadline.Token);
    }

    /// <summary>The next line, or null when the stream is over.</summary>
    private async Task<string?> ReadAsync(WebSocket socket)
    {
        var buffer = new byte[1024];
        try
        {
            var frame = await socket.ReceiveAsync(buffer, _deadline.Token);
            return frame.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(buffer, 0, frame.Count) : null;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            return null;
        }
    }

    [Theory]
    [InlineData("agent1")]
    [InlineData("AGENT1")]
    public async Task An_agent_outside_Docker_streams_its_log_without_one_Docker_request(string agent)
    {
        Assert.Null((await _memory.ProvisionAsync(Launch)).Fault);
        _memory.Say(Container, "info: ready");
        _memory.Say(Container, "found hidden-value");
        await using var host = await HostAsync(_memory);

        using var socket = await ConnectAsync(host, agent);

        Assert.Equal("info: ready", await ReadAsync(socket));
        Assert.Equal(Hidden, await ReadAsync(socket));
        _memory.Say(Container, "info: later");
        Assert.Equal("info: later", await ReadAsync(socket));
        Assert.Empty(_docker.Calls);
    }

    [Fact]
    public async Task A_Docker_agent_is_inspected_by_name_and_followed_by_id()
    {
        var runtime = _docker.Runtime();
        var launched = await runtime.ProvisionAsync(Launch);
        await _docker.SayAsync(Container, "info: ready");
        await _docker.SayAsync(Container, "found hidden-value");
        await using var host = await HostAsync(runtime);
        _docker.Calls.Clear();

        using var socket = await ConnectAsync(host, "agent1");

        Assert.EndsWith(" info: ready", await ReadAsync(socket));
        Assert.Equal(Hidden, await ReadAsync(socket));
        Assert.Equal([$"GET /containers/{Container}/json", $"GET /containers/{launched.Id}/logs"], _docker.Calls);
    }

    /// <summary>Each is one thing that proves the instance is the agent provisioned here, taken away.</summary>
    [Theory]
    [InlineData("another name")]
    [InlineData("no id")]
    [InlineData("a short id")]
    [InlineData("a Compose service")]
    [InlineData("labels unknown")]
    [InlineData("environment unknown")]
    [InlineData("mounts unknown")]
    [InlineData("no workspace")]
    [InlineData("another workspace")]
    [InlineData("a second workspace")]
    [InlineData("a volume as workspace")]
    [InlineData("other settings")]
    [InlineData("writable settings")]
    public async Task An_instance_that_is_not_proven_to_be_the_agent_has_no_log_here(string flaw)
    {
        Assert.Null((await _memory.ProvisionAsync(Launch)).Fault);
        _memory.Say(Container, "info: ready");
        _memory.Reports = given =>
        {
            var (work, settings) = (given.Mounts![0], given.Mounts[1]);
            return flaw switch
            {
                "another name" => given with { Name = "fleet-agent2" },
                "no id" => given with { Id = null },
                "a short id" => given with { Id = given.Id![..12] },
                "a Compose service" => given with
                {
                    Labels = new Dictionary<string, string?> { ["com.docker.compose.service"] = "fleet-memory" },
                },
                "labels unknown" => given with { Labels = null },
                "environment unknown" => given with { Env = null },
                "mounts unknown" => given with { Mounts = null },
                "no workspace" => given with { Mounts = [settings] },
                "another workspace" => given with { Mounts = [work with { Source = "/other" }, settings] },
                "a second workspace" => given with { Mounts = [work, work, settings] },
                "a volume as workspace" => given with { Mounts = [work with { Type = "volume" }, settings] },
                "other settings" => given with { Mounts = [work, settings with { Source = "/other.json" }] },
                "writable settings" => given with { Mounts = [work, settings with { ReadOnly = false }] },
                _ => throw new ArgumentOutOfRangeException(nameof(flaw)),
            };
        };
        await using var host = await HostAsync(_memory);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectAsync(host, "agent1"));

        Assert.Contains("404", refused.Message);
    }

    [Theory]
    [InlineData("agent2")]
    [InlineData(Container)]
    public async Task Only_the_name_of_a_configured_agent_finds_a_log(string agent)
    {
        Assert.Null((await _memory.ProvisionAsync(Launch)).Fault);
        Assert.Null((await _memory.ProvisionAsync(Launch with { Name = "agent2" })).Fault);
        await using var host = await HostAsync(_memory);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectAsync(host, agent));

        Assert.Contains("404", refused.Message);
    }

    [Fact]
    public async Task The_log_of_an_instance_that_was_replaced_meanwhile_is_not_its_successors()
    {
        Assert.Null((await _memory.ProvisionAsync(Launch)).Fault);
        _memory.Reports = verified =>
        {
            _memory.RemoveAsync(Container).Wait();
            _memory.ProvisionAsync(Launch).Wait();
            _memory.Say(Container, "info: the successor");
            return verified;
        };
        await using var host = await HostAsync(_memory);

        using var socket = await ConnectAsync(host, "agent1");

        Assert.Null(await ReadAsync(socket));
    }
}
