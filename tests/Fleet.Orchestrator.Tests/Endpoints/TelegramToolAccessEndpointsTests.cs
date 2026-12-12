extern alias FleetTelegram;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using BotClientFactory = FleetTelegram::Fleet.Telegram.Services.BotClientFactory;
using MinioFileFetcher = FleetTelegram::Fleet.Telegram.Services.MinioFileFetcher;
using SendMessageTool = FleetTelegram::Fleet.Telegram.Tools.SendMessageTool;
using TelegramSender = FleetTelegram::Fleet.Telegram.Services.TelegramSender;
using TelegramToolAccessClient = FleetTelegram::Fleet.Telegram.Services.TelegramToolAccessClient;
using ToolSendReceiptPublisher = FleetTelegram::Fleet.Telegram.Services.ToolSendReceiptPublisher;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// Live authorization tests for <c>POST /internal/telegram-tool-access</c> and end-to-end
/// verified-agent attachment sends through <see cref="TelegramToolAccessClient"/> and a stub Bot API (#665).
/// </summary>
public sealed class TelegramToolAccessEndpointsTests : IAsyncLifetime
{
    private const string Grant = TelegramToolAccessEndpoints.SendMessageGrant;
    private const string OperatorToken = "operator-test-bearer-token";
    private const long User = 1001;
    private const long Group = -1002003004;

    private static readonly byte[] IdentityKey = Enumerable.Range(10, 32).Select(i => (byte)i).ToArray();

