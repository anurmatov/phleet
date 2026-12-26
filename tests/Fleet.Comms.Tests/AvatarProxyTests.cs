using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Comms.Tests;

/// <summary>
/// The pictures of a room (#878), through the real client and the orchestrator's real internal
/// routes. The room holds the owner, Ann and agent1. Bob and agent2 have pictures and are not in it.
/// </summary>
public sealed class AvatarProxyTests : IAsyncLifetime
{
    private const string Ann = "u_ann";
    private const string Bob = "u_bob";

    private readonly FakeConversationStore _store = new() { ConversationId = Ulid.NewUlid() };
    private readonly OrchestratorLink _link = new();
    private WebApplication _orchestrator = null!;
    private NorthTestHost _host = null!;
    private string _owner = null!, _ann = null!, _bob = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["Journal:TokenKey"] = JournalTestHost.KeyA;
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<OrchestratorDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddSingleton<JournalTokenService>();
        _orchestrator = builder.Build();
        _orchestrator.MapAvatarEndpoints();
        await _orchestrator.StartAsync();
        _link.InnerHandler = _orchestrator.GetTestServer().CreateHandler();

        await using (var scope = _orchestrator.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            foreach (var (kind, id) in new[]
                     { ("user", Ann), ("user", Bob), ("agent", "agent1"), ("agent", "agent2"), ("agent", Ann), ("user", "agent1") })
                db.Avatars.Add(new Avatar
                {
                    OwnerKind = kind, OwnerId = id, ContentType = "image/png", Data = Picture(kind, id), Sha256 = Sha256(kind, id),
                });
            await db.SaveChangesAsync();
        }

