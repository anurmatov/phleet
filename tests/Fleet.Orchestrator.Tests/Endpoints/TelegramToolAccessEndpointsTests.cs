extern alias FleetTelegram;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Identity;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using BotClientFactory = FleetTelegram::Fleet.Telegram.Services.BotClientFactory;
using PeerConfigHostedService = FleetTelegram::Fleet.Telegram.Services.PeerConfigHostedService;
using TelegramMcpApp = FleetTelegram::Fleet.Telegram.TelegramMcpApp;
using TelegramToolAccessClient = FleetTelegram::Fleet.Telegram.Services.TelegramToolAccessClient;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// <c>POST /internal/telegram-tool-access</c> (#660 K1) through the orchestrator's real pipeline, with
/// an operator token configured: sign-in, the MCP identity, both service-identity gates, the handler.
/// </summary>
/// <remarks>
/// The MCP-level integration across fleet-telegram (send_message against this route and a fake Bot
/// API) is <see cref="OverMcp"/>.
/// </remarks>
public sealed partial class TelegramToolAccessEndpointsTests : IAsyncLifetime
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
/// tool-access <c>UseServiceIdentity</c> gates, then <see cref="TelegramToolAccessEndpoints.MapTelegramToolAccess"/>
/// beside the grants route (<see cref="AgentIdentityEndpoints.MapAgentIdentityEndpoints"/>).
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
        builder.Services.AddSingleton<DbAgentGrantSource>();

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
        // The grants fleet-telegram's tool filter reads (OrchestratorGrantCache), from the same rows.
        app.MapAgentIdentityEndpoints();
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

public sealed partial class TelegramToolAccessEndpointsTests
{
    /// <summary>
    /// #660 across services, over MCP: the real fleet-telegram server (<see cref="TelegramMcpApp"/>: caller
    /// identity, the grant filter, the request limits, <c>send_message</c>) on loopback Kestrel, called by the
    /// real MCP client with an agent's signed <c>fa1</c> token. Its grants read and its live access check are
    /// both answered by this service's real routes on <see cref="TelegramToolAccessHost"/>, from the same
    /// SQLite rows. Behind the real Telegram.Bot client, a fake Bot API counts every request, the notifier's
    /// included.
    /// </summary>
    /// <remarks>
    /// Text (the tool's default formatting), mixed (text–photo–text) and file-only calls are held to the same
    /// rule: the exact enabled <c>mcp__fleet-telegram__send_message</c> grant and the agent's own live user
    /// (positive chat) or group (negative chat) row. All data is synthetic.
    /// </remarks>
    public sealed class OverMcp : IAsyncLifetime
    {
        private const long OtherUser = 2002;
        private const long OtherGroup = -1003004005;
        private const string AccessDenied = """{"ok":false,"error":"access_denied"}""";

        /// <summary>The bound on every wait: a connect, a call, a grants read, the server's stop.</summary>
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        /// <summary>A minimal valid 1x1 PNG: signature, IHDR, one IDAT, IEND.</summary>
        private static readonly byte[] Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

        /// <summary>Every seeded agent has its own bot, so no refusal below is for want of one.</summary>
        private static readonly Dictionary<string, string> Bots = new(StringComparer.Ordinal)
        {
            ["agent-a"] = "100001:SYNTHETIC-agent-a-bot",
            ["agent-b"] = "100002:SYNTHETIC-agent-b-bot",
            ["no-grant"] = "100003:SYNTHETIC-no-grant-bot",
            ["disabled-grant"] = "100004:SYNTHETIC-disabled-grant-bot",
            ["wildcard-only"] = "100005:SYNTHETIC-wildcard-only-bot",
        };

        /// <summary>Configured, so a fallback to the notifier would reach the fake Bot API and be counted.</summary>
        private const string NotifierBot = "100009:SYNTHETIC-notifier-bot";

        private static readonly string[] CallShapes = ["text", "mixed", "file"];

