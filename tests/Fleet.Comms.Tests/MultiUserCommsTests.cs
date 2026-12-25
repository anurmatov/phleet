using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Comms.Auth;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Comms.Tests;

/// <summary>
/// Issue #862: fail-closed role parsing, member cache bypass (HTTP + stream ping), per-member
/// agent allowlist enforcement across all Comms routes including cursor and attachment download,
/// and verified caller identity on command envelopes.
/// </summary>
public sealed class MultiUserCommsTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly PresentedCredential MemberCred = new("Bearer member-access-token", null);
    private static readonly PresentedCredential OwnerCred = new("Bearer owner-access-token", null);

    [Theory]
    [InlineData("""{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app"}""")]
    [InlineData("""{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app","role":null}""")]
    [InlineData("""{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app","role":"admin"}""")]
    [InlineData("""{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app","role":"member"}""")]
    [InlineData("""{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app","role":"member","allowedAgents":null}""")]
    [InlineData("""{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app","role":"member","allowedAgents":["",123]}""")]
    public async Task Parse_RejectsMissingOrUnknownRoleForNonOwner_AndMalformedMemberAllowedAgents(string json)
    {
        using var check = BuildCheck(new StubHandler(_ => Json(HttpStatusCode.OK, json)));
        var answer = await check.CheckAsync(MemberCred, "agent1", fresh: false, CancellationToken.None);
        Assert.Equal(SignInOutcome.Unavailable, answer.Outcome);
    }

    [Fact]
    public async Task Parse_AcceptsMissingRoleOnlyForSeededOwner()
    {
        using var check = BuildCheck(new StubHandler(_ => Json(HttpStatusCode.OK,
            """{"principalId":"owner","deviceId":"d1","credentialId":"c1","kind":"app"}""")));
        var answer = await check.CheckAsync(OwnerCred, null, fresh: false, CancellationToken.None);
        Assert.Equal(SignInOutcome.Signed, answer.Outcome);
        Assert.True(answer.Caller!.IsOwner);
    }

    [Fact]
    public async Task MemberGrants_BypassPositiveCache_SoRevocationAndAllowlistEditsApplyImmediately()
    {
        var currentBody = """{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app","role":"member","displayName":"Member One","allowedAgents":["agent1"],"agentChatEnabled":true}""";
        var currentStatus = HttpStatusCode.OK;
        var calls = 0;

        using var check = BuildCheck(new StubHandler(_ =>
        {
            calls++;
            return Json(currentStatus, currentBody);
        }));

        // Warm check #1.
        var first = await check.CheckAsync(MemberCred, "agent1", fresh: false, CancellationToken.None);
        Assert.Equal(SignInOutcome.Signed, first.Outcome);
        Assert.True(first.Caller!.CanAccessAgent("agent1"));
        Assert.Equal(1, calls);

        // Allowlist edited: agent1 removed -> VERY NEXT non-fresh HTTP check sees it immediately.
        currentBody = """{"principalId":"u_m1","deviceId":"d1","credentialId":"c1","kind":"app","role":"member","displayName":"Member One","allowedAgents":[],"agentChatEnabled":false}""";
        var second = await check.CheckAsync(MemberCred, "agent1", fresh: false, CancellationToken.None);
        Assert.Equal(SignInOutcome.Signed, second.Outcome);
        Assert.False(second.Caller!.CanAccessAgent("agent1"));
        Assert.Equal(2, calls);

        // Member revoked -> next check (fresh or non-fresh, as on stream ping) returns Refused.
        currentStatus = HttpStatusCode.Unauthorized;
        var third = await check.CheckAsync(MemberCred, "agent1", fresh: true, CancellationToken.None);
        Assert.Equal(SignInOutcome.Refused, third.Outcome);
        Assert.Equal(3, calls);

        // Contrast: owner positive answer still uses the 10s cache.
        currentStatus = HttpStatusCode.OK;
        currentBody = """{"principalId":"owner","deviceId":"d0","credentialId":"c0","kind":"app","role":"owner","displayName":"Owner","allowedAgents":null,"agentChatEnabled":true}""";
        var ownerFirst = await check.CheckAsync(OwnerCred, "agent1", fresh: false, CancellationToken.None);
        var ownerSecond = await check.CheckAsync(OwnerCred, "agent1", fresh: false, CancellationToken.None);
        Assert.Equal(SignInOutcome.Signed, ownerFirst.Outcome);
        Assert.Equal(SignInOutcome.Signed, ownerSecond.Outcome);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task MemberAllowlist_IsEnforcedOnAllRoutes_IncludingCursorAndAttachments_AndCommandEnvelopeCarriesVerifiedCaller()
    {
        var attachmentDir = Path.Combine(Path.GetTempPath(), $"fleet-mu-att-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachmentDir);
        try
        {
            var store = new FakeConversationStore
            {
                OwnerPrincipalId = "u_m1",
                AgentName = "agent-secret",
            };
            var attId = "01JATTACHMENT0000000000001";
            store.Attachments[attId] = FakeConversationStore.Attachment(attId) with { AgentName = "agent-secret" };
            var filePath = Path.Combine(attachmentDir, attId);
            await File.WriteAllBytesAsync(filePath, [0x89, 0x50, 0x4E, 0x47]);

            var allowed = new HashSet<string>(StringComparer.Ordinal) { "agent-allowed" };
            var memberSignIn = new DelegateSignInCheck((cred, agent, _) =>
            {
                var caller = new AuthenticatedPrincipal("u_m1", "d1", "c1", IsBrowser: false,
                    Role: "member", DisplayName: "Member One", AllowedAgents: new HashSet<string>(allowed, StringComparer.Ordinal));
                bool? chatEnabled = agent is null ? null : allowed.Contains(agent);
                return Task.FromResult(new SignInAnswer(SignInOutcome.Signed, caller, chatEnabled, false));
            });

            await using var host = await NorthTestHost.StartAsync(
                conversations: store,
                attachmentRoot: attachmentDir,
                issuer: memberSignIn);
            host.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "member-token");

            // 1. List filters out unassigned agent-secret.
            var list = await host.Client.GetFromJsonAsync<JsonElement>("/v1/conversations");
            Assert.Empty(list.GetProperty("conversations").EnumerateArray());

            // 2. Open with unassigned agent is refused (409).
            var openDenied = await host.Client.PostAsJsonAsync("/v1/conversations", new
            {
                protocol = ProtocolVersion.Current,
                agent = "agent-secret",
                externalRef = "main",
            });
            Assert.Equal(HttpStatusCode.Conflict, openDenied.StatusCode);

            // 3. Catch-up, search, submit, cancel, cursor, reserve attachment, download attachment, stream all refuse unassigned conversation.
            Assert.Equal(HttpStatusCode.NotFound,
                (await host.Client.GetAsync($"/v1/conversations/{store.ConversationId}/events")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await host.Client.GetAsync($"/v1/conversations/{store.ConversationId}/search?q=hello")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await host.Client.PostAsJsonAsync($"/v1/conversations/{store.ConversationId}/submissions", new
                {
                    protocol = ProtocolVersion.Current,
                    type = "create",
                    submissionId = "sub_denied",
                    text = "hi",
                })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await host.Client.PostAsJsonAsync($"/v1/conversations/{store.ConversationId}:cancel", new
                {
                    protocol = ProtocolVersion.Current,
                    scope = "current",
                })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await host.Client.PostAsJsonAsync($"/v1/conversations/{store.ConversationId}/attachments", new
                {
                    protocol = ProtocolVersion.Current,
                    kind = "image",
                    contentType = "image/png",
                    byteSize = 4,
                    sha256 = new string('a', 64),
                })).StatusCode);

            // Denied cursor write returns 404 AND leaves the read cursor unchanged.
            var cursorDenied = await host.Client.PostAsJsonAsync($"/v1/conversations/{store.ConversationId}/cursor", new
            {
                protocol = ProtocolVersion.Current,
                clientInstanceId = "ci-1",
                deliveredSeq = 5UL,
                readSeq = 5UL,
            });
            Assert.Equal(HttpStatusCode.NotFound, cursorDenied.StatusCode);
            Assert.Empty(store.Cursors);

            // Attachment download for unassigned agent returns 404.
            Assert.Equal(HttpStatusCode.NotFound,
                (await host.Client.GetAsync($"/v1/attachments/{attId}/content")).StatusCode);

            // Stream connect for unassigned agent returns 404 before upgrade.
            var wsClient = host.WebSocketClient();
            wsClient.ConfigureRequest = req => req.Headers.Authorization = "Bearer member-token";
            await Assert.ThrowsAnyAsync<Exception>(() =>
                wsClient.ConnectAsync(new Uri($"ws://localhost/v1/conversations/{store.ConversationId}/stream?clientInstanceId=ci-1"), CancellationToken.None));

            // 4. Grant agent-secret: submit succeeds and stamps server-verified caller identity on command payload.
            allowed.Add("agent-secret");
            var submitOk = await host.Client.PostAsJsonAsync($"/v1/conversations/{store.ConversationId}/submissions", new
            {
                protocol = ProtocolVersion.Current,
                type = "create",
                submissionId = "sub_ok",
                text = "hello from member",
            });
            Assert.Equal(HttpStatusCode.Created, submitOk.StatusCode);
            var accepted = Assert.Single(store.Accepted);
            var envelope = JsonNode.Parse(accepted.CommandPayloadJson)!;
            Assert.Equal("u_m1", envelope["principalId"]!.GetValue<string>());
            Assert.Equal("Member One", envelope["principalDisplayName"]!.GetValue<string>());
            Assert.Equal("member", envelope["principalRole"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(attachmentDir)) Directory.Delete(attachmentDir, recursive: true);
        }
    }

    private static OrchestratorSignInCheck BuildCheck(HttpMessageHandler handler) =>
        new(new HttpClient(handler), "http://orchestrator.test", Key, TimeProvider.System, NullLogger<OrchestratorSignInCheck>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class DelegateSignInCheck(
        Func<PresentedCredential, string?, bool, Task<SignInAnswer>> handler) : ISignInCheck
    {
        public Task<SignInAnswer> CheckAsync(
            PresentedCredential credential, string? agent, bool fresh, CancellationToken ct) =>
            handler(credential, agent, fresh);
    }
}
