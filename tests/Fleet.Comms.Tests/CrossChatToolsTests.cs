using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Routes;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Comms.Tests;

/// <summary>
/// The two permissions an agent needs past its own chats (#986), end to end: the real south and
/// journal listeners ask the orchestrator's real endpoint over saved rows, and every change of a
/// saved row counts on the next call. Only the two stores are doubles.
/// </summary>
public sealed class CrossChatToolsTests : IAsyncLifetime
{
    private const string Secret = "SYNTHETIC_PRIVATE_TEXT";
    private const string Theirs = "01JCHATEVENTB0000000000001";
    private const string Mine = "01JCHATEVENTA0000000000001";
    private const string NotAllowed = """{"error":"cross_chat_not_allowed"}""";
    private const string NotGranted = """{"error":"not_granted"}""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-cross-{Guid.NewGuid():N}");
    private readonly FakeConversationStore _store = new();
    private readonly ChatDouble _chat = new();
    private readonly Logs _logs = new();
    private readonly Link _link = new();
    private WebApplication _orchestrator = null!, _south = null!, _journal = null!;

    public async Task InitializeAsync()
    {
        var issuer = Builder();
        issuer.Configuration["Journal:TokenKey"] = JournalTestHost.KeyA;
        var database = Guid.NewGuid().ToString();
        issuer.Services.AddDbContext<OrchestratorDbContext>(o => o.UseInMemoryDatabase(database));
        issuer.Services.AddSingleton<JournalTokenService>();
        _orchestrator = issuer.Build();
        _orchestrator.MapChatSendEndpoints();
        await _orchestrator.StartAsync();
        _link.InnerHandler = _orchestrator.GetTestServer().CreateHandler();

        await using (var scope = _orchestrator.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.Add(new Fleet.Orchestrator.Data.Agent
            {
                Name = "agent1", DisplayName = "agent1", Role = "developer", Model = "example-model", ContainerName = "fleet-agent1",
                Tools =
                [
                    Grant(SignIn.HistoryServer, SignIn.SearchChatMessagesTool),
                    Grant(SignIn.HistoryServer, SignIn.GetChatMessageTool),
                    Grant(SignIn.SendServer, SignIn.DeleteChatMessageTool),
                ],
            });
            await db.SaveChangesAsync();
        }

        var options = new CommsOptions
        {
            ConversationConnectionString = "Server=unused-by-this-test;",
            Journal = new() { Enabled = true, TokenKeys = JournalTestHost.KeyA },
        };
        _south = CommsApp.BuildSouthApp(Builder(), _store, options,
            attachments: new AttachmentStore(_root, NullLogger.Instance), crossChat: Check());
        _journal = CommsApp.BuildJournalApp(Builder(), new FakeJournalStore(), options, new JournalRuntimeStats(),
            reads: new FakeJournalReadStore(), chatHistory: _chat, crossChat: Check());
        await _south.StartAsync();
        await _journal.StartAsync();

        WebApplicationBuilder Builder()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(_logs);
            return builder;
        }

        OrchestratorCrossChatCheck Check() => new(
            new HttpClient(_link, disposeHandler: false), "http://localhost", JournalTokens.ParseKeys(JournalTestHost.KeyA)[0],
            new LoggerFactory([_logs]).CreateLogger<OrchestratorCrossChatCheck>());

        AgentTool Grant(string server, string tool) => new() { ToolName = AgentToolGrants.GrantName(server, tool), IsEnabled = true };
    }

    public async Task DisposeAsync()
    {
        await _south.DisposeAsync();
        await _journal.DisposeAsync();
        await _orchestrator.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // ── deleting ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deleting_takes_its_own_permission_and_its_own_grant_at_the_moment_of_the_call()
    {
        var files = new AttachmentStore(_root, NullLogger.Instance);
        var file = Ulid.NewUlid();
        await files.WriteAsync(file, new MemoryStream([1, 2, 3]), 10, default);
        _store.NextDeletion = new DeleteMessageResult(DeleteMessageOutcome.Deleted, "01JCHATC0NVERSAT10N0000009", [file]);

        // Off as saved, and searching everywhere does not turn it on.
        Assert.Equal(NotAllowed, await DeleteAsync());
        await SaveAsync(a => a.AllowCrossChatSearch = true);
        Assert.Equal(NotAllowed, await DeleteAsync());
        Assert.Empty(_store.Deletions);
        Assert.True(File.Exists(files.PathFor(file)));

        // On: anyone's conversation, as the agent the token names, and the files go too.
        await SaveAsync(a => a.AllowCrossChatDelete = true);
        Assert.Equal($$"""{"conversation_id":"01JCHATC0NVERSAT10N0000009","event_id":"{{Theirs}}"}""", await DeleteAsync());
        var asked = Assert.Single(_store.Deletions);
        Assert.Equal((null, Theirs, EventActor.ForAgent("agent1"), false), (asked.ConversationId, asked.EventId, asked.Actor, asked.IsOwner));
        Assert.False(File.Exists(files.PathFor(file)));

        // Off again, or no longer granted: the next call is refused.
        await SaveAsync(a => a.AllowCrossChatDelete = false);
        Assert.Equal(NotAllowed, await DeleteAsync());
        await SaveAsync(a =>
        {
            a.AllowCrossChatDelete = true;
            a.Tools.Single(t => t.ToolName.EndsWith(SignIn.DeleteChatMessageTool, StringComparison.Ordinal)).IsEnabled = false;
        });
        Assert.Equal(NotGranted, await DeleteAsync());
        Assert.Equal(NotGranted, await DeleteAsync(agent: "agent2"));
        Assert.Single(_store.Deletions);
    }

    [Fact]
    public async Task What_cannot_be_deleted_and_who_cannot_be_asked_delete_nothing()
    {
        await SaveAsync(a => a.AllowCrossChatDelete = true);
        Assert.Equal("""{"error":"not_found"}""", await DeleteAsync("not.an.id"));
        Assert.Empty(_store.Deletions);

        _store.NextDeletion = DeleteMessageResult.Refused(DeleteMessageOutcome.MessageNotFound);
        Assert.Equal("""{"error":"not_found"}""", await DeleteAsync(conversation: _store.ConversationId));
        Assert.Equal(_store.ConversationId, Assert.Single(_store.Deletions).ConversationId);

        _store.Unavailable = true;
        Assert.Equal("""{"error":"unavailable"}""", await DeleteAsync());
        _store.Unavailable = false;

        foreach (var broken in Broken())
        {
            _link.Override = broken;
            Assert.Equal("""{"error":"unavailable"}""", await DeleteAsync());
        }

        Assert.Single(_store.Deletions);
    }

    // ── searching ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Searching_past_ones_own_chat_takes_its_own_permission_at_the_moment_of_the_call()
    {
        // Off, also with the other permission on. The reader's own chat never needs either.
        await SaveAsync(a => a.AllowCrossChatDelete = true);
        foreach (var arguments in new object[] { new { all_conversations = true }, new { agent = "agent2" } })
            Assert.Equal(NotAllowed, await SearchAsync(arguments));
        Assert.Equal("""{"error":"not_found"}""", await GetAsync(Theirs));
        Assert.Empty(_chat.Scopes);

        var own = await SearchAsync(new { });
        Assert.Contains(Mine, own, StringComparison.Ordinal);
        Assert.DoesNotContain("user_id", own, StringComparison.Ordinal);
        Assert.Equal(own, await SearchAsync(new { agent = "agent1", all_conversations = true }));
        Assert.Contains(Mine, await GetAsync(Mine), StringComparison.Ordinal);
        Assert.Equal(["agent1", "agent1"], _chat.Scopes);
        _chat.Scopes.Clear();

        // On: everyone's, or one agent's, and each says whose chat it is.
        await SaveAsync(a => (a.AllowCrossChatSearch, a.AllowCrossChatDelete) = (true, false));
        foreach (var arguments in new object[] { new { all_conversations = true }, new { agent = "agent2" }, new { agent = "agent2", all_conversations = true } })
        {
            using var page = JsonDocument.Parse(await SearchAsync(arguments));
            var item = page.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("message_id").GetString() == Theirs);
            Assert.Equal(("agent2", "member-1"), (item.GetProperty("agent").GetString(), item.GetProperty("user_id").GetString()));
        }
        Assert.Equal([null, "agent2", "agent2"], _chat.Scopes);
        using (var whole = JsonDocument.Parse(await GetAsync(Theirs)))
            Assert.Equal((Secret, "agent2", "member-1"), (whole.RootElement.GetProperty("text").GetString(),
                whole.RootElement.GetProperty("agent").GetString(), whole.RootElement.GetProperty("user_id").GetString()));
        Assert.Equal("""{"error":"not_found"}""", await GetAsync("01JCHATEVENTZZZZZZ00000001"));

        // Off again, or no longer granted: the next call stays at home.
        await SaveAsync(a => a.AllowCrossChatSearch = false);
        Assert.Equal(NotAllowed, await SearchAsync(new { all_conversations = true }));
        Assert.Equal("""{"error":"not_found"}""", await GetAsync(Theirs));
        await SaveAsync(a => { a.AllowCrossChatSearch = true; a.Tools.ForEach(t => t.IsEnabled = false); });
        Assert.Equal(NotGranted, await SearchAsync(new { all_conversations = true }));
        Assert.Equal("""{"error":"not_found"}""", await GetAsync(Theirs));
    }

    [Fact]
    public async Task Without_an_answer_only_the_readers_own_chat_is_read()
    {
        await SaveAsync(a => a.AllowCrossChatSearch = true);
        foreach (var broken in Broken())
        {
            _link.Override = broken;
            Assert.Equal(ChatHistoryTools.CrossChatUnavailableBody, await SearchAsync(new { all_conversations = true }));
            Assert.Equal(ChatHistoryTools.CrossChatUnavailableBody, await GetAsync(Theirs));
            Assert.Contains(Mine, await SearchAsync(new { }), StringComparison.Ordinal);
            Assert.Contains(Mine, await GetAsync(Mine), StringComparison.Ordinal);
        }
        Assert.All(_chat.Scopes, scope => Assert.Equal("agent1", scope));
    }

    [Fact]
    public async Task A_cursor_of_one_scope_does_not_page_another()
    {
        await SaveAsync(a => a.AllowCrossChatSearch = true);
        _chat.Next = new ChatHistoryPosition(DateTimeOffset.UnixEpoch.AddYears(50), Mine);
        var cursor = JsonDocument.Parse(await SearchAsync(new { all_conversations = true })).RootElement.GetProperty("next_cursor").GetString();

        Assert.Contains(Theirs, await SearchAsync(new { all_conversations = true, cursor }), StringComparison.Ordinal);
        foreach (var other in new object[] { new { cursor }, new { agent = "agent2", cursor } })
            Assert.Equal(ChatHistoryTools.InvalidCursorBody, await SearchAsync(other));
        Assert.Equal("""{"error":"invalid_argument","field":"agent"}""", await SearchAsync(new { agent = "not an agent" }));
    }

    [Fact]
    public async Task Journal_app_falls_back_to_shared_orchestrator_url_when_journal_url_is_unset()
    {
        // A stand-in orchestrator reachable only over real HTTP, like the deployed one. It
        // answers as the orchestrator does: the search tool is allowed only when its owner
        // switch is on, and every other cross-chat tool is refused.
        var allowSearch = false;
        var stubBuilder = WebApplication.CreateBuilder();
        stubBuilder.Configuration.Sources.Clear();
        stubBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>());
        stubBuilder.Logging.ClearProviders();
        stubBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var stub = stubBuilder.Build();
        stub.MapPost(SignIn.CrossChatPath, async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            var allowed = allowSearch
                && body.RootElement.GetProperty("tool").GetString() == SignIn.SearchChatMessagesTool;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(allowed
                ? """{"allowed":true}"""
                : """{"refusal":"cross_chat_not_allowed"}""");
        });
        await stub.StartAsync();

        // Journal.OrchestratorUrl stays at its default empty value: only the shared URL is set.
        var options = new CommsOptions
        {
            ConversationConnectionString = "Server=unused-by-this-test;",
            OrchestratorUrl = stub.Urls.Single(),
            Journal = new() { Enabled = true, TokenKeys = JournalTestHost.KeyA },
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(_logs);
        await using var journal = CommsApp.BuildJournalApp(builder, new FakeJournalStore(), options,
            new JournalRuntimeStats(), reads: new FakeJournalReadStore(), chatHistory: _chat);
        await journal.StartAsync();

        var readToken = Token(JournalTokens.PurposeRead, "agent1");
        Assert.Equal("""{"error":"not_found"}""",
            await CallAsync(journal, JournalMcp.Path, readToken, SignIn.GetChatMessageTool,
                new { message_id = "01JCHATEVENTZZZZZZ00000001" }));
        Assert.Equal("""{"error":"cross_chat_not_allowed"}""",
            await CallAsync(journal, JournalMcp.Path, readToken, SignIn.SearchChatMessagesTool,
                new { all_conversations = true }));

        allowSearch = true;
        Assert.Contains(Theirs, await CallAsync(journal, JournalMcp.Path, readToken,
            SignIn.SearchChatMessagesTool, new { all_conversations = true }), StringComparison.Ordinal);

        allowSearch = false;
        Assert.Equal("""{"error":"cross_chat_not_allowed"}""",
            await CallAsync(journal, JournalMcp.Path, readToken, SignIn.SearchChatMessagesTool,
                new { all_conversations = true }));
    }

    // ── the orchestrator's side of the question ──────────────────────────────

    [Fact]
    public async Task Only_the_chat_services_own_token_may_ask_and_only_about_these_tools()
    {
        using var client = _orchestrator.GetTestClient();
        async Task<(HttpStatusCode, string)> AskAsync(string? token, string body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, SignIn.CrossChatPath)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        const string question = """{"agent":"agent1","tool":"delete_chat_message"}""";
        var own = Token(SignIn.CheckTokenPurpose, SignIn.CheckTokenSubject);
        await SaveAsync(a => a.AllowCrossChatDelete = true);

        Assert.Equal((HttpStatusCode.OK, """{"allowed":true}"""), await AskAsync(own, question));
        foreach (var token in new[] { null, "x", Token(SignIn.SendTokenPurpose, "agent1"), Token(JournalTokens.PurposeRead, "agent1"),
                     Token(SignIn.CheckTokenPurpose, "agent1") })
            Assert.Equal(HttpStatusCode.Forbidden, (await AskAsync(token, question)).Item1);
        // Names are compared exactly, whatever the database does.
        Assert.Equal((HttpStatusCode.OK, """{"refusal":"not_granted"}"""),
            await AskAsync(own, """{"agent":"AGENT1","tool":"delete_chat_message"}"""));
        foreach (var body in new[] { """{"agent":"agent1","tool":"send_to_owner"}""", """{"tool":"delete_chat_message"}""", "{}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await AskAsync(own, body)).Item1);

        Assert.False(OrchestratorAuth.RequiresBearerToken("POST", SignIn.CrossChatPath));
        Assert.True(OrchestratorAuth.RequiresBearerToken("POST", SignIn.CrossChatPath + "/more"));
        Assert.Equal(AgentConfigFiles.JournalMcpServerName, SignIn.HistoryServer);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static Func<HttpResponseMessage>[] Broken() =>
    [
        () => throw new HttpRequestException("unreachable"),
        () => throw new TaskCanceledException("timed out"),
        .. new (HttpStatusCode Status, string Body)[]
        {
            (HttpStatusCode.InternalServerError, "{}"), (HttpStatusCode.Forbidden, """{"allowed":true}"""),
            (HttpStatusCode.OK, "{}"), (HttpStatusCode.OK, "not json"), (HttpStatusCode.OK, """{"allowed":"true"}"""),
            (HttpStatusCode.OK, """{"refusal":"something_new"}"""),
        }.Select(a => (Func<HttpResponseMessage>)(() => new HttpResponseMessage(a.Status)
            { Content = new StringContent(a.Body, Encoding.UTF8, "application/json") })),
    ];

    private async Task SaveAsync(Action<Fleet.Orchestrator.Data.Agent> change)
    {
        await using var scope = _orchestrator.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        change(await db.Agents.Include(a => a.Tools).SingleAsync(a => a.Name == "agent1"));
        await db.SaveChangesAsync();
    }

    private static string Token(string purpose, string subject) =>
        JournalTokens.Mint(JournalTokens.ParseKeys(JournalTestHost.KeyA)[0], purpose, subject);

    private Task<string> DeleteAsync(string message = Theirs, string? conversation = null, string agent = "agent1") =>
        CallAsync(_south, SendTools.Path, Token(SignIn.SendTokenPurpose, agent), SignIn.DeleteChatMessageTool,
            conversation is null ? new { event_id = message } : new { event_id = message, conversation_id = conversation });

    private Task<string> SearchAsync(object arguments) =>
        CallAsync(_journal, JournalMcp.Path, Token(JournalTokens.PurposeRead, "agent1"), SignIn.SearchChatMessagesTool, arguments);

    private Task<string> GetAsync(string message) =>
        CallAsync(_journal, JournalMcp.Path, Token(JournalTokens.PurposeRead, "agent1"), SignIn.GetChatMessageTool, new { message_id = message });

    /// <summary>What a tool answers. No call may leave a message's text or a token in a log.</summary>
    private async Task<string> CallAsync(WebApplication app, string path, string token, string tool, object arguments)
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(
                new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var body = await (await client.SendAsync(request)).Content.ReadAsStringAsync();
        var data = body.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(Secret, StringComparison.Ordinal)
            || line.Contains("cj1.", StringComparison.Ordinal));
        return JsonDocument.Parse(data).RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    /// <summary>Two agents with one message each, scoped as the MySQL store scopes them.</summary>
    private sealed class ChatDouble : IChatHistoryReadStore
    {
        private static readonly ChatHistoryMessage[] All = [Said(Mine, "agent1", "mine"), Said(Theirs, "agent2", Secret)];

        /// <summary>Whose chat each search was asked for; null is everyone's.</summary>
        public List<string?> Scopes { get; } = [];
        public ChatHistoryPosition? Next { get; set; }

        public Task<ChatHistoryPage> SearchAsync(string? agentName, ChatHistoryQuery query, CancellationToken ct = default)
        {
            Scopes.Add(agentName);
            return Task.FromResult(new ChatHistoryPage([.. All.Where(m => agentName is null || m.DirectAgent == agentName)], Next));
        }

        public Task<ChatHistoryMessage?> GetAsync(string? agentName, string eventId, CancellationToken ct = default) =>
            Task.FromResult(All.FirstOrDefault(m => m.EventId == eventId && (agentName is null || m.DirectAgent == agentName)));

        private static ChatHistoryMessage Said(string id, string agent, string text) => new()
        {
            EventId = id, ConversationId = "01JCHATC0NVERSAT10N0000001", Kind = ConversationEventKind.TurnFinal, Text = text,
            At = new DateTimeOffset(2026, 11, 14, 9, 0, 0, TimeSpan.Zero), DirectAgent = agent, DirectUserId = "member-1",
        };
    }

    private sealed class Link : DelegatingHandler
    {
        public Func<HttpResponseMessage>? Override { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Override is { } answer ? Task.FromResult(answer()) : base.SendAsync(request, ct);
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue($"{formatter(state, exception)} {exception}");
        public void Dispose() { }
    }
}