        _host = await NorthTestHost.StartAsync(conversations: _store, services: services => services.AddSingleton(
            new AvatarClient(new HttpClient(_link), "http://localhost", JournalTokens.ParseKeys(JournalTestHost.KeyA)[0],
                NullLogger<AvatarClient>.Instance)));
        _owner = _host.SignIn.AddApp().Token;
        _ann = _host.SignIn.AddMember(Ann, "Ann");
        _bob = _host.SignIn.AddMember(Bob, "Bob");
        _store.Room = new RoomInfo("Release", ["agent1"], [FakeSignIn.Owner, Ann], Muted: false);
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        await _orchestrator.DisposeAsync();
    }

    private static byte[] Picture(string kind, string id) => Encoding.UTF8.GetBytes($"{kind}/{id}");
    private static string Sha256(string kind, string id) => Convert.ToHexStringLower(SHA256.HashData(Picture(kind, id)));

    private string Path(string kind, string id) => $"/v1/conversations/{_store.ConversationId}/avatars/{kind}/{id}";

    private Task<HttpResponseMessage> GetAsync(string path, string? bearer, string? etag = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        return _host.Client.SendAsync(request);
    }

    [Fact]
    public async Task Whoever_is_in_the_room_sees_everyone_in_it()
    {
        foreach (var caller in new[] { _owner, _ann })
            foreach (var (kind, id) in new[] { ("user", Ann), ("agent", "agent1") })
            {
                var served = await GetAsync(Path(kind, id) + "?v=anything", caller);

                Assert.Equal(HttpStatusCode.OK, served.StatusCode);
                Assert.Equal(Picture(kind, id), await served.Content.ReadAsByteArrayAsync());
                Assert.Equal("image/png", served.Content.Headers.ContentType!.ToString());
                Assert.Equal("nosniff", Assert.Single(served.Headers.GetValues("X-Content-Type-Options")));
                Assert.Equal("default-src 'none'; sandbox", Assert.Single(served.Headers.GetValues("Content-Security-Policy")));
                Assert.Equal(CacheControlHeaderValue.Parse("private, max-age=300, must-revalidate"), served.Headers.CacheControl);
                Assert.Equal($"\"{Sha256(kind, id)}\"", served.Headers.ETag!.ToString());

                Assert.Equal(HttpStatusCode.NotModified, (await GetAsync(Path(kind, id), caller, served.Headers.ETag.ToString())).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await GetAsync(Path(kind, id), caller, "\"another\"")).StatusCode);
            }
    }

    /// <summary>
    /// The internal route has a picture for each of these and gives it to this service. So the
    /// answer must be decided here, before it is asked, and be the one for a picture nobody has.
    /// </summary>
    [Fact]
    public async Task Whoever_is_not_in_the_same_room_is_the_same_404_as_a_picture_nobody_set()
    {
        var unset = await GetAsync(Path("user", FakeSignIn.Owner), _ann);
        Assert.Equal(HttpStatusCode.NotFound, unset.StatusCode);
        var expected = await unset.Content.ReadAsStringAsync();
        _link.Requests.Clear();

        foreach (var (what, path, caller) in new[]
                 {
                     ("another user", Path("user", Bob), _ann),
                     ("another user, asked by the owner", Path("user", Bob), _owner),
                     ("another agent", Path("agent", "agent2"), _ann),
                     ("another agent, asked by the owner", Path("agent", "agent2"), _owner),
                     ("a user as an agent", Path("agent", Ann), _ann),
                     ("an agent as a user", Path("user", "agent1"), _ann),
                     ("another case", Path("agent", "AGENT1"), _ann),
                     ("another kind", Path("room", Ann), _ann),
                     ("nobody", Path("user", "nobody"), _ann),
                     ("a room the caller is not in", Path("user", Ann), _bob),
                     ("themselves in a room they are not in", Path("user", Bob), _bob),
                     ("another room", $"/v1/conversations/{Ulid.NewUlid()}/avatars/user/{Ann}", _ann),
                 })
        {
            var refused = await GetAsync(path, caller);
            Assert.True(HttpStatusCode.NotFound == refused.StatusCode, what);
            Assert.Equal(expected, await refused.Content.ReadAsStringAsync());
            Assert.False(refused.Headers.Contains("ETag"), what);
        }
        Assert.Empty(_link.Requests);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(Path("user", Ann), bearer: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(Path("user", Ann), "not-a-credential")).StatusCode);
    }

    [Fact]
    public async Task Leaving_the_room_ends_it_for_both_sides()
    {
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Path("agent", "agent1"), _ann)).StatusCode);

        _store.Room = _store.Room! with { Agents = [] };
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Path("agent", "agent1"), _ann)).StatusCode);

        _store.Room = _store.Room! with { Members = [FakeSignIn.Owner] };
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Path("user", Ann), _ann)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Path("user", Ann), _owner)).StatusCode);
    }

    /// <summary>A direct conversation has no members: its agent's picture is the orchestrator's to show.</summary>
    [Fact]
    public async Task A_direct_conversation_has_no_such_route()
    {
        _store.Room = null;

        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Path("user", FakeSignIn.Owner), _owner)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Path("agent", NorthTestHost.ChatAgent), _owner)).StatusCode);
        var listed = Assert.Single((await ListAsync(_owner)).EnumerateArray());
        Assert.False(listed.TryGetProperty("participants", out _));
    }

    [Fact]
    public async Task A_room_says_which_picture_each_participant_has()
    {
        var room = Assert.Single((await ListAsync(_ann)).EnumerateArray());

        Assert.Equal(
            $$"""[{"kind":"user","id":"{{FakeSignIn.Owner}}"},{"kind":"user","id":"{{Ann}}","avatarVersion":"{{Sha256("user", Ann)[..12]}}"},{"kind":"agent","id":"agent1","avatarVersion":"{{Sha256("agent", "agent1")[..12]}}"}]""",
            room.GetProperty("participants").GetRawText());
    }

    [Fact]
    public async Task An_orchestrator_that_does_not_answer_costs_the_pictures_and_not_the_rooms()
    {
        foreach (var fault in new Func<HttpResponseMessage>[]
                 {
                     () => new(HttpStatusCode.InternalServerError), () => new(HttpStatusCode.Forbidden),
                     () => throw new HttpRequestException("unreachable"),
                     () => new(HttpStatusCode.OK) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") },
                 })
        {
            _link.Override = fault;

            var room = Assert.Single((await ListAsync(_ann)).EnumerateArray());
            Assert.Equal(3, room.GetProperty("participants").GetArrayLength());
            Assert.All(room.GetProperty("participants").EnumerateArray(), p => Assert.False(p.TryGetProperty("avatarVersion", out _)));

            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GetAsync(Path("user", Ann), _ann)).StatusCode);
        }
    }

    private async Task<JsonElement> ListAsync(string bearer) =>
        JsonDocument.Parse(await (await GetAsync("/v1/conversations", bearer)).Content.ReadAsStringAsync())
            .RootElement.GetProperty("conversations");

    /// <summary>The network between the two services: the real routes, or whatever a test puts in their way.</summary>
    private sealed class OrchestratorLink : DelegatingHandler
    {
        public Func<HttpResponseMessage>? Override { get; set; }
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.AbsolutePath);
            return Override is { } answer ? Task.FromResult(answer()) : base.SendAsync(request, ct);
        }
    }
}
