using System.Net;
using System.Text.Json;
using Fleet.Comms.Configuration;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Comms.Tests;

/// <summary>
/// Deleting a message (#986) on the north listener: who asks, what each refusal is, and that the
/// files go. What it does to the conversation is the real store's to show.
/// </summary>
public sealed class MessageDeletionRouteTests : IAsyncLifetime
{
    private const string Ann = "u_ann";
    private const string Target = "01JEVENT000000000000000007";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-delete-{Guid.NewGuid():N}");
    private readonly FakeConversationStore _store = new() { ConversationId = Ulid.NewUlid() };
    private NorthTestHost _host = null!;
    private string _owner = null!, _ann = null!;

    public async Task InitializeAsync()
    {
        _host = await NorthTestHost.StartAsync(conversations: _store, attachmentRoot: _root);
        _owner = _host.SignIn.AddApp().Token;
        _ann = _host.SignIn.AddMember(Ann, "Ann");
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private HttpRequestMessage Delete(string message = Target) =>
        new(HttpMethod.Delete, $"/v1/conversations/{_store.ConversationId}/events/{message}");

    private async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpRequestMessage request, string? bearer)
    {
        if (bearer is not null) request.Headers.Add("Authorization", $"Bearer {bearer}");
        using var response = await _host.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.Length == 0 ? null : JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_store_is_told_who_asks_and_whether_that_is_the_owner(bool room)
    {
        if (room) _store.Room = new RoomInfo("Release", ["agent1"], [FakeSignIn.Owner, Ann], Muted: false);

        Assert.Equal((HttpStatusCode.NoContent, null), await SendAsync(Delete(), _owner));
        var asked = Assert.Single(_store.Deletions);
        Assert.Equal((_store.ConversationId, Target, true), (asked.ConversationId, asked.EventId, asked.IsOwner));
        Assert.Equal(new EventActor(EventActor.User, FakeSignIn.Owner, FakeSignIn.Owner), asked.Actor);

        var member = await SendAsync(Delete(), _ann);
        if (!room)
        {
            // Someone else's direct conversation is one that does not exist.
            Assert.Equal((HttpStatusCode.NotFound, "conversation_not_found"), member);
            Assert.Single(_store.Deletions);
            return;
        }

        Assert.Equal(HttpStatusCode.NoContent, member.Status);
        Assert.Equal((new EventActor(EventActor.User, Ann, "Ann"), false), (_store.Deletions[1].Actor, _store.Deletions[1].IsOwner));
    }

    [Theory]
    [InlineData(DeleteMessageOutcome.MessageNotFound, HttpStatusCode.NotFound, "event_not_found")]
    [InlineData(DeleteMessageOutcome.NotYours, HttpStatusCode.Forbidden, "unauthorized")]
    [InlineData(DeleteMessageOutcome.ConversationNotFound, HttpStatusCode.NotFound, "conversation_not_found")]
    public async Task Each_refusal_has_its_own_answer(DeleteMessageOutcome outcome, HttpStatusCode status, string code)
    {
        _store.NextDeletion = DeleteMessageResult.Refused(outcome);

        Assert.Equal((status, code), await SendAsync(Delete(), _owner));
    }

    [Fact]
    public async Task A_stranger_a_browser_without_its_header_and_a_malformed_id_reach_nothing()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Delete(), bearer: null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Delete(), "not-a-token")).Status);

        HttpRequestMessage FromBrowser()
        {
            var request = Delete();
            request.Headers.Add("Cookie", $"{SignIn.SessionCookie}={_host.SignIn.AddBrowser()}");
            return request;
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(FromBrowser(), bearer: null)).Status);
        Assert.Equal((HttpStatusCode.NotFound, "event_not_found"), await SendAsync(Delete("not.an.id"), _owner));
        Assert.Empty(_store.Deletions);

        var withHeader = FromBrowser();
        withHeader.Headers.Add(SignIn.RequestHeader, "1");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(withHeader, bearer: null)).Status);
    }

    /// <summary>Their own chat with an agent the owner took from them is not there to delete in, as it is not to read.</summary>
    [Fact]
    public async Task A_member_who_may_no_longer_use_the_agent_deletes_nothing_in_their_chat_with_it()
    {
        _store.OwnerPrincipalId = Ann;
        var may = _host.SignIn.AddMember(Ann, "Ann", _store.AgentName);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(Delete(), may)).Status);

        Assert.Equal((HttpStatusCode.NotFound, "conversation_not_found"), await SendAsync(Delete(), _ann));
        Assert.Single(_store.Deletions);
    }

    [Fact]
    public async Task Deletions_count_towards_the_conversation_rate_limit()
    {
        var last = HttpStatusCode.OK;
        for (var i = 0; i <= ConversationRateLimits.PermitsPerWindow && last != HttpStatusCode.TooManyRequests; i++)
        {
            var request = Delete();
            request.Headers.Add("Authorization", $"Bearer {_owner}");
            using var response = await _host.Client.SendAsync(request);
            last = response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    /// <summary>The bytes of the message's files leave the disk with it, and no other file does.</summary>
    [Fact]
    public async Task The_files_of_a_deleted_message_leave_the_disk()
    {
        var files = new AttachmentStore(_root, NullLogger.Instance);
        string mine = Ulid.NewUlid(), other = Ulid.NewUlid();
        foreach (var id in new[] { mine, other })
            Assert.True((await files.WriteAsync(id, new MemoryStream([1, 2, 3]), 10, default)).Succeeded);
        _store.NextDeletion = new DeleteMessageResult(DeleteMessageOutcome.Deleted, _store.ConversationId, [mine]);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(Delete(), _owner)).Status);

        Assert.False(File.Exists(files.PathFor(mine)));
        Assert.True(File.Exists(files.PathFor(other)));
    }
}