        private TelegramToolAccessHost _orchestrator = null!;
        private FakeBotApi _botApi = null!;
        private FleetTelegramServer _telegram = null!;

        public async Task InitializeAsync()
        {
            _orchestrator = await TelegramToolAccessHost.StartAsync();
            await _orchestrator.SeedAgentAsync("agent-a", [(Grant, true)], users: [User], groups: [Group]);
            await _orchestrator.SeedAgentAsync("agent-b", [(Grant, true)], users: [OtherUser], groups: [OtherGroup]);
            // Another fleet-telegram tool, so the server knows the agent and lists something for it.
            await _orchestrator.SeedAgentAsync("no-grant", [("mcp__fleet-telegram__get_chat_info", true)], users: [User], groups: [Group]);
            await _orchestrator.SeedAgentAsync("disabled-grant", [(Grant, false)], users: [User], groups: [Group]);
            await _orchestrator.SeedAgentAsync("wildcard-only", [("mcp__fleet-telegram__*", true)], users: [User], groups: [Group]);

            _botApi = new FakeBotApi();
            _telegram = await FleetTelegramServer.StartAsync(_orchestrator, _botApi);
        }

        public async Task DisposeAsync()
        {
            if (_telegram is not null) await _telegram.DisposeAsync();
            if (_orchestrator is not null) await _orchestrator.DisposeAsync();
        }

        private static string Allowed(string agent) => $"Telegram tool access: agent={agent} outcome=allowed";
        private static string Denied(string agent) => $"Telegram tool access: agent={agent} outcome=denied";

        public static TheoryData<string> Shapes()
        {
            var data = new TheoryData<string>();
            foreach (var shape in CallShapes) data.Add(shape);
            return data;
        }

        private static TheoryData<string, T> EachShapeWith<T>(params T[] values)
        {
            var data = new TheoryData<string, T>();
            foreach (var shape in CallShapes)
                foreach (var value in values)
                    data.Add(shape, value);
            return data;
        }

        public static TheoryData<string, long> OwnChats() => EachShapeWith(User, Group);

        // ── permitted: the exact enabled grant and the agent's own row ───────────

        [Theory]
        [MemberData(nameof(OwnChats))]
        public async Task TheExactEnabledGrant_AndAnOwnChat_SendExactlyOneRequest_WithTheAgentsOwnBot(string shape, long chat)
        {
            await using var client = await _telegram.ConnectAsync("agent-a");

            var result = await CallAsync(client, Call(shape, chat));

            var request = Assert.Single(_botApi.Requests);
            Assert.Equal(Bots["agent-a"], request.Token);
            if (shape == "text")
            {
                Assert.Equal("""{"ok":true,"message_id":101}""", result);
                Assert.Equal("sendMessage", request.Method);
                Assert.Equal(chat, JsonDocument.Parse(request.Body).RootElement.GetProperty("chat_id").GetInt64());
            }
            else
            {
                Assert.Equal("""{"ok":true,"message_id":17}""", result);
                Assert.Equal("sendRichMessage", request.Method);
                var form = await ReadMultipartAsync(request);
                Assert.Equal(Invariant(chat), form.Single(p => p.Name == "chat_id").Text);
                var blocks = Blocks(form);
                Assert.Equal(shape == "mixed" ? new[] { "paragraph", "photo", "paragraph" } : new[] { "photo" },
                    blocks.Select(b => b.GetProperty("type").GetString()));
                var file = Assert.Single(form, p => p.FileName is not null);
                Assert.Equal(Png, file.Bytes);
                Assert.Equal("attach://" + file.Name,
                    blocks.Single(b => b.GetProperty("type").GetString() == "photo").GetProperty("photo").GetProperty("media").GetString());
            }
            Assert.Equal([Allowed("agent-a")], _orchestrator.LogLines());
        }

        // ── no exact enabled grant ───────────────────────────────────────────────