    private SqliteConnection _connection = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orchestrator:AuthToken"] = OperatorToken,
            ["AgentIdentity:Key"] = Base64Url(IdentityKey),
        });

        builder.Services.AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(_connection));
        builder.Services.AddFleetSignIn(durable: false);
        builder.Services.AddAgentIdentity(builder.Configuration);

        _app = builder.Build();
        _app.UseFleetAccess();
        _app.UseServiceIdentity(TelegramToolAccessEndpoints.IsTelegramToolAccess);
        _app.MapTelegramToolAccess();

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        await _app.StartAsync();
        _client = _app.GetTestClient();

        await SeedAgentAsync("agent-a", [(Grant, true)], users: [User], groups: [Group]);
        await SeedAgentAsync("agent-b", [(Grant, true)], users: [2002], groups: [-3003]);
        await SeedAgentAsync("no-grant", [], users: [User], groups: [Group]);
        await SeedAgentAsync("disabled-grant", [(Grant, false)], users: [User], groups: [Group]);
        await SeedAgentAsync("wildcard-only", [("mcp__fleet-telegram__*", true)], users: [User], groups: [Group]);
        await SeedAgentAsync("case-variant", [("MCP__FLEET-TELEGRAM__SEND_MESSAGE", true)], users: [User], groups: [Group]);
        await SeedAgentAsync("other-tool", [("mcp__fleet-telegram__get_chat_info", true)], users: [User], groups: [Group]);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        await _connection.DisposeAsync();
    }

    // ── Orchestrator endpoint contract ───────────────────────────────────────

    [Theory]
    [InlineData("agent-a", User)]
    [InlineData("agent-a", Group)]
    public async Task ExactEnabledGrant_AndOwnRow_IsAllowed(string agent, long chatId)
    {
        using var resp = await PostAsync(ServiceToken(TelegramToolAccessEndpoints.CallerSubject), Body(agent, chatId));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("""{"allowed":true}""", await resp.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("no-grant", User)]
    [InlineData("disabled-grant", User)]
    [InlineData("wildcard-only", User)]
    [InlineData("wildcard-only", Group)]
    [InlineData("case-variant", User)]
    [InlineData("other-tool", User)]
    [InlineData("agent-a", 1002)]
    [InlineData("agent-a", -1002)]
    [InlineData("agent-a", -User)]
    [InlineData("agent-a", -Group)]
    [InlineData("agent-a", 2002)]
    [InlineData("agent-a", -3003)]
    [InlineData("agent-b", User)]
    [InlineData("ghost", User)]
    [InlineData("AGENT-A", User)]
    public async Task MissingOrNonExactGrant_OrUnlistedDestination_IsDenied(string agent, long chatId)
    {
        using var resp = await PostAsync(ServiceToken(TelegramToolAccessEndpoints.CallerSubject), Body(agent, chatId));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("""{"allowed":false}""", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AuthenticationBoundaries_RejectMissingAgentAndOtherServices()
    {
        using var noAuth = await PostAsync(null, Body("agent-a", User));
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

        using var operatorOnly = await PostAsync(OperatorToken, Body("agent-a", User));
        Assert.Equal(HttpStatusCode.Unauthorized, operatorOnly.StatusCode);

        using var agentToken = await PostAsync(AgentIdentityTokens.Mint(IdentityKey, AgentIdentityTokens.PurposeAgent, "agent-a"), Body("agent-a", User));
        Assert.Equal(HttpStatusCode.Forbidden, agentToken.StatusCode);
        Assert.Contains(AgentIdentityApp.ServiceRequiredCode, await agentToken.Content.ReadAsStringAsync());

        using var otherService = await PostAsync(ServiceToken("fleet-memory"), Body("agent-a", User));
        Assert.Equal(HttpStatusCode.Forbidden, otherService.StatusCode);
        Assert.Contains("service_not_permitted", await otherService.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("""{"agent":"agent-a","chat_id":0}""")]
    [InlineData("""{"agent":"agent-a","chat_id":"1001"}""")]
    [InlineData("""{"agent":"agent-a","chat_id":4503599627370496}""")]
    [InlineData("""{"agent":"agent-a","chat_id":1001,"extra":true}""")]
    [InlineData("""{"agent":"agent-a","chat_id":1001,"chat_id":1001}""")]
    [InlineData("""{"agent":"bad name","chat_id":1001}""")]
    [InlineData("not-json")]
    public async Task InvalidRequestBodies_Return400(string payload)
    {
        using var resp = await PostAsync(ServiceToken(TelegramToolAccessEndpoints.CallerSubject), payload);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task UnavailableDatabase_Returns503FailClosed()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentIdentity:Key"] = Base64Url(IdentityKey),
        });
        builder.Services.AddAgentIdentity(builder.Configuration);

        await using var app = builder.Build();
        app.UseServiceIdentity(TelegramToolAccessEndpoints.IsTelegramToolAccess);
        app.MapTelegramToolAccess();
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, TelegramToolAccessEndpoints.Path)
        {
            Content = new StringContent(Body("agent-a", User), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServiceToken(TelegramToolAccessEndpoints.CallerSubject));

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Contains("database_unavailable", await resp.Content.ReadAsStringAsync());
    }

    // ── End-to-end: real orchestrator DB + TelegramToolAccessClient + SendMessageTool + stub Bot API ──

    [Fact]
    public async Task EndToEnd_AllowedSendsOnce_RevokedAndDeniedAndMissingBotProduceNoOutboundRequests()
    {
        const string ownToken = "123456:AGENT_A_OWN_TOKEN";
        const string notifierToken = "999999:NOTIFIER_TOKEN";
        var botRequests = new List<string>();
        var nextMessageId = 500;
        Action<string>? onBotRequest = null;

        using var stubBotHttp = new HttpClient(new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            botRequests.Add(path);
            onBotRequest?.Invoke(path);
            var id = ++nextMessageId;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        ok = true,
                        result = new { message_id = id, date = 1700000000, chat = new { id = User, type = "private" } },
                    }),
                    Encoding.UTF8, "application/json"),
            };
        }));

        var factory = new BotClientFactory(NullLogger<BotClientFactory>.Instance, "http://stub-telegram.invalid", stubBotHttp);
        factory.ApplyAgentTokens(new Dictionary<string, string>
        {
            ["agent-a"] = ownToken,
            ["wildcard-only"] = "222222:WILDCARD_TOKEN",
            ["disabled-grant"] = "333333:DISABLED_TOKEN",
        });
        factory.ApplyNotifierToken(notifierToken);

        var accessHttpFactory = Substitute.For<IHttpClientFactory>();
        accessHttpFactory.CreateClient(TelegramToolAccessClient.HttpClientName)
            .Returns(_ => _app.GetTestClient());
        var accessConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentIdentity:OrchestratorUrl"] = "http://localhost" })
            .Build();
        var accessClient = new TelegramToolAccessClient(
            accessHttpFactory, new AgentIdentitySettings([IdentityKey]), accessConfig,
            NullLogger<TelegramToolAccessClient>.Instance);

        var minio = new MinioFileFetcher(
            new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
            })),
            "http://fleet-minio:9000", null, "telegram-media", NullLogger<MinioFileFetcher>.Instance);
        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));

        SendMessageTool ToolFor(string agent)
        {
            var ctx = new DefaultHttpContext();
            AgentCallerHttp.Set(ctx, new AgentCaller(agent, AgentCallerKind.Agent));
            var accessor = Substitute.For<IHttpContextAccessor>();
            accessor.HttpContext.Returns(ctx);
            return new SendMessageTool(factory, accessor, sender, NullLogger<SendMessageTool>.Instance, minio, accessClient);
        }

        // 1. Allowed attachment sends once via the agent's own bot.
        var okDoc = JsonDocument.Parse(await ToolFor("agent-a").SendAsync(User.ToString(), "chart", file_url: "telegram-media/agent-a/c.png")).RootElement;
        Assert.True(okDoc.GetProperty("ok").GetBoolean());
        Assert.Equal($"/bot{ownToken}/sendPhoto", Assert.Single(botRequests));
        botRequests.Clear();

        // 2. Denied destination, wildcard-only grant, disabled grant, and missing own bot produce zero outbound requests.
        Assert.False(JsonDocument.Parse(await ToolFor("agent-a").SendAsync("9999", "x", file_url: "telegram-media/agent-a/c.png")).RootElement.GetProperty("ok").GetBoolean());
        Assert.False(JsonDocument.Parse(await ToolFor("wildcard-only").SendAsync(User.ToString(), "x", file_url: "telegram-media/a/c.png")).RootElement.GetProperty("ok").GetBoolean());
        Assert.False(JsonDocument.Parse(await ToolFor("disabled-grant").SendAsync(User.ToString(), "x", file_url: "telegram-media/a/c.png")).RootElement.GetProperty("ok").GetBoolean());
        Assert.False(JsonDocument.Parse(await ToolFor("agent-b").SendAsync("2002", "x", file_url: "telegram-media/agent-b/c.png")).RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(botRequests);

        // 3. Revoking the destination mid-call (after photo succeeds, before long-text follow-up) stops the follow-up immediately.
        onBotRequest = _ => RemoveUserAsync("agent-a", User).GetAwaiter().GetResult();
        var revokedFollowUp = JsonDocument.Parse(await ToolFor("agent-a").SendAsync(User.ToString(), new string('z', 1500), file_url: "telegram-media/agent-a/c.png")).RootElement;
        onBotRequest = null;

        Assert.False(revokedFollowUp.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.AccessDenied, revokedFollowUp.GetProperty("error").GetString());
        Assert.Equal($"/bot{ownToken}/sendPhoto", Assert.Single(botRequests));
        botRequests.Clear();

        // 4. Subsequent attachment send to the revoked destination produces zero outbound requests (no restart, no cache).
        var afterRevoke = JsonDocument.Parse(await ToolFor("agent-a").SendAsync(User.ToString(), "again", file_url: "telegram-media/agent-a/c.png")).RootElement;
        Assert.False(afterRevoke.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.AccessDenied, afterRevoke.GetProperty("error").GetString());
        Assert.Empty(botRequests);

        // 5. Revoking the exact grant also blocks group sends with zero outbound requests.
        await DisableGrantAsync("agent-a");
        var afterGrantRevoke = JsonDocument.Parse(await ToolFor("agent-a").SendAsync(Group.ToString(), "group", file_url: "telegram-media/agent-a/c.png")).RootElement;
        Assert.False(afterGrantRevoke.GetProperty("ok").GetBoolean());
        Assert.Equal(SendMessageTool.AccessDenied, afterGrantRevoke.GetProperty("error").GetString());
        Assert.Empty(botRequests);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string Body(string agent, long chatId) => $$"""{"agent":"{{agent}}","chat_id":{{chatId}}}""";

    private static string ServiceToken(string subject) =>
        AgentIdentityTokens.Mint(IdentityKey, AgentIdentityTokens.PurposeService, subject);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<HttpResponseMessage> PostAsync(string? bearerToken, string body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, TelegramToolAccessEndpoints.Path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (bearerToken is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return await _client.SendAsync(req);
    }

    private async Task SeedAgentAsync(string name, (string Tool, bool Enabled)[] tools, long[] users, long[] groups)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var agent = new Agent
        {
            Name = name,
            ShortName = name,
            DisplayName = name,
            Role = "developer",
            Provider = "claude",
            Model = "sonnet",
            ContainerName = $"fleet-agent-{name}",
        };
        db.Agents.Add(agent);
        await db.SaveChangesAsync();

        foreach (var (tool, enabled) in tools)
            db.AgentTools.Add(new AgentTool { AgentId = agent.Id, ToolName = tool, IsEnabled = enabled });
        foreach (var u in users)
            db.AgentTelegramUsers.Add(new AgentTelegramUser { AgentId = agent.Id, UserId = u });
        foreach (var g in groups)
            db.AgentTelegramGroups.Add(new AgentTelegramGroup { AgentId = agent.Id, GroupId = g });
        await db.SaveChangesAsync();
    }

    private async Task RemoveUserAsync(string agentName, long userId)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var agent = await db.Agents.SingleAsync(a => a.Name == agentName);
        var rows = await db.AgentTelegramUsers.Where(u => u.AgentId == agent.Id && u.UserId == userId).ToListAsync();
        db.AgentTelegramUsers.RemoveRange(rows);
        await db.SaveChangesAsync();
    }

    private async Task DisableGrantAsync(string agentName)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var agent = await db.Agents.SingleAsync(a => a.Name == agentName);
        var rows = await db.AgentTools.Where(t => t.AgentId == agent.Id && t.ToolName == Grant).ToListAsync();
        foreach (var row in rows) row.IsEnabled = false;
        await db.SaveChangesAsync();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
