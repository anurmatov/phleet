using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>The feed's routes and socket (#876) behind the production sign-in pipeline.</summary>
public class ActivityEndpointsTests
{
    private const string Feed = "/api/activity";
    private const string Socket = "/ws/activity";

    private static Task<SignInHost> StartAsync(string? serviceToken = SignInHost.ServiceToken, bool feed = true) =>
        SignInHost.StartAsync(serviceToken, durable: true,
            configure: builder =>
            {
                builder.Services.AddSingleton<WorkflowStore>();
                builder.Services.AddSingleton<TemporalClientRegistry>();
                if (feed) builder.Services.AddSingleton<ActivityFeedService>();
            },
            map: app =>
            {
                app.MapActivityEndpoints();
                app.MapLiveSocketEndpoints();
            });

    // ── who may read ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutACredential_NothingIsReadable_FromTheInternalNetworkEither(bool edge)
    {
        await using var host = await StartAsync();
        await SeedAsync(host, Turn("agent1"));

        foreach (var path in new[] { Feed, $"{Feed}/1/steps", Socket })
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Get, path, edge: edge)).StatusCode);

        // The control: the shared gate does let other reads through from there.
        Assert.Equal(edge ? HttpStatusCode.Unauthorized : HttpStatusCode.OK,
            (await host.SendAsync(HttpMethod.Get, "/api/agents", edge: edge)).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMember_IsRefused(bool edge)
    {
        await using var host = await StartAsync();
        var cookie = await MemberCookieAsync(host);

        foreach (var path in new[] { Feed, $"{Feed}/1/steps", Socket })
            Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, path, cookie: cookie, edge: edge)).StatusCode);
    }

    [Fact]
    public async Task TheOwner_ReadsByBrowserAppAndServiceBearer()
    {
        await using var host = await StartAsync();
        await SeedAsync(host, Turn("agent1"));
        var app = await host.EnrolledAppAsync();

        foreach (var (bearer, cookie) in new[] { (null, app.Cookie), (app.AccessToken, null), (SignInHost.ServiceToken, (string?)null) })
        {
            Assert.Single(Ids(await GetAsync(host, Feed, bearer, cookie)));
            Assert.Equal("agent1", (await GetAsync(host, $"{Feed}/1/steps", bearer, cookie)).GetProperty("item").GetProperty("agent").GetString());
        }
    }

    [Fact]
    public async Task WithSignInOff_TheFeedIsOpenLikeEveryOtherRead()
    {
        await using var host = await StartAsync(serviceToken: null);
        await SeedAsync(host, Turn("agent1"));

        Assert.Single(Ids(await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Get, Feed))));
    }

    [Fact]
    public async Task WithoutADatabase_TheFeedSaysItIsUnavailable()
    {
        await using var host = await StartAsync(feed: false);

        var response = await host.SendAsync(HttpMethod.Get, Feed, bearer: SignInHost.ServiceToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("activity_unavailable", (await SignInHost.JsonAsync(response)).GetProperty("error").GetString());
    }

    // ── the feed ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("", "waiting,unknown,failed,done,running")]
    [InlineData("?filter=all", "waiting,unknown,failed,done,running")]
    [InlineData("?filter=active", "waiting,running")]
    [InlineData("?filter=workflows", "waiting,running")]
    [InlineData("?filter=relays", "failed")]
    [InlineData("?filter=errors", "unknown,failed")]
    [InlineData("?agent=agent2", "idle,done")]
    [InlineData("?filter=active&agent=agent2", "")]
    public async Task EachFilter_ListsItsCards_NewestFirst(string query, string titles)
    {
        await using var host = await StartAsync();
        await SeedAsync(host,
            Turn("agent1", ActivityStatus.Running, AgentActivityOrigin.Workflow),
            Turn("agent2", ActivityStatus.Done, AgentActivityOrigin.Telegram),
            Turn("agent1", ActivityStatus.Failed, AgentActivityOrigin.Relay),
            Turn("agent1", ActivityStatus.Unknown, AgentActivityOrigin.Chat),
            Turn("agent2", ActivityStatus.Idle, AgentActivityOrigin.CheckIn),
            Run("default", "run-1", ActivityStatus.Waiting));

        var page = await GetAsync(host, Feed + query);

        Assert.Equal(titles, string.Join(',', page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString())));
    }

    [Fact]
    public async Task AnUnknownFilter_IsRefused()
    {
        await using var host = await StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.SendAsync(HttpMethod.Get, Feed + "?filter=everything", bearer: SignInHost.ServiceToken)).StatusCode);
    }

    [Fact]
    public async Task Pages_JoinWithoutGapOrRepeat()
    {
        await using var host = await StartAsync();
        await SeedAsync(host, [.. Enumerable.Range(0, 7).Select(_ => Turn("agent1"))]);

        var first = await GetAsync(host, Feed + "?limit=3");
        await SeedAsync(host, Turn("agent1"));
        var second = await GetAsync(host, $"{Feed}?limit=3&before={first.GetProperty("nextBefore").GetInt64()}");
        var third = await GetAsync(host, $"{Feed}?limit=3&before={second.GetProperty("nextBefore").GetInt64()}");

        Assert.Equal([7L, 6, 5, 4, 3, 2, 1], Ids(first).Concat(Ids(second)).Concat(Ids(third)));
        Assert.Equal(JsonValueKind.Null, third.GetProperty("nextBefore").ValueKind);
    }

    // ── one card ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Steps_ArePagedByTheirNumber()
    {
        await using var host = await StartAsync();
        var card = Turn("agent1");
        for (var seq = 0; seq < 5; seq++)
            card.Steps.Add(new ActivityStep { Seq = seq * 2, Kind = "tool", Text = $"Tool{seq}", Truncated = seq == 4, At = At });
        await SeedAsync(host, card);

        var first = await GetAsync(host, $"{Feed}/1/steps?limit=3");
        var rest = await GetAsync(host, $"{Feed}/1/steps?limit=3&after={first.GetProperty("nextAfter").GetInt32()}");

        Assert.Equal([0, 2, 4], Seqs(first));
        Assert.Equal([6, 8], Seqs(rest));
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("nextAfter").ValueKind);
        var last = rest.GetProperty("steps")[1];
        Assert.Equal(("tool", "Tool4", true, "2026-01-01T00:00:00+00:00"), (last.GetProperty("kind").GetString(),
            last.GetProperty("text").GetString(), last.GetProperty("truncated").GetBoolean(), last.GetProperty("at").GetString()));
    }

    [Fact]
    public async Task ARunsTurns_AreItsOwn_AcrossARepeatedWorkflowIdInEitherDirection()
    {
        await using var host = await StartAsync();
        await SeedAsync(host,
            Run("default", "run-1"), Run("default", "run-2"), Run("other", "run-1"),
            Turn("agent1", ns: "default", run: "run-1"), Turn("agent2", ns: "default", run: "run-1"),
            Turn("agent3", ns: "default", run: "run-2"), Turn("agent4", ns: "other", run: "run-1"),
            Turn("agent5"));

        async Task<string> Turns(int card) => string.Join(',',
            (await GetAsync(host, $"{Feed}/{card}/steps")).GetProperty("turns").EnumerateArray().Select(t => t.GetProperty("agent").GetString()));

        Assert.Equal("agent1,agent2", await Turns(1));
        Assert.Equal("agent3", await Turns(2));
        Assert.Equal("agent4", await Turns(3));
        Assert.Equal("", await Turns(4));
    }

    [Fact]
    public async Task ACardThatIsNotThere_Is404()
    {
        await using var host = await StartAsync();
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.SendAsync(HttpMethod.Get, $"{Feed}/99/steps", bearer: SignInHost.ServiceToken)).StatusCode);
    }

    // ── the socket ───────────────────────────────────────────────────────────

    [Fact]
    public async Task TheSocket_SendsACardWhenItChanges_AndNeverAStepsText()
    {
        await using var host = await StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await ConnectAsync(host, SignInHost.ServiceToken, deadline.Token);

        await host.Services.GetRequiredService<ActivityFeedService>().ApplyAsync(
        [
            new AgentActivityEvent("agent1", "card-1", 0, AgentActivityKind.Started, host.Time.GetUtcNow(), AgentActivityOrigin.Relay,
                Title: "a title", Text: "the whole request"),
            new AgentActivityEvent("agent1", "card-1", 1, AgentActivityKind.Message, host.Time.GetUtcNow(), AgentActivityOrigin.Relay,
                Text: "what the agent said"),
        ], deadline.Token);

        var buffer = new byte[4096];
        var received = await socket.ReceiveAsync(buffer, deadline.Token);
        var text = Encoding.UTF8.GetString(buffer, 0, received.Count);
        using var frame = JsonDocument.Parse(text);
        Assert.Equal("item", frame.RootElement.GetProperty("type").GetString());
        var item = frame.RootElement.GetProperty("item");
        Assert.Equal((1L, "agent1", "running", 1), (item.GetProperty("id").GetInt64(), item.GetProperty("agent").GetString(),
            item.GetProperty("status").GetString(), item.GetProperty("stepCount").GetInt32()));
        Assert.DoesNotContain("the whole request", text);
        Assert.DoesNotContain("what the agent said", text);
        socket.Abort();
    }

    [Fact]
    public async Task ARevokedDevice_LosesTheSocketWithin30Seconds()
    {
        await using var host = await StartAsync();
        var app = await host.EnrolledAppAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = await ConnectAsync(host, app.AccessToken, deadline.Token);

        (await host.SendAsync(HttpMethod.Post, $"/api/auth/devices/{app.DeviceId}/revoke", cookie: app.Cookie, requestHeader: true))
            .EnsureSuccessStatusCode();

        try { await socket.ReceiveAsync(new byte[64], deadline.Token); }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException) { }
        Assert.False(deadline.IsCancellationRequested, "a revoked device may not keep reading the feed");
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static int _keys;

    /// <summary>Titled by its status, so a list of titles says which cards came back.</summary>
    private static ActivityItem Turn(string agent, string status = ActivityStatus.Running, string origin = AgentActivityOrigin.Relay,
        string? ns = null, string? run = null) => new()
    {
        ItemKey = $"turn:{Interlocked.Increment(ref _keys)}", Kind = ActivityFeedService.TurnKind, Origin = origin, Agent = agent,
        Title = status, Status = status, StartedAt = At, UpdatedAt = At, Namespace = ns, WorkflowId = run is null ? null : "wf-1", RunId = run,
    };

    private static ActivityItem Run(string ns, string run, string status = ActivityStatus.Running) => new()
    {
        ItemKey = $"run:{ns}:{run}", Kind = ActivityFeedService.RunKind, Origin = AgentActivityOrigin.Workflow,
        Title = status, Status = status, StartedAt = At, UpdatedAt = At, Namespace = ns, WorkflowId = "wf-1", RunId = run,
    };

    /// <summary>One save per card, so ids follow the order they are given in.</summary>
    private static async Task SeedAsync(SignInHost host, params ActivityItem[] cards)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        foreach (var card in cards)
        {
            db.ActivityItems.Add(card);
            await db.SaveChangesAsync();
        }
    }

    private static async Task<string> MemberCookieAsync(SignInHost host)
    {
        var owner = await host.SignInBrowserAsync();
        var member = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, "/api/auth/users", cookie: owner, requestHeader: true,
            body: new { displayName = "Member One", agents = Array.Empty<string>() }));
        var code = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post,
            $"/api/auth/users/{member.GetProperty("userId").GetString()}/browser-codes", cookie: owner, requestHeader: true, body: new { }));
        var signedIn = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code = code.GetProperty("code").GetString(), deviceName = "Member Browser" });
        return SignInHost.SessionCookieOf(signedIn)!;
    }

    private static async Task<JsonElement> GetAsync(SignInHost host, string path, string? bearer = SignInHost.ServiceToken, string? cookie = null)
    {
        var response = await host.SendAsync(HttpMethod.Get, path, bearer, cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await SignInHost.JsonAsync(response);
    }

    private static Task<WebSocket> ConnectAsync(SignInHost host, string bearer, CancellationToken ct)
    {
        var client = host.SocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Authorization = "Bearer " + bearer;
            request.Headers[OrchestratorAuth.EdgeHeader] = "1";
        };
        return client.ConnectAsync(new Uri("ws://localhost" + Socket), ct);
    }

    private static List<long> Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64())];

    private static List<int> Seqs(JsonElement page) => [.. page.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("seq").GetInt32())];
}