        public static TheoryData<string, string> WithoutTheGrant() => EachShapeWith("no-grant", "disabled-grant");

        /// <summary>Neither holds the grant, so fleet-telegram's tool filter refuses before the tool runs.</summary>
        [Theory]
        [MemberData(nameof(WithoutTheGrant))]
        public async Task WithoutTheExactEnabledGrant_TheCallIsRefused_AndNothingIsSent(string shape, string agent)
        {
            await using var client = await _telegram.ConnectAsync(agent);

            var result = await CallAsync(client, Call(shape, User));

            Assert.StartsWith($"ERROR {AgentToolAuthorization.NotGrantedCode}: '{agent}' is not granted {Grant}.", result);
            Assert.Empty(_botApi.Requests);
            Assert.Empty(_orchestrator.LogLines());
        }

        /// <summary>
        /// fleet-telegram's own tool filter admits a server wildcard (<c>mcp__fleet-telegram__*</c>), so the tool
        /// runs; the orchestrator's exact check is what refuses it.
        /// </summary>
        [Theory]
        [MemberData(nameof(OwnChats))]
        public async Task AWildcardOnlyGrant_PassesTheToolFilter_ButIsDeniedLive_AndNothingIsSent(string shape, long chat)
        {
            await using var client = await _telegram.ConnectAsync("wildcard-only");

            Assert.Equal(AccessDenied, await CallAsync(client, Call(shape, chat)));

            Assert.Empty(_botApi.Requests);
            Assert.Equal([Denied("wildcard-only")], _orchestrator.LogLines());
        }

        // ── a chat that is not the agent's own ───────────────────────────────────

        /// <summary>Unlisted chats, including an own id with the sign that picks the other table.</summary>
        public static TheoryData<string, long> UnlistedChats() => EachShapeWith(1002L, -1002L, -User, -Group);

        [Theory]
        [MemberData(nameof(UnlistedChats))]
        public async Task AnUnlistedChat_IsDeniedLive_AndNothingIsSent(string shape, long chat)
        {
            await using var client = await _telegram.ConnectAsync("agent-a");

            Assert.Equal(AccessDenied, await CallAsync(client, Call(shape, chat)));

            Assert.Empty(_botApi.Requests);
            Assert.Equal([Denied("agent-a")], _orchestrator.LogLines());
        }

        public static TheoryData<string, long> OtherAgentsChats() => EachShapeWith(OtherUser, OtherGroup);

        [Theory]
        [MemberData(nameof(OtherAgentsChats))]
        public async Task AnotherAgentsChat_IsDeniedLive_AndNothingIsSent_ThoughItsOwnerMaySendThere(string shape, long chat)
        {
            await using (var agentA = await _telegram.ConnectAsync("agent-a"))
                Assert.Equal(AccessDenied, await CallAsync(agentA, Call(shape, chat)));
            Assert.Empty(_botApi.Requests);

            // The control: the chat is agent-b's, and agent-b's own bot sends there.
            await using (var agentB = await _telegram.ConnectAsync("agent-b"))
                Assert.StartsWith("""{"ok":true,"message_id":""", await CallAsync(agentB, Call(shape, chat)));
            Assert.Equal(Bots["agent-b"], Assert.Single(_botApi.Requests).Token);

            Assert.Equal([Denied("agent-a"), Allowed("agent-b")], _orchestrator.LogLines());
        }

        // ── a lookup that cannot complete ────────────────────────────────────────

        [Theory]
        [MemberData(nameof(Shapes))]
        public async Task AFailedLookup_IsAccessUnverified_AndNothingIsSent(string shape)
        {
            await using var client = await _telegram.ConnectAsync("agent-a");
            Assert.StartsWith("""{"ok":true,"message_id":""", await CallAsync(client, Call(shape, User)));
            Assert.Single(_botApi.Requests);

            // The orchestrator's database stops answering: its route is 503, never an answer.
            await _orchestrator.BreakDatabaseAsync();

            Assert.Equal("""{"ok":false,"error":"access_unverified"}""", await CallAsync(client, Call(shape, User)));
            Assert.Single(_botApi.Requests);
            Assert.Equal(
                [Allowed("agent-a"), "Telegram tool access: agent=agent-a outcome=database_unavailable"],
                _orchestrator.LogLines());
        }

