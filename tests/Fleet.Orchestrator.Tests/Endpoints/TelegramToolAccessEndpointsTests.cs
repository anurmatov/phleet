using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Identity;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// <c>POST /internal/telegram-tool-access</c> (#660 K1) through the orchestrator's real pipeline, with
/// an operator token configured: sign-in, the MCP identity, both service-identity gates, the handler.
/// </summary>
/// <remarks>
/// The MCP-level integration across fleet-telegram (send_message against this route and a fake Bot
/// API) is added separately; it can run fleet-telegram's access client against
/// <see cref="TelegramToolAccessHost.CreateHandler"/>, seeded with <see cref="TelegramToolAccessHost.SeedAgentAsync"/>.
/// </remarks>
public sealed class TelegramToolAccessEndpointsTests : IAsyncLifetime
{
    private const string Grant = TelegramToolAccessEndpoints.SendMessageGrant;
    private const long User = 1001;
    private const long Group = -1002003004;

    private TelegramToolAccessHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await TelegramToolAccessHost.StartAsync();
        await _host.SeedAgentAsync("agent-a", [(Grant, true)], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("agent-b", [(Grant, true)], users: [2002], groups: [-3003]);
        await _host.SeedAgentAsync("no-grant", [], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("disabled-grant", [(Grant, false)], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("wildcard-only", [("mcp__fleet-telegram__*", true)], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("server-only", [("mcp__fleet-telegram", true)], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("case-variant", [("MCP__FLEET-TELEGRAM__SEND_MESSAGE", true)], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("other-tool", [("mcp__fleet-telegram__get_chat_info", true)], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("stale-media", [("mcp__local-media__send_media", true)], users: [User], groups: [Group]);
        await _host.SeedAgentAsync("edge", [(Grant, true)], users: [TelegramToolAccessEndpoints.ChatIdBound - 1],
            groups: [-(TelegramToolAccessEndpoints.ChatIdBound - 1)]);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static string Body(string agent, long chat) => $$"""{"agent":"{{agent}}","chat_id":{{chat}}}""";

    private async Task<string> AnswerAsync(string agent, long chat)
    {
        using var response = await _host.PostAsync(TelegramToolAccessHost.ServiceToken(), Body(agent, chat));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {text}");
        return text;
    }

    // ── allowed ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("agent-a", User)]
    [InlineData("agent-a", Group)]
    [InlineData("edge", TelegramToolAccessEndpoints.ChatIdBound - 1)]
    [InlineData("edge", -(TelegramToolAccessEndpoints.ChatIdBound - 1))]
    public async Task ExactEnabledGrant_AndOwnRow_IsAllowed(string agent, long chat) =>
        Assert.Equal("""{"allowed":true}""", await AnswerAsync(agent, chat));

    // ── denied ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("no-grant", User)]
    [InlineData("no-grant", Group)]
    [InlineData("disabled-grant", User)]
    [InlineData("disabled-grant", Group)]
    [InlineData("wildcard-only", User)]
    [InlineData("wildcard-only", Group)]
    [InlineData("server-only", User)]
    [InlineData("case-variant", User)]
    [InlineData("other-tool", User)]
    // A stale retired local-media grant confers no send_message access.
    [InlineData("stale-media", User)]
    [InlineData("stale-media", Group)]
    // Unlisted chats, including the sign that picks the wrong table.
    [InlineData("agent-a", 1002)]
    [InlineData("agent-a", -1002)]
    [InlineData("agent-a", -User)]
    [InlineData("agent-a", -Group)]
    // Another agent's chats.
    [InlineData("agent-a", 2002)]
    [InlineData("agent-a", -3003)]
    [InlineData("agent-b", User)]
    [InlineData("agent-b", Group)]
    // No such agent, and names that differ from a stored one only in case.
    [InlineData("ghost", User)]
    [InlineData("AGENT-A", User)]
    [InlineData("Agent-a", Group)]
    public async Task AnythingButTheExactGrantAndOwnRow_IsDenied(string agent, long chat) =>
        Assert.Equal("""{"allowed":false}""", await AnswerAsync(agent, chat));

    [Fact]
    public async Task Revocation_IsVisibleOnTheNextCall_Uncached()
    {
        Assert.Equal("""{"allowed":true}""", await AnswerAsync("agent-a", User));

        await _host.MutateAsync(async db => (await db.AgentTools.SingleAsync(t => t.Agent.Name == "agent-a")).IsEnabled = false);
        Assert.Equal("""{"allowed":false}""", await AnswerAsync("agent-a", User));
        Assert.Equal("""{"allowed":false}""", await AnswerAsync("agent-a", Group));

        await _host.MutateAsync(async db => (await db.AgentTools.SingleAsync(t => t.Agent.Name == "agent-a")).IsEnabled = true);
        Assert.Equal("""{"allowed":true}""", await AnswerAsync("agent-a", User));

        await _host.MutateAsync(async db => db.AgentTelegramUsers.Remove(
            await db.AgentTelegramUsers.SingleAsync(u => u.Agent.Name == "agent-a" && u.UserId == User)));
        Assert.Equal("""{"allowed":false}""", await AnswerAsync("agent-a", User));
        Assert.Equal("""{"allowed":true}""", await AnswerAsync("agent-a", Group));

        await _host.MutateAsync(async db => db.AgentTelegramGroups.Remove(
            await db.AgentTelegramGroups.SingleAsync(g => g.Agent.Name == "agent-a" && g.GroupId == Group)));
        Assert.Equal("""{"allowed":false}""", await AnswerAsync("agent-a", Group));

        await _host.MutateAsync(async db => db.AgentTelegramUsers.Add(new AgentTelegramUser
        {
            AgentId = (await db.Agents.SingleAsync(a => a.Name == "agent-a")).Id, UserId = User,
        }));
        Assert.Equal("""{"allowed":true}""", await AnswerAsync("agent-a", User));

        await _host.MutateAsync(async db => db.AgentTools.Remove(await db.AgentTools.SingleAsync(t => t.Agent.Name == "agent-a")));
        Assert.Equal("""{"allowed":false}""", await AnswerAsync("agent-a", User));
    }

    [Fact]
    public async Task TheAnswer_ChangesNothingStored()
    {
        var before = await _host.SnapshotAsync();
        await AnswerAsync("agent-a", User);
        await AnswerAsync("ghost", User);
        Assert.Equal(before, await _host.SnapshotAsync());
    }

    // ── who may ask ──────────────────────────────────────────────────────────

    /// <summary>
    /// Refused before the body is read or the database is touched: the body is malformed and the host
    /// has no database, so a refusal that came later would be 400 or 503.
    /// </summary>
    [Theory]
    [InlineData("agent", "agent-a", HttpStatusCode.Forbidden, "service_identity_required")]
    [InlineData("agent", "fleet-telegram", HttpStatusCode.Forbidden, "service_identity_required")]
    [InlineData("service", "operator", HttpStatusCode.Forbidden, "service_not_permitted")]
    [InlineData("service", "fleet-memory", HttpStatusCode.Forbidden, "service_not_permitted")]
    [InlineData("service", "fleet-comms", HttpStatusCode.Forbidden, "service_not_permitted")]
    [InlineData("service", "Fleet-Telegram", HttpStatusCode.Forbidden, "service_not_permitted")]
    [InlineData("service", "fleet-telegram-x", HttpStatusCode.Forbidden, "service_not_permitted")]
    [InlineData("missing", "", HttpStatusCode.Unauthorized, "agent_identity_required")]
    [InlineData("forged", "fleet-telegram", HttpStatusCode.Unauthorized, "agent_identity_invalid")]
    [InlineData("tampered", "fleet-telegram", HttpStatusCode.Unauthorized, "agent_identity_invalid")]
    [InlineData("operator", "", HttpStatusCode.Unauthorized, "agent_identity_required")]
    public async Task OnlyFleetTelegramsServiceToken_IsServed(string kind, string subject, HttpStatusCode status, string error)
    {
        await using var host = await TelegramToolAccessHost.StartAsync(database: false);
        var bearer = kind switch
        {
            "agent" => TelegramToolAccessHost.AgentToken(subject),
            "service" => TelegramToolAccessHost.ServiceToken(subject),
            "forged" => AgentIdentityTokens.Mint(AgentIdentityTokensTests.OtherKey, AgentIdentityTokens.PurposeService, subject),
            "tampered" => TelegramToolAccessHost.ServiceToken(subject)[..^2] + "xx",
            "operator" => TelegramToolAccessHost.OperatorBearer,
            _ => null,
        };

        using var response = await host.PostAsync(bearer, "not json");

        Assert.Equal(status, response.StatusCode);
        Assert.Equal($$"""{"error":"{{error}}"}""", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/internal/telegram-tool-access", true)]
    [InlineData("/internal/telegram-tool-access/", true)]
    [InlineData("/INTERNAL/Telegram-Tool-Access", true)]
    [InlineData("/internal/telegram-tool-access/extra", false)]
    [InlineData("/internal/telegram-tool-access-forged", false)]
    [InlineData("/internal/agent-mcp-grants", false)]
    [InlineData("/mcp", false)]
    public void ServiceIdentity_ProtectsOnlyThisRoute_AndItsRoutingAliases(string path, bool protectedPath)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Path = path;
        Assert.Equal(protectedPath, TelegramToolAccessEndpoints.IsTelegramToolAccess(context));
    }

    /// <summary>
    /// The routing aliases reach the handler only as the exact path does. With no operator token
    /// configured nothing else gates them, so this is the service-identity gate alone.
    /// </summary>
    [Theory]
    [InlineData("/internal/telegram-tool-access/")]
    [InlineData("/INTERNAL/TELEGRAM-TOOL-ACCESS")]
    public async Task RoutingAliases_AreServiceOnlyToo(string path)
    {
        await using var host = await TelegramToolAccessHost.StartAsync(database: false, operatorToken: false);

        using var agent = await host.PostAsync(TelegramToolAccessHost.AgentToken("agent-a"), Body("agent-a", User), path);
        Assert.Equal(HttpStatusCode.Forbidden, agent.StatusCode);
        Assert.Equal("""{"error":"service_identity_required"}""", await agent.Content.ReadAsStringAsync());

        using var other = await host.PostAsync(TelegramToolAccessHost.ServiceToken("operator"), Body("agent-a", User), path);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Equal("""{"error":"service_not_permitted"}""", await other.Content.ReadAsStringAsync());

        using var none = await host.PostAsync(null, Body("agent-a", User), path);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);

        // fleet-telegram itself is served: no database here, so its answer is 503.
        using var served = await host.PostAsync(TelegramToolAccessHost.ServiceToken(), Body("agent-a", User), path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, served.StatusCode);
    }

    // ── the operator-bearer exemption (OrchestratorAuth) ─────────────────────

    [Theory]
    [InlineData("POST", "/internal/telegram-tool-access", false)]
    [InlineData("POST", "/internal/telegram-tool-access/", true)]
    [InlineData("POST", "/internal/telegram-tool-access/extra", true)]
    [InlineData("POST", "/internal/telegram-tool-access-forged", true)]
    [InlineData("POST", "/internal/telegram", true)]
    [InlineData("PUT", "/internal/telegram-tool-access", false)]
    [InlineData("POST", "/api/agents/agent-a/config", true)]
    public void OrchestratorAuth_ExemptsOnlyTheExactTelegramToolAccessPath(string method, string path, bool gated) =>
        Assert.Equal(gated, OrchestratorAuth.RequiresBearerToken(method, path));

    /// <summary>
    /// With <c>Orchestrator:AuthToken</c> set, fleet-telegram's signed service token reaches the handler
    /// on the exact path. On a path the exemption does not cover, the sign-in gate answers 401 first:
    /// that is what the exemption is for.
    /// </summary>
    [Fact]
    public async Task OrchestratorAuth_WithOperatorTokenConfigured_FleetTelegramServiceTokenReachesTheHandler()
    {
        using (var served = await _host.PostAsync(TelegramToolAccessHost.ServiceToken(), Body("agent-a", User)))
        {
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal("""{"allowed":true}""", await served.Content.ReadAsStringAsync());
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, TelegramToolAccessEndpoints.Path + "/")
        {
            Content = new StringContent(Body("agent-a", User), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", TelegramToolAccessHost.ServiceToken());
        using var gated = await _host.Client().SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, gated.StatusCode);
        Assert.Equal("""{"error":"Unauthorized"}""", await gated.Content.ReadAsStringAsync());
    }

    // ── what may be asked ────────────────────────────────────────────────────

    public static TheoryData<string> InvalidBodies() => new()
    {
        "",
        "not json",
        "null",
        "[]",
        "\"agent-a\"",
        "{}",
        """{"agent":"agent-a"}""",
        """{"chat_id":1001}""",
        """{"agent":"agent-a","chat_id":0}""",
        """{"agent":"agent-a","chat_id":-0}""",
        """{"agent":"agent-a","chat_id":4503599627370496}""",
        """{"agent":"agent-a","chat_id":-4503599627370496}""",
        """{"agent":"agent-a","chat_id":9223372036854775807}""",
        """{"agent":"agent-a","chat_id":9223372036854775808}""",
        """{"agent":"agent-a","chat_id":"1001"}""",
        """{"agent":"agent-a","chat_id":1001.0}""",
        """{"agent":"agent-a","chat_id":1e3}""",
        """{"agent":"agent-a","chat_id":null}""",
        """{"agent":"agent-a","chat_id":true}""",
        """{"agent":null,"chat_id":1001}""",
        """{"agent":1,"chat_id":1001}""",
        """{"agent":"","chat_id":1001}""",
        """{"agent":"agent a","chat_id":1001}""",
        """{"agent":"agent-a\n","chat_id":1001}""",
        """{"agent":"agent.a","chat_id":1001}""",
        """{"agent":"agént","chat_id":1001}""",
        $$"""{"agent":"{{new string('a', 129)}}","chat_id":1001}""",
        """{"agent":"agent-a","chat_id":1001,"extra":1}""",
        """{"agent":"agent-a","chat_id":1001,"bot_id":1}""",
        """{"agent":"agent-a","chat_id":1001,"chat_id":1001}""",
        """{"agent":"agent-a","agent":"agent-a","chat_id":1001}""",
        """{"Agent":"agent-a","chat_id":1001}""",
        """{"agent":"agent-a","chatId":1001}""",
        """{"agent":"agent-a","chat_id":1001,}""",
        """{"agent":"agent-a",/*c*/"chat_id":1001}""",
        """{"agent":"agent-a","chat_id":1001}{}""",
        """{"agent":"agent-a","chat_id":[1001]}""",
    };

    /// <summary>On a host with no database: a body that got past validation would be 503.</summary>
    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task MalformedBody_IsBadRequest(string json)
    {
        await using var host = await TelegramToolAccessHost.StartAsync(database: false);
        using var response = await host.PostAsync(TelegramToolAccessHost.ServiceToken(), json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("""{"error":"invalid_request"}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TheLargestName_AndA1KiBBody_AreAccepted()
    {
        var name = new string('n', 128);
        await _host.SeedAgentAsync(name, [(Grant, true)], users: [User]);
        var json = Body(name, User);
        Assert.Equal("""{"allowed":true}""", await AnswerAsync(name, User));

        var padded = json + new string(' ', TelegramToolAccessEndpoints.MaxBodyBytes - Encoding.UTF8.GetByteCount(json));
        using var response = await _host.PostAsync(TelegramToolAccessHost.ServiceToken(), padded);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"allowed":true}""", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BodyOver1KiB_IsBadRequest_WithOrWithoutALength(bool withLength)
    {
        var json = Body("agent-a", User);
        var oversize = Encoding.UTF8.GetBytes(json + new string(' ', TelegramToolAccessEndpoints.MaxBodyBytes + 1 - json.Length));
        HttpContent content = withLength
            ? new ByteArrayContent(oversize)
            : new StreamContent(new UnseekableStream(oversize));
        using var request = new HttpRequestMessage(HttpMethod.Post, TelegramToolAccessEndpoints.Path) { Content = content };
        request.Headers.Authorization = new("Bearer", TelegramToolAccessHost.ServiceToken());
        if (!withLength) request.Headers.TransferEncodingChunked = true;

        using var response = await _host.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("""{"error":"invalid_request"}""", await response.Content.ReadAsStringAsync());
    }

    // ── when the database cannot answer ──────────────────────────────────────

    [Fact]
    public async Task WithoutADatabase_IsServiceUnavailable()
    {
        await using var host = await TelegramToolAccessHost.StartAsync(database: false);
        using var response = await host.PostAsync(TelegramToolAccessHost.ServiceToken(), Body("agent-a", User));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("""{"error":"database_unavailable"}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ADatabaseFailure_IsServiceUnavailable_NeverAnAnswer()
    {
        Assert.Equal("""{"allowed":true}""", await AnswerAsync("agent-a", User));
        await _host.BreakDatabaseAsync();
        using var response = await _host.PostAsync(TelegramToolAccessHost.ServiceToken(), Body("agent-a", User));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("""{"error":"database_unavailable"}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TheLog_CarriesAgentAndOutcome_NotTheChat()
    {
        await AnswerAsync("agent-a", User);
        await AnswerAsync("agent-a", 987654321);
        await _host.BreakDatabaseAsync();
        using (await _host.PostAsync(TelegramToolAccessHost.ServiceToken(), Body("agent-a", User))) { }

        Assert.Equal(
            [
                "Telegram tool access: agent=agent-a outcome=allowed",
                "Telegram tool access: agent=agent-a outcome=denied",
                "Telegram tool access: agent=agent-a outcome=database_unavailable",
            ],
            _host.LogLines());
    }

    /// <summary>A body of unknown length: the client sends it chunked.</summary>
    private sealed class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}

/// <summary>
/// The route as <c>Program.cs</c> wires it, with an operator token (<c>Orchestrator:AuthToken</c>)
/// configured: <c>UseFleetAccess</c>, <c>UseMcpAgentIdentity</c>, the bootstrap and the Telegram
/// tool-access <c>UseServiceIdentity</c> gates, then <see cref="TelegramToolAccessEndpoints.MapTelegramToolAccess"/>.
/// SQLite in memory, or no database at all.
/// </summary>
internal sealed class TelegramToolAccessHost : IAsyncDisposable
{
    public const string OperatorBearer = "synthetic-operator-token";
    private static readonly byte[] Key = AgentIdentityTokensTests.Key;

    private readonly WebApplication _app;
    private readonly SqliteConnection? _connection;
    private readonly CapturingLoggerProvider _logs;

    private TelegramToolAccessHost(WebApplication app, SqliteConnection? connection, CapturingLoggerProvider logs)
    {
        _app = app;
        _connection = connection;
        _logs = logs;
    }

    /// <param name="database">False registers no database, as an orchestrator without a connection string.</param>
    /// <param name="operatorToken">False configures no <c>Orchestrator:AuthToken</c>: the sign-in gate then gates nothing.</param>
    public static async Task<TelegramToolAccessHost> StartAsync(bool database = true, bool operatorToken = true)
    {
        SqliteConnection? connection = null;
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orchestrator:AuthToken"] = operatorToken ? OperatorBearer : null,
            ["AgentIdentity:Key"] = AgentIdentityTokensTests.Encode(Key),
        });
        if (database)
        {
            connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            builder.Services.AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(connection));
        }
        builder.Services.AddSingleton<ISecretHasher>(new Argon2idSecretHasher(memoryKib: 64, iterations: 1));
        builder.Services.AddFleetSignIn(durable: database);
        builder.Services.AddAgentIdentity(builder.Configuration);

        var app = builder.Build();
        if (database)
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.EnsureCreatedAsync();
        }

        // The production order (Program.cs).
        app.UseFleetAccess();
        app.UseMcpAgentIdentity();
        app.UseServiceIdentity(AgentIdentityEndpoints.IsAuthorizationBootstrap);
        app.UseServiceIdentity(TelegramToolAccessEndpoints.IsTelegramToolAccess);
        app.MapTelegramToolAccess();
        await app.StartAsync();
        return new TelegramToolAccessHost(app, connection, logs);
    }

    public static string ServiceToken(string subject = TelegramToolAccessEndpoints.CallerSubject) =>
        AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeService, subject);

    public static string AgentToken(string name) => AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, name);

    public HttpClient Client() => _app.GetTestClient();

    /// <summary>For an HTTP client of another service (fleet-telegram's access client) aimed at this host.</summary>
    public HttpMessageHandler CreateHandler() => _app.GetTestServer().CreateHandler();

    public async Task<HttpResponseMessage> PostAsync(string? bearer, string json, string path = TelegramToolAccessEndpoints.Path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await Client().SendAsync(request);
    }

    public async Task SeedAgentAsync(string name, (string Tool, bool Enabled)[] tools, long[]? users = null, long[]? groups = null)
    {
        await MutateAsync(db =>
        {
            db.Agents.Add(new Agent
            {
                Name = name, DisplayName = name, Role = "developer", Model = "example-model", Provider = "claude",
                ContainerName = "fleet-" + name, MemoryLimitMb = 512,
                Tools = [.. tools.Select(t => new AgentTool { ToolName = t.Tool, IsEnabled = t.Enabled })],
                TelegramUsers = [.. (users ?? []).Select(id => new AgentTelegramUser { UserId = id })],
                TelegramGroups = [.. (groups ?? []).Select(id => new AgentTelegramGroup { GroupId = id })],
            });
            return Task.CompletedTask;
        });
    }

    public async Task MutateAsync(Func<OrchestratorDbContext, Task> mutate)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await mutate(db);
        await db.SaveChangesAsync();
    }

    /// <summary>Every stored agent, grant and allowlist row, as text.</summary>
    public async Task<string> SnapshotAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var agents = await db.Agents.AsNoTracking().Include(a => a.Tools).Include(a => a.TelegramUsers).Include(a => a.TelegramGroups)
            .OrderBy(a => a.Id).ToListAsync();
        return string.Join("\n", agents.Select(a =>
            $"{a.Id} {a.Name} [{string.Join(",", a.Tools.OrderBy(t => t.Id).Select(t => $"{t.ToolName}:{t.IsEnabled}"))}]" +
            $" [{string.Join(",", a.TelegramUsers.OrderBy(u => u.Id).Select(u => u.UserId))}]" +
            $" [{string.Join(",", a.TelegramGroups.OrderBy(g => g.Id).Select(g => g.GroupId))}]"));
    }

    /// <summary>The next query finds a fresh, empty in-memory database: no tables, so it fails.</summary>
    public async Task BreakDatabaseAsync() => await _connection!.CloseAsync();

    public IReadOnlyList<string> LogLines() => _logs.Lines;

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
    }

    /// <summary>The route's own log lines (category <c>Fleet.Orchestrator.TelegramToolAccess</c>).</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private const string Category = "Fleet.Orchestrator.TelegramToolAccess";
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines { get { lock (_lines) return [.. _lines]; } }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName == Category);

        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner, bool captured) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => captured;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!captured) return;
                lock (owner._lines) owner._lines.Add(formatter(state, exception));
            }
        }
    }
}
