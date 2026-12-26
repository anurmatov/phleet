using System.Net;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Fleet.Shared.Push;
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

        // Create member assigned only to agent1 (using the documented `agents` field).
        var createResp = await host.SendAsync(HttpMethod.Post, "/api/auth/users", cookie: ownerCookie, requestHeader: true,
            body: new { displayName = "Member One", agents = new[] { "agent1" } });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await SignInHost.JsonAsync(createResp);
        var memberId = created.GetProperty("userId").GetString()!;
        Assert.Equal("member", created.GetProperty("role").GetString());
        Assert.Equal(["agent1"], created.GetProperty("allowedAgents").EnumerateArray().Select(e => e.GetString()!).ToArray());

        // The seeded owner has every agent and cannot be revoked.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.SendAsync(HttpMethod.Put, "/api/auth/users/owner", cookie: ownerCookie, requestHeader: true,
                body: new { agents = new[] { "agent1" } })).StatusCode);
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

        // Owner updates member allowlist via `agents`; check reflects immediately.
        var updateResp = await host.SendAsync(HttpMethod.Put, $"/api/auth/users/{memberId}", cookie: ownerCookie, requestHeader: true,
            body: new { displayName = "Member Renamed", agents = new[] { "agent2" } });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

        var checkAfterEdit = await SignInHost.JsonAsync(await CheckAsync(host, cookie: memberCookie, agent: "agent1"));
        Assert.False(checkAfterEdit.GetProperty("agentChatEnabled").GetBoolean());
        Assert.Equal("Member Renamed", checkAfterEdit.GetProperty("displayName").GetString());
        Assert.Equal(["agent2"], checkAfterEdit.GetProperty("allowedAgents").EnumerateArray().Select(e => e.GetString()!).ToArray());

        // Clearing agents via PUT {"agents":[]} immediately removes access.
        var clearResp = await host.SendAsync(HttpMethod.Put, $"/api/auth/users/{memberId}", cookie: ownerCookie, requestHeader: true,
            body: new { agents = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
        var checkAfterClear = await SignInHost.JsonAsync(await CheckAsync(host, cookie: memberCookie, agent: "agent2"));
        Assert.False(checkAfterClear.GetProperty("agentChatEnabled").GetBoolean());
        Assert.Empty(checkAfterClear.GetProperty("allowedAgents").EnumerateArray());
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

        // Unassigning agent1 via `agents: []` stops member chat-reply push delivery.
        apns.Sent.Clear();
        (await host.SendAsync(HttpMethod.Put, $"/api/auth/users/{member}", cookie: ownerCookie, requestHeader: true,
            body: new { agents = Array.Empty<string>() })).EnsureSuccessStatusCode();
        var memberChat2 = PushMessages.ChatReply("agent1", "Agent 1", "01JCONVERSATION00000000001", 2, member);
        await delivery.DeliverAsync([memberChat2], _ => true, CancellationToken.None, badge: 3);
        Assert.Empty(apns.Sent);
    }

    [Fact]
    public async Task PushDelivery_DropsRetriedOwnerPush_WhenDeviceIdIsReRegisteredToMember()
    {
        await using var host = await SignInHost.StartAsync(durable: true, push: true);
        await SeedAgentsAsync(host, ("agent1", true));

        var (ownerCookie, ownerDeviceId, _, ownerAccess) = await host.EnrolledAppAsync();
        (await host.SendAsync(HttpMethod.Put, "/api/push/devices/shared-install-id", bearer: ownerAccess,
            body: new { token = ApnsTokenA })).EnsureSuccessStatusCode();

        // Fail first attempt so the owner notification stays queued in _owed for retry.
        var apns = new FailOnceApns();
        var delivery = new PushDelivery(host.Services.GetRequiredService<IServiceScopeFactory>(), apns, NullLogger.Instance);
        var ownerAlert = PushMessages.BadgeOnly(2);
        await delivery.DeliverAsync([ownerAlert], _ => true, CancellationToken.None, badge: 2);
        Assert.Equal(1, delivery.Owed);
        Assert.Single(apns.Sent);
        Assert.Equal(ApnsTokenA, apns.Sent[0].Token);

        // Revoke owner device (deletes push row) and enroll a member reusing the same install device ID.
        (await host.SendAsync(HttpMethod.Post, $"/api/auth/devices/{ownerDeviceId}/revoke", cookie: ownerCookie, requestHeader: true))
            .EnsureSuccessStatusCode();
        var memberId = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, "/api/auth/users",
            cookie: ownerCookie, requestHeader: true, body: new { displayName = "Member Reuse", agents = new[] { "agent1" } })))
            .GetProperty("userId").GetString()!;
        var code = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/enrollments",
            cookie: ownerCookie, requestHeader: true, body: new { deviceName = "Reused Phone" }))).GetProperty("enrollmentCode").GetString()!;
        var reg = await SignInHost.JsonAsync(await host.RegisterAsync(code));
        var memberAccess = (await SignInHost.JsonAsync(await host.TokenAsync(
            reg.GetProperty("deviceId").GetString(), reg.GetProperty("deviceSecret").GetString()))).GetProperty("accessToken").GetString()!;
        (await host.SendAsync(HttpMethod.Put, "/api/push/devices/shared-install-id", bearer: memberAccess,
            body: new { token = ApnsTokenB })).EnsureSuccessStatusCode();

        // Next delivery pass must drop the owed owner notification rather than delivering it to the member.
        apns.Sent.Clear();
        await delivery.DeliverAsync([], _ => true, CancellationToken.None, badge: 2);
        Assert.Empty(apns.Sent);
        Assert.Equal(0, delivery.Owed);
    }

    [Fact]
    public async Task PushPass_MemberReplyDoesNotSuppressOwnerBadgeClear()
    {
        await using var host = await SignInHost.StartAsync(durable: true, push: true);
        await SeedAgentsAsync(host, ("agent1", true));
        var (ownerCookie, _, _, ownerAccess) = await host.EnrolledAppAsync();
        (await host.SendAsync(HttpMethod.Put, "/api/push/devices/owner-phone", bearer: ownerAccess,
            body: new { token = ApnsTokenA })).EnsureSuccessStatusCode();

        var memberId = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, "/api/auth/users",
            cookie: ownerCookie, requestHeader: true, body: new { displayName = "Member Badge", agents = new[] { "agent1" } })))
            .GetProperty("userId").GetString()!;
        var code = (await SignInHost.JsonAsync(await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{memberId}/enrollments",
            cookie: ownerCookie, requestHeader: true, body: new { deviceName = "Member Phone" }))).GetProperty("enrollmentCode").GetString()!;
        var reg = await SignInHost.JsonAsync(await host.RegisterAsync(code));
        var memberAccess = (await SignInHost.JsonAsync(await host.TokenAsync(
            reg.GetProperty("deviceId").GetString(), reg.GetProperty("deviceSecret").GetString()))).GetProperty("accessToken").GetString()!;
        (await host.SendAsync(HttpMethod.Put, "/api/push/devices/member-phone", bearer: memberAccess,
            body: new { token = ApnsTokenB })).EnsureSuccessStatusCode();

        var apns = new RecordingApns();
        var detector = new PushEventDetector(TimeSpan.FromMinutes(1), new OperatorStops());
        var delivery = new PushDelivery(host.Services.GetRequiredService<IServiceScopeFactory>(), apns, NullLogger.Instance);
        var replies = new ChatReplyPushes(TimeProvider.System);
        var now = DateTimeOffset.UtcNow;

        // Pass 1: seed with 1 waiting human gate.
        var waiting = new Models.WorkflowSummary(
            "wf-1", "r-1", "UwePrImplementationWorkflow", "fleet", "fleet", "Running", now.AddMinutes(-5),
            PrNumber: 42, Repo: "example/project", Phase: "merge-approval", GateRef: "gate-a");
        await PushNotifierService.PassAsync(detector, delivery, [waiting], [], [], now, CancellationToken.None, replies);
        Assert.Equal(1, detector.WaitingCount);
        apns.Sent.Clear();

        // Pass 2: gate clears (0 waiting) in the same pass a member receives a chat reply.
        replies.Enqueue(PushMessages.ChatReply("agent1", "Agent 1", "01JCONVERSATION00000000001", 1, memberId));
        await PushNotifierService.PassAsync(detector, delivery, [], [], [], now.AddSeconds(5), CancellationToken.None, replies);

        // Owner receives badge=0 update AND member receives chat reply without owner badge.
        var ownerPush = Assert.Single(apns.Sent, s => s.Token == ApnsTokenA);
        Assert.Equal(PushMessage.BadgeKind, ownerPush.Message.Kind);
        Assert.Equal(0, ownerPush.Message.Badge);

        var memberPush = Assert.Single(apns.Sent, s => s.Token == ApnsTokenB);
        Assert.Equal("chat", memberPush.Message.Kind);
        Assert.Null(memberPush.Message.Badge);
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

    private sealed class FailOnceApns : IApnsClient
    {
        private bool _failedOnce;
        public List<(string Token, PushMessage Message)> Sent { get; } = [];
        public Task<ApnsResult> SendAsync(string deviceToken, PushMessage message, CancellationToken ct)
        {
            Sent.Add((deviceToken, message));
            if (!_failedOnce)
            {
                _failedOnce = true;
                return Task.FromResult(new ApnsResult(ApnsOutcome.Failed, "transient"));
            }
            return Task.FromResult(new ApnsResult(ApnsOutcome.Accepted));
        }
    }
}
