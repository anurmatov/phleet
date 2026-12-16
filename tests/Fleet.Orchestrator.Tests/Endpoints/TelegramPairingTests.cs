using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

public sealed class TelegramPairingTests : IAsyncLifetime
{
    private const string Path = "/api/setup/telegram/pairing";
    private const string Token = "123456:abcdefghijklmnopqrstuvwxyz123456789";
    private readonly string _dir = Directory.CreateTempSubdirectory("pairing-").FullName;
    private readonly BotApi _bot = new();
    private SignInHost _host = null!;
    private string _owner = "";
    private string Env => System.IO.Path.Combine(_dir, ".env");

    private sealed class BotApi : HttpMessageHandler
    {
        public readonly List<(long Offset, int Timeout)> Polls = [];
        public readonly SortedDictionary<long, object> Queue = [];
        public HttpStatusCode? ReadError;
        public HttpStatusCode? AckError;
        public TaskCompletionSource? Entered;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.telegram.org", request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath.EndsWith("/getMe"))
                return Reply(new { ok = true, result = new { id = 123456, username = "example_bot" } });
            Assert.EndsWith("/getUpdates", request.RequestUri.AbsolutePath);
            var body = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct));
            var offset = body.GetProperty("offset").GetInt64();
            var timeout = body.GetProperty("timeout").GetInt32();
            Polls.Add((offset, timeout));
            if ((timeout == 0 ? AckError : ReadError) is { } error)
                return new(error) { Content = new StringContent(Token) };
            if (Entered is not null && timeout != 0)
            {
                Entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            foreach (var old in Queue.Keys.Where(id => id < offset).ToArray()) Queue.Remove(old);
            return Reply(new { ok = true, result = Queue.Values.ToArray() });
        }

        private static HttpResponseMessage Reply(object response) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
    }

    public async Task InitializeAsync()
    {
        await File.WriteAllTextAsync(Env, "KEEP=1\n");
        _host = await SignInHost.StartAsync(durable: true, configure: b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                { ["Provisioning:EnvFilePath"] = Env, ["Provisioning:BaseDir"] = _dir });
            b.Services.AddSingleton(sp => new TelegramPairing(sp.GetRequiredService<TimeProvider>(), _bot));
            b.Services.AddSingleton<ContainerProvisioningService>();
            b.Services.AddSingleton<ICredentialsReader, EnvFileCredentialsReader>();
            b.Services.AddSingleton<UsageReadiness>();
            b.Services.AddSingleton<SetupService>();
            b.Services.AddSingleton<ConfigService>();
            b.Services.AddSingleton<TemporalClientRegistry>();
        }, map: app => app.MapSetupEndpoints());
        _owner = await _host.SignInBrowserAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_dir, true);
    }

    private Task<HttpResponseMessage> Post(string path, object body, string? owner = null, bool header = true) =>
        _host.SendAsync(HttpMethod.Post, path, cookie: owner ?? _owner, requestHeader: header, body: body);

    private Task<HttpResponseMessage> Poll(string id, string stage = "private", string? owner = null) =>
        Post($"{Path}/{id}/poll", new { stage }, owner);

    private async Task<JsonElement> Start()
    {
        using var response = await Post(Path, new { ctoBotToken = Token, confirmUnusedBot = true });
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return await Read(response);
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string Field(JsonElement obj, string key) => obj.GetProperty(key).GetString()!;
    private static string Payload(JsonElement obj, string link) => Field(obj, link).Split('=')[1];

    private void Message(long id, string text, long sender = 1234, string type = "private",
        bool forwarded = false, bool stale = false)
    {
        var chatId = type == "private" ? sender : -1001234;
        var date = _host.Time.GetUtcNow().ToUnixTimeSeconds() - (stale ? 5 : 0);
        var message = new Dictionary<string, object>
        {
            ["text"] = text, ["date"] = date,
            ["from"] = new { id = sender, is_bot = false, first_name = "Example" },
            ["chat"] = new { id = chatId, type, title = "Example group" },
        };
        if (forwarded) message["forward_origin"] = new { type = "user" };
        _bot.Queue[id] = new { update_id = id, message };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandoffAcknowledgesOnlyThroughEachMatchedCommand(bool group)
    {
        var start = await Start();
        var id = Field(start, "id");
        var command = "/start " + Payload(start, "privateUrl");
        Message(1, command + " extra");
        Message(2, command, forwarded: true);
        Message(3, command, stale: true);
        Message(4, command);
        Message(5, "later private message");
        var user = await Read(await Poll(id));
        Assert.Equal("1234", Field(user, "userId"));
        Assert.Equal("Example", Field(user, "displayName"));
        Assert.Equal([(0L, 4), (5L, 0)], _bot.Polls);
        Assert.Equal([5L], _bot.Queue.Keys);
        Assert.Equal("1234", Field(await Read(await Poll(id)), "userId")); // cached; no re-poll
        Assert.Equal(2, _bot.Polls.Count);
        if (group)
        {
            var groupCommand = "/start@example_bot " + Payload(user, "groupUrl");
            _bot.Queue[6] = new { update_id = 6, my_chat_member = new { } };
            Message(7, groupCommand, sender: 666, type: "supergroup");
            Message(8, groupCommand, type: "supergroup");
            Message(9, "later group message", type: "supergroup");
            var pairedGroup = await Read(await Poll(id, "group"));
            Assert.Equal("-1001234", Field(pairedGroup, "groupChatId"));
            Assert.Equal("Example group", Field(pairedGroup, "title"));
            Assert.Equal([(0L, 4), (5L, 0), (5L, 4), (9L, 0)], _bot.Polls);
            Assert.Equal([9L], _bot.Queue.Keys);
        }
        using var cancelled = await _host.SendAsync(HttpMethod.Delete, $"{Path}/{id}", cookie: _owner, requestHeader: true);
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Poll(id)).StatusCode);
        Assert.Equal("KEEP=1\n", await File.ReadAllTextAsync(Env));
    }

    [Fact]
    public async Task RequiresConfirmationCurrentOwnerAndAnUnusedBot()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Path, new { ctoBotToken = Token })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(Path, new { ctoBotToken = Token, confirmUnusedBot = true }, header: false)).StatusCode);
        await File.WriteAllTextAsync(Env, $"TELEGRAM_CTO_BOT_TOKEN={Token}\n");
        Assert.Equal(HttpStatusCode.Conflict, (await Post(Path, new { ctoBotToken = Token, confirmUnusedBot = true })).StatusCode);
        await File.WriteAllTextAsync(Env, "KEEP=1\n");
        var id = Field(await Start(), "id");
        Assert.Equal(HttpStatusCode.NotFound, (await Poll(id, owner: await _host.SignInBrowserAsync())).StatusCode);
        _host.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.NotFound, (await Poll(id)).StatusCode);
        Assert.Empty(_bot.Polls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictOrFailedAcknowledgementNeverCompletesPairing(bool ack)
    {
        var start = await Start();
        var id = Field(start, "id");
        Message(1, "/start " + Payload(start, "privateUrl"));
        if (ack) _bot.AckError = HttpStatusCode.BadGateway;
        else _bot.ReadError = HttpStatusCode.Conflict;
        using var response = await Poll(id);
        Assert.Equal(ack ? HttpStatusCode.BadGateway : HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(Token, await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Poll(id)).StatusCode);
        Assert.Equal(ack ? 2 : 1, _bot.Polls.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguringTheBotBetweenPollsStopsPairing(bool group)
    {
        var start = await Start();
        var id = Field(start, "id");
        if (group) Message(1, "/start " + Payload(start, "privateUrl"));
        await Read(await Poll(id));
        var previousCalls = _bot.Polls.Count;
        Assert.Equal(group ? 2 : 1, previousCalls);
        await File.WriteAllTextAsync(Env, $"TELEGRAM_CTO_BOT_TOKEN={Token}\n");

        using var response = await Poll(id, group ? "group" : "private");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("bot_in_use", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Poll(id)).StatusCode);
        Assert.Equal(previousCalls, _bot.Polls.Count);
    }

    [Fact]
    public async Task TelegramClientsDoNotTraceTheTokenInRequestUrls()
    {
        var captured = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                foreach (var tag in activity.TagObjects) captured.Enqueue($"{tag.Key}={tag.Value}");
            },
        };
        ActivitySource.AddActivityListener(listener);

        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/bot{Token}";
        probe.Stop();
        using (var plain = new HttpClient(new SocketsHttpHandler { UseProxy = false }))
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => plain.GetAsync(url + "/getMe"));
        Assert.Contains(captured, tag => tag.Contains(Token, StringComparison.Ordinal));
        captured.Clear();

        using var validation = new HttpClient(SetupService.CreateTelegramHandler());
        using var pairing = new TelegramPairing(TimeProvider.System);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => validation.GetAsync(url + "/getMe"));
        using var body = JsonContent.Create(new { offset = 1, timeout = 0 });
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => pairing.Http.PostAsync(url + "/getUpdates", body));
        Assert.DoesNotContain(captured, tag => tag.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASecondPollDoesNotOverlapAndCancelStopsTheFirst()
    {
        var id = Field(await Start(), "id");
        _bot.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Poll(id);
        try
        {
            await _bot.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.Conflict, (await Poll(id)).StatusCode);
            Assert.Single(_bot.Polls);
            using var cancel = await _host.SendAsync(HttpMethod.Delete, $"{Path}/{id}", cookie: _owner, requestHeader: true)
                .WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await first).StatusCode);
        }
        finally { (await first).Dispose(); }
    }
}
