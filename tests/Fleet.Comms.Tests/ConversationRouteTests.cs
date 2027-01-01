using System.Net;
using System.Text.Json.Nodes;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Comms.Routes;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Comms.Tests;

/// <summary>
/// The six conversation routes: their statuses, their bodies, and the two things that are never
/// clamped (AC1–AC9).
/// </summary>
/// <remarks>
/// Driven against the real route table through <see cref="NorthTestHost"/>, with the store
/// substituted — these are questions about the boundary, not about MySQL, and the transactional
/// layer is exercised against a real database in <c>Fleet.Conversations.Tests</c>.
/// </remarks>
public class ConversationRouteTests
{
    private static readonly FakeConversationStore Prototype = new();

    // ── AC1: the surface exists and answers ──────────────────────────────────

    [Fact]
    public async Task Opening_a_conversation_returns_the_identifiers_a_client_needs()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(
            Post("/v1/conversations", token, new
            {
                protocol = ProtocolVersion.Current,
                externalRef = "main-thread",
                agent = NorthTestHost.ChatAgent,
            }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await ReadAsync<OpenConversationResponse>(response);
        Assert.Equal(store.ConversationId, body.ConversationId);
        Assert.Equal(NorthTestHost.ChatAgent, body.Agent);
        Assert.Equal(NorthTestHost.ChatAgent, Assert.Single(store.Opened).AgentName);
        Assert.Equal(store.NextSeq, body.NextSeq);
        Assert.Equal(store.RetainedFloorSeq, body.RetainedFloorSeq);
    }

    /// <summary>
    /// The route table is EXACTLY the published routes when the feature is on.
    /// </summary>
    /// <remarks>
    /// Probing for 200s proves these answer; this proves nothing else was mapped. The surface grows
    /// deliberately and visibly — this is where "visibly" is enforced. Since #530 there is no
    /// <c>/v1/auth/…</c> route at all: sign-in is the orchestrator's.
    /// </remarks>
    [Fact]
    public async Task The_enabled_north_route_table_is_exactly_the_published_routes()
    {
        await using var host = await NorthTestHost.StartAsync(conversations: new FakeConversationStore());

        var registered = host.Services.GetServices<EndpointDataSource>()
            .SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(e =>
            {
                var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
                return $"{string.Join(",", methods)} /{e.RoutePattern.RawText?.TrimStart('/')}";
            })
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var expected = NorthEndpoints.Routes.Concat(ConversationEndpoints.Routes).Concat(RoomEndpoints.Routes)
            .Concat(ReactionEndpoints.Routes)
            .Concat(MessageDeletionEndpoint.Routes)
            .Concat(ForwardEndpoint.Routes)
            .Concat(AvatarProxyEndpoints.Routes)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(expected, registered);
    }

    // ── AC2: the limit is never clamped ──────────────────────────────────────

    [Fact]
    public async Task A_limit_above_the_maximum_is_refused_and_the_maximum_itself_succeeds()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var over = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq=0&limit=1001", token));

        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
        await AssertFixedBodyAsync(over, ProtocolErrorCode.UnsupportedKind);

        var atMax = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq=0&limit=1000", token));

        Assert.Equal(HttpStatusCode.OK, atMax.StatusCode);
    }

    // ── AC3 and AC4: the cursor is never clamped, and is rejected before comparison ──

