using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Endpoints;

public sealed class ConsultationTokenTests
{
    private const string OwnerPath = "/api/consultation/tokens";

    [Fact]
    public async Task Owner_mints_once_and_live_dispatch_refuses_case_collisions_and_revocation()
    {
        using var runtime = new Runtime();
        using var dockerHttp = new HttpClient(runtime) { BaseAddress = new Uri("http://localhost") };
        await using var host = await SignInHost.StartAsync(durable: true, configure: b =>
        {
            b.Services.AddOptions<RabbitMqOptions>();
            b.Services.AddSingleton<ConfigService>();
            b.Services.AddSingleton(new DockerService(NullLogger<DockerService>.Instance, dockerHttp));
        }, map: app => app.MapConsultationTokenEndpoints());

        var cookie = await host.SignInBrowserAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var a = Agent("agent-a", "Work");
        db.Agents.Add(a);
        await db.SaveChangesAsync();
        using var http = host.Client();
        var body = new { label = "sample", agentIds = new[] { a.Id } };

        using var anon = await http.SendAsync(SignInHost.Request(HttpMethod.Get, OwnerPath));
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        using var noHeader = await http.SendAsync(SignInHost.Request(HttpMethod.Post, OwnerPath, cookie: cookie, body: body));
        Assert.False(noHeader.IsSuccessStatusCode);
        using var created = await http.SendAsync(SignInHost.Request(HttpMethod.Post, OwnerPath, cookie: cookie, requestHeader: true, body: body));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);
        using var minted = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var bearer = minted.RootElement.GetProperty("token").GetString()!;
        Assert.Matches("^fc_[a-f0-9]{64}$", bearer);
        var stored = await db.ConsultationTokens.AsNoTracking().SingleAsync();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bearer))), stored.Hash);
        Assert.False(stored.MirrorTelegram);
        using var listed = await http.SendAsync(SignInHost.Request(HttpMethod.Get, OwnerPath, cookie: cookie));
        var listedBody = await listed.Content.ReadAsStringAsync();
        Assert.DoesNotContain(bearer, listedBody);
        Assert.DoesNotContain(stored.Hash, listedBody);
        using var browserSnapshot = await http.SendAsync(SignInHost.Request(HttpMethod.Get, ConsultationToken.PeerPath, cookie: cookie));
        Assert.Equal(HttpStatusCode.Unauthorized, browserSnapshot.StatusCode);
        using var peerSnapshot = await http.SendAsync(SignInHost.Request(HttpMethod.Get, ConsultationToken.PeerPath, bearer: SignInHost.ConfigToken));
        Assert.Equal(stored.Hash, (await peerSnapshot.Content.ReadFromJsonAsync<ConsultationTokenHash[]>())!.Single().Hash);

        var path = $"{ConsultationToken.PeerPath}/{stored.Id}/validate";
        async Task<HttpResponseMessage> Validate(string? target = null) => await http.SendAsync(SignInHost.Request(
            HttpMethod.Post, path, bearer: SignInHost.ConfigToken, body: new ConsultationValidation(target, Dispatch: true)));

        using var unprovisioned = await Validate();
        Assert.Equal(HttpStatusCode.Conflict, unprovisioned.StatusCode);
        var registry = host.Services.GetRequiredService<AgentRegistry>();
        var heartbeatName = a.ShortName.ToLowerInvariant();
        registry.UpdateAgent(new AgentHeartbeat(heartbeatName, "idle", DateTimeOffset.UtcNow));
        runtime.Status = "exited";
        using var stopped = await Validate();
        Assert.Equal(HttpStatusCode.Conflict, stopped.StatusCode);
        Assert.Null((await db.ConsultationTokens.AsNoTracking().SingleAsync()).LastUsedAt);
        runtime.Status = "running";
        registry.UpdateAgent(new AgentHeartbeat(heartbeatName, "idle", DateTimeOffset.UtcNow.AddMinutes(-2)));
        using var stale = await Validate();
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        registry.UpdateAgent(new AgentHeartbeat(heartbeatName, "idle", DateTimeOffset.UtcNow));

        using var correct = await Validate(a.Name);
        Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
        Assert.Equal(new ConsultationDestination("work", null), await correct.Content.ReadFromJsonAsync<ConsultationDestination>());
        Assert.NotNull((await db.ConsultationTokens.AsNoTracking().SingleAsync()).LastUsedAt);
        db.Agents.Add(Agent("agent-b", "wOrK"));
        await db.SaveChangesAsync();
        using var collision = await Validate();
        Assert.Equal(HttpStatusCode.Forbidden, collision.StatusCode);
        using var outOfScope = await Validate("agent-b");
        Assert.Equal(HttpStatusCode.Forbidden, outOfScope.StatusCode);

        using var revoked = await http.SendAsync(SignInHost.Request(HttpMethod.Delete, $"{OwnerPath}/{stored.Id}",
            cookie: cookie, requestHeader: true));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        using var denied = await Validate();
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    [Fact]
    public void Multi_target_scope_requires_a_registered_name_and_checks_disabled_collisions()
    {
        ConsultationTokenEndpoints.RelayAgent[] fleet =
        [
            new(1, "agent-a", "work-architect", true),
            new(2, "agent-b", "review", true),
            new(3, "agent-c", "REVIEW", false),
        ];
        Assert.Null(ConsultationTokenEndpoints.ResolveTarget(fleet, [1, 2], null));
        Assert.Equal(fleet[0], ConsultationTokenEndpoints.ResolveTarget(fleet, [1, 2], "agent-a"));
        Assert.Null(ConsultationTokenEndpoints.ResolveTarget(fleet, [1, 2], "agent-b"));
        Assert.Null(ConsultationTokenEndpoints.ResolveTarget(fleet, [1], "work-architect"));
    }

    private sealed class Runtime : HttpMessageHandler
    {
        public string Status = "running";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.EndsWith("/containers/fleet-agent-a/json", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { State = new { Status } }, options: new JsonSerializerOptions()),
            });
        }
    }

    private static Agent Agent(string name, string shortName) => new()
    {
        Name = name, ShortName = shortName, DisplayName = name, Role = "test",
        Model = "sample", ContainerName = $"fleet-{name}",
    };
}
