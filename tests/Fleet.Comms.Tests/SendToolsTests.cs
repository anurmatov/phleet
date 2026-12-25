using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Routes;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleet.Comms.Tests;

/// <summary>
/// The tools an agent messages people first with (#868), end to end: the real south listener asks
/// the orchestrator's real endpoint over saved rows. Only the conversation store is a double.
/// </summary>
public sealed class SendToolsTests : IAsyncLifetime
{
    private const string Text = "SYNTHETIC_MESSAGE_TEXT";
    private const string Member = "member-1";
    private const string NotReachable = """{"error":"user_not_reachable"}""";

    private readonly FakeConversationStore _store = new();
    private readonly RecordingReplies _replies = new();
    private readonly CapturingLogs _logs = new();
    private readonly OrchestratorLink _link = new();
    private WebApplication _orchestrator = null!;
    private WebApplication _south = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var issuer = WebApplication.CreateBuilder();
        issuer.WebHost.UseTestServer();
        issuer.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(_logs);
        issuer.Configuration["Journal:TokenKey"] = JournalTestHost.KeyA;
        var database = Guid.NewGuid().ToString();
        issuer.Services.AddDbContext<OrchestratorDbContext>(o => o.UseInMemoryDatabase(database));
        issuer.Services.AddSingleton<JournalTokenService>();
        _orchestrator = issuer.Build();
        _orchestrator.MapChatSendEndpoints();
        await _orchestrator.StartAsync();
        _link.InnerHandler = _orchestrator.GetTestServer().CreateHandler();