    [Fact]
    public async Task A_cursor_at_or_beyond_next_seq_is_refused()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq={store.NextSeq}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.InvalidCursor);
    }

    /// <summary>
    /// A negative or non-integral cursor is refused BEFORE anything compares it against an unsigned
    /// column.
    /// </summary>
    /// <remarks>
    /// `-1` bound to an unsigned type is a very large number, and a very large number compared
    /// against `next_seq` is an empty page rather than an error — which is the specific way an
    /// over-range cursor turns into silent truncation. Parsing it as unsigned from the raw string is
    /// what makes it a refusal.
    /// </remarks>
    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("99999999999999999999999999")]
    [InlineData("not-a-number")]
    public async Task A_malformed_cursor_is_refused_rather_than_coerced(string cursor)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq={cursor}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.InvalidCursor);
    }

    // ── #832: reading backwards ──────────────────────────────────────────────

    /// <summary>
    /// <c>beforeSeq=nextSeq</c> reads the tail: the newest page, oldest first, saying older history
    /// remains; the next page up starts below it and says when it reached the floor.
    /// </summary>
    [Fact]
    public async Task BeforeSeq_reads_the_newest_page_oldest_first_and_pages_up_to_the_floor()
    {
        var store = new FakeConversationStore { NextSeq = 26, RetainedFloorSeq = 20 };
        for (ulong seq = 18; seq <= 25; seq++) store.Events.Add(FakeConversationStore.Stored(seq));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var tail = await ReadPageAsync(host, token, store, $"beforeSeq={store.NextSeq}&limit=4");
        Assert.Equal([22L, 23L, 24L, 25L], tail.Seqs);
        Assert.True(tail.HasMore);
        Assert.Equal(25UL, tail.NextAfterSeq);
        Assert.Equal(26UL, Assert.Single(store.Reads.Where(r => r.BeforeSeq is not null)).BeforeSeq);

        // Seqs 18 and 19 are below the retained floor: the page stops at 20 and says it is the last.
        var older = await ReadPageAsync(host, token, store, "beforeSeq=22&limit=4");
        Assert.Equal([20L, 21L], older.Seqs);
        Assert.False(older.HasMore);

        var exact = await ReadPageAsync(host, token, store, "beforeSeq=24&limit=4");
        Assert.Equal([20L, 21L, 22L, 23L], exact.Seqs);
        Assert.False(exact.HasMore);
    }

    [Theory]
    [InlineData("beforeSeq=10&afterSeq=0")]
    [InlineData("afterSeq=0&beforeSeq=10")]
    [InlineData("beforeSeq=0")]
    [InlineData("beforeSeq=")]
    [InlineData("beforeSeq=-1")]
    [InlineData("beforeSeq=1.5")]
    [InlineData("beforeSeq=not-a-number")]
    [InlineData("beforeSeq=42")]
    public async Task A_beforeSeq_with_afterSeq_or_naming_nothing_is_refused(string query)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/events?{query}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.InvalidCursor);
    }

    [Fact]
    public async Task A_backward_read_of_another_principals_conversation_is_not_found()
    {
        var store = new FakeConversationStore { OwnerPrincipalId = "p_somebody_else" };
        store.Events.Add(FakeConversationStore.Stored(20));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var theirs = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?beforeSeq={store.NextSeq}", token));

        Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
        await AssertFixedBodyAsync(theirs, ProtocolErrorCode.ConversationNotFound);
    }

    // ── #833: a window around one seq ────────────────────────────────────────

    /// <summary>
    /// <c>aroundSeq</c> is half a limit below and the rest from it, oldest first, saying whether
    /// more is on either side; the forward cursor is the window's last seq.
    /// </summary>
    [Theory]
    [InlineData(20UL, new long[] { 17, 18, 19, 20, 21, 22 }, true, true)]
    [InlineData(11UL, new long[] { 10, 11, 12, 13 }, false, true)]
    [InlineData(30UL, new long[] { 27, 28, 29, 30 }, true, false)]
    public async Task AroundSeq_reads_a_window_centred_on_it_with_both_flags(ulong around, long[] seqs, bool older, bool newer)
    {
        var store = new FakeConversationStore { NextSeq = 31, RetainedFloorSeq = 10 };
        for (ulong seq = 8; seq <= 30; seq++) store.Events.Add(FakeConversationStore.Stored(seq));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/events?aroundSeq={around}&limit=6", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        Assert.Equal(seqs, body["events"]!.AsArray().Select(e => e!["seq"]!.GetValue<long>()).ToArray());
        Assert.Equal(older, body["hasOlder"]!.GetValue<bool>());
        Assert.Equal(newer, body["hasNewer"]!.GetValue<bool>());
        Assert.Equal((ulong)seqs[^1], body["nextAfterSeq"]!.GetValue<ulong>());
    }

    [Fact]
    public async Task A_forward_or_backward_page_carries_no_window_flags()
    {
        var store = new FakeConversationStore();
        store.Events.Add(FakeConversationStore.Stored(20));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        foreach (var query in new[] { "afterSeq=0", $"beforeSeq={store.NextSeq}" })
        {
            var json = await (await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/events?{query}", token))).Content.ReadAsStringAsync();
            Assert.DoesNotContain("hasOlder", json, StringComparison.Ordinal);
            Assert.DoesNotContain("hasNewer", json, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("aroundSeq=20&afterSeq=0")]
    [InlineData("aroundSeq=20&beforeSeq=30")]
    [InlineData("beforeSeq=30&aroundSeq=20")]
    [InlineData("aroundSeq=0")]
    [InlineData("aroundSeq=-1")]
    [InlineData("aroundSeq=x")]
    [InlineData("aroundSeq=41")]
    public async Task An_aroundSeq_with_another_cursor_or_naming_no_event_is_refused(string query)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/events?{query}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.InvalidCursor);
    }

    // ── #978: the same window around one event ───────────────────────────────

    [Fact]
    public async Task AroundEventId_reads_the_window_aroundSeq_reads_for_that_event()
    {
        var store = new FakeConversationStore { NextSeq = 31, RetainedFloorSeq = 10 };
        for (ulong seq = 8; seq <= 30; seq++) store.Events.Add(FakeConversationStore.Stored(seq));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);
        async Task<string> ReadAsync(string around)
        {
            var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/events?{around}&limit=6", token));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        var byId = await ReadAsync($"aroundEventId={FakeConversationStore.Stored(20).EventId}");

        Assert.Equal(await ReadAsync("aroundSeq=20"), byId);
        var body = JsonNode.Parse(byId)!;
        Assert.Equal([17L, 18L, 19L, 20L, 21L, 22L], body["events"]!.AsArray().Select(e => e!["seq"]!.GetValue<long>()));
        Assert.True(body["hasOlder"]!.GetValue<bool>());
        Assert.True(body["hasNewer"]!.GetValue<bool>());
        Assert.Equal(OwnerPrincipal(store), store.Reads[0].PrincipalId);
    }

    /// <summary>Unknown here, whether it aged out or belongs to another conversation: the store's tests tell those apart.</summary>
    [Theory]
    [InlineData(8UL)]
    [InlineData(99UL)]
    public async Task An_aroundEventId_the_conversation_does_not_hold_is_404_and_not_a_missing_conversation(ulong seq)
    {
        var store = new FakeConversationStore { NextSeq = 31, RetainedFloorSeq = 10 };
        for (ulong held = 8; held <= 30; held++) store.Events.Add(FakeConversationStore.Stored(held));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?aroundEventId={FakeConversationStore.Stored(seq).EventId}", token));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.EventNotFound);
    }

    [Theory]
    [InlineData("aroundEventId=01JEVENT000000000000000020&afterSeq=0")]
    [InlineData("aroundEventId=01JEVENT000000000000000020&beforeSeq=30")]
    [InlineData("aroundEventId=01JEVENT000000000000000020&aroundSeq=20")]
    [InlineData("aroundEventId=")]
    [InlineData("aroundEventId=20")]
    [InlineData("aroundEventId=01jevent000000000000000020")]
    [InlineData("aroundEventId=01JEVENT000000000000000020&aroundEventId=01JEVENT000000000000000021")]
    public async Task An_aroundEventId_with_a_cursor_or_that_is_no_event_id_is_refused(string query)
    {
        var store = new FakeConversationStore();
        store.Events.Add(FakeConversationStore.Stored(20));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/events?{query}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.InvalidCursor);
        Assert.Empty(store.Reads);
    }

    [Fact]
    public async Task AroundEventId_in_another_principals_conversation_is_a_conversation_not_found()
    {
        var store = new FakeConversationStore { OwnerPrincipalId = "p_somebody_else" };
        store.Events.Add(FakeConversationStore.Stored(20));
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?aroundEventId={FakeConversationStore.Stored(20).EventId}", token));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.ConversationNotFound);
    }

    // ── #833: search ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Search_asks_the_store_for_the_trimmed_query_and_answers_newest_first_with_snippets()
    {
        var store = new FakeConversationStore
        {
            SearchResult = new SearchConversationResult
            {
                Matches =
                [
                    new SearchMatch { Seq = 30, EventId = "e30", Kind = ConversationEventKind.TurnFinal, EmittedAt = DateTimeOffset.UnixEpoch, Text = "The logs are\nclean now." },
                    new SearchMatch { Seq = 12, EventId = "e12", Kind = ConversationEventKind.SubmissionText, EmittedAt = DateTimeOffset.UnixEpoch, Text = "check the LOGS" },
                ],
                HasMore = true,
            },
        };
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/search?q=%20logs%20&beforeSeq=31", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var asked = Assert.Single(store.Searches);
        Assert.Equal(("logs", 31UL, CommsLimits.SearchLimitDefault, OwnerPrincipal(store)), (asked.Query, asked.BeforeSeq!.Value, asked.Limit, asked.PrincipalId));
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var matches = body["matches"]!.AsArray();
        Assert.Equal([30L, 12L], matches.Select(m => m!["seq"]!.GetValue<long>()));
        Assert.Equal("The logs are clean now.", matches[0]!["snippet"]!.GetValue<string>());
        Assert.Equal("e12", matches[1]!["eventId"]!.GetValue<string>());
        Assert.Equal("turn.final", matches[0]!["kind"]!.GetValue<string>());
        Assert.True(body["hasMore"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("", ProtocolErrorCode.UnsupportedKind)]
    [InlineData("q=", ProtocolErrorCode.UnsupportedKind)]
    [InlineData("q=%20%20", ProtocolErrorCode.UnsupportedKind)]
    [InlineData("q=logs&limit=0", ProtocolErrorCode.UnsupportedKind)]
    [InlineData("q=logs&limit=101", ProtocolErrorCode.UnsupportedKind)]
    [InlineData("q=logs&limit=ten", ProtocolErrorCode.UnsupportedKind)]
    [InlineData("q=logs&beforeSeq=0", ProtocolErrorCode.InvalidCursor)]
    [InlineData("q=logs&beforeSeq=-3", ProtocolErrorCode.InvalidCursor)]
    public async Task A_search_without_a_query_or_with_a_bad_bound_is_refused_and_asks_nothing(string query, ProtocolErrorCode code)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/search?{query}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, code);
        Assert.Empty(store.Searches);
    }

    [Fact]
    public async Task A_query_over_the_bound_is_refused_not_shortened()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var tooLong = new string('a', CommsLimits.SearchQueryMaxLength + 1);
        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/search?q={tooLong}", token));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(store.Searches);

        var atBound = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/search?q={tooLong[1..]}", token));
        Assert.Equal(HttpStatusCode.OK, atBound.StatusCode);
    }

    [Fact]
    public async Task Searching_another_principals_conversation_is_not_found()
    {
        var store = new FakeConversationStore { OwnerPrincipalId = "p_somebody_else" };
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var theirs = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/search?q=logs", token));

        Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
        await AssertFixedBodyAsync(theirs, ProtocolErrorCode.ConversationNotFound);
    }

    [Theory]
    [InlineData("short text", "text", "short text")]
    [InlineData("line one\n\nline   two", "two", "line one line two")]
    public void A_snippet_is_the_text_around_the_match_on_one_line(string text, string query, string snippet) =>
        Assert.Equal(snippet, ConversationEndpoints.Snippet(text, query));

    [Fact]
    public void A_long_text_is_cut_around_the_match_with_an_ellipsis_and_never_through_a_character()
    {
        var text = new string('a', 100) + " needle " + new string('b', 200);
        var snippet = ConversationEndpoints.Snippet(text, "NEEDLE");
        Assert.StartsWith("…", snippet);
        Assert.EndsWith("…", snippet);
        Assert.Contains("needle", snippet);
        Assert.True(snippet.Length <= 40 + "needle".Length + 100 + 2);

        // 40 before the match falls on the second half of a surrogate pair: the cut moves to a whole
        // character, so the snippet starts with the emoji rather than half of it.
        var emoji = new string('a', 59) + "😀" + new string('a', 39) + "needle";
        Assert.True(char.IsLowSurrogate(emoji[100 - 40]));
        var cut = ConversationEndpoints.Snippet(emoji, "needle");
        Assert.StartsWith("…😀", cut);
    }

    private static string OwnerPrincipal(FakeConversationStore store) => store.OwnerPrincipalId;

    private sealed record Page(long[] Seqs, bool HasMore, ulong NextAfterSeq);

    private static async Task<Page> ReadPageAsync(NorthTestHost host, string token, FakeConversationStore store, string query)
    {
        var response = await host.Client.SendAsync(Get($"/v1/conversations/{store.ConversationId}/events?{query}", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return new Page(
            body["events"]!.AsArray().Select(e => e!["seq"]!.GetValue<long>()).ToArray(),
            body["hasMore"]!.GetValue<bool>(),
            body["nextAfterSeq"]!.GetValue<ulong>());
    }

    // ── AC5 and AC6 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Another_principals_conversation_is_not_found()
    {
        var store = new FakeConversationStore { OwnerPrincipalId = "p_somebody_else" };
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var theirs = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq=0", token));

        Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
        await AssertFixedBodyAsync(theirs, ProtocolErrorCode.ConversationNotFound);
    }

    [Fact]
    public async Task The_same_catch_up_request_twice_returns_byte_identical_bodies()
    {
        var store = new FakeConversationStore();
        store.Events.Add(FakeConversationStore.Stored(20));
        store.Events.Add(FakeConversationStore.Stored(21, ConversationEventKind.TurnFinal));

        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var first = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq=0", token));
        var second = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq=0", token));

        Assert.Equal(
            await first.Content.ReadAsStringAsync(),
            await second.Content.ReadAsStringAsync());
    }

    // ── AC7, AC7a, AC8 ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_submission_carrying_attachments_is_refused_and_creates_nothing()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new
            {
                protocol = ProtocolVersion.Current,
                type = "create",
                submissionId = "s_1",
                text = "hello",
                attachments = new[] { new { kind = "image" } },
            }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.UnsupportedAttachments);

        // "creates nothing" asserted on the store, not inferred from the status.
        Assert.Empty(store.Accepted);
    }

    [Theory]
    [InlineData("create", ConversationEventKind.SubmissionCreate)]
    [InlineData("steer", ConversationEventKind.SubmissionSteer)]
    public async Task The_submission_type_selects_the_command_kind(string type, string expectedKind)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type, submissionId = "s_1", text = "hello" }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(expectedKind, Assert.Single(store.Accepted).CommandKind);

        var body = await ReadAsync<SubmitAcceptedResponse>(response);
        Assert.Equal(store.NextSeq, body.AcceptedSeq);
    }

    // ── replies ──────────────────────────────────────────────────────────────

    private const string ReplyTargetId = "01JREPLYTARGET000000000001";

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task A_reply_to_an_old_or_unknown_runtime_is_refused_before_accepting(bool? supported)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);
        host.SignIn.ReplySupported = supported;
        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1", text = "fix it", replyToEventId = ReplyTargetId }));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(store.Accepted);
        Assert.Contains(host.SignIn.Asked, question => question.Fresh);
        var ordinary = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s_2", text = "a new message" }));
        Assert.Equal(HttpStatusCode.Created, ordinary.StatusCode);
        Assert.Null(Assert.Single(store.Accepted).ReplyToEventId);
    }

    /// <summary>
    /// A reply to a message of this conversation is accepted, the transcript entry is told what it
    /// answers, and the agent's command carries who wrote that message and how it starts — the
    /// agent has no way to turn an event id into words.
    /// </summary>
    [Fact]
    public async Task A_reply_to_a_message_of_the_conversation_is_accepted_and_quoted_to_the_agent()
    {
        var store = new FakeConversationStore();
        store.ReplyTargets[ReplyTargetId] = new ReplyTarget
        {
            Kind = ConversationEventKind.TurnFinal,
            Text = "The table has a fixed minimum width.",
        };
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1", text = "fix it", replyToEventId = ReplyTargetId }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var accepted = Assert.Single(store.Accepted);
        Assert.Equal(ReplyTargetId, accepted.ReplyToEventId);

        var payload = JsonNode.Parse(accepted.CommandPayloadJson)!["payload"]!;
        Assert.Equal(ReplyTargetId, payload["replyToEventId"]!.GetValue<string>());
        Assert.Equal("agent", payload["replyTo"]!["from"]!.GetValue<string>());
        Assert.Equal("The table has a fixed minimum width.", payload["replyTo"]!["text"]!.GetValue<string>());
        Assert.Null(payload["replyTo"]!["truncated"]);
    }

    /// <summary>The quote is the start of the message, never the whole of a long one, and says it was cut.</summary>
    [Fact]
    public async Task A_long_replied_to_message_is_quoted_from_its_start_and_marked_cut()
    {
        var store = new FakeConversationStore();
        store.ReplyTargets[ReplyTargetId] = new ReplyTarget
        {
            Kind = ConversationEventKind.SubmissionText,
            Text = new string('x', ProtocolLimits.MaxReplyQuoteChars + 50),
        };
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1", text = "and this", replyToEventId = ReplyTargetId }));

        var quote = JsonNode.Parse(Assert.Single(store.Accepted).CommandPayloadJson)!["payload"]!["replyTo"]!;
        Assert.Equal("user", quote["from"]!.GetValue<string>());
        Assert.Equal(ProtocolLimits.MaxReplyQuoteChars, quote["text"]!.GetValue<string>().Length);
        Assert.True(quote["truncated"]!.GetValue<bool>());
    }

    /// <summary>
    /// A reply to nothing this conversation holds is refused whole: unknown, malformed, and the
    /// store saying "not a message" all answer identically, and nothing is made durable.
    /// </summary>
    [Theory]
    [InlineData("01JNOSUCHEVENT000000000001")]
    [InlineData("not-a-ulid")]
    [InlineData("")]
    public async Task A_reply_to_nothing_is_refused_and_creates_nothing(string replyToEventId)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1", text = "fix it", replyToEventId }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.ReplyTargetNotFound);
        Assert.Empty(store.Accepted);
    }

    /// <summary>A message that answers nothing sends the agent the command it always did: no reply key at all.</summary>
    [Fact]
    public async Task A_message_that_answers_nothing_carries_no_reply_in_its_command()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1", text = "hello" }));

        var accepted = Assert.Single(store.Accepted);
        Assert.Null(accepted.ReplyToEventId);
        Assert.DoesNotContain("replyTo", accepted.CommandPayloadJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// #831. Dictated text is carried as <c>transcribed: true</c> on the transcript entry and on the
    /// agent's command; <c>false</c> and absent leave both exactly as a typed message's.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Only_dictated_text_is_marked_transcribed_on_the_entry_and_the_command(bool? transcribed)
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var body = new JsonObject
        {
            ["protocol"] = ProtocolVersion.Current, ["type"] = "create", ["submissionId"] = "s_1", ["text"] = "open the logs",
        };
        if (transcribed is not null) body["transcribed"] = transcribed;
        var response = await host.Client.SendAsync(Post($"/v1/conversations/{store.ConversationId}/submissions", token, body));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var accepted = Assert.Single(store.Accepted);
        var payload = JsonNode.Parse(accepted.CommandPayloadJson)!["payload"]!;
        if (transcribed == true)
        {
            Assert.True(accepted.Transcribed);
            Assert.True(payload["transcribed"]!.GetValue<bool>());
        }
        else
        {
            Assert.Null(accepted.Transcribed);
            Assert.DoesNotContain("transcribed", accepted.CommandPayloadJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Text_above_the_inbound_bound_is_refused_and_creates_nothing()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new
            {
                protocol = ProtocolVersion.Current,
                type = "create",
                submissionId = "s_1",
                text = new string('x', ProtocolLimits.MaxInboundTextBytes + 1),
            }));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.PayloadTooLarge);
        Assert.Empty(store.Accepted);
    }

    /// <summary>
    /// The bound is BYTES, so text that is short in characters and long in bytes is still refused.
    /// </summary>
    /// <remarks>
    /// A character count admits roughly four times the payload for text outside Basic Latin — which
    /// is most of the world's text, and exactly the input a limit like this exists to bound.
    /// </remarks>
    [Fact]
    public async Task The_inbound_bound_counts_bytes_rather_than_characters()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        // Three bytes each in UTF-8, so a third of the character budget is over the byte budget.
        var text = new string('世', (ProtocolLimits.MaxInboundTextBytes / 3) + 1);
        Assert.True(text.Length < ProtocolLimits.MaxInboundTextBytes);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new { protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1", text }));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task A_same_key_retry_mid_disposition_is_accepted_pending_with_no_accepted_seq()
    {
        var store = new FakeConversationStore { NextOutcome = AcceptOutcome.ReplayPending };
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new
            {
                protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1",
                idempotencyKey = "k-1", text = "hello",
            }));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        // No acceptedSeq — it is not yet known, and a null on the wire would be a number a client
        // could try to catch up from.
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("acceptedSeq", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_same_key_with_a_different_payload_is_a_conflict()
    {
        var store = new FakeConversationStore { NextOutcome = AcceptOutcome.Conflict };
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/submissions", token,
            new
            {
                protocol = ProtocolVersion.Current, type = "create", submissionId = "s_1",
                idempotencyKey = "k-1", text = "different",
            }));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.IdempotencyConflict);
    }

    // ── AC7b: cancel ─────────────────────────────────────────────────────────

    /// <summary>
    /// Cancel answers `200 { protocol, accepted: true }` and carries NO `hadRunningTask`.
    /// </summary>
    /// <remarks>
    /// Only the agent runtime knows whether a turn was running, and cancel is dispatched
    /// asynchronously through the command outbox — so a value here would be invented, and it would
    /// contradict the `control.ack` event that follows. Asserted on the raw bytes, because a field
    /// whose value happened to be right would still be a field a client could come to depend on.
    /// </remarks>
    [Fact]
    public async Task Cancel_is_accepted_and_carries_no_had_running_task()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}:cancel", token,
            new { protocol = ProtocolVersion.Current, scope = "current" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(
            FleetProtocolJson.Serialize(new CancelResponse()), raw);
        Assert.DoesNotContain("hadRunningTask", raw, StringComparison.OrdinalIgnoreCase);

        // And it really dispatched a cancel command rather than answering locally.
        Assert.Equal(ConversationEventKind.SubmissionCancel,
            Assert.Single(store.Accepted).CommandKind);
    }

    // ── cursor ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_cursor_advance_is_no_content_and_reaches_the_store()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/cursor", token,
            new
            {
                protocol = ProtocolVersion.Current, clientInstanceId = "inst_a1",
                deliveredSeq = 12, readSeq = 12,
            }));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var written = Assert.Single(store.Cursors);
        Assert.Equal("inst_a1", written.ClientInstanceId);
        Assert.Equal(12UL, written.DeliveredSeq);
    }

    /// <summary>A read cursor ahead of the delivered one is incoherent and is refused.</summary>
    [Fact]
    public async Task A_read_cursor_ahead_of_the_delivered_one_is_refused_and_writes_nothing()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(Post(
            $"/v1/conversations/{store.ConversationId}/cursor", token,
            new
            {
                protocol = ProtocolVersion.Current, clientInstanceId = "inst_a1",
                deliveredSeq = 10, readSeq = 11,
            }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.InvalidCursor);
        Assert.Empty(store.Cursors);
    }

    // ── authentication ───────────────────────────────────────────────────────

    /// <summary>Every conversation route refuses an absent credential.</summary>
    public static TheoryData<string, string> AuthenticatedRoutes() => new()
    {
        { "GET", "/v1/session" },
        { "GET", "/v1/conversations" },
        { "POST", "/v1/conversations" },
        { "GET", "/v1/conversations/c_1/events" },
        { "GET", "/v1/conversations/c_1/search?q=logs" },
        { "POST", "/v1/conversations/c_1/submissions" },
        { "POST", "/v1/conversations/c_1:cancel" },
        { "POST", "/v1/conversations/c_1/cursor" },
    };

    [Theory]
    [MemberData(nameof(AuthenticatedRoutes))]
    public async Task Every_conversation_route_refuses_an_absent_credential(string method, string path)
    {
        await using var host = await NorthTestHost.StartAsync(conversations: new FakeConversationStore());

        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = new StringContent(
                $$"""{"protocol":"{{ProtocolVersion.Current}}"}""", Encoding.UTF8, "application/json");
        }

        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertFixedBodyAsync(response, ProtocolErrorCode.Unauthorized);
    }

    /// <summary>
    /// A stream upgrade carrying the token in the query string is refused.
    /// </summary>
    /// <remarks>
    /// A token in a query string is a token in every intermediary's access log. There is no code
    /// path that reads one from there, and this is the assertion that keeps it that way.
    /// </remarks>
    [Fact]
    public async Task A_stream_upgrade_with_the_token_in_the_query_string_is_refused()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);
        var token = await AuthorizeAsync(host);

        var response = await host.Client.SendAsync(new HttpRequestMessage(
            HttpMethod.Get,
            $"/v1/conversations/{store.ConversationId}/stream?clientInstanceId=inst_a1&access_token={token}"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ── AC16a: budgets are per credential, not per address ───────────────────

    /// <summary>
    /// Two devices arriving from the same address have INDEPENDENT budgets on the conversation
    /// routes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every request in this test comes from the same in-process peer, which is the situation a
    /// household NAT, a corporate egress or a proxy that does not forward produces. Partitioning on
    /// the address there means one client's catch-up storm throttles the other's — and catch-up
    /// after a reconnect is exactly when a client issues a burst.
    /// </para>
    /// <para>
    /// Driven by actually exhausting a budget rather than by inspecting the partition key, because
    /// the key is an implementation detail and the independence is the contract.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Two_devices_at_one_address_do_not_share_a_conversation_budget()
    {
        var store = new FakeConversationStore();
        await using var host = await NorthTestHost.StartAsync(conversations: store);

        var first = await AuthorizeAsync(host);

        // A second device, for a second person so the request below reaches a 404 rather than the
        // first person's conversation.
        var (_, _, second) = await host.EnrolledDeviceAsync("p_second");

        // Spend the first device's whole window.
        HttpStatusCode last = HttpStatusCode.OK;
        for (var i = 0; i <= ConversationRateLimits.PermitsPerWindow; i++)
        {
            var response = await host.Client.SendAsync(
                Get($"/v1/conversations/{store.ConversationId}/events?afterSeq=0", first));
            last = response.StatusCode;
            if (last == HttpStatusCode.TooManyRequests) break;
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last);

        // The second device, from the same address, is unaffected.
        //
        // Asserted as "not throttled" rather than as `200`: the second device belongs to a second
        // person, and a second person reading the first's conversation is a `404` by design. What matters here is that the request reached
        // the handler at all, which is the thing a shared budget would have prevented.
        var other = await host.Client.SendAsync(
            Get($"/v1/conversations/{store.ConversationId}/events?afterSeq=0", second));

        Assert.NotEqual(HttpStatusCode.TooManyRequests, other.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static async Task<string> AuthorizeAsync(NorthTestHost host)
    {
        var (_, _, token) = await host.EnrolledDeviceAsync();
        return token;
    }

    private static HttpRequestMessage Post(string path, string token, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(
                FleetProtocolJson.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static HttpRequestMessage Get(string path, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return FleetProtocolJson.Deserialize<T>(json)
            ?? throw new InvalidOperationException($"could not read a {typeof(T).Name} from: {json}");
    }

    private static async Task AssertFixedBodyAsync(
        HttpResponseMessage response, ProtocolErrorCode code) =>
        Assert.Equal(
            FleetProtocolJson.Serialize(ErrorResponse.For(code)),
            await response.Content.ReadAsStringAsync());
}
