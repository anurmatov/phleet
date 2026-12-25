using System.Net;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Auth;

/// <summary>
/// Issue #862: multi-user owner/member roles, agent allowlists, revoked invite refusal,
/// open-mode safety, and principal-scoped push delivery.
/// </summary>
public sealed class MultiUserAuthTests
{
    private const string ApnsTokenA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ApnsTokenB = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    [Fact]
    public async Task OpenMode_RefusesUserManagement_AndRefusesAnonymousOwnerSessionWhenMembersExist()
    {
        await using var host = await SignInHost.StartAsync(serviceToken: null, durable: true);

        // Open mode hides/refuses /api/auth/users management endpoints.
        var listResp = await host.SendAsync(HttpMethod.Get, "/api/auth/users");
        Assert.Equal(HttpStatusCode.Forbidden, listResp.StatusCode);
        Assert.Equal("auth_required_for_multi_user", (await SignInHost.JsonAsync(listResp)).GetProperty("error").GetString());

        // Solo open mode still allows browser-session issuance when no active non-owner exists.
        var soloResp = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session", body: new { deviceName = "Solo" });
        Assert.Equal(HttpStatusCode.OK, soloResp.StatusCode);

        // Once an active member exists in the store, open mode refuses anonymous owner session issuance.
        var member = await host.Auth.CreateMemberAsync("Member One", []);
        Assert.NotNull(member);
        Assert.True(await host.Auth.HasActiveNonOwnerUsersAsync());

        var blockedResp = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session", body: new { deviceName = "Anon" });
        Assert.Equal(HttpStatusCode.Forbidden, blockedResp.StatusCode);
        Assert.Equal("auth_required_for_multi_user", (await SignInHost.JsonAsync(blockedResp)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task OwnerManagesMembers_AndMemberIsRestrictedToAssignedAgentsAndSelfSurface()
    {
        await using var host = await SignInHost.StartAsync(durable: true, push: true);
        await SeedAgentsAsync(host, ("agent1", true), ("agent2", true), ("agent-off", false));
        var ownerCookie = await host.SignInBrowserAsync();

        // Unknown agent is rejected on create.
        var badCreate = await host.SendAsync(HttpMethod.Post, "/api/auth/users", cookie: ownerCookie, requestHeader: true,
            body: new { displayName = "Member One", allowedAgents = new[] { "nonexistent" } });
        Assert.Equal(HttpStatusCode.BadRequest, badCreate.StatusCode);

        // Create member assigned only to agent1.
        var createResp = await host.SendAsync(HttpMethod.Post, "/api/auth/users", cookie: ownerCookie, requestHeader: true,
            body: new { displayName = "Member One", allowedAgents = new[] { "agent1" } });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await SignInHost.JsonAsync(createResp);
        var memberId = created.GetProperty("userId").GetString()!;
        Assert.Equal("member", created.GetProperty("role").GetString());
        Assert.Equal(["agent1"], created.GetProperty("allowedAgents").EnumerateArray().Select(e => e.GetString()!).ToArray());

        // Cannot modify or revoke the seeded owner.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.SendAsync(HttpMethod.Put, "/api/auth/users/owner", cookie: ownerCookie, requestHeader: true,
                body: new { displayName = "Nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.SendAsync(HttpMethod.Post, "/api/auth/users/owner/revoke", cookie: ownerCookie, requestHeader: true)).StatusCode);

        // Issue a one-time browser invite for the member and sign in.
        var codeResp = await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/browser-codes",
            cookie: ownerCookie, requestHeader: true);
        Assert.Equal(HttpStatusCode.OK, codeResp.StatusCode);
        var browserCode = (await SignInHost.JsonAsync(codeResp)).GetProperty("code").GetString()!;

        var signInResp = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code = browserCode, deviceName = "Member Browser" });
        Assert.Equal(HttpStatusCode.OK, signInResp.StatusCode);
        var memberCookie = SignInHost.SessionCookieOf(signInResp)!;

        // Session reflects member role and allowedAgents.
        var session = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Get, "/api/auth/session", cookie: memberCookie));
        Assert.Equal(memberId, session.GetProperty("userId").GetString());
        Assert.Equal("member", session.GetProperty("role").GetString());
        Assert.Equal(["agent1"], session.GetProperty("allowedAgents").EnumerateArray().Select(e => e.GetString()!).ToArray());