        await SaveAsync(db =>
        {
            db.Agents.Add(NewAgent("agent1", SignIn.SendToOwnerTool, SignIn.SendToUserTool));
            db.Agents.Add(NewAgent("agent2", SignIn.SendToOwnerTool));
            db.Agents.Add(NewAgent("agent3"));
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(_logs);
        _south = CommsApp.BuildSouthApp(builder, _store, new CommsOptions
        {
            ConversationConnectionString = "configured",
            Journal = new() { TokenKeys = JournalTestHost.KeyA },
        }, replies: _replies, targets: new OrchestratorSendTargetCheck(
            new HttpClient(_link), "http://localhost", JournalTokens.ParseKeys(JournalTestHost.KeyA)[0],
            new LoggerFactory([_logs]).CreateLogger<OrchestratorSendTargetCheck>()));
        await _south.StartAsync();
        _client = _south.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _south.DisposeAsync();
        await _orchestrator.DisposeAsync();
    }

    // ── a message that is sent ───────────────────────────────────────────────

    [Fact]
    public async Task A_message_to_the_owner_goes_to_the_main_thread_with_the_tokens_agent_and_is_announced()
    {
        var answer = await CallAsync(SignIn.SendToOwnerTool, new { text = Text });

        Assert.False(answer.IsError);
        using var ids = JsonDocument.Parse(answer.Text);
        Assert.Equal(["conversation_id", "message_id"], ids.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(_store.ConversationId, ids.RootElement.GetProperty("conversation_id").GetString());

        var sent = Assert.Single(_store.AgentMessages);
        Assert.Equal(("client", "main", UserRecord.OwnerId, "agent1", Text),
            (sent.Thread.ChannelId, sent.Thread.ExternalRef, sent.Thread.PrincipalId, sent.Thread.AgentName, sent.Text));
        Assert.Equal(("agent1", _store.ConversationId, _store.NextSeq, UserRecord.OwnerId), Assert.Single(_replies.Sent));
    }

    [Fact]
    public async Task A_member_who_may_chat_with_the_agent_is_reached_until_that_changes()
    {
        await AddMemberAsync();
        Assert.False((await ToUserAsync(Member)).IsError);
        Assert.Equal(Member, Assert.Single(_store.AgentMessages).Thread.PrincipalId);
        Assert.Equal(Member, Assert.Single(_replies.Sent).PrincipalId);

        await SaveAsync(db => db.AuthUserAgents.RemoveRange(db.AuthUserAgents));
        Assert.Equal(NotReachable, (await ToUserAsync(Member)).Text);

        await SaveAsync(db => db.AuthUserAgents.Add(new AuthUserAgent { UserId = Member, AgentName = "agent1" }));
        Assert.False((await ToUserAsync(Member)).IsError);

        await SaveAsync(db => db.AuthUsers.Single().RevokedAt = DateTime.UtcNow);
        Assert.Equal(NotReachable, (await ToUserAsync(Member)).Text);

        await SaveAsync(db => db.AuthUsers.Single().RevokedAt = null);
        await SaveAsync(db => db.Agents.Include(a => a.Tools).Single(a => a.Name == "agent1")
            .Tools.Single(t => t.ToolName.EndsWith(SignIn.SendToUserTool, StringComparison.Ordinal)).IsEnabled = false);
        Assert.Equal("""{"error":"not_granted"}""", (await ToUserAsync(Member)).Text);
        // The other tool keeps its own grant.
        Assert.False((await CallAsync(SignIn.SendToOwnerTool, new { text = Text })).IsError);

        Assert.Equal(3, _store.AgentMessages.Count);
        Assert.Equal(3, _replies.Sent.Count);
    }

    /// <summary>With no saved users at all, the owner is still the owner and nobody else exists.</summary>
    [Fact]
    public async Task In_open_mode_send_to_user_reaches_the_owner_and_nobody_else()
    {
        Assert.False((await ToUserAsync(UserRecord.OwnerId)).IsError);
        Assert.Equal(UserRecord.OwnerId, Assert.Single(_store.AgentMessages).Thread.PrincipalId);

        Assert.Equal(NotReachable, (await ToUserAsync(Member)).Text);
        Assert.Single(_store.AgentMessages);
    }

    // ── a message that is not ────────────────────────────────────────────────

    /// <summary>
    /// One answer for everyone who cannot be reached, and nothing written. A blank id is one of
    /// them: it must never become a message to the owner.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("nobody")]
    [InlineData("OWNER")]
    [InlineData(" owner ")]
    [InlineData("A Display Name")]
    [InlineData("member-revoked")]
    [InlineData("member-of-another-agent")]
    public async Task Someone_who_cannot_be_reached_gets_the_one_answer_and_nothing_is_written(string? userId)
    {
        await AddMemberAsync("member-revoked", revoked: true);
        await AddMemberAsync("member-of-another-agent", agent: "agent2");

        var answer = await ToUserAsync(userId);

        Assert.True(answer.IsError);
        Assert.Equal(NotReachable, answer.Text);
        AssertNothingSent();
    }

    [Theory]
    [InlineData("agent2", SignIn.SendToUserTool, "not_granted")]
    [InlineData("agent3", SignIn.SendToOwnerTool, "not_granted")]
    [InlineData("AGENT1", SignIn.SendToOwnerTool, "not_granted")]
    [InlineData("no-such-agent", SignIn.SendToOwnerTool, "not_granted")]
    [InlineData("agent1", SignIn.SendToOwnerTool, "chat_unavailable")]
    public async Task An_agent_that_may_not_send_is_told_why(string agent, string tool, string expected)
    {
        if (expected == "chat_unavailable")
            await SaveAsync(db => db.Agents.Single(a => a.Name == "agent1").ChatEnabled = false);

        var answer = await CallAsync(tool, new { text = Text, user_id = UserRecord.OwnerId }, SendToken(agent));

        Assert.Equal($$"""{"error":"{{expected}}"}""", answer.Text);
        AssertNothingSent();
    }

    [Fact]
    public async Task Empty_or_over_long_text_is_refused_and_never_cut()
    {
        foreach (var text in new[] { "", " \n", new string('x', ProtocolLimits.MaxFinalTextChars + 1) })
            Assert.Equal("""{"error":"invalid_text"}""", (await CallAsync(SignIn.SendToOwnerTool, new { text })).Text);
        AssertNothingSent();

        var longest = new string('x', ProtocolLimits.MaxFinalTextChars);
        Assert.False((await CallAsync(SignIn.SendToOwnerTool, new { text = longest })).IsError);
        Assert.Equal(longest, Assert.Single(_store.AgentMessages).Text);
    }

    public static TheoryData<HttpStatusCode?, string> UnusableAnswers() => new()
    {
        { null, "" }, // nothing answers at all
        { HttpStatusCode.Forbidden, """{"error":"check_token_invalid"}""" },
        { HttpStatusCode.ServiceUnavailable, """{"error":"database_unavailable"}""" },
        { HttpStatusCode.InternalServerError, """{"principalId":"owner"}""" },
        { HttpStatusCode.OK, "not json" },
        { HttpStatusCode.OK, "[]" },
        { HttpStatusCode.OK, "{}" },
        { HttpStatusCode.OK, """{"principalId":""}""" },
        { HttpStatusCode.OK, """{"refusal":"something_new"}""" },
        { HttpStatusCode.OK, """{"principalId":"owner","refusal":"something_new"}""" },
        { HttpStatusCode.OK, "{\"principalId\":\"owner\",\"x\":\"" + new string('x', 5000) + "\"}" },
    };

    [Theory]
    [MemberData(nameof(UnusableAnswers))]
    public async Task Without_the_orchestrators_answer_nothing_is_written(HttpStatusCode? status, string body)
    {
        _link.Override = () => status is { } code
            ? new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
            : throw new HttpRequestException("synthetic outage");

        Assert.Equal("""{"error":"unavailable"}""", (await CallAsync(SignIn.SendToOwnerTool, new { text = Text })).Text);
        AssertNothingSent();
    }

    [Fact]
    public async Task A_message_that_cannot_be_stored_is_unavailable_and_not_announced()
    {
        _store.Unavailable = true;

        Assert.Equal("""{"error":"unavailable"}""", (await CallAsync(SignIn.SendToOwnerTool, new { text = Text })).Text);
        AssertNothingSent();
    }

    // ── the credential ───────────────────────────────────────────────────────

    /// <summary>
    /// Each token opens its own surface and no other, however the path is written: the south token,
    /// which can commit turns, does not send, and the send token, which sits in an MCP config, does
    /// nothing else.
    /// </summary>
    [Theory]
    [InlineData("/mcp", SignIn.AgentTokenPurpose)]
    [InlineData("/MCP", SignIn.AgentTokenPurpose)]
    [InlineData("/mcp/", SignIn.AgentTokenPurpose)]
    [InlineData("/mcp", JournalTokens.PurposeRead)]
    [InlineData("/mcp", SignIn.CheckTokenPurpose)]
    [InlineData("/mcp", null)]
    [InlineData("/deliveries:claim", SignIn.SendTokenPurpose)]
    [InlineData("/submissions:disposition", SignIn.SendTokenPurpose)]
    [InlineData("/deliveries:complete", SignIn.SendTokenPurpose)]
    [InlineData("/turns:start", SignIn.SendTokenPurpose)]
    [InlineData("/turns:commit", SignIn.SendTokenPurpose)]
    [InlineData("/events:append", SignIn.SendTokenPurpose)]
    [InlineData("/leases:heartbeat", SignIn.SendTokenPurpose)]
    [InlineData("/attachments/x/content", SignIn.SendTokenPurpose)]
    [InlineData("/mcpx", SignIn.SendTokenPurpose)]
    public async Task A_token_of_the_other_purpose_gets_the_south_401(string path, string? purpose)
    {
        var response = await PostAsync(path, purpose is null ? null : Token(purpose, "agent1"),
            Rpc("tools/call", new { name = SignIn.SendToOwnerTool, arguments = new { text = Text } }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthorized",
            JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        AssertNothingSent();
    }

    [Theory]
    [InlineData("/MCP")]
    [InlineData("/mcp/")]
    public async Task The_send_token_works_however_routing_accepts_the_path(string path) =>
        Assert.Equal(HttpStatusCode.OK,
            (await PostAsync(path, SendToken("agent1"), Rpc("tools/list", new { }))).StatusCode);

    [Fact]
    public async Task No_argument_can_name_another_sender()
    {
        await CallAsync(SignIn.SendToOwnerTool, new { text = Text, agent = "agent1", agent_name = "agent1" }, SendToken("agent2"));

        Assert.Equal("agent2", Assert.Single(_store.AgentMessages).Thread.AgentName);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task A_get_or_delete_is_405(string method)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), SendTools.Path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", SendToken("agent1"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Exactly_the_two_tools_are_listed()
    {
        var result = await ResultAsync(await PostAsync(SendTools.Path, SendToken("agent1"), Rpc("tools/list", new { })));
        var tools = result.GetProperty("tools").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!,
                t => t.GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray());

        Assert.Equal([SignIn.SendToOwnerTool, SignIn.SendToUserTool], tools.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["text"], tools[SignIn.SendToOwnerTool]);
        Assert.Equal(["user_id", "text"], tools[SignIn.SendToUserTool]);
    }

    // ── the orchestrator's side of the question ──────────────────────────────

    [Fact]
    public async Task Only_the_chat_services_own_token_may_ask_and_only_about_these_tools()
    {
        using var client = _orchestrator.GetTestClient();
        async Task<HttpStatusCode> AskAsync(string? token, string body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, SignIn.SendTargetPath)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return (await client.SendAsync(request)).StatusCode;
        }

        const string question = """{"agent":"agent1","tool":"send_to_owner"}""";
        var own = Token(SignIn.CheckTokenPurpose, SignIn.CheckTokenSubject);

        Assert.Equal(HttpStatusCode.OK, await AskAsync(own, question));
        foreach (var token in new[] { null, "x", SendToken("agent1"), Token(SignIn.CheckTokenPurpose, "agent1"),
                     Token(SignIn.ChatReplyPushTokenPurpose, SignIn.CheckTokenSubject) })
            Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(token, question));
        Assert.Equal(HttpStatusCode.BadRequest, await AskAsync(own, """{"agent":"agent1","tool":"another_tool"}"""));
        Assert.Equal(HttpStatusCode.BadRequest, await AskAsync(own, """{"tool":"send_to_owner"}"""));

        Assert.False(OrchestratorAuth.RequiresBearerToken("POST", SignIn.SendTargetPath));
        Assert.True(OrchestratorAuth.RequiresBearerToken("POST", SignIn.SendTargetPath + "/more"));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private void AssertNothingSent()
    {
        Assert.Empty(_store.AgentMessages);
        Assert.Empty(_store.Opened);
        Assert.Empty(_replies.Sent);
    }

    private static Fleet.Orchestrator.Data.Agent NewAgent(string name, params string[] tools) => new()
    {
        Name = name, DisplayName = name, Role = "developer", Model = "example-model", ContainerName = $"fleet-{name}",
        Tools = [.. tools.Select(t => new AgentTool { ToolName = AgentToolGrants.GrantName(SignIn.SendServer, t), IsEnabled = true })],
    };

    private async Task SaveAsync(Action<OrchestratorDbContext> change)
    {
        await using var scope = _orchestrator.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private Task AddMemberAsync(string id = Member, string agent = "agent1", bool revoked = false) => SaveAsync(db =>
    {
        db.AuthUsers.Add(new AuthUser
        {
            UserId = id, DisplayName = "A Display Name", Role = UserRole.Member, RevokedAt = revoked ? DateTime.UtcNow : null,
        });
        db.AuthUserAgents.Add(new AuthUserAgent { UserId = id, AgentName = agent });
    });

    private static string Token(string purpose, string subject) =>
        JournalTokens.Mint(JournalTokens.ParseKeys(JournalTestHost.KeyA)[0], purpose, subject);

    private static string SendToken(string agent) => Token(SignIn.SendTokenPurpose, agent);

    private static string Rpc(string method, object parameters) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters });

    private Task<HttpResponseMessage> PostAsync(string path, string? token, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> ResultAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        var data = body.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        return JsonDocument.Parse(data).RootElement.GetProperty("result");
    }

    private Task<(string Text, bool IsError)> ToUserAsync(string? userId) =>
        CallAsync(SignIn.SendToUserTool, new { user_id = userId, text = Text });

    /// <summary>Calls a tool, and holds every call to saying nothing of the message or a token in a log.</summary>
    private async Task<(string Text, bool IsError)> CallAsync(string tool, object arguments, string? token = null)
    {
        token ??= SendToken("agent1");
        var result = await ResultAsync(await PostAsync(SendTools.Path, token, Rpc("tools/call", new { name = tool, arguments })));

        Assert.DoesNotContain(_logs.Lines, line => line.Contains(Text, StringComparison.Ordinal)
            || line.Contains("cj1.", StringComparison.Ordinal) || line.Contains("synthetic", StringComparison.Ordinal));
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!,
            result.TryGetProperty("isError", out var flag) && flag.GetBoolean());
    }

    private sealed class RecordingReplies : IChatReplyNotifier
    {
        public List<(string Agent, string ConversationId, ulong Seq, string? PrincipalId)> Sent { get; } = [];

        public void Replied(string agent, string conversationId, ulong seq, string? principalId = null) =>
            Sent.Add((agent, conversationId, seq, principalId));
    }

    /// <summary>The network between the two services: the real endpoint, or whatever a test puts in its way.</summary>
    private sealed class OrchestratorLink : DelegatingHandler
    {
        public Func<HttpResponseMessage>? Override { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Override is { } answer ? Task.FromResult(answer()) : base.SendAsync(request, ct);
    }

    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue($"{formatter(state, exception)} {exception}");
        public void Dispose() { }
    }
}
