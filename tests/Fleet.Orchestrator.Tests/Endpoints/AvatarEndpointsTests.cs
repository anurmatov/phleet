using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// The pictures of people and agents (#878): who sets one, who sees it, what is taken for one.
/// Two members: Ann is allowed agent1, Bob nobody.
/// </summary>
public sealed class AvatarEndpointsTests : IAsyncLifetime
{
    private const string Users = "/api/avatars/users/";
    private const string Agents = "/api/avatars/agents/";
    private const string Me = "/api/avatars/me";

    private SignInHost _host = null!;
    private string _owner = null!, _ann = null!, _bob = null!, _annId = null!, _bobId = null!;

    public async Task InitializeAsync()
    {
        _host = await SignInHost.StartAsync(durable: true, map: app => app.MapAvatarEndpoints());
        await _host.SeedAgentAsync("agent1", chatEnabled: true);
        await _host.SeedAgentAsync("agent2", chatEnabled: true);
        _owner = await _host.SignInBrowserAsync();
        (_annId, _ann) = await MemberAsync("Ann", "agent1");
        (_bobId, _bob) = await MemberAsync("Bob");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<(string Id, string Cookie)> MemberAsync(string name, params string[] agents)
    {
        var id = (await _host.Auth.CreateMemberAsync(name, agents))!.UserId;
        var issued = await _host.SendAsync(
            HttpMethod.Post, $"/api/auth/users/{id}/browser-codes", cookie: _owner, requestHeader: true);
        var code = (await SignInHost.JsonAsync(issued)).GetProperty("code").GetString();
        var signedIn = await _host.SendAsync(HttpMethod.Post, "/api/auth/browser-session", body: new { code, deviceName = name });
        return (id, SignInHost.SessionCookieOf(signedIn)!);
    }

    private async Task<HttpResponseMessage> PutAsync(
        string path, byte[] picture, string? cookie, bool requestHeader = true, string contentType = "image/png")
    {
        var request = SignInHost.Request(HttpMethod.Put, path, cookie: cookie, requestHeader: requestHeader);
        request.Content = new ByteArrayContent(picture);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return await _host.Client().SendAsync(request);
    }

    private Task<HttpResponseMessage> GetAsync(string path, string? cookie = null, bool edge = true, string? bearer = null) =>
        _host.SendAsync(HttpMethod.Get, path, bearer, cookie, edge);

    private Task<HttpResponseMessage> DeleteAsync(string path, string? cookie) =>
        _host.SendAsync(HttpMethod.Delete, path, cookie: cookie, requestHeader: true);

    private static async Task<string?> VersionAsync(HttpResponseMessage response) =>
        (await SignInHost.JsonAsync(response)).GetProperty("avatarVersion").GetString();

    // ── who sets one ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Anyone_signed_in_sets_and_clears_their_own()
    {
        foreach (var (id, cookie) in new[] { (UserRecord.OwnerId, _owner), (_annId, _ann) })
        {
            Assert.Null(await VersionAsync(await GetAsync("/api/auth/session", cookie)));

            var picture = Png(256, 256, id);
            var set = await PutAsync(Me, picture, cookie);

            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
            var version = Convert.ToHexStringLower(SHA256.HashData(picture))[..12];
            Assert.Equal(version, await VersionAsync(set));
            Assert.Equal(version, await VersionAsync(await GetAsync("/api/auth/session", cookie)));
            Assert.Equal(picture, await (await GetAsync(Users + id, cookie)).Content.ReadAsByteArrayAsync());

            // Setting another replaces it.
            var other = Png(100, 100, id);
            Assert.Equal(HttpStatusCode.OK, (await PutAsync(Me, other, cookie)).StatusCode);
            Assert.Equal(other, await (await GetAsync(Users + id, cookie)).Content.ReadAsByteArrayAsync());

            Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(Me, cookie)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(Me, cookie)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Users + id, cookie)).StatusCode);
            Assert.Null(await VersionAsync(await GetAsync("/api/auth/session", cookie)));
        }
    }

    [Fact]
    public async Task The_owner_sets_and_clears_any_and_a_member_nobody_elses()
    {
        foreach (var path in new[] { Users + _annId, Agents + "agent1" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(path, Png(1, 1), _ann)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(path, _owner)).StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await PutAsync(path, Png(1, 1), _owner)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(path, _ann)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(path, _owner)).StatusCode);

            Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(path, _owner)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(path, _owner)).StatusCode);
        }

        foreach (var unknown in new[] { Users + "nobody", Users + "OWNER", Agents + "agent3", Agents + "AGENT1" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(unknown, Png(1, 1), _owner)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(unknown, _owner)).StatusCode);
        }
    }

    [Fact]
    public async Task A_write_needs_a_caller_and_a_browser_the_header()
    {
        foreach (var path in new[] { Me, Users + _annId, Agents + "agent1" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(path, Png(1, 1), cookie: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await _host.SendAsync(HttpMethod.Delete, path, edge: false)).StatusCode);

            var withoutHeader = await PutAsync(path, Png(1, 1), _owner, requestHeader: false);
            Assert.Equal(HttpStatusCode.Forbidden, withoutHeader.StatusCode);
            Assert.Equal("request_header_required", (await SignInHost.JsonAsync(withoutHeader)).GetProperty("error").GetString());
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(Me, Png(1, 1), _ann, requestHeader: false)).StatusCode);
    }

    [Fact]
    public async Task A_revoked_member_can_neither_set_nor_read()
    {
        await PutAsync(Me, Png(1, 1), _ann);
        await _host.SendAsync(HttpMethod.Post, $"/api/auth/users/{_annId}/revoke", cookie: _owner, requestHeader: true);

        Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(Me, Png(1, 1), _ann)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(Users + _annId, _ann)).StatusCode);
    }

    // ── what is taken for one ────────────────────────────────────────────────

    public static TheoryData<string, byte[]> Refused() => new()
    {
        { "nothing", [] },
        { "a GIF", [.. "GIF89a"u8, 10, 0, 10, 0, 0, 0] },
        { "SVG", Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><script/></svg>") },
        { "HTML", Encoding.UTF8.GetBytes("<!DOCTYPE html><script>alert(1)</script>") },
        { "no width", Png(0, 100) },
        { "no height", Png(100, 0) },
        { "one row too many", Png(2048, 2049) },
        { "a product that overflows", Png(uint.MaxValue, uint.MaxValue) },
        { "a JPEG that ends before it says its size", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0, 0, 0xFF, 0xDA] },
        { "a JPEG with no height", Jpeg(100, 0) },
        { "a JPEG too large", Jpeg(4096, 2048) },
        { "a WebP of an unknown layout", [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPXXXX"u8, .. new byte[16]] },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Only_a_picture_of_a_known_and_modest_size_is_taken(string what, byte[] bytes)
    {
        var refused = await PutAsync(Me, bytes, _owner);

        Assert.True(HttpStatusCode.UnprocessableEntity == refused.StatusCode, what);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(Users + UserRecord.OwnerId, _owner)).StatusCode);
    }

    public static TheoryData<string, byte[]> Taken() => new()
    {
        { "image/png", Png(2048, 2048) },
        { "image/jpeg", Jpeg(256, 256) },
        { "image/webp", [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPVP8L"u8, 0, 0, 0, 0, 0x2F, 0xFF, 0xC0, 0x3F, 0x00] },
    };

    /// <summary>The type it is served as is the one its bytes have, whatever the upload called it.</summary>
    [Theory]
    [MemberData(nameof(Taken))]
    public async Task It_is_served_as_what_its_bytes_are(string contentType, byte[] bytes)
    {
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(Me, bytes, _owner, contentType: "text/html")).StatusCode);

        var served = await GetAsync(Users + UserRecord.OwnerId, _owner);
        Assert.Equal(contentType, served.Content.Headers.ContentType!.ToString());
        Assert.Equal(bytes, await served.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task One_byte_over_512_KiB_is_too_large()
    {
        var largest = Png(256, 256, length: 512 * 1024);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(Me, largest, _owner)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await PutAsync(Me, [.. largest, 0], _owner)).StatusCode);

        // The same without a declared length.
        var chunked = SignInHost.Request(HttpMethod.Put, Me, cookie: _owner, requestHeader: true);
        chunked.Content = new StreamContent(new Unsized([.. largest, 0]));
        Assert.Null(chunked.Content.Headers.ContentLength);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await _host.Client().SendAsync(chunked)).StatusCode);

        Assert.Equal(largest, await (await GetAsync(Users + UserRecord.OwnerId, _owner)).Content.ReadAsByteArrayAsync());
    }

    // ── who sees one ─────────────────────────────────────────────────────────

    /// <summary>A read from the internal network passes the gate every route is behind; not this one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nobody_reads_one_without_a_verified_credential(bool edge)
    {
        await PutAsync(Me, Png(1, 1), _owner);
        await PutAsync(Agents + "agent1", Png(1, 1), _owner);

        foreach (var path in new[] { Users + UserRecord.OwnerId, Agents + "agent1", Users + "nobody", Agents + "agent3" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(path, edge: edge)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(path, edge: edge, bearer: "not-a-credential")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(path, "not-a-session", edge)).StatusCode);
            // The chat service's own token opens the internal route and no other.
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(path, edge: edge, bearer: ChatToken())).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Agents + "agent1", edge: edge, bearer: SignInHost.ServiceToken)).StatusCode);
    }

    [Fact]
    public async Task A_member_sees_themselves_and_their_agents_and_cannot_tell_who_else_there_is()
    {
        foreach (var path in new[] { Me, Users + _annId, Users + _bobId, Agents + "agent1", Agents + "agent2" })
            Assert.Equal(HttpStatusCode.OK, (await PutAsync(path, Png(1, 1), _owner)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Users + _annId, _ann)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Agents + "agent1", _ann)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(Users + _bobId, _bob)).StatusCode);

        var nobody = await (await GetAsync(Users + "nobody", _ann)).Content.ReadAsStringAsync();
        foreach (var (path, cookie) in new[]
                 {
                     (Users + _bobId, _ann), (Users + UserRecord.OwnerId, _ann), (Agents + "agent2", _ann),
                     (Agents + "AGENT1", _ann), (Agents + "agent3", _ann), (Agents + "agent1", _bob), (Users + _annId, _bob),
                 })
        {
            foreach (var edge in new[] { true, false })
            {
                var hidden = await GetAsync(path, cookie, edge);
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                Assert.Equal(nobody, await hidden.Content.ReadAsStringAsync());
            }
        }

        foreach (var path in new[] { Users + _annId, Users + _bobId, Agents + "agent2" })
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(path, _owner)).StatusCode);
    }

    [Fact]
    public async Task With_nothing_gated_whoever_reaches_it_is_the_owner()
    {
        await using var open = await SignInHost.StartAsync(serviceToken: null, durable: true, map: app => app.MapAvatarEndpoints());
        await open.SeedAgentAsync("agent1", chatEnabled: true);

        foreach (var (put, get) in new[] { (Me, Users + UserRecord.OwnerId), (Agents + "agent1", Agents + "agent1") })
        {
            var set = await open.Client().PutAsync(put, new ByteArrayContent(Png(1, 1)));
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await open.Client().GetAsync(get)).StatusCode);
        }
    }

    [Fact]
    public async Task It_cannot_run_is_not_shared_and_is_sent_again_only_when_it_changed()
    {
        var picture = Png(1, 1);
        await PutAsync(Me, picture, _owner);

        var served = await GetAsync(Users + UserRecord.OwnerId + "?v=anything", _owner);
        Assert.Equal("nosniff", Assert.Single(served.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("default-src 'none'; sandbox", Assert.Single(served.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal(CacheControlHeaderValue.Parse("private, max-age=300, must-revalidate"), served.Headers.CacheControl);
        Assert.Equal($"\"{Convert.ToHexStringLower(SHA256.HashData(picture))}\"", served.Headers.ETag!.ToString());

        async Task<HttpResponseMessage> AgainAsync()
        {
            var request = SignInHost.Request(HttpMethod.Get, Users + UserRecord.OwnerId, cookie: _owner);
            request.Headers.IfNoneMatch.Add(served.Headers.ETag);
            return await _host.Client().SendAsync(request);
        }

        var same = await AgainAsync();
        Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
        Assert.Empty(await same.Content.ReadAsByteArrayAsync());
        Assert.Equal(served.Headers.ETag, same.Headers.ETag);

        await PutAsync(Me, Png(2, 2), _owner);
        Assert.Equal(HttpStatusCode.OK, (await AgainAsync()).StatusCode);
    }

    // ── where the version is said ────────────────────────────────────────────

    [Fact]
    public async Task The_lists_of_people_and_agents_say_who_has_which()
    {
        var ann = await VersionAsync(await PutAsync(Me, Png(1, 1, "ann"), _ann));
        var agent = await VersionAsync(await PutAsync(Agents + "agent1", Png(1, 1, "agent"), _owner));

        var users = (await SignInHost.JsonAsync(await GetAsync("/api/auth/users", _owner))).GetProperty("users");
        Assert.Equal(ann, Of(users, "userId", _annId).GetString());
        Assert.Equal(JsonValueKind.Null, Of(users, "userId", _bobId).ValueKind);

        var agents = (await SignInHost.JsonAsync(await GetAsync("/api/chat/agents", _owner))).GetProperty("agents");
        Assert.Equal(agent, Of(agents, "agentName", "agent1").GetString());
        Assert.Equal(JsonValueKind.Null, Of(agents, "agentName", "agent2").ValueKind);

        static JsonElement Of(JsonElement list, string key, string id) =>
            list.EnumerateArray().Single(e => e.GetProperty(key).GetString() == id).GetProperty("avatarVersion");
    }

    /// <summary>The state the dashboard is pushed holds it too, or the next push would take it off the card.</summary>
    [Fact]
    public async Task The_agent_registry_follows_a_change()
    {
        var registry = _host.Services.GetRequiredService<AgentRegistry>();
        registry.UpdateAgent(new AgentHeartbeat("agent1", "idle", DateTimeOffset.UtcNow));

        var version = await VersionAsync(await PutAsync(Agents + "agent1", Png(1, 1), _owner));
        Assert.Equal(version, registry.Get("agent1")!.AvatarVersion);
        registry.UpdateAgent(new AgentHeartbeat("agent1", "busy", DateTimeOffset.UtcNow));
        Assert.Equal(version, registry.Get("agent1")!.AvatarVersion);

        await DeleteAsync(Agents + "agent1", _owner);
        Assert.Null(registry.Get("agent1")!.AvatarVersion);
    }

    // ── the chat service ─────────────────────────────────────────────────────

    private string ChatToken() => _host.Tokens.Mint(SignIn.CheckTokenPurpose, SignIn.CheckTokenSubject);

    [Fact]
    public async Task The_internal_routes_take_the_chat_services_token_alone()
    {
        var picture = Png(1, 1);
        var version = await VersionAsync(await PutAsync(Me, picture, _owner));
        var one = $"/internal/avatars/user/{UserRecord.OwnerId}";

        foreach (var path in new[] { "/internal/avatars", one })
        {
            foreach (var bearer in new[]
                     {
                         null, SignInHost.ServiceToken, "not-a-credential",
                         _host.Tokens.Mint(SignIn.CheckTokenPurpose, "agent1"),
                         _host.Tokens.Mint(SignIn.AgentTokenPurpose, SignIn.CheckTokenSubject),
                     })
                Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(path, edge: false, bearer: bearer)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(path, _owner, edge: false)).StatusCode);
        }

        var versions = await SignInHost.JsonAsync(await GetAsync("/internal/avatars", edge: false, bearer: ChatToken()));
        Assert.Equal(version, versions.GetProperty("users").GetProperty(UserRecord.OwnerId).GetString());
        Assert.Equal("{}", versions.GetProperty("agents").GetRawText());
        Assert.Equal(picture, await (await GetAsync(one, edge: false, bearer: ChatToken())).Content.ReadAsByteArrayAsync());
        foreach (var missing in new[] { $"/internal/avatars/agent/{UserRecord.OwnerId}", $"/internal/avatars/room/{UserRecord.OwnerId}" })
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(missing, edge: false, bearer: ChatToken())).StatusCode);
    }

    // ── pictures ─────────────────────────────────────────────────────────────

    /// <summary>A PNG's signature and header; what follows is not read. <paramref name="tail"/> makes it its own.</summary>
    private static byte[] Png(uint width, uint height, string tail = "", int length = 0)
    {
        byte[] bytes = [0x89, .. "PNG\r\n"u8, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, .. new byte[8], .. Encoding.UTF8.GetBytes(tail)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        if (length > 0) Array.Resize(ref bytes, length);
        return bytes;
    }

    private static byte[] Jpeg(int width, int height) =>
    [
        0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 8,
        (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 0,
    ];

    private sealed class Unsized(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