        // ── a revocation between two calls ───────────────────────────────────────

        public static TheoryData<string, string> Revocations() => EachShapeWith("grant_disabled", "grant_removed", "chat_removed");

        /// <summary>
        /// fleet-telegram keeps serving with the grants it read at start (no restart, no re-read); the
        /// orchestrator's uncached check alone refuses the second call. Once fleet-telegram reads its grants
        /// again, a revoked grant is refused by its tool filter as well.
        /// </summary>
        [Theory]
        [MemberData(nameof(Revocations))]
        public async Task ARevocationBetweenTwoCalls_StopsTheSecond_WithoutARestart(string shape, string revocation)
        {
            await using var client = await _telegram.ConnectAsync("agent-a");
            Assert.StartsWith("""{"ok":true,"message_id":""", await CallAsync(client, Call(shape, User)));
            Assert.Single(_botApi.Requests);

            await _orchestrator.MutateAsync(async db =>
            {
                switch (revocation)
                {
                    case "grant_disabled":
                        (await db.AgentTools.SingleAsync(t => t.Agent.Name == "agent-a")).IsEnabled = false;
                        break;
                    case "grant_removed":
                        db.AgentTools.Remove(await db.AgentTools.SingleAsync(t => t.Agent.Name == "agent-a"));
                        break;
                    default:
                        db.AgentTelegramUsers.Remove(
                            await db.AgentTelegramUsers.SingleAsync(u => u.Agent.Name == "agent-a" && u.UserId == User));
                        break;
                }
            });

            Assert.Equal(AccessDenied, await CallAsync(client, Call(shape, User)));
            Assert.Single(_botApi.Requests);
            Assert.Equal([Allowed("agent-a"), Denied("agent-a")], _orchestrator.LogLines());

            await _telegram.RefreshGrantsAsync();
            var third = await CallAsync(client, Call(shape, User));
            if (revocation == "chat_removed")
                Assert.Equal(AccessDenied, third);
            else
                Assert.StartsWith($"ERROR {AgentToolAuthorization.NotGrantedCode}: 'agent-a' is not granted {Grant}.", third);
            Assert.Single(_botApi.Requests);
        }

        // ── who may ask ──────────────────────────────────────────────────────────

        /// <summary>
        /// The route that answered fleet-telegram's check refuses any other caller, before any lookup:
        /// another service, a near-miss subject, an agent's own token.
        /// </summary>
        [Fact]
        public async Task TheAccessRoute_ServesFleetTelegramsCheck_AndRefusesABadServiceSubject()
        {
            await using (var client = await _telegram.ConnectAsync("agent-a"))
                Assert.Equal("""{"ok":true,"message_id":101}""", await CallAsync(client, Call("text", User)));

            foreach (var (bearer, status, error) in new[]
            {
                (TelegramToolAccessHost.ServiceToken("fleet-memory"), HttpStatusCode.Forbidden, "service_not_permitted"),
                (TelegramToolAccessHost.ServiceToken("Fleet-Telegram"), HttpStatusCode.Forbidden, "service_not_permitted"),
                (TelegramToolAccessHost.AgentToken("agent-a"), HttpStatusCode.Forbidden, "service_identity_required"),
            })
            {
                using var response = await _orchestrator.PostAsync(bearer, Body("agent-a", User));
                Assert.Equal(status, response.StatusCode);
                Assert.Equal($$"""{"error":"{{error}}"}""", await response.Content.ReadAsStringAsync());
            }

            Assert.Single(_botApi.Requests);
            Assert.Equal([Allowed("agent-a")], _orchestrator.LogLines());
        }

