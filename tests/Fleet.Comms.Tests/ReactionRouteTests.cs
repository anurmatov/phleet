using System.Net;
using System.Text;
using System.Text.Json;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Fleet.Shared;

namespace Fleet.Comms.Tests;

/// <summary>
/// Reactions (#878) on the north listener: who may react, what each refusal is, and what a page says
/// of its messages. What a reaction does to the conversation is the real store's to show.
/// </summary>
public sealed class ReactionRouteTests : IAsyncLifetime
{
    private const string Ann = "u_ann";
    private const string Target = "01JEVENT000000000000000007";
    private const string Emoji = "\U0001F44D";

    private readonly FakeConversationStore _store = new() { ConversationId = Ulid.NewUlid() };
    private NorthTestHost _host = null!;
    private string _owner = null!, _ann = null!;

    public async Task InitializeAsync()
    {
        _host = await NorthTestHost.StartAsync(conversations: _store);
        _owner = _host.SignIn.AddApp().Token;
        _ann = _host.SignIn.AddMember(Ann, "Ann");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private string PathOf(string message = Target) =>
        $"/v1/conversations/{_store.ConversationId}/events/{message}/reactions";

    private static HttpRequestMessage Put(string path, object? body = null) => new(HttpMethod.Put, path)
    {
        Content = new StringContent(
            FleetProtocolJson.Serialize(body ?? new { protocol = ProtocolVersion.Current, emoji = Emoji }), Encoding.UTF8, "application/json"),
    };

    private static HttpRequestMessage Delete(string path) =>
        new(HttpMethod.Delete, $"{path}?emoji={Uri.EscapeDataString(Emoji)}");

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpRequestMessage request, string? bearer)
    {
        if (bearer is not null) request.Headers.Add("Authorization", $"Bearer {bearer}");
        using var response = await _host.Client.SendAsync(request);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whoever_is_in_the_conversation_reacts_as_themselves(bool room)
    {
        if (room) _store.Room = new RoomInfo("Release", ["agent1"], [FakeSignIn.Owner, Ann], Muted: false);
        var (bearer, id, name) = room ? (_ann, Ann, "Ann") : (_owner, FakeSignIn.Owner, FakeSignIn.Owner);

        // Whatever the body claims, the credential says who it is. Either may be asked for twice.
        for (var i = 0; i < 2; i++)
        {
            var (status, body) = await SendAsync(
                Put(PathOf(), new { protocol = ProtocolVersion.Current, emoji = Emoji, actor = "someone", action = "remove" }), bearer);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal((Target, _store.NextSeq), (body.GetProperty("eventId").GetString(), body.GetProperty("reactionsAsOfSeq").GetUInt64()));
            var chip = Assert.Single(body.GetProperty("reactions").EnumerateArray());
            Assert.Equal(Emoji, chip.GetProperty("emoji").GetString());
            Assert.Equal($$"""{"kind":"user","id":"{{id}}","name":"{{name}}"}""",
                Assert.Single(chip.GetProperty("actors").EnumerateArray()).GetRawText());
        }

        var (removed, after) = await SendAsync(Delete(PathOf()), bearer);
        Assert.Equal(HttpStatusCode.OK, removed);
        Assert.Empty(after.GetProperty("reactions").EnumerateArray());

        Assert.Equal([ReactionAction.Add, ReactionAction.Add, ReactionAction.Remove], _store.ReactionRequests.Select(r => r.Action));
        Assert.All(_store.ReactionRequests, r => Assert.Equal(
            (_store.ConversationId, Target, Emoji, new EventActor(EventActor.User, id, name)), (r.ConversationId, r.EventId, r.Emoji, r.Actor)));

        // The verified role is passed separately; delivery is the store's atomic side effect.
        Assert.All(_store.ReactionRequests, r => Assert.Equal(room ? "member" : "owner", r.HumanRole));
        Assert.Empty(_store.Accepted);
        Assert.Empty(_store.RoomMessages);
    }

    [Fact]
    public async Task A_direct_reaction_cannot_queue_work_after_chat_is_disabled()
    {
        _host.SignIn.ChatAgents[_store.AgentName] = false;

        var (status, body) = await SendAsync(Put(PathOf()), _owner);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("agent_unavailable", body.GetProperty("code").GetString());
        Assert.Empty(_store.ReactionRequests); // no store call means no atomic outbox write

        var (removed, _) = await SendAsync(Delete(PathOf()), _owner);
        Assert.Equal(HttpStatusCode.OK, removed);
        Assert.Equal(ReactionAction.Remove, Assert.Single(_store.ReactionRequests).Action);
    }

    [Theory]
    [InlineData(ReactionOutcome.InvalidEmoji, HttpStatusCode.BadRequest, "invalid_emoji")]
    [InlineData(ReactionOutcome.TargetNotFound, HttpStatusCode.NotFound, "reaction_target_not_found")]
    [InlineData(ReactionOutcome.ConversationNotFound, HttpStatusCode.NotFound, "conversation_not_found")]
    [InlineData(ReactionOutcome.ConversationClosed, HttpStatusCode.Conflict, "conversation_closed")]
    [InlineData(ReactionOutcome.LimitReached, HttpStatusCode.UnprocessableEntity, "reaction_limit")]
    public async Task Each_refusal_has_its_own_answer(ReactionOutcome outcome, HttpStatusCode status, string code)
    {
        _store.NextReaction = SetReactionResult.Refused(outcome);

        foreach (var request in new[] { Put(PathOf()), Delete(PathOf()) })
        {
            var refused = await SendAsync(request, _owner);
            Assert.Equal((status, code), (refused.Status, refused.Body.GetProperty("code").GetString()));
        }
    }

    [Fact]
    public async Task A_stranger_a_browser_without_its_header_and_a_malformed_request_reach_nothing()
    {
        foreach (var make in new Func<HttpRequestMessage>[] { () => Put(PathOf()), () => Delete(PathOf()) })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(make(), bearer: null)).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(make(), "not-a-token")).Status);

            var browser = make();
            browser.Headers.Add("Cookie", $"{SignIn.SessionCookie}={_host.SignIn.AddBrowser()}");
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(browser, bearer: null)).Status);
        }

        foreach (var body in new object[] { new { emoji = Emoji }, new { protocol = "another", emoji = Emoji } })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Put(PathOf(), body), _owner)).Status);
        var notAnId = await SendAsync(Put(PathOf("not.an.id")), _owner);
        Assert.Equal((HttpStatusCode.NotFound, "reaction_target_not_found"),
            (notAnId.Status, notAnId.Body.GetProperty("code").GetString()));
        Assert.Empty(_store.ReactionRequests);

        // Someone else's conversation is one that does not exist.
        var foreign = await SendAsync(Put(PathOf()), _ann);
        Assert.Equal((HttpStatusCode.NotFound, "conversation_not_found"),
            (foreign.Status, foreign.Body.GetProperty("code").GetString()));

        var withHeader = Put(PathOf());
        withHeader.Headers.Add("Cookie", $"{SignIn.SessionCookie}={_host.SignIn.AddBrowser()}");
        withHeader.Headers.Add(SignIn.RequestHeader, "1");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(withHeader, bearer: null)).Status);
    }

    /// <summary>
    /// Every page says what it knows and when, also when that is nothing: an empty answer that was
    /// left out would leave a client showing the last reaction someone took off.
    /// </summary>
    [Theory]
    [InlineData("afterSeq=0")]
    [InlineData("beforeSeq=41")]
    [InlineData("aroundSeq=1")]
    public async Task Every_page_says_what_its_messages_reactions_are_and_as_of_when(string page)
    {
        _store.Events.Add(FakeConversationStore.Stored(1));
        var path = $"/v1/conversations/{_store.ConversationId}/events?{page}";

        var none = (await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), _owner)).Body;
        Assert.Equal("{}", none.GetProperty("reactions").GetRawText());
        Assert.Equal(_store.NextSeq - 1, none.GetProperty("reactionsAsOfSeq").GetUInt64());

        _store.Reactions[Target] = [new MessageReaction(Emoji, [EventActor.ForAgent("agent1")])];
        var one = (await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), _owner)).Body;
        var chip = Assert.Single(one.GetProperty("reactions").GetProperty(Target).EnumerateArray());
        Assert.Equal(Emoji, chip.GetProperty("emoji").GetString());
        Assert.Equal("""[{"kind":"agent","id":"agent1","name":"agent1"}]""", chip.GetProperty("actors").GetRawText());
    }

    /// <summary>The agent is told which message it answers, which is the one it may react to.</summary>
    [Fact]
    public async Task A_command_names_the_event_its_message_is_stored_as()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/conversations/{_store.ConversationId}/submissions")
        {
            Content = new StringContent(FleetProtocolJson.Serialize(new
            {
                protocol = ProtocolVersion.Current, type = "create", submissionId = "s-1", text = "hello", eventId = "from-the-client",
            }), Encoding.UTF8, "application/json"),
        };

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(request, _owner)).Status);

        var accepted = Assert.Single(_store.Accepted);
        Assert.True(Ulid.IsValid(accepted.TranscriptEventId), accepted.TranscriptEventId);
        using var command = JsonDocument.Parse(accepted.CommandPayloadJson);
        Assert.Equal(accepted.TranscriptEventId, command.RootElement.GetProperty("eventId").GetString());
    }
}
