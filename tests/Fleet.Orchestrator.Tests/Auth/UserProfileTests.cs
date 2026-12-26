using System.Net;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

namespace Fleet.Orchestrator.Tests.Auth;

/// <summary>
/// Issue #891: what the owner can say about a person, themselves included, who else may not, and
/// the file each agent then finds about the people it may know.
/// </summary>
public sealed class UserProfileTests
{
    private const string Users = "/api/auth/users";
    private const string OwnerUser = $"{Users}/owner";

    [Fact]
    public async Task TheOwner_EditsTheirOwnProfile_AndStaysTheOwner()
    {
        await using var host = await SignInHost.StartAsync(durable: true);
        await host.SeedAgentAsync("agent1", chatEnabled: true);
        var cookie = await host.SignInBrowserAsync();

        var edited = await EditAsync(host, cookie, OwnerUser, new
        {
            displayName = "Sample Owner", notes = "Prefers\r\n short\tanswers. ", telegramUserId = 4242, role = "member",
        });

        Assert.Equal("Sample Owner", edited.GetProperty("displayName").GetString());
        Assert.Equal("Prefers short answers.", edited.GetProperty("notes").GetString());
        Assert.Equal(4242, edited.GetProperty("telegramUserId").GetInt64());
        Assert.Equal("owner", edited.GetProperty("role").GetString());
        Assert.Equal(edited.GetProperty("notes").GetString(), (await RowAsync(host, cookie, "owner")).GetProperty("notes").GetString());

        // The name chat stamps on the owner's messages is the one that was just set.
        var check = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, AuthEndpoints.CheckPath,
            bearer: host.Tokens.Mint(AuthEndpoints.CheckTokenPurpose, AuthEndpoints.CheckTokenSubject), edge: false,
            body: new { cookie = $"{CallerAuthenticator.SessionCookie}={cookie}" }));
        Assert.Equal("Sample Owner", check.GetProperty("displayName").GetString());
        Assert.Equal("owner", check.GetProperty("role").GetString());

        // A field that is left out stays; null removes it.
        edited = await EditAsync(host, cookie, OwnerUser, new { telegramUserId = (long?)null });
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("telegramUserId").ValueKind);
        Assert.Equal("Prefers short answers.", edited.GetProperty("notes").GetString());
        edited = await EditAsync(host, cookie, OwnerUser, new { notes = (string?)null });
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("notes").ValueKind);
        Assert.Equal("Sample Owner", edited.GetProperty("displayName").GetString());

        // Still no way to narrow or to end the owner's access.
        Assert.Equal((HttpStatusCode.BadRequest, "cannot_modify_owner"),
            await RefusedAsync(host, cookie, HttpMethod.Patch, OwnerUser, new { agents = new[] { "agent1" } }));
        Assert.Equal((HttpStatusCode.BadRequest, "cannot_revoke_owner"),
            await RefusedAsync(host, cookie, HttpMethod.Post, $"{OwnerUser}/revoke", null));
    }

    [Fact]
    public async Task OnlyTheOwner_ReadsOrWritesProfiles_AndABrowserWriteNeedsItsHeader()
    {
        await using var host = await SignInHost.StartAsync(durable: true);
        var app = await host.EnrolledAppAsync();
        var member = await host.Auth.CreateMemberAsync("Member One", [], notes: "Synthetic note", telegramUserId: 4343);
        var code = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, $"{Users}/{member!.UserId}/browser-codes",
            cookie: app.Cookie, requestHeader: true));
        var memberCookie = SignInHost.SessionCookieOf(await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code = code.GetProperty("code").GetString(), deviceName = "Member Browser" }))!;

        foreach (var (bearer, cookie) in new[] { (null, memberCookie), (app.AccessToken, (string?)null) })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, Users, bearer, cookie)).StatusCode);
            foreach (var target in new[] { "owner", member.UserId })
                Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Patch, $"{Users}/{target}", bearer, cookie,
                    requestHeader: true, body: new { displayName = "Changed" })).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Patch, OwnerUser, cookie: app.Cookie,
            body: new { displayName = "Changed" })).StatusCode);

        Assert.Equal("Owner", (await host.Auth.FindUserAsync("owner"))!.DisplayName);
        Assert.Equal("Member One", (await host.Auth.FindUserAsync(member.UserId))!.DisplayName);
        // Nor does a member's own session say what was written about them.
        var session = await (await host.SendAsync(HttpMethod.Get, "/api/auth/session", cookie: memberCookie)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Synthetic note", session);
        Assert.DoesNotContain("4343", session);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATelegramId_BelongsToOnePerson_UntilTheyAreRevoked(bool durable)
    {
        await using var host = await SignInHost.StartAsync(durable: durable);
        var cookie = await host.SignInBrowserAsync();
        var linked = (HttpStatusCode.Conflict, "telegram_user_already_linked");

        var first = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, Users, cookie: cookie, requestHeader: true,
            body: new { displayName = "Member One", notes = "First note", telegramUserId = 4242 }));
        var firstId = first.GetProperty("userId").GetString()!;
        Assert.Equal(4242, first.GetProperty("telegramUserId").GetInt64());
        Assert.Equal("First note", first.GetProperty("notes").GetString());

        // Refused as a whole: no second member, and no half of an edit.
        Assert.Equal(linked, await RefusedAsync(host, cookie, HttpMethod.Post, Users, new { displayName = "Member Two", telegramUserId = 4242 }));
        Assert.Equal(linked, await RefusedAsync(host, cookie, HttpMethod.Patch, OwnerUser, new { displayName = "Changed", telegramUserId = 4242 }));
        Assert.Equal(2, (await host.Auth.ListUsersAsync()).Count);
        Assert.Equal("Owner", (await host.Auth.FindUserAsync("owner"))!.DisplayName);

        // Their own is no conflict, and a revoked person's is free again.
        await EditAsync(host, cookie, $"{Users}/{firstId}", new { displayName = "Member One B", telegramUserId = 4242 });
        (await host.SendAsync(HttpMethod.Post, $"{Users}/{firstId}/revoke", cookie: cookie, requestHeader: true)).EnsureSuccessStatusCode();
        var owner = await EditAsync(host, cookie, OwnerUser, new { telegramUserId = 4242 });
        Assert.Equal(4242, owner.GetProperty("telegramUserId").GetInt64());
    }

    [Theory]
    [InlineData("""{"telegramUserId":0}""", "invalid_telegram_user_id")]
    [InlineData("""{"telegramUserId":-1001}""", "invalid_telegram_user_id")]
    [InlineData("""{"telegramUserId":1.5}""", "invalid_telegram_user_id")]
    [InlineData("""{"telegramUserId":"4242"}""", "invalid_telegram_user_id")]
    [InlineData("""{"telegramUserId":9223372036854775808}""", "invalid_telegram_user_id")]
    [InlineData("""{"notes":7}""", "invalid_notes")]
    [InlineData("""{"notes":"<301>"}""", "notes_too_long")]
    [InlineData("""{"displayName":" \n "}""", "display_name_required")]
    public async Task AFieldThatCannotBeStored_IsRefused_AndNothingIsChanged(string json, string error)
    {
        await using var host = await SignInHost.StartAsync(durable: true);
        var cookie = await host.SignInBrowserAsync();
        await host.Auth.UpdateUserAsync("owner", null, null, notes: "Kept", telegramUserId: 4242);
        var before = await host.Auth.FindUserAsync("owner");

        var body = JsonSerializer.Deserialize<JsonElement>(json.Replace("<301>", new string('x', AuthService.MaxNotesLength + 1)));
        Assert.Equal((HttpStatusCode.BadRequest, error), await RefusedAsync(host, cookie, HttpMethod.Patch, OwnerUser, body));
        Assert.Equal(before, await host.Auth.FindUserAsync("owner"));

        var longest = new string('x', AuthService.MaxNotesLength);
        Assert.Equal(longest, (await EditAsync(host, cookie, OwnerUser, new { notes = longest })).GetProperty("notes").GetString());
    }

    [Fact]
    public async Task EachChange_ReachesTheFilesOfTheAgentsItConcerns_AndOfNoOther()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using var host = await SignInHost.StartAsync(durable: true, configure: builder =>
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Provisioning:BaseDir"] = root }));
            var cookie = await host.SignInBrowserAsync();
            foreach (var name in new[] { "agent-broken", "agent1", "agent2", "agent-new" })
                await host.SeedAgentAsync(name, chatEnabled: true);
            string FileOf(string agent) => Path.Combine(root, "agent-skills", $"fleet-{agent}", UserDirectoryEntry.FileName);
            string[] IdsOf(string agent) =>
                JsonSerializer.Deserialize<UserDirectoryEntry[]>(File.ReadAllText(FileOf(agent)))!.Select(u => u.UserId).ToArray();
            foreach (var name in new[] { "agent1", "agent2" })
                Directory.CreateDirectory(Path.GetDirectoryName(FileOf(name))!);
            // This one cannot be written. It must stop neither the change nor the other agents' files.
            Directory.CreateDirectory(FileOf("agent-broken"));

            var member = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, Users, cookie: cookie, requestHeader: true,
                body: new { displayName = "Member One", agents = new[] { "agent1", "agent-broken" }, telegramUserId = 4242 }));
            var memberId = member.GetProperty("userId").GetString()!;
            Assert.Equal(["owner", memberId], IdsOf("agent1"));
            Assert.Equal(["owner"], IdsOf("agent2"));
            // An agent that was never provisioned gets its file with its first container.
            Assert.False(Directory.Exists(Path.GetDirectoryName(FileOf("agent-new"))));

            await EditAsync(host, cookie, $"{Users}/{memberId}", new { agents = new[] { "agent2" }, notes = "Synthetic note" });
            Assert.Equal(["owner"], IdsOf("agent1"));
            Assert.Equal(["owner", memberId], IdsOf("agent2"));
            Assert.Contains("Synthetic note", await File.ReadAllTextAsync(FileOf("agent2")));

            await EditAsync(host, cookie, OwnerUser, new { displayName = "Sample Owner" });
            Assert.Contains("Sample Owner", await File.ReadAllTextAsync(FileOf("agent1")));

            (await host.SendAsync(HttpMethod.Post, $"{Users}/{memberId}/revoke", cookie: cookie, requestHeader: true)).EnsureSuccessStatusCode();
            Assert.Equal(["owner"], IdsOf("agent2"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<JsonElement> EditAsync(SignInHost host, string cookie, string path, object body)
    {
        var response = await host.SendAsync(HttpMethod.Patch, path, cookie: cookie, requestHeader: true, body: body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await SignInHost.JsonAsync(response);
    }

    private static async Task<(HttpStatusCode, string?)> RefusedAsync(
        SignInHost host, string cookie, HttpMethod method, string path, object? body)
    {
        var response = await host.SendAsync(method, path, cookie: cookie, requestHeader: true, body: body);
        return (response.StatusCode, (await SignInHost.JsonAsync(response)).GetProperty("error").GetString());
    }

    private static async Task<JsonElement> RowAsync(SignInHost host, string cookie, string userId) =>
        (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Get, Users, cookie: cookie)))
            .GetProperty("users").EnumerateArray().Single(u => u.GetProperty("userId").GetString() == userId);
}