        // ── calls ────────────────────────────────────────────────────────────────

        private static string Call(string shape, long chat) => shape switch
        {
            "text" => $$"""{"chat_id":"{{chat}}","text":"synthetic text call"}""",
            "mixed" => $$"""
                {"chat_id":"{{chat}}","parts":[{"type":"text","text":"synthetic before"},{"type":"file","kind":"photo","file_b64":"{{Convert.ToBase64String(Png)}}"},{"type":"text","text":"synthetic after"}]}
                """,
            "file" => $$"""{"chat_id":"{{chat}}","parts":[{"type":"file","kind":"photo","file_b64":"{{Convert.ToBase64String(Png)}}"}]}""",
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        private static async Task<string> CallAsync(McpClient client, string argumentsJson)
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var arguments = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
            using var timeout = new CancellationTokenSource(Bound);
            var result = await client.CallToolAsync("send_message", arguments, cancellationToken: timeout.Token);
            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
            return result.IsError == true ? "ERROR " + text : text;
        }

        private static string Invariant(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static List<JsonElement> Blocks(List<Part> form) =>
            [.. JsonDocument.Parse(form.Single(p => p.Name == "rich_message").Text).RootElement.GetProperty("blocks").EnumerateArray()];

        // ── fleet-telegram ───────────────────────────────────────────────────────

        /// <summary>
        /// fleet-telegram as <c>Program.cs</c> builds it (<see cref="TelegramMcpApp"/>), with what the test
        /// replaces: no peer-config broker, the Bot API behind <see cref="BotClientFactory"/>, both orchestrator
        /// clients aimed at <see cref="TelegramToolAccessHost"/>, and a grants refresh that parks.
        /// </summary>
        private sealed class FleetTelegramServer : IAsyncDisposable
        {
            private readonly WebApplication _app;
            private readonly string _contentRoot;

            private FleetTelegramServer(WebApplication app, string contentRoot)
            {
                _app = app;
                _contentRoot = contentRoot;
            }

            private Uri Url => new(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/");

            public static async Task<FleetTelegramServer> StartAsync(TelegramToolAccessHost orchestrator, FakeBotApi botApi)
            {
                // An empty content root: no other service's appsettings.json from the test output is read.
                var contentRoot = Directory.CreateTempSubdirectory("fleet-telegram-660-").FullName;
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    // What fleet-telegram's grants read signs as (fleet-telegram), as in production.
                    ApplicationName = "Fleet.Telegram",
                    ContentRootPath = contentRoot,
                });
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                    ["AgentIdentity:Key"] = AgentIdentityTokensTests.Encode(AgentIdentityTokensTests.Key),
                    ["AgentIdentity:OrchestratorUrl"] = "http://orchestrator.test",
                    ["Journal:ToolSendReceipts"] = "false",
                });
                builder.Logging.ClearProviders();

                TelegramMcpApp.AddFleetTelegram(builder);

                var services = builder.Services;
                foreach (var peer in services.Where(d => d.ImplementationType == typeof(PeerConfigHostedService)).ToList())
                    services.Remove(peer);
                services.AddSingleton(sp =>
                {
                    var factory = new BotClientFactory(sp.GetRequiredService<ILogger<BotClientFactory>>(),
                        "http://bot-api.test", new HttpClient(botApi, disposeHandler: false));
                    factory.ApplyAgentTokens(new Dictionary<string, string>(Bots));
                    factory.ApplyNotifierToken(NotifierBot);
                    return factory;
                });

                // Both of fleet-telegram's orchestrator clients reach this service's real routes, in memory.
                services.AddHttpClient(TelegramToolAccessClient.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => orchestrator.CreateHandler());
                services.AddHttpClient(OrchestratorGrantCache.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => orchestrator.CreateHandler());