        // GET /api/chat/agents is filtered to agent1 for member, while owner sees both enabled agents.
        var memberAgents = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Get, "/api/chat/agents", cookie: memberCookie));
        Assert.Equal(["agent1"], memberAgents.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("agentName").GetString()!).ToArray());

        var ownerAgents = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Get, "/api/chat/agents", cookie: ownerCookie));
        Assert.Equal(["agent1", "agent2"], ownerAgents.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("agentName").GetString()!).ToArray());

        // Member is denied admin, config, websocket, user management, and device management routes.
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, "/api/agents", cookie: memberCookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, "/api/agents/agent1/restart", cookie: memberCookie, requestHeader: true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, "/api/config/values", cookie: memberCookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, "/ws", cookie: memberCookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, "/api/auth/users", cookie: memberCookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, "/api/auth/devices", cookie: memberCookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, "/api/auth/enrollments", cookie: memberCookie, requestHeader: true, body: new { })).StatusCode);

        // /internal/auth/check returns role, displayName, allowedAgents, and enforces agent allowlist.
        var checkAssigned = await SignInHost.JsonAsync(await CheckAsync(host, cookie: memberCookie, agent: "agent1"));
        Assert.Equal("member", checkAssigned.GetProperty("role").GetString());
        Assert.Equal("Member One", checkAssigned.GetProperty("displayName").GetString());
        Assert.True(checkAssigned.GetProperty("agentChatEnabled").GetBoolean());
        Assert.Equal(["agent1"], checkAssigned.GetProperty("allowedAgents").EnumerateArray().Select(e => e.GetString()!).ToArray());

        var checkUnassigned = await SignInHost.JsonAsync(await CheckAsync(host, cookie: memberCookie, agent: "agent2"));
        Assert.False(checkUnassigned.GetProperty("agentChatEnabled").GetBoolean());

        // Owner updates member allowlist to agent2; check reflects immediately.
        var updateResp = await host.SendAsync(HttpMethod.Put, $"/api/auth/users/{memberId}", cookie: ownerCookie, requestHeader: true,
            body: new { displayName = "Member Renamed", allowedAgents = new[] { "agent2" } });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

        var checkAfterEdit = await SignInHost.JsonAsync(await CheckAsync(host, cookie: memberCookie, agent: "agent1"));
        Assert.False(checkAfterEdit.GetProperty("agentChatEnabled").GetBoolean());
        Assert.Equal("Member Renamed", checkAfterEdit.GetProperty("displayName").GetString());
        Assert.Equal(["agent2"], checkAfterEdit.GetProperty("allowedAgents").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public async Task RevokingMember_KillsDevicesAndTokens_AndRefusesPreIssuedAndNewBrowserAndIosInvites()
    {
        await using var host = await SignInHost.StartAsync(durable: true, push: true);
        await SeedAgentsAsync(host, ("agent1", true));
        var ownerCookie = await host.SignInBrowserAsync();

        var created = await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, "/api/auth/users",
            cookie: ownerCookie, requestHeader: true, body: new { displayName = "Member Two", allowedAgents = new[] { "agent1" } }));
        var memberId = created.GetProperty("userId").GetString()!;

        // Enroll one active iOS app device + issue one UNUSED iOS enrollment + one UNUSED browser invite before revocation.
        var enroll1 = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/enrollments",
            cookie: ownerCookie, requestHeader: true, body: new { deviceName = "Member Phone" }))).GetProperty("enrollmentCode").GetString()!;
        var reg1 = await SignInHost.JsonAsync(await host.RegisterAsync(enroll1));
        var devId = reg1.GetProperty("deviceId").GetString()!;
        var devSecret = reg1.GetProperty("deviceSecret").GetString()!;
        var accessToken = (await SignInHost.JsonAsync(await host.TokenAsync(devId, devSecret))).GetProperty("accessToken").GetString()!;

        var unusedIosCode = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/enrollments",
            cookie: ownerCookie, requestHeader: true, body: new { deviceName = "Second Phone" }))).GetProperty("enrollmentCode").GetString()!;
        var unusedBrowserCode = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/browser-codes",
            cookie: ownerCookie, requestHeader: true))).GetProperty("code").GetString()!;

        // Register push for the member's phone.
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Put, "/api/push/devices/member-phone-1",
            bearer: accessToken, body: new { token = ApnsTokenA })).StatusCode);

        // Revoke the member.
        Assert.Equal(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/revoke",
            cookie: ownerCookie, requestHeader: true)).StatusCode);

        // Existing token, minting, push registration, and /internal/auth/check all fail immediately.
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Get, "/api/chat/agents", bearer: accessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.TokenAsync(devId, devSecret)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CheckAsync(host, authorization: $"Bearer {accessToken}", agent: "agent1")).StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().PushDevices.ToListAsync());

        // Pre-issued unused iOS and browser invites cannot be redeemed after revocation.
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.RegisterAsync(unusedIosCode)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code = unusedBrowserCode })).StatusCode);

        // Issuing new iOS or browser invites for a revoked member is refused.
        Assert.Equal(HttpStatusCode.Conflict, (await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/enrollments",
            cookie: ownerCookie, requestHeader: true, body: new { deviceName = "Late Phone" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/browser-codes",
            cookie: ownerCookie, requestHeader: true)).StatusCode);
    }

    [Fact]
    public async Task PushDelivery_ScopesWorkflowsToOwnerOnly_AndChatRepliesToOwningPrincipal()
    {
        await using var host = await SignInHost.StartAsync(durable: true, push: true);
        await SeedAgentsAsync(host, ("agent1", true));

        // Enroll owner phone + member phone.
        var (ownerCookie, _, _, ownerAccess) = await host.EnrolledAppAsync();
        (await host.SendAsync(HttpMethod.Put, "/api/push/devices/owner-phone", bearer: ownerAccess,
            body: new { token = ApnsTokenA })).EnsureSuccessStatusCode();

        var member = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, "/api/auth/users",
            cookie: ownerCookie, requestHeader: true, body: new { displayName = "Member Push", allowedAgents = new[] { "agent1" } })))
            .GetProperty("userId").GetString()!;
        var enrollCode = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{member}/enrollments",
            cookie: ownerCookie, requestHeader: true, body: new { deviceName = "Member Phone" }))).GetProperty("enrollmentCode").GetString()!;
        var reg = await SignInHost.JsonAsync(await host.RegisterAsync(enrollCode));
        var memberAccess = (await SignInHost.JsonAsync(await host.TokenAsync(
            reg.GetProperty("deviceId").GetString(), reg.GetProperty("deviceSecret").GetString()))).GetProperty("accessToken").GetString()!;
        (await host.SendAsync(HttpMethod.Put, "/api/push/devices/member-phone", bearer: memberAccess,
            body: new { token = ApnsTokenB })).EnsureSuccessStatusCode();

        var apns = new RecordingApns();
        var delivery = new PushDelivery(host.Services.GetRequiredService<IServiceScopeFactory>(), apns, NullLogger.Instance);

        // Workflow/alert notifications go ONLY to owner's phone (never member's).
        var alert = PushMessages.BadgeOnly(3);
        await delivery.DeliverAsync([alert], _ => true, CancellationToken.None, badge: 3);
        Assert.Single(apns.Sent);
        Assert.Equal(ApnsTokenA, apns.Sent[0].Token);

        // Chat reply for member goes ONLY to member's phone, and carries no owner workflow badge count.
        apns.Sent.Clear();
        var memberChat = PushMessages.ChatReply("agent1", "Agent 1", "01JCONVERSATION00000000001", 1, member);
        await delivery.DeliverAsync([memberChat], _ => true, CancellationToken.None, badge: 3);
        Assert.Single(apns.Sent);
        Assert.Equal(ApnsTokenB, apns.Sent[0].Token);
        Assert.Null(apns.Sent[0].Message.Badge);

        // Unassigning agent1 stops member chat-reply push delivery.
        apns.Sent.Clear();
        (await host.SendAsync(HttpMethod.Put, $"/api/auth/users/{member}", cookie: ownerCookie, requestHeader: true,
            body: new { allowedAgents = Array.Empty<string>() })).EnsureSuccessStatusCode();
        var memberChat2 = PushMessages.ChatReply("agent1", "Agent 1", "01JCONVERSATION00000000001", 2, member);
        await delivery.DeliverAsync([memberChat2], _ => true, CancellationToken.None, badge: 3);
        Assert.Empty(apns.Sent);
    }

    [Theory]
    [InlineData("GET", "/api/agents", AccessDecision.Forbidden)]
    [InlineData("GET", "/api/workflows", AccessDecision.Forbidden)]
    [InlineData("GET", "/api/config/values", AccessDecision.Forbidden)]
    [InlineData("GET", "/ws", AccessDecision.Forbidden)]
    [InlineData("POST", "/mcp", AccessDecision.Forbidden)]
    [InlineData("POST", "/api/secret-intake/redeem", AccessDecision.Forbidden)]
    [InlineData("GET", "/api/auth/users", AccessDecision.Forbidden)]
    [InlineData("GET", "/api/chat/agents", AccessDecision.Allow)]
    [InlineData("DELETE", "/api/auth/browser-session", AccessDecision.Allow)]
    [InlineData("POST", "/api/auth/devices/dev1/revoke", AccessDecision.Allow)]
    [InlineData("PUT", "/api/push/devices/install-1", AccessDecision.Allow)]
    [InlineData("DELETE", "/api/push/devices/install-1", AccessDecision.Allow)]
    public void OrchestratorAuth_Decide_RestrictsMemberAndMissingRoleFailClosed(string method, string path, AccessDecision expected)
    {
        Assert.Equal(expected, OrchestratorAuth.Decide(true, method, path, isEdge: true, CallerKind.Browser, hasRequestHeader: true, callerRole: UserRole.Member));
        Assert.Equal(expected, OrchestratorAuth.Decide(true, method, path, isEdge: true, CallerKind.App, hasRequestHeader: false, callerRole: UserRole.Member));
        // Missing or unknown role on an authenticated App/Browser caller fails closed to member restrictions.
        Assert.Equal(expected, OrchestratorAuth.Decide(true, method, path, isEdge: true, CallerKind.Browser, hasRequestHeader: true, callerRole: null));
        Assert.Equal(expected, OrchestratorAuth.Decide(true, method, path, isEdge: true, CallerKind.Browser, hasRequestHeader: true, callerRole: "unknown"));
    }

    private static Task<HttpResponseMessage> CheckAsync(
        SignInHost host, string? authorization = null, string? cookie = null, string? agent = null) =>
        host.SendAsync(
            HttpMethod.Post,
            AuthEndpoints.CheckPath,
            bearer: host.Tokens.Mint(AuthEndpoints.CheckTokenPurpose, AuthEndpoints.CheckTokenSubject),
            edge: false,
            body: new
            {
                authorization,
                cookie = cookie is null ? null : $"{CallerAuthenticator.SessionCookie}={cookie}",
                agent,
            });

    private static async Task SeedAgentsAsync(SignInHost host, params (string Name, bool ChatEnabled)[] agents)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        foreach (var (name, chatEnabled) in agents)
        {
            db.Agents.Add(new Agent
            {
                Name = name,
                DisplayName = name,
                Role = "developer",
                Model = "sonnet",
                ContainerName = $"fleet-{name}",
                ChatEnabled = chatEnabled,
            });
        }
        await db.SaveChangesAsync();
    }

    private sealed class RecordingApns : IApnsClient
    {
        public List<(string Token, PushMessage Message)> Sent { get; } = [];
        public Task<ApnsResult> SendAsync(string deviceToken, PushMessage message, CancellationToken ct)
        {
            Sent.Add((deviceToken, message));
            return Task.FromResult(new ApnsResult(ApnsOutcome.Accepted));
        }
    }
}
