using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Fleet.PushRelay;
using Fleet.Shared.Push;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleet.PushRelay.Tests;

public sealed class PushRelayTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private const string LowerToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string UpperToken = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string MixedToken = "0123456789AbCdEf0123456789aBcDeF0123456789AbCdEf0123456789aBcDeF";

    private sealed class MutableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class CaptureHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, byte[] Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            Seen.Add((request, body));
            return answers[Math.Min(Seen.Count - 1, answers.Length - 1)](request);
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

    private static string NewKeyBase64()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(key.ExportPkcs8PrivateKeyPem()));
    }

    private static HttpResponseMessage ApnsAnswer(HttpStatusCode status, string? reason = null, string? retryAfter = null)
    {
        var resp = new HttpResponseMessage(status)
        {
            Content = new StringContent(reason is null ? "" : JsonSerializer.Serialize(new { reason })),
        };
        if (retryAfter is not null) resp.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return resp;
    }

    private static async Task<(WebApplication App, HttpClient Client, CaptureHandler Apns, LogLines Logs, MutableTime Time)> StartRelayAsync(
        CaptureHandler apns,
        Action<Dictionary<string, string?>>? configure = null)
    {
        var time = new MutableTime(Now);
        var logs = new LogLines();
        var config = new Dictionary<string, string?>
        {
            ["PushRelay:ApnsKeyBase64"] = NewKeyBase64(),
            ["PushRelay:ApnsKeyId"] = "KEYID12345",
            ["PushRelay:ApnsTeamId"] = "TEAMID1234",
            ["PushRelay:ApnsTopic"] = "com.example.phleet",
            ["PushRelay:ApnsHost"] = "api.push.apple.com",
        };
        configure?.Invoke(config);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(config);
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        builder.Services.Configure<PushRelayOptions>(builder.Configuration.GetSection(PushRelayOptions.Section));
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddSingleton(sp =>
            new PushRelayRateLimiter(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PushRelayOptions>>().Value, time));
        builder.Services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PushRelayOptions>>().Value;
            return new ApnsProviderToken(opts.ApnsKeyBase64, opts.ApnsKeyId, opts.ApnsTeamId);
        });
        builder.Services.AddHttpClient(ApnsClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => apns)
            .RemoveAllLoggers();
        builder.Services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PushRelayOptions>>().Value;
            return new ApnsClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(ApnsClient.HttpClientName),
                opts.ApnsHost,
                opts.ApnsTopic,
                sp.GetRequiredService<ApnsProviderToken>(),
                time);
        });

        var app = builder.Build();
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PushRelayOptions>>().Value;
        Assert.Null(options.DescribeFault());
        PushRelayApp.ConfigurePipeline(app, options);
        await app.StartAsync();
        return (app, app.GetTestClient(), apns, logs, time);
    }

    // ── Round-trip parity: Orchestrator PushMessages.* -> RelayPushClient -> Fleet.PushRelay -> APNs ──

    [Fact]
    public async Task RoundTrip_EveryPushMessageKind_MatchesDirectToPayloadByteForByte()
    {
        var run = new WorkflowSummary(
            WorkflowId: "pr-42",
            RunId: "run-1",
            WorkflowType: "UwePrImplementationWorkflow",
            Namespace: "fleet",
            TaskQueue: "fleet",
            Status: "Failed",
            StartTime: Now.AddHours(-1),
            PrNumber: 42,
            Repo: "example/project");
        var signal = new SignalRegistry.SignalDef("merge-approval", "merge approval", [], ValidPhases: ["waiting"], IsHumanGate: true);
        var agent = new AgentState { AgentName = "agent1" };

        PushMessage[] cases =
        [
            PushMessages.GateWaiting(run, signal, "gate\u001ffleet\u001fpr-42\u001frun-1") with { Badge = 3 },
            PushMessages.RunFailed(run, "run\u001ffleet\u001fpr-42\u001frun-1") with { Badge = 1 },
            PushMessages.RunFailed(run with { Status = "TimedOut" }, "run\u001ffleet\u001fpr-42\u001frun-2"),
            PushMessages.AgentDown(agent, Now) with { Badge = 2 },
            PushMessages.ChatReply("agent1", "Agent One", "01JCONVERSATION00000000001", 7, "owner"),
            PushMessages.BadgeOnly(0),
            PushMessages.BadgeOnly(4),
            new PushMessage(
                Kind: "room",
                Title: "Team Room",
                Body: "user1 sent a message",
                Target: new Dictionary<string, string> { ["conversationId"] = "01JROOM0000000000000000001" },
                Key: "room\u001f01JROOM0000000000000000001\u001f12"),
        ];

        var apns = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;
        var relayClient = new RelayPushClient(http, http.BaseAddress!);

        foreach (var msg in cases)
        {
            apns.Seen.Clear();
            var result = await relayClient.SendAsync(UpperToken, msg, CancellationToken.None);

            Assert.Equal(ApnsOutcome.Accepted, result.Outcome);
            var (apnsReq, apnsBody) = Assert.Single(apns.Seen);
            Assert.Equal($"https://api.push.apple.com/3/device/{LowerToken}", apnsReq.RequestUri!.ToString());
            Assert.Equal("com.example.phleet", Assert.Single(apnsReq.Headers.GetValues("apns-topic")));
            Assert.Equal(msg.CollapseId, Assert.Single(apnsReq.Headers.GetValues("apns-collapse-id")));
            Assert.Equal(msg.IsBadgeOnly ? "5" : "10", Assert.Single(apnsReq.Headers.GetValues("apns-priority")));

            // Byte-for-byte identical APNs JSON payload compared to direct PushMessage.ToPayload().
            Assert.Equal(msg.ToPayload(), apnsBody);
        }
    }

    [Fact]
    public async Task RelayPushClient_TruncatesOverCapTextFields_AndPreserves255CharTargetValues()
    {
        var longDisplayName = new string('A', 200);
        var longWorkflowId = new string('w', 255);
        var apns = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;
        var relayClient = new RelayPushClient(http, http.BaseAddress!);

        var chat = PushMessages.ChatReply("agent1", longDisplayName, "01JCONVERSATION00000000001", 1);
        Assert.Equal(ApnsOutcome.Accepted, (await relayClient.SendAsync(LowerToken, chat, CancellationToken.None)).Outcome);
        using (var doc = JsonDocument.Parse(apns.Seen[^1].Body))
        {
            var title = doc.RootElement.GetProperty("aps").GetProperty("alert").GetProperty("title").GetString()!;
            Assert.Equal(PushRelayContract.MaxDisplayNameLength, title.Length);
        }

        var run = new WorkflowSummary(
            WorkflowId: longWorkflowId,
            RunId: new string('r', 255),
            WorkflowType: "UwePrImplementationWorkflow",
            Namespace: "fleet",
            TaskQueue: "fleet",
            Status: "Running",
            StartTime: Now.AddHours(-1));
        var signal = new SignalRegistry.SignalDef("merge-approval", "merge approval", [], ValidPhases: ["waiting"], IsHumanGate: true);
        var gate = PushMessages.GateWaiting(run, signal, "gate-long");
        Assert.Equal(ApnsOutcome.Accepted, (await relayClient.SendAsync(LowerToken, gate, CancellationToken.None)).Outcome);
        using (var doc = JsonDocument.Parse(apns.Seen[^1].Body))
        {
            Assert.Equal(longWorkflowId, doc.RootElement.GetProperty("phleet").GetProperty("workflowId").GetString());
            Assert.Equal(255, doc.RootElement.GetProperty("phleet").GetProperty("runId").GetString()!.Length);
            Assert.Equal(PushRelayContract.MaxSubjectLength, doc.RootElement.GetProperty("aps").GetProperty("alert").GetProperty("body").GetString()!.Length);
        }
    }

    // ── Wire validation & rejection ──

    [Theory]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"chat\",\"displayName\":\"A\",\"collapseId\":\"c1\",\"title\":\"raw\"}")]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"chat\",\"displayName\":\"A\",\"collapseId\":\"c1\",\"body\":\"free text\"}")]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"chat\",\"displayName\":\"A\",\"collapseId\":\"c1\",\"aps\":{}}")]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"chat\",\"displayName\":\"A\",\"collapseId\":\"c1\",\"signalLabel\":\"wrong\"}")]
    [InlineData("{\"deviceToken\":\"not-hex\",\"kind\":\"badge\",\"badge\":1,\"collapseId\":\"c1\"}")]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"gate\",\"signalLabel\":\"Merge\\nInject\",\"subject\":\"repo\",\"collapseId\":\"c1\"}")]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"room\",\"roomTitle\":\"R\",\"actorName\":\"u\",\"collapseId\":\"c1\",\"target\":{\"agentName\":\"forbidden\"}}")]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"badge\",\"collapseId\":\"c1\"}")]
    [InlineData("{\"deviceToken\":\"0123456789abcdef0123456789abcdef\",\"kind\":\"unknown\",\"collapseId\":\"c1\"}")]
    public async Task InvalidPayloads_Return400_WithoutCallingApns(string json)
    {
        var apns = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;

        var resp = await http.PostAsync("/v1/push", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Empty(apns.Seen);
    }

    [Fact]
    public async Task OversizeBody_Returns413_WithoutCallingApns()
    {
        var apns = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;

        var huge = new string('x', PushRelayContract.MaxBodyBytes + 1);
        var resp = await http.PostAsync("/v1/push", new StringContent(huge, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
        Assert.Empty(apns.Seen);
    }

    // ── Error mapping & strict RelayPushClient handling ──

    [Theory]
    [InlineData(HttpStatusCode.Gone, "Unregistered", "Unregistered")]
    [InlineData(HttpStatusCode.BadRequest, "BadDeviceToken", "BadDeviceToken")]
    [InlineData(HttpStatusCode.BadRequest, "DeviceTokenNotForTopic", "DeviceTokenNotForTopic")]
    [InlineData(HttpStatusCode.Gone, "ExpiredToken", "Unregistered")]
    [InlineData(HttpStatusCode.Gone, null, "Unregistered")]
    public async Task ApnsUnregisteredOr410_MapsTo410WithAllowedReason_AndPrunesOnClient(
        HttpStatusCode apnsStatus, string? apnsReason, string expectedRelayReason)
    {
        var apns = new CaptureHandler(_ => ApnsAnswer(apnsStatus, apnsReason));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;

        var rawResp = await http.PostAsync("/v1/push", new StringContent(
            JsonSerializer.Serialize(PushRelayContract.FromPushMessage(LowerToken, PushMessages.BadgeOnly(1)), PushRelayContract.JsonOptions),
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Gone, rawResp.StatusCode);
        using var doc = JsonDocument.Parse(await rawResp.Content.ReadAsStringAsync());
        Assert.Equal(expectedRelayReason, doc.RootElement.GetProperty("reason").GetString());

        var relayClient = new RelayPushClient(http, http.BaseAddress!);
        var result = await relayClient.SendAsync(LowerToken, PushMessages.BadgeOnly(1), CancellationToken.None);
        Assert.Equal(ApnsOutcome.Unregistered, result.Outcome);
        Assert.Equal(expectedRelayReason, result.Reason);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "BadTopic")]
    [InlineData(HttpStatusCode.Forbidden, "InvalidProviderToken")]
    [InlineData(HttpStatusCode.InternalServerError, "InternalServerError")]
    public async Task OtherApnsErrors_MapTo502_AndKeepDevice(HttpStatusCode apnsStatus, string apnsReason)
    {
        var apns = new CaptureHandler(_ => ApnsAnswer(apnsStatus, apnsReason));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;

        var rawResp = await http.PostAsync("/v1/push", new StringContent(
            JsonSerializer.Serialize(PushRelayContract.FromPushMessage(LowerToken, PushMessages.BadgeOnly(1)), PushRelayContract.JsonOptions),
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadGateway, rawResp.StatusCode);

        var relayClient = new RelayPushClient(http, http.BaseAddress!);
        var result = await relayClient.SendAsync(LowerToken, PushMessages.BadgeOnly(1), CancellationToken.None);
        Assert.Equal(ApnsOutcome.Failed, result.Outcome);
        Assert.Equal(apnsReason, result.Reason);
    }

    [Fact]
    public async Task Apns429_MapsTo429WithRetryAfter_AndKeepsDevice()
    {
        var apns = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.TooManyRequests, "TooManyRequests", retryAfter: "45"));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;

        var rawResp = await http.PostAsync("/v1/push", new StringContent(
            JsonSerializer.Serialize(PushRelayContract.FromPushMessage(LowerToken, PushMessages.BadgeOnly(1)), PushRelayContract.JsonOptions),
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.TooManyRequests, rawResp.StatusCode);
        Assert.Equal("45", Assert.Single(rawResp.Headers.GetValues("Retry-After")));

        var relayClient = new RelayPushClient(http, http.BaseAddress!);
        var result = await relayClient.SendAsync(LowerToken, PushMessages.BadgeOnly(1), CancellationToken.None);
        Assert.Equal(ApnsOutcome.Failed, result.Outcome);
        Assert.Equal("TooManyRequests", result.Reason);
    }

    [Fact]
    public async Task ApnsExpiredProviderToken_RefreshesJwtAndRetriesOnce()
    {
        var apns = new CaptureHandler(
            _ => ApnsAnswer(HttpStatusCode.Forbidden, "ExpiredProviderToken"),
            _ => ApnsAnswer(HttpStatusCode.OK));
        var (app, http, _, _, _) = await StartRelayAsync(apns);
        await using var _ = app;

        var relayClient = new RelayPushClient(http, http.BaseAddress!);
        var result = await relayClient.SendAsync(LowerToken, PushMessages.BadgeOnly(1), CancellationToken.None);

        Assert.Equal(ApnsOutcome.Accepted, result.Outcome);
        Assert.Equal(2, apns.Seen.Count);
    }

    // ── Rate limiting: IPv4-mapped IPv6, IPv6 /64, mixed-case device tokens, bounded table ──

    [Fact]
    public void RateLimiter_NormalizesIpv4MappedIpv6_AndNativeIpv6Slash64()
    {
        var ipv4 = IPAddress.Parse("198.51.100.7");
        var mapped = IPAddress.Parse("::ffff:198.51.100.7");
        Assert.Equal(PushRelayRateLimiter.NormalizeIpKey(ipv4), PushRelayRateLimiter.NormalizeIpKey(mapped));

        var v6a = IPAddress.Parse("2001:db8:abcd:1::1");
        var v6b = IPAddress.Parse("2001:db8:abcd:1:ffff:ffff:ffff:ffff");
        var v6other = IPAddress.Parse("2001:db8:abcd:2::1");
        Assert.Equal(PushRelayRateLimiter.NormalizeIpKey(v6a), PushRelayRateLimiter.NormalizeIpKey(v6b));
        Assert.NotEqual(PushRelayRateLimiter.NormalizeIpKey(v6a), PushRelayRateLimiter.NormalizeIpKey(v6other));
    }

    [Fact]
    public async Task MixedCaseDeviceTokens_ShareOnePerDeviceBudget()
    {
        var apns = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app, http, _, _, _) = await StartRelayAsync(apns, cfg =>
        {
            cfg["PushRelay:DeviceRequestsPerMinute"] = "2";
            cfg["PushRelay:IpRequestsPerMinute"] = "100";
            cfg["PushRelay:IpBurst"] = "100";
        });
        await using var _ = app;
        var relayClient = new RelayPushClient(http, http.BaseAddress!);

        Assert.Equal(ApnsOutcome.Accepted, (await relayClient.SendAsync(LowerToken, PushMessages.BadgeOnly(1), CancellationToken.None)).Outcome);
        Assert.Equal(ApnsOutcome.Accepted, (await relayClient.SendAsync(UpperToken, PushMessages.BadgeOnly(2), CancellationToken.None)).Outcome);

        var third = await relayClient.SendAsync(MixedToken, PushMessages.BadgeOnly(3), CancellationToken.None);
        Assert.Equal(ApnsOutcome.Failed, third.Outcome);
        Assert.Equal("TooManyRequests", third.Reason);
        Assert.Equal(2, apns.Seen.Count);
    }

    [Fact]
    public void RateLimiter_FailsClosedWhenPartitionTableIsFull_AndRecoversAfterSweep()
    {
        var time = new MutableTime(Now);
        var limiter = new PushRelayRateLimiter(new PushRelayOptions
        {
            IpRequestsPerMinute = 60,
            IpBurst = 20,
            DeviceRequestsPerMinute = 12,
            MaxPartitions = 2,
        }, time);

        Assert.True(limiter.TryAcquireIp(IPAddress.Parse("198.51.100.1"), out _));
        Assert.True(limiter.TryAcquireIp(IPAddress.Parse("198.51.100.2"), out _));
        Assert.False(limiter.TryAcquireIp(IPAddress.Parse("198.51.100.3"), out var retryAfter));
        Assert.Equal(60, retryAfter);
        Assert.Equal(2, limiter.IpPartitionCount);

        time.Current = Now.AddMinutes(2);
        Assert.True(limiter.TryAcquireIp(IPAddress.Parse("198.51.100.3"), out _));
        Assert.Equal(1, limiter.IpPartitionCount);
    }

    [Fact]
    public async Task TrustForwardedHeaders_ControlsWhetherXForwardedForSeparatesIpBuckets()
    {
        var body = JsonSerializer.Serialize(PushRelayContract.FromPushMessage(LowerToken, PushMessages.BadgeOnly(1)), PushRelayContract.JsonOptions);

        // Untrusted (default): distinct X-Forwarded-For values share the same peer bucket.
        var apnsUntrusted = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app1, http1, _, _, _) = await StartRelayAsync(apnsUntrusted, cfg =>
        {
            cfg["PushRelay:TrustForwardedHeaders"] = "false";
            cfg["PushRelay:IpRequestsPerMinute"] = "1";
            cfg["PushRelay:IpBurst"] = "1";
        });
        await using (app1)
        {
            using var req1 = new HttpRequestMessage(HttpMethod.Post, "/v1/push") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req1.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.10");
            Assert.Equal(HttpStatusCode.OK, (await http1.SendAsync(req1)).StatusCode);

            using var req2 = new HttpRequestMessage(HttpMethod.Post, "/v1/push") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req2.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.11");
            Assert.Equal(HttpStatusCode.TooManyRequests, (await http1.SendAsync(req2)).StatusCode);
        }

        // Trusted: distinct X-Forwarded-For values get independent IP buckets.
        var apnsTrusted = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app2, http2, _, _, _) = await StartRelayAsync(apnsTrusted, cfg =>
        {
            cfg["PushRelay:TrustForwardedHeaders"] = "true";
            cfg["PushRelay:IpRequestsPerMinute"] = "1";
            cfg["PushRelay:IpBurst"] = "1";
        });
        await using (app2)
        {
            using var req1 = new HttpRequestMessage(HttpMethod.Post, "/v1/push") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req1.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.10");
            Assert.Equal(HttpStatusCode.OK, (await http2.SendAsync(req1)).StatusCode);

            using var req2 = new HttpRequestMessage(HttpMethod.Post, "/v1/push") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req2.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.11");
            Assert.Equal(HttpStatusCode.OK, (await http2.SendAsync(req2)).StatusCode);
        }
    }

    // ── Health, options, and zero token/payload logging ──

    [Fact]
    public async Task HealthReturnsOk_AndLogsNeverContainTokensOrPayloadText()
    {
        var apns = new CaptureHandler(_ => ApnsAnswer(HttpStatusCode.OK));
        var (app, http, _, logs, _) = await StartRelayAsync(apns);
        await using var _ = app;

        var health = await http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var relayClient = new RelayPushClient(http, http.BaseAddress!);
        var secretTitle = "UniqueDisplayName987";
        var msg = PushMessages.ChatReply("agent1", secretTitle, "01JCONVERSATION00000000001", 9);
        Assert.Equal(ApnsOutcome.Accepted, (await relayClient.SendAsync(LowerToken, msg, CancellationToken.None)).Outcome);

        Assert.DoesNotContain(logs.Lines, l => l.Contains(LowerToken, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logs.Lines, l => l.Contains(secretTitle, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logs.Lines, l => l.Contains("01JCONVERSATION00000000001", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PushRelayOptions_DescribeFault_CatchesMissingAndBadSettings()
    {
        var key = NewKeyBase64();
        var valid = new PushRelayOptions { ApnsKeyBase64 = key, ApnsKeyId = "K", ApnsTeamId = "T", ApnsTopic = "com.example.app" };
        Assert.Null(valid.DescribeFault());

        Assert.Equal("push_relay_apns_key_missing", new PushRelayOptions { ApnsKeyId = "K", ApnsTeamId = "T", ApnsTopic = "x" }.DescribeFault());
        Assert.Equal("push_relay_apns_key_id_missing", new PushRelayOptions { ApnsKeyBase64 = key, ApnsTeamId = "T", ApnsTopic = "x" }.DescribeFault());
        Assert.Equal("push_relay_apns_team_id_missing", new PushRelayOptions { ApnsKeyBase64 = key, ApnsKeyId = "K", ApnsTopic = "x" }.DescribeFault());
        Assert.Equal("push_relay_apns_topic_missing", new PushRelayOptions { ApnsKeyBase64 = key, ApnsKeyId = "K", ApnsTeamId = "T" }.DescribeFault());
        Assert.Equal("push_relay_apns_host_invalid", new PushRelayOptions { ApnsKeyBase64 = key, ApnsKeyId = "K", ApnsTeamId = "T", ApnsTopic = "x", ApnsHost = "https://bad/host" }.DescribeFault());
        Assert.StartsWith("the APNs key ", new PushRelayOptions { ApnsKeyBase64 = "c3ludGhldGlj", ApnsKeyId = "K", ApnsTeamId = "T", ApnsTopic = "x" }.DescribeFault());
    }
}