                // The periodic grants read parks after its first read and never fires again: a test, not a
                // timer, decides when fleet-telegram reads its grants again.
                var clock = new ParkedClock();
                foreach (var cache in services.Where(d => d.ServiceType == typeof(OrchestratorGrantCache)).ToList())
                    services.Remove(cache);
                services.AddSingleton(sp => new OrchestratorGrantCache(
                    sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<AgentIdentitySettings>(),
                    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<OrchestratorGrantCache>>(),
                    clock, sp.GetRequiredService<IHostEnvironment>()));

                var app = builder.Build();
                TelegramMcpApp.UseFleetTelegram(app);
                var server = new FleetTelegramServer(app, contentRoot);
                try
                {
                    using var timeout = new CancellationTokenSource(Bound);
                    await app.StartAsync(timeout.Token);
                    await clock.Parked.WaitAsync(Bound);
                    await server.RefreshGrantsAsync();

                    // The grants were read from the orchestrator's route, not assumed.
                    var grants = await app.Services.GetRequiredService<OrchestratorGrantCache>().GrantsOfAsync("agent-a", timeout.Token);
                    Assert.True(grants.Known, "fleet-telegram could not read the grants");
                    Assert.Contains(Grant, grants.Grants);
                    return server;
                }
                catch
                {
                    await server.DisposeAsync();
                    throw;
                }
            }

            /// <summary>A read of the grants now, as fleet-telegram's periodic refresh would make.</summary>
            public async Task RefreshGrantsAsync()
            {
                using var timeout = new CancellationTokenSource(Bound);
                await _app.Services.GetRequiredService<OrchestratorGrantCache>().RefreshAsync(force: true, timeout.Token);
            }

