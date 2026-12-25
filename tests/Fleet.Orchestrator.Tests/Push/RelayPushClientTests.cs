using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services.Push;
using Fleet.Shared.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Orchestrator.Tests.Push;

public sealed class RelayPushClientTests
{
    private const string DeviceToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request, body));
            return answer(request);
        }
    }

    private sealed class LogLines : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));
        public void Dispose() { }
    }

    // ── Mode selection & URL validation ──

    [Theory]
    [InlineData("https://push.example.com")]
    [InlineData("https://push.example.com/relay")]
    [InlineData("http://127.0.0.1:8085")]
    [InlineData("http://localhost:8085")]
    [InlineData("http://[::1]:8085")]
    public void ValidRelayUrls_AreReadyWithoutDirectApnsSettings(string url)
    {
        var opts = new PushOptions { Enabled = true, RelayUrl = url };
        Assert.True(opts.IsRelayMode);
        Assert.Null(opts.DescribeFault());

        var readiness = new PushReadiness(Options.Create(opts));
        Assert.True(readiness.IsReady);
        Assert.Null(readiness.Fault);
    }

    [Theory]
    [InlineData("http://push.example.com")]
    [InlineData("https://user:pass@push.example.com")]
    [InlineData("https://push.example.com?foo=bar")]
    [InlineData("https://push.example.com#frag")]
    [InlineData("ftp://push.example.com")]
    [InlineData("not-a-url")]
    public void InvalidRelayUrls_FailClosed(string url)
    {
        var opts = new PushOptions { Enabled = true, RelayUrl = url };
        Assert.Equal("push_relay_url_invalid", opts.DescribeFault());
        Assert.False(new PushReadiness(Options.Create(opts)).IsReady);
    }

    [Fact]
    public void MixingRelayUrlAndDirectApnsFields_FailsClosedWithModeAmbiguous()
    {
        var cases = new[]
        {
            new PushOptions { Enabled = true, RelayUrl = "https://push.example.com", ApnsKeyBase64 = "k" },
            new PushOptions { Enabled = true, RelayUrl = "https://push.example.com", ApnsKeyId = "i" },
            new PushOptions { Enabled = true, RelayUrl = "https://push.example.com", ApnsTeamId = "t" },
            new PushOptions { Enabled = true, RelayUrl = "https://push.example.com", ApnsTopic = "com.example.app" },
        };

        foreach (var opts in cases)
        {
            Assert.Equal("push_mode_ambiguous", opts.DescribeFault());
            var readiness = new PushReadiness(Options.Create(opts));
            Assert.False(readiness.IsReady);
            Assert.Equal("push_mode_ambiguous", readiness.Fault);
        }
    }

    // ── Strict RelayPushClient response validation ──

    [Theory]
    [InlineData(HttpStatusCode.OK, "<html>parked page</html>")]
    [InlineData(HttpStatusCode.OK, "{\"status\":\"other\"}")]
    [InlineData(HttpStatusCode.Gone, "")]
    [InlineData(HttpStatusCode.Gone, "{\"reason\":\"OtherReason\"}")]
    [InlineData(HttpStatusCode.BadRequest, "{\"reason\":\"InvalidKind\"}")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "{\"reason\":\"PayloadTooLarge\"}")]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"reason\":\"TooManyRequests\"}")]
    [InlineData(HttpStatusCode.BadGateway, "{\"reason\":\"UpstreamUnavailable\"}")]
    [InlineData(HttpStatusCode.Redirect, "")]
    public async Task NonCanonicalOrErrorResponses_NeverAcceptAndNeverPrune(HttpStatusCode status, string body)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
        var client = new RelayPushClient(new HttpClient(handler), new Uri("https://push.example.com"));

        var result = await client.SendAsync(DeviceToken, PushMessages.BadgeOnly(1), CancellationToken.None);

        Assert.Equal(ApnsOutcome.Failed, result.Outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("0123456789abcdef0123456789abcdef/../../x")]
    public async Task MalformedToken_ReturnsFailed_MakesNoHttpRequest_AndKeepsDeviceRow(string badToken)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new RelayPushClient(new HttpClient(handler), new Uri("https://push.example.com"));

        var direct = await client.SendAsync(badToken, PushMessages.BadgeOnly(1), CancellationToken.None);
        Assert.Equal(new ApnsResult(ApnsOutcome.Failed, "malformed_token"), direct);
        Assert.Empty(handler.Seen);

        var dbName = $"relay-malformed-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<OrchestratorDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using var sp = services.BuildServiceProvider();

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.PushDevices.Add(new PushDevice { DeviceId = "dev-bad", Token = badToken, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var delivery = new PushDelivery(sp.GetRequiredService<IServiceScopeFactory>(), client, NullLogger.Instance);
        await delivery.DeliverAsync([PushMessages.BadgeOnly(1)], _ => true, CancellationToken.None, badge: 1);

        Assert.Empty(handler.Seen);
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            Assert.Equal("dev-bad", (await db.PushDevices.SingleAsync()).DeviceId);
        }
    }

    [Fact]
    public async Task DIWiring_SelectsRelayPushClient_WithoutKey_AndNeverLogsToken()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Push:Enabled"] = "true",
            ["Push:RelayUrl"] = "https://push.example.com",
        }).Build();

        var logs = new LogLines();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { status = "accepted" }), Encoding.UTF8, "application/json"),
        });

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddPushNotifications(configuration);
        services.AddHttpClient(RelayPushClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<IApnsClient>();
        Assert.IsType<RelayPushClient>(client);

        var result = await client.SendAsync(DeviceToken, PushMessages.ChatReply("agent1", "Agent 1", "01JCONVERSATION00000000001", 1), CancellationToken.None);

        Assert.Equal(ApnsOutcome.Accepted, result.Outcome);
        var (req, _) = Assert.Single(handler.Seen);
        Assert.Equal("https://push.example.com/v1/push", req.RequestUri!.ToString());
        Assert.DoesNotContain(logs.Lines, l => l.Contains(DeviceToken, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PushDelivery_InRelayMode_PrunesOnlyOn410WithAllowedReason_AndPreservesPrincipalIsolation()
    {
        var dbName = $"relay-push-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<OrchestratorDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using var sp = services.BuildServiceProvider();

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.AuthUsers.Add(new AuthUser { UserId = UserRecord.OwnerId, DisplayName = "Owner", Role = UserRole.Owner, CreatedAt = DateTime.UtcNow });
            db.AuthUsers.Add(new AuthUser { UserId = "member1", DisplayName = "Member 1", Role = UserRole.Member, CreatedAt = DateTime.UtcNow });
            db.AuthDevices.Add(new AuthDevice { DeviceId = "auth-owner", UserId = UserRecord.OwnerId, Kind = "app", Name = "OwnerPhone", SecretHash = "h", RegisteredAt = DateTime.UtcNow });
            db.AuthDevices.Add(new AuthDevice { DeviceId = "auth-member", UserId = "member1", Kind = "app", Name = "MemberPhone", SecretHash = "h", RegisteredAt = DateTime.UtcNow });
            db.PushDevices.Add(new PushDevice { DeviceId = "dev-owner", AuthDeviceId = "auth-owner", Token = DeviceToken, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.PushDevices.Add(new PushDevice { DeviceId = "dev-member", AuthDeviceId = "auth-member", Token = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        // Bare 410 -> must NOT prune.
        var bare410 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Gone));
        var deliveryBare = new PushDelivery(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new RelayPushClient(new HttpClient(bare410), new Uri("https://push.example.com")),
            NullLogger.Instance);
        await deliveryBare.DeliverAsync([PushMessages.BadgeOnly(1)], _ => true, CancellationToken.None, badge: 1);

        // Only owner device received the badge push (member isolated), and bare 410 did not prune it.
        Assert.Single(bare410.Seen);
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            Assert.Equal(2, await db.PushDevices.CountAsync());
        }

        // Canonical 410 + Unregistered -> prunes owner device only.
        var real410 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Gone)
        {
            Content = new StringContent("{\"reason\":\"Unregistered\"}", Encoding.UTF8, "application/json"),
        });
        var deliveryReal = new PushDelivery(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new RelayPushClient(new HttpClient(real410), new Uri("https://push.example.com")),
            NullLogger.Instance);
        await deliveryReal.DeliverAsync([PushMessages.BadgeOnly(2)], _ => true, CancellationToken.None, badge: 2);

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var remaining = await db.PushDevices.SingleAsync();
            Assert.Equal("dev-member", remaining.DeviceId);
        }
    }
}
