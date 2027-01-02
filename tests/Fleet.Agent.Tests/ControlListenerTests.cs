using System.Net;
using System.Net.Sockets;
using Fleet.Agent;
using Fleet.Agent.Services.JournalFiles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Fleet.Agent.Tests;

/// <summary>Where an agent's own HTTP endpoints and its <c>fleet-journal-files</c> server listen (#1047).</summary>
public sealed class ControlListenerTests
{
    /// <summary>Takes every address and opens no socket: 8080 may be in use where the tests run.</summary>
    private sealed class NoSockets : IConnectionListenerFactory
    {
        public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken ct = default) => new(new Listener(endpoint));

        private sealed class Listener(EndPoint endpoint) : IConnectionListener
        {
            private readonly TaskCompletionSource<ConnectionContext?> _unbound = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public EndPoint EndPoint => endpoint;
            public ValueTask<ConnectionContext?> AcceptAsync(CancellationToken ct = default) => new(_unbound.Task);
            public ValueTask DisposeAsync() => UnbindAsync();

            public ValueTask UnbindAsync(CancellationToken ct = default)
            {
                _unbound.TrySetResult(null);
                return default;
            }
        }
    }

    private static int[] FreePorts(int count)
    {
        var taken = Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        foreach (var listener in taken) listener.Start();
        var ports = taken.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
        foreach (var listener in taken) listener.Stop();
        return ports;
    }

    /// <summary>A host with the agent's own control listener in front of one endpoint that says whose it is.</summary>
    private static (WebApplication App, string? Fault) Build(
        string name, (string Key, string Value)[] settings, IConnectionListenerFactory? transport = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value));
        if (transport is not null) builder.Services.AddSingleton(transport);
        var fault = ControlListener.Configure(builder.WebHost, builder.Configuration);
        var app = builder.Build();
        app.MapGet("/health", () => name);
        return (app, fault);
    }

    /// <summary>The addresses an agent with these settings listens on.</summary>
    private static async Task<string[]> ListenAsync(params (string Key, string Value)[] settings)
    {
        var (app, fault) = Build("agent1", settings, new NoSockets());
        await using (app)
        {
            Assert.Null(fault);
            await app.StartAsync();
            return [.. app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses];
        }
    }

    [Fact]
    public async Task ThePortAndTheAddressAreTheConfiguredOnes()
    {
        Assert.Equal(["http://127.0.0.1:9001"],
            await ListenAsync(("Agent:ControlPort", "9001"), ("Agent:ControlListenAddress", "127.0.0.1"), ("urls", "http://127.0.0.1:9100")));
        Assert.Equal(["http://[::]:9001"], await ListenAsync(("Agent:ControlPort", "9001"), ("Journal:FilesEnabled", "true")));
        Assert.Equal(["http://127.0.0.1:8080"], await ListenAsync(("Agent:ControlListenAddress", "127.0.0.1")));
    }

    /// <summary>What a container has always had: its environment decides, or 8080 on every address beside the files server.</summary>
    [Fact]
    public async Task WithoutTheSettingsNothingChanges()
    {
        var environment = ("urls", "http://127.0.0.1:9100");

        Assert.Equal(["http://127.0.0.1:9100"], await ListenAsync(environment));
        Assert.Equal(["http://127.0.0.1:9100"],
            await ListenAsync(environment, ("Agent:ControlPort", ""), ("Agent:ControlListenAddress", " ")));
        foreach (var server in new[] { "Journal:FilesEnabled", "Journal:SendEnabled" })
            Assert.Equal(["http://[::]:8080"], await ListenAsync(environment, (server, "true")));
    }

    [Theory]
    [InlineData("Agent:ControlPort", "0")]
    [InlineData("Agent:ControlPort", "65536")]
    [InlineData("Agent:ControlPort", "-1")]
    [InlineData("Agent:ControlPort", "http")]
    [InlineData("Agent:ControlListenAddress", "localhost")]
    [InlineData("Agent:ControlListenAddress", "127.0.0.1:8080")]
    public async Task ASettingThatCannotBeUsedIsNamed_AndItsValueIsNotRepeated(string key, string value)
    {
        var (app, fault) = Build("agent1", [(key, value)]);
        await app.DisposeAsync();

        Assert.StartsWith(key + " is not ", fault);
        Assert.EndsWith(key == "Agent:ControlPort" ? "a port (1 to 65535)." : "an IP address.", fault);
    }

    /// <summary>Two agents that are plain processes on one host, each with the ports it was given.</summary>
    [Fact]
    public async Task TwoAgentsOnOneLoopback_EachServeTheirOwnPorts()
    {
        var root = Path.Combine(TestTemp.Root, "co-located-" + Guid.NewGuid().ToString("N"));
        var ports = FreePorts(4);
        var agents = new List<(WebApplication Control, IHost Host, JournalFilesListener Files)>();
        try
        {
            foreach (var (name, control, files) in new[] { ("agent1", ports[0], ports[1]), ("agent2", ports[2], ports[3]) })
            {
                (string, string)[] settings =
                [
                    ("Agent:WorkDir", Path.Combine(root, name)), ("Telegram:AttachmentDir", Path.Combine(root, name, "attachments")),
                    ("Journal:IngestToken", $"cj1.ingest.{name}.signature"), ("Journal:ReadToken", $"cj1.read.{name}.signature"),
                    ("Journal:FilesEnabled", "true"), ("Journal:FilesPort", $"{files}"),
                    ("Agent:ControlPort", $"{control}"), ("Agent:ControlListenAddress", "127.0.0.1"),
                ];
                var (app, fault) = Build(name, settings);
                Assert.Null(fault);

                // The listener as the agent's own registration builds it.
                var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
                builder.Configuration.AddInMemoryCollection(settings.ToDictionary(s => s.Item1, s => (string?)s.Item2));
                builder.Services.AddAgentCoreServices(builder.Configuration);
                builder.Services.AddAgentDaemonServices(builder.Configuration);
                var host = builder.Build();
                var listener = host.Services.GetRequiredService<JournalFilesListener>();
                agents.Add((app, host, listener));

                await app.StartAsync();
                await listener.StartAsync(default);
                Assert.True(listener.Ready);
            }

            using var client = new HttpClient();
            Assert.Equal("agent1", await client.GetStringAsync($"http://127.0.0.1:{ports[0]}/health"));
            Assert.Equal("agent2", await client.GetStringAsync($"http://127.0.0.1:{ports[2]}/health"));
            foreach (var files in new[] { ports[1], ports[3] })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{files}{JournalFilesListener.Path}")
                {
                    Content = new StringContent(
                        """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", System.Text.Encoding.UTF8, "application/json"),
                };
                request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                using var reply = await client.SendAsync(request);
                Assert.Contains("fetch_attachment", await reply.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            foreach (var (control, host, files) in agents)
            {
                await files.DisposeAsync();
                await control.DisposeAsync();
                host.Dispose();
            }
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