            /// <summary>An MCP client as an agent's CLI is: the server's URL and the agent's identity token.</summary>
            public async Task<McpClient> ConnectAsync(string agent)
            {
                using var timeout = new CancellationTokenSource(Bound);
                return await McpClient.CreateAsync(
                    new HttpClientTransport(
                        new HttpClientTransportOptions
                        {
                            Endpoint = Url,
                            TransportMode = HttpTransportMode.StreamableHttp,
                            AdditionalHeaders = new Dictionary<string, string>
                            {
                                ["Authorization"] = $"Bearer {TelegramToolAccessHost.AgentToken(agent)}",
                            },
                        },
                        new HttpClient(new FixedLength(new SocketsHttpHandler())), NullLoggerFactory.Instance, ownsHttpClient: true),
                    cancellationToken: timeout.Token);
            }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    using var timeout = new CancellationTokenSource(Bound);
                    await _app.StopAsync(timeout.Token);
                }
                finally
                {
                    await _app.DisposeAsync();
                    try { Directory.Delete(_contentRoot, recursive: true); } catch (IOException) { }
                }
            }
        }

        /// <summary>
        /// For the grants cache only: its periodic delay is the one timer it makes, after each read. This one
        /// never fires, and says when the first read is done.
        /// </summary>
        private sealed class ParkedClock : TimeProvider
        {
            private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Parked => _parked.Task;

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _parked.TrySetResult();
                return new NeverFires();
            }

            private sealed class NeverFires : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period) => true;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }

        /// <summary>
        /// Sends every MCP POST with a Content-Length, as the agents' CLIs do. The .NET MCP client streams its
        /// JSON without one, which fleet-telegram's request limits count as a large body of unknown length.
        /// </summary>
        private sealed class FixedLength(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.Content is { } content)
                {
                    var bytes = await content.ReadAsByteArrayAsync(ct);
                    var fixedLength = new ByteArrayContent(bytes);
                    foreach (var header in content.Headers)
                        fixedLength.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    fixedLength.Headers.ContentLength = bytes.Length;
                    request.Content = fixedLength;
                }
                return await base.SendAsync(request, ct);
            }
        }

        // ── the fake Bot API ─────────────────────────────────────────────────────

        private sealed record BotApiRequest(string Token, string Method, string? ContentType, byte[] Body);

        /// <summary>
        /// Counts every Bot API request from any bot and keeps its raw body. Accepts <c>sendMessage</c> and
        /// <c>sendRichMessage</c> (echoing the requested blocks, as Telegram describes a sent rich message);
        /// anything else is a rejection the tests would see.
        /// </summary>
        private sealed class FakeBotApi : HttpMessageHandler
        {
            private readonly ConcurrentQueue<BotApiRequest> _requests = new();

            public IReadOnlyList<BotApiRequest> Requests => [.. _requests];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var segments = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
                var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
                var seen = new BotApiRequest(segments[0]["bot".Length..], segments[^1], request.Content?.Headers.ContentType?.ToString(), body);
                _requests.Enqueue(seen);
                var n = _requests.Count;

                switch (seen.Method)
                {
                    case "sendMessage":
                    {
                        var chat = JsonDocument.Parse(seen.Body).RootElement.GetProperty("chat_id").GetInt64();
                        return Json(HttpStatusCode.OK, $$$"""
                            {"ok":true,"result":{"message_id":{{{100 + n}}},"date":1767225600,"chat":{{{Chat(chat)}}},"text":"ok"}}
                            """);
                    }
                    case "sendRichMessage":
                    {
                        var form = await ReadMultipartAsync(seen);
                        var chat = long.Parse(form.Single(p => p.Name == "chat_id").Text, System.Globalization.CultureInfo.InvariantCulture);
                        // Echoes each paragraph's requested text, as Telegram does for a sent rich message.
                        var blocks = Blocks(form).Select(b => b.GetProperty("type").GetString() == "photo"
                            ? """{"type":"photo","photo":[{"file_id":"AgAD-synthetic","file_unique_id":"u-synthetic","width":1,"height":1}]}"""
                            : $$"""{"type":"paragraph","text":{{JsonSerializer.Serialize(
                                b.GetProperty("text") is { ValueKind: JsonValueKind.String } t ? t.GetString() : b.GetProperty("text").GetProperty("text").GetString())}}}""");
                        var rich = $$"""{"blocks":[{{string.Join(",", blocks)}}]}""";
                        return Json(HttpStatusCode.OK, $$$"""
                            {"ok":true,"result":{"message_id":17,"date":1767225600,"chat":{{{Chat(chat)}}},"rich_message":{{{rich}}}}}
                            """);
                    }
                    default:
                        return Json(HttpStatusCode.BadRequest, """{"ok":false,"error_code":400,"description":"Bad Request: not expected in this test"}""");
                }
            }

            private static string Chat(long id) => $$"""{"id":{{id}},"type":"{{(id > 0 ? "private" : "group")}}"}""";

            private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
                new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        private sealed record Part(string Name, string? FileName, byte[] Bytes)
        {
            public string Text => Encoding.UTF8.GetString(Bytes);
        }

        /// <summary>A captured multipart body, part by part, as the Bot API would read it.</summary>
        private static async Task<List<Part>> ReadMultipartAsync(BotApiRequest request)
        {
            var type = MediaTypeHeaderValue.Parse(request.ContentType!);
            Assert.Equal("multipart/form-data", type.MediaType);
            var boundary = type.Parameters.Single(p => p.Name == "boundary").Value!.Trim('"');
            var reader = new MultipartReader(boundary, new MemoryStream(request.Body));
            var parts = new List<Part>();
            while (await reader.ReadNextSectionAsync() is { } section)
            {
                var disposition = ContentDispositionHeaderValue.Parse(section.ContentDisposition!);
                using var bytes = new MemoryStream();
                await section.Body.CopyToAsync(bytes);
                parts.Add(new Part(disposition.Name!.Trim('"'), disposition.FileName?.Trim('"'), bytes.ToArray()));
            }
            return parts;
        }
    }
}
