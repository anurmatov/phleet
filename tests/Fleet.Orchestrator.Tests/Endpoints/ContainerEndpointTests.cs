using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Fleet.Orchestrator.Tests.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Endpoints;

public sealed class ContainerEndpointTests
{
    private const string Path = "/api/containers";
    private static readonly string Service = new('a', 64);
    private static readonly string Protected = new('b', 64);
    private static readonly string Worker = new('c', 64);
    private static readonly string Foreign = new('d', 64);

    private sealed class Notifier : IAclChangeNotifier
    {
        public Task PublishAclChangedAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Engine : HttpMessageHandler
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public bool WrongDirectory, WrongWorkspace, Replaced, NoStats, AgentRunning, ForeignConfig;
        public bool GeneratedNames, OneOff, MissingConfig, Stopped;
        public string ProtectedService = "fleet-orchestrator";
        public string ServiceLabel = "fleet-memory";
        public string? ListQuery;
        private int _samples;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Enqueue(path);
            if (path == "/v1.41/containers/json")
            {
                ListQuery = request.RequestUri.Query;
                // Even an unexpected match from the daemon must pass inspection.
                return Json(new[] { Service, Protected, Foreign }.Select(id => new { Id = id }));
            }
            var id = path.Split('/')[3];
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (path.EndsWith("/stats"))
            {
                if (NoStats) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                int tick = id == Service ? Interlocked.Increment(ref _samples) : 1;
                return Json(new
                {
                    cpu_stats = new { cpu_usage = new { total_usage = tick * 20 }, system_cpu_usage = tick * 200, online_cpus = 4 },
                    memory_stats = new { usage = 300, stats = new { inactive_file = 50 } },
                });
            }
            if (path.EndsWith("/logs"))
            {
                static byte[] Frame(byte channel, string text)
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    return [channel, 0, 0, 0, 0, 0, 0, (byte)bytes.Length, ..bytes];
                }
                byte[] frame = [..Frame(1, "hidden-"), ..Frame(2, "info: ready\n"), ..Frame(1, "value\n")];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(frame) });
            }
            var (service, actualId) = id switch
            {
                _ when id == Service || id == "fleet-memory" => ("fleet-memory", Replaced ? Foreign : Service),
                _ when id == Worker || id == "fleet-agent1" => ("fleet-agent1", Worker),
                _ when id == Protected || id == "fleet-orchestrator" => (ProtectedService, Protected),
                _ when id == Foreign || id == "fleet-telegram" => ("fleet-telegram", Foreign),
                _ => ("", ""),
            };
            if (service.Length == 0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var agent = actualId == Worker;
            var name = !agent && GeneratedNames ? $"fleet-{service}-1" : service;
            return Json(new
            {
                Id = actualId, Name = "/" + name, RestartCount = 3,
                State = new { Status = (agent && !AgentRunning) || (actualId == Service && Stopped) ? "exited" : "running", Health = new { Status = "healthy" }, StartedAt = "2026-01-01T00:00:00Z" },
                Config = new
                {
                    Image = "example:1",
                    Env = new[] { "EXAMPLE_SECRET=hidden-value", "RabbitMq__Host=rabbitmq", "CUSTOM_REF=private-example" },
                    Labels = agent ? null : new Dictionary<string, string>
                    {
                        ["com.docker.compose.project"] = actualId == Foreign ? "other" : "fleet",
                        ["com.docker.compose.project.working_dir"] = WrongDirectory ? "/elsewhere" : "/state",
                        ["com.docker.compose.project.config_files"] = MissingConfig ? "" : ForeignConfig ? "/elsewhere/compose.yml" : "/state/docker-compose.yml",
                        ["com.docker.compose.service"] = actualId == Service ? ServiceLabel : service,
                        ["com.docker.compose.oneoff"] = OneOff ? "True" : "False",
                    },
                },
                Mounts = new[]
                {
                    new { Type = "bind", Source = WrongWorkspace ? "/other" : "/state/workspaces/fleet-agent1", Destination = "/workspace", RW = true },
                    new { Type = "bind", Source = "/state/workspaces/fleet-agent1/.generated/appsettings.json", Destination = "/app/appsettings.json", RW = false },
                },
            });
        }

        private static Task<HttpResponseMessage> Json(object value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
    }

    private static Task<SignInHost> Host(Engine engine, bool required = true) =>
        SignInHost.StartAsync(durable: true, serviceToken: required ? SignInHost.ServiceToken : null, configure: b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = "/state",
                ["COMPOSE_PROJECT_NAME"] = "fleet",
            });
            b.Services.AddSingleton(new DockerService(NullLogger<DockerService>.Instance,
                new HttpClient(engine) { BaseAddress = new Uri("http://localhost") }));
            b.Services.AddMemoryCache();
            b.Services.AddScoped<ContainerInventory>();
            b.Services.AddSingleton<ContainerProvisioningService>();
            b.Services.AddSingleton<IAclChangeNotifier, Notifier>();
            b.Services.AddAgentWrites();
        }, map: app => app.MapContainerEndpoints());

    [Fact]
    public async Task OnlySignedInBrowserOwnerCanReadOrWrite()
    {
        var engine = new Engine();
        await using var host = await Host(engine);
        var (cookie, _, _, access) = await host.EnrolledAppAsync();
        var restart = $"{Path}/{Service}/restart";
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Get, Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, Path, edge: false)).StatusCode);
        foreach (var bearer in new[] { SignInHost.ServiceToken, access })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, Path, bearer)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, restart, bearer)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, restart, cookie: cookie)).StatusCode);
        Assert.Empty(engine.Calls);
    }

    [Fact]
    public async Task OpenModeCannotExposeDocker()
    {
        var engine = new Engine();
        await using var host = await Host(engine, required: false);
        var cookie = await host.SignInBrowserAsync(null);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, Path, cookie: cookie)).StatusCode);
        Assert.Empty(engine.Calls);
    }

    [Fact]
    public async Task InventoryVerifiesComposeAndAgentOwnershipAndSamplesOnlyRunningContainers()
    {
        var engine = new Engine();
        await using var host = await Host(engine);
        await host.SeedAgentAsync("agent1", false);
        var cookie = await host.SignInBrowserAsync();
        async Task<FleetContainer[]> List()
        {
            var response = await host.SendAsync(HttpMethod.Get, Path, cookie: cookie);
            response.EnsureSuccessStatusCode();
            Assert.DoesNotContain("hidden-value", await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<FleetContainer[]>())!;
        }
        var rows = await List();
        Assert.Equal(3, rows.Length);
        Assert.Null(rows.Single(r => r.Id == Service).CpuPercent);
        Assert.Empty(rows.Single(r => r.Id == Protected).Actions);
        Assert.Equal(["start"], rows.Single(r => r.Id == Worker).Actions);
        var sample = (await List()).Single(r => r.Id == Service);
        Assert.Equal(40d, sample.CpuPercent);
        Assert.Equal(250, sample.MemoryBytes);
        Assert.DoesNotContain(engine.Calls, c => c.EndsWith($"{Worker}/stats") || c.EndsWith($"{Foreign}/stats"));
        engine.NoStats = true;
        engine.WrongWorkspace = true;
        rows = await List();
        Assert.DoesNotContain(rows, r => r.Id == Worker);
        Assert.All(rows, r => Assert.Null(r.MemoryBytes));
        engine.ForeignConfig = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.SendAsync(HttpMethod.Get, Path, cookie: cookie)).StatusCode);
        engine.ForeignConfig = false;
        engine.WrongDirectory = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.SendAsync(HttpMethod.Get, Path, cookie: cookie)).StatusCode);
    }

    [Theory]
    [InlineData("fleet-dashboard")]
    [InlineData("fleet-orchestrator")]
    [InlineData("fleet-mysql")]
    public async Task GeneratedNamesUseServiceLabelsForDiscoveryAndProtection(string protectedService)
    {
        var engine = new Engine { GeneratedNames = true, ProtectedService = protectedService, Stopped = true };
        await using var host = await Host(engine);
        var cookie = await host.SignInBrowserAsync();
        var response = await host.SendAsync(HttpMethod.Get, Path, cookie: cookie);
        response.EnsureSuccessStatusCode();
        var rows = (await response.Content.ReadFromJsonAsync<FleetContainer[]>())!;
        Assert.Equal(2, rows.Length);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(engine.ListQuery);
        Assert.Equal("true", query["all"].ToString());
        using var filters = JsonDocument.Parse(query["filters"].ToString());
        Assert.Equal("com.docker.compose.project=fleet", filters.RootElement.GetProperty("label")[0].GetString());
        var row = rows.Single(r => r.Name == "fleet-fleet-memory-1");
        Assert.Equal("Core", row.Group);
        Assert.Equal(["start"], row.Actions);
        Assert.Empty(rows.Single(r => r.Name == $"fleet-{protectedService}-1").Actions);
        Assert.Equal(HttpStatusCode.Conflict, (await host.SendAsync(HttpMethod.Post, $"{Path}/{Protected}/restart",
            cookie: cookie, requestHeader: true)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Post, $"{Path}/{Service}/start",
            cookie: cookie, requestHeader: true)).StatusCode);
        Assert.Contains($"/v1.41/containers/{Service}/start", engine.Calls);
        Assert.DoesNotContain(engine.Calls, c => c.Contains("/containers/fleet-"));
    }

    [Fact]
    public async Task UnverifiedComposeLabelsNeverGrantActions()
    {
        var engine = new Engine { ServiceLabel = "unknown" };
        await using var host = await Host(engine);
        var cookie = await host.SignInBrowserAsync();
        async Task Refused() => Assert.Equal(HttpStatusCode.NotFound,
            (await host.SendAsync(HttpMethod.Post, $"{Path}/{Service}/restart", cookie: cookie, requestHeader: true)).StatusCode);
        await Refused();
        engine.ServiceLabel = "fleet-memory";
        engine.OneOff = true;
        await Refused();
        engine.OneOff = false;
        engine.MissingConfig = true;
        await Refused();
        engine.MissingConfig = false;
        engine.WrongDirectory = true;
        await Refused();
        Assert.All(engine.Calls, c => Assert.EndsWith("/json", c));
    }

    [Fact]
    public async Task ActionsAreStateCheckedAndPinnedToTheVerifiedId()
    {
        var engine = new Engine();
        await using var host = await Host(engine);
        var cookie = await host.SignInBrowserAsync();
        async Task<HttpStatusCode> Post(string id, string action) =>
            (await host.SendAsync(HttpMethod.Post, $"{Path}/{id}/{action}", cookie: cookie, requestHeader: true)).StatusCode;

        Assert.Equal(HttpStatusCode.NotFound, await Post("fleet-memory", "stop"));
        Assert.Empty(engine.Calls);
        Assert.Equal(HttpStatusCode.Conflict, await Post(Protected, "restart"));
        Assert.Equal(HttpStatusCode.NotFound, await Post(Foreign, "restart"));
        Assert.Equal(HttpStatusCode.Conflict, await Post(Service, "start"));
        Assert.Equal(HttpStatusCode.Conflict, await Post(Service, "remove"));
        Assert.Equal(HttpStatusCode.NoContent, await Post(Service, "restart"));
        engine.Replaced = true;
        Assert.Equal(HttpStatusCode.NotFound, await Post(Service, "stop"));
        Assert.Equal($"/v1.41/containers/{Service}/restart", Assert.Single(engine.Calls, c => !c.EndsWith("/json")));
    }

    [Fact]
    public async Task StartingAnAgentStillRequiresAppliedProviderVerification()
    {
        var engine = new Engine();
        await using var host = await Host(engine);
        await host.SeedAgentAsync("agent1", false);
        using var scope = host.Services.CreateScope();
        var agent = await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Agents.SingleAsync();
        host.Services.GetRequiredService<AgentRegistry>().PreloadFromDbConfig(agent);
        var cookie = await host.SignInBrowserAsync();
        var result = await host.SendAsync(HttpMethod.Post, $"{Path}/{Worker}/start", cookie: cookie, requestHeader: true);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.DoesNotContain(engine.Calls, c => c.EndsWith("/start"));

        engine.AgentRunning = true;
        var stop = await host.SendAsync(HttpMethod.Post, $"{Path}/{Worker}/stop", cookie: cookie, requestHeader: true);
        Assert.Equal(HttpStatusCode.NoContent, stop.StatusCode);
        Assert.Contains($"/v1.41/containers/{Worker}/stop", engine.Calls);
        Assert.True(host.Services.GetRequiredService<OperatorStops>().Contains(agent.Name));
    }

    [Fact]
    public async Task LogsAreLimitedToVerifiedContainersAndSameOriginOwner()
    {
        var engine = new Engine();
        await using var host = await Host(engine);
        var client = host.SocketClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var cookie = await host.SignInBrowserAsync();
        Task<WebSocket> Connect(string id) => client.ConnectAsync(new Uri($"ws://localhost/ws/containers/{id}/logs"), deadline.Token);
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(Service));
        client.ConfigureRequest = request =>
        {
            request.Headers["Cookie"] = CallerAuthenticator.SessionCookie + "=" + cookie;
            request.Headers["Origin"] = "http://localhost";
        };
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(Foreign));
        using var socket = await Connect(Service);
        var buffer = new byte[256];
        var result = await socket.ReceiveAsync(buffer, deadline.Token);
        Assert.Equal("info: ready", Encoding.UTF8.GetString(buffer, 0, result.Count));
        result = await socket.ReceiveAsync(buffer, deadline.Token);
        Assert.Equal("[sensitive log entry hidden]", Encoding.UTF8.GetString(buffer, 0, result.Count));
        Assert.DoesNotContain(engine.Calls, c => c.EndsWith($"{Foreign}/logs"));
    }

    [Fact]
    public void RoutineDiagnosticsRemainReadable()
    {
        var filter = new ContainerLogFilter(["ASPNETCORE_ENVIRONMENT=Production", "RabbitMq__Host=rabbitmq",
            "ASPNETCORE_URLS=http://+:3600", "WORKDIR=/workspace/project", "EXAMPLE_PASSWORD=1234"]);
        foreach (var line in new[]
        {
            "Hosting environment: Production", "Connected to rabbitmq", "Listening on http://+:3600",
            "Working in /workspace/project", "Token refresh completed", "Password rotation completed",
            "Secret store ready", "Signature verification failed", "Processing index-update: 4 files",
            "Task 12345678-1234-4321-a123-0123456789ab finished", "Commit " + new string('a', 40),
            "Container " + new string('b', 64), "Started ReallyLongDescriptiveWorkflowNameForReview",
        })
            Assert.Equal(line, filter.Filter(line));
    }

    [Fact]
    public async Task CustomRefsAndBindingsAreSensitiveEvenWithoutStandardKeyNames()
    {
        await using var host = await Host(new Engine());
        await host.SeedAgentAsync("agent1", false);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        db.AgentEnvRefs.Add(new AgentEnvRef { Agent = await db.Agents.SingleAsync(), EnvKeyName = "CUSTOM_REF" });
        db.SecretBindings.Add(new SecretBinding { EnvKeyName = "BOUND_REF", Hosts = "example.invalid" });
        await db.SaveChangesAsync();
        var filter = await ContainerLogFilter.CreateAsync(["CUSTOM_REF=private-example", "BOUND_REF=short", "MODE=Production"],
            db, CancellationToken.None);
        Assert.Equal("[sensitive log entry hidden]", filter.Filter("found private-example"));
        Assert.Equal("[sensitive log entry hidden]", filter.Filter("found short"));
        Assert.Equal("Production", filter.Filter("Production"));
    }

    [Fact]
    public void LogFilterSuppressesSensitiveValuesAndMultilineKeys()
    {
        var filter = new ContainerLogFilter(["EXAMPLE_SECRET=hidden-value", "EXAMPLE_PASSWORD=1234"]);
        foreach (var text in new[] { "some hidden-value", "Authorization: Bearer example", "X-Example: value",
            "found 1234", "Bearer example", "api_key=example", "AuthToken: example", "https://user:pass@example.invalid",
            "fa1.example", "cj1.example", "https://example.invalid/bot12345:example-value/get",
            "fleet_placeholder_example", "password=example", "-----BEGIN PRIVATE KEY-----", "key data", "-----END PRIVATE KEY-----" })
            Assert.Equal("[sensitive log entry hidden]", filter.Filter(text));
        Assert.Equal("info: ready", filter.Filter("info: ready"));
    }
}
