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
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// AC15 (#648): <c>POST /internal/telegram-media/destination</c> behind the orchestrator's real
/// sign-in gate (with an operator bearer configured, as every deployment has) and the real
/// service-identity middleware, answering from SQLite rows read on every call.
/// </summary>
public sealed class TelegramMediaDestinationEndpointsTests : IAsyncLifetime
{
    private const string OperatorBearer = "synthetic-operator-bearer";
    private static readonly byte[] Key = AgentIdentityTokensTests.Key;

    private const long AgentOneUser = 1001;
    private const long AgentOneGroup = -1002;
    private const long AgentTwoUser = 2001;
    private const long AgentTwoGroup = -2002;

    private SqliteConnection _connection = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly CaptureLogs _logs = new();

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _app = await StartAsync(withDatabase: true);
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Agents.Add(NewAgent("agent1", AgentOneUser, AgentOneGroup));
            db.Agents.Add(NewAgent("agent2", AgentTwoUser, AgentTwoGroup));
            await db.SaveChangesAsync();
        }
        _client = _app.GetTestClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceToken("fleet-telegram"));
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
    }

    /// <summary>The production order from <c>Program.cs</c>: the sign-in gate, then service identity on this path only.</summary>
    private async Task<WebApplication> StartAsync(bool withDatabase)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(_logs);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orchestrator:AuthToken"] = OperatorBearer,
            ["AgentIdentity:Key"] = AgentIdentityTokensTests.Encode(Key),
        });
        if (withDatabase)
            builder.Services.AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(_connection));
        builder.Services.AddSingleton<ISecretHasher>(new Argon2idSecretHasher(memoryKib: 64, iterations: 1));
        builder.Services.AddFleetSignIn(durable: false);
        builder.Services.AddAgentIdentity(builder.Configuration);

        var app = builder.Build();
        app.UseFleetAccess();
        app.UseServiceIdentity(AgentIdentityEndpoints.IsAuthorizationBootstrap);
        app.UseServiceIdentity(TelegramMediaDestinationEndpoints.IsDestinationCheck);
        app.MapTelegramMediaDestination();
        await app.StartAsync();
        return app;
    }

    private static Agent NewAgent(string name, long user, long group) => new()
    {
        Name = name, DisplayName = name, Role = "developer", Model = "sonnet", Provider = "claude",
        ContainerName = "fleet-" + name, MemoryLimitMb = 512,
        TelegramUsers = [new() { UserId = user }],
        TelegramGroups = [new() { GroupId = group }],
    };

    private static string ServiceToken(string service) => AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeService, service);
    private static string AgentToken(string agent) => AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, agent);

    private Task<HttpResponseMessage> PostAsync(string json, HttpClient? client = null) =>
        (client ?? _client).PostAsync(TelegramMediaDestinationEndpoints.Path, new StringContent(json, Encoding.UTF8, "application/json"));

    private static string Body(string agent, long chatId) => $"{{\"agent\":\"{agent}\",\"chat_id\":{chatId}}}";

    private async Task<bool> AllowedAsync(string agent, long chatId)
    {
        using var response = await PostAsync(Body(agent, chatId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // Exactly {"allowed":<bool>}.
        Assert.Equal(["allowed"], json.RootElement.EnumerateObject().Select(p => p.Name));
        return json.RootElement.GetProperty("allowed").GetBoolean();
    }

    private static async Task<string?> ErrorOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

    // ── answers from the rows ────────────────────────────────────────────────

    [Fact]
    public async Task AnAgentsOwnUserAndGroupRows_AreAllowed()
    {
        Assert.True(await AllowedAsync("agent1", AgentOneUser));
        Assert.True(await AllowedAsync("agent1", AgentOneGroup));
        Assert.True(await AllowedAsync("agent2", AgentTwoUser));
        Assert.True(await AllowedAsync("agent2", AgentTwoGroup));
    }

    [Fact]
    public async Task AnotherAgentsRows_AndUnknownChats_AreDenied()
    {
        // Allowed for agent2 only: not visible to agent1, either way round.
        Assert.False(await AllowedAsync("agent1", AgentTwoUser));
        Assert.False(await AllowedAsync("agent1", AgentTwoGroup));
        Assert.False(await AllowedAsync("agent2", AgentOneUser));
        // A positive id reads user rows only and a negative one group rows only.
        Assert.False(await AllowedAsync("agent1", -AgentOneUser));
        Assert.False(await AllowedAsync("agent1", -AgentOneGroup));
        Assert.False(await AllowedAsync("agent1", 3003));
        // The name is matched exactly.
        Assert.False(await AllowedAsync("AGENT1", AgentOneUser));
    }

    [Fact]
    public async Task AnUnknownAgent_IsDenied_NotAnError()
    {
        Assert.False(await AllowedAsync("no-such-agent", AgentOneUser));
    }

    [Fact]
    public async Task TheRowsAreReadOnEveryCall_SoARemovalAppliesAtOnce()
    {
        Assert.True(await AllowedAsync("agent1", AgentOneGroup));
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.AgentTelegramGroups.RemoveRange(db.AgentTelegramGroups.Where(g => g.GroupId == AgentOneGroup));
            await db.SaveChangesAsync();
        }
        Assert.False(await AllowedAsync("agent1", AgentOneGroup));

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var agent = await db.Agents.SingleAsync(a => a.Name == "agent1");
            db.AgentTelegramGroups.Add(new AgentTelegramGroup { AgentId = agent.Id, GroupId = AgentOneGroup });
            await db.SaveChangesAsync();
        }
        Assert.True(await AllowedAsync("agent1", AgentOneGroup));
    }

    [Fact]
    public async Task TheCheck_ChangesNothing()
    {
        Assert.False(await AllowedAsync("agent1", AgentTwoUser));
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal([AgentOneUser, AgentTwoUser], await db.AgentTelegramUsers.OrderBy(u => u.UserId).Select(u => u.UserId).ToListAsync());
        Assert.Equal([AgentTwoGroup, AgentOneGroup], await db.AgentTelegramGroups.OrderBy(g => g.GroupId).Select(g => g.GroupId).ToListAsync());
    }

    // ── who may ask ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAgentToken_IsForbidden_EvenForItsOwnChat()
    {
        using var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AgentToken("agent1"));
        using var response = await PostAsync(Body("agent1", AgentOneUser), client);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(AgentIdentityApp.ServiceRequiredCode, await ErrorOf(response));
    }

    [Theory]
    [InlineData("fleet-memory")]
    [InlineData("fleet-orchestrator")]
    [InlineData("operator")]
    [InlineData("Fleet-Telegram")]
    public async Task AnotherServicesSubject_IsForbidden(string service)
    {
        using var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ServiceToken(service));
        using var response = await PostAsync(Body("agent1", AgentOneUser), client);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("service_not_permitted", await ErrorOf(response));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OperatorBearer)]
    [InlineData("fa1.service.fleet-telegram.forged")]
    public async Task NoVerifiedServiceToken_IsUnauthorized(string? bearer)
    {
        using var client = _app.GetTestClient();
        if (bearer is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", bearer);
        using var response = await PostAsync(Body("agent1", AgentOneUser), client);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AServiceTokenFromAnotherKey_IsUnauthorized()
    {
        using var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            AgentIdentityTokens.Mint(AgentIdentityTokensTests.OtherKey, AgentIdentityTokens.PurposeService, "fleet-telegram"));
        using var response = await PostAsync(Body("agent1", AgentOneUser), client);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(TelegramMediaDestinationEndpoints.Path, false)]
    [InlineData(TelegramMediaDestinationEndpoints.Path + "/extra", true)]
    [InlineData(TelegramMediaDestinationEndpoints.Path + "-forged", true)]
    public void TheOperatorGate_ExemptsOnlyTheExactServiceAuthenticatedPath(string path, bool gated) =>
        Assert.Equal(gated, OrchestratorAuth.RequiresBearerToken("POST", path));

    [Theory]
    [InlineData(TelegramMediaDestinationEndpoints.Path, true)]
    [InlineData(TelegramMediaDestinationEndpoints.Path + "/", true)]
    [InlineData("/INTERNAL/Telegram-Media/Destination", true)]
    [InlineData("/internal/telegram-media", false)]
    [InlineData("/internal/agent-mcp-grants", false)]
    [InlineData("/mcp", false)]
    public void ServiceIdentity_CoversThisRouteAndItsAliases_AndNothingElse(string path, bool covered)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Path = path;
        Assert.Equal(covered, TelegramMediaDestinationEndpoints.IsDestinationCheck(context));
    }

    [Fact]
    public async Task TheTrailingSlashAlias_IsNeverServedToAnAgent()
    {
        using var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AgentToken("agent1"));
        using var response = await client.PostAsync(TelegramMediaDestinationEndpoints.Path + "/",
            new StringContent(Body("agent1", AgentOneUser), Encoding.UTF8, "application/json"));
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    // ── what is a valid question ─────────────────────────────────────────────

    [Theory]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":0}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":-0}")]
    // The agent's reserved conversation band starts at 2^56; the valid range ends below 2^52.
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":72057594037927936}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":72057594037927937}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":4503599627370496}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":-4503599627370496}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":9223372036854775807}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":-9223372036854775808}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":9223372036854775808}")]
    public async Task AZeroReservedOrOverflowingChat_IsBadRequest(string json)
    {
        using var response = await PostAsync(json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", await ErrorOf(response));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"agent\":\"agent1\"}")]
    [InlineData("{\"chat_id\":1001}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":\"1001\"}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":1001.0}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":1e3}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":null}")]
    [InlineData("{\"agent\":null,\"chat_id\":1001}")]
    [InlineData("{\"agent\":7,\"chat_id\":1001}")]
    [InlineData("{\"agent\":\"\",\"chat_id\":1001}")]
    [InlineData("{\"agent\":\"agent.with.dots\",\"chat_id\":1001}")]
    [InlineData("{\"agent\":\"agent 1\",\"chat_id\":1001}")]
    [InlineData("{\"Agent\":\"agent1\",\"chat_id\":1001}")]
    [InlineData("{\"agent\":\"agent1\",\"chatId\":1001}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":1001,\"bot\":1}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":1001,\"agent\":\"agent2\"}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":1001,\"chat_id\":2001}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":1001} {}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":1001,}")]
    [InlineData("{\"agent\":\"agent1\",\"chat_id\":{\"id\":1001}}")]
    public async Task AMalformedBody_OrAnExtraKey_IsBadRequest(string json)
    {
        using var response = await PostAsync(json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", await ErrorOf(response));
    }

    [Fact]
    public async Task ABodyOverOneKibibyte_IsBadRequest()
    {
        var padded = "{\"agent\":\"agent1\",\"chat_id\":1001}" + new string(' ', 1024);
        using var response = await PostAsync(padded);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TheLargestValidIds_AreAnswered()
    {
        Assert.False(await AllowedAsync("agent1", (1L << 52) - 1));
        Assert.False(await AllowedAsync("agent1", -((1L << 52) - 1)));
    }

    // ── when the database cannot answer ──────────────────────────────────────

    [Fact]
    public async Task AnUnavailableDatabase_Is503_NeverAnAnswer()
    {
        await _connection.CloseAsync();
        using var response = await PostAsync(Body("agent1", AgentOneUser));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("allowed", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task NoConfiguredDatabase_Is503()
    {
        await using var app = await StartAsync(withDatabase: false);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ServiceToken("fleet-telegram"));
        using var response = await PostAsync(Body("agent1", AgentOneUser), client);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    // ── what is logged ───────────────────────────────────────────────────────

    [Fact]
    public async Task TheLog_NamesTheAgentAndOutcome_AndNeverTheChat()
    {
        Assert.True(await AllowedAsync("agent1", AgentOneGroup));
        Assert.False(await AllowedAsync("agent1", AgentTwoUser));
        using (await PostAsync("{\"agent\":\"agent1\",\"chat_id\":0,\"note\":\"synthetic-marker\"}")) { }

        var lines = _logs.Messages
            .Where(m => m.Category == typeof(TelegramMediaDestinationEndpoints).FullName)
            .Select(m => m.Text).ToList();
        Assert.Contains(lines, l => l.Contains("agent=agent1") && l.Contains("outcome=allowed"));
        Assert.Contains(lines, l => l.Contains("agent=agent1") && l.Contains("outcome=denied"));
        Assert.Contains(lines, l => l.Contains("outcome=invalid_request"));
        foreach (var line in lines)
        {
            Assert.DoesNotContain(AgentOneGroup.ToString(), line);
            Assert.DoesNotContain(AgentTwoUser.ToString(), line);
        }
        Assert.DoesNotContain(_logs.Messages, m => m.Text.Contains("synthetic-marker", StringComparison.Ordinal));
    }

    private sealed class CaptureLogs : ILoggerProvider
    {
        public readonly ConcurrentQueue<(string Category, string Text)> Messages = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);
        public void Dispose() { }

        private sealed class CaptureLogger(CaptureLogs capture, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter) =>
                capture.Messages.Enqueue((category, formatter(state, error) + (error is null ? "" : "\n" + error)));
        }
    }
}
