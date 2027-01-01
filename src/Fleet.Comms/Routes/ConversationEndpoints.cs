using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Fleet.Comms.Routes;

/// <summary>
/// The five conversation routes of docs/first-party-api.md §5, plus the stream, mapped on the
/// NORTH listener only when the conversation feature is configured.
/// </summary>
/// <remarks>
/// <para>
/// These are client-reachable, so everything they accept is treated as hostile: the principal is
/// always the one on the validated token and never a field in the body, a conversation belonging to
/// someone else is reported byte-identically to one that does not exist, and neither the cursor nor
/// the page limit is ever clamped.
/// </para>
/// <para>
/// <b>Not clamping is the load-bearing part.</b> A client that asked for 5000 events and silently
/// received 1000 would conclude it had the whole suffix; a cursor ahead of the server means client
/// corruption or a restored backup, and clamping it hands back partial history the client believes
/// is complete. Both are refused instead, which is the only version a client can detect.
/// </para>
/// </remarks>
public static class ConversationEndpoints
{
    /// <summary>The conversation routes. The north table is these plus <see cref="NorthEndpoints.Routes"/>.</summary>
    public static readonly IReadOnlyList<string> Routes =
    [
        "GET /v1/conversations",
        "POST /v1/conversations",
        "GET /v1/conversations/{id}/events",
        "GET /v1/conversations/{id}/search",
        "POST /v1/conversations/{id}/submissions",
        "POST /v1/conversations/{id}:cancel",
        "POST /v1/conversations/{id}/cursor",
        "GET /v1/conversations/{id}/stream",
    ];

    /// <summary>
    /// The one route attachments add to THIS class's table. The two byte-moving routes live in
    /// <see cref="AttachmentEndpoints"/>, because they are the pair whose credentials must stay
    /// textually apart.
    /// </summary>
    public static readonly IReadOnlyList<string> AttachmentRoutes =
    [
        "POST /v1/conversations/{id}/attachments",
    ];

    /// <summary>The channel every client conversation belongs to. Fixed; there is no fan-out.</summary>
    public const string ClientChannelId = "client";

    /// <param name="attachmentsEnabled">
    /// Whether an attachment root is configured. False leaves the three attachment routes unmapped.
    /// </param>
    public static IEndpointRouteBuilder MapConversationApi(
        this IEndpointRouteBuilder app, bool attachmentsEnabled = false)
    {
        // The conversation limiter. Authenticated routes partition on the caller's
        // credential rather than its address, so two devices behind one forwarded address cannot
        // exhaust each other's budget (§12).
        app.MapGet("/v1/conversations", ListAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        app.MapPost("/v1/conversations", OpenAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        app.MapGet("/v1/conversations/{id}/events", CatchUpAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        app.MapGet("/v1/conversations/{id}/search", SearchAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        app.MapPost("/v1/conversations/{id}/submissions", SubmitAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        // `:cancel` is a literal suffix on the id segment, matching §5 and the existing
        // `:revoke` route.
        app.MapPost("/v1/conversations/{id}:cancel", CancelAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        app.MapPost("/v1/conversations/{id}/cursor", CursorAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        app.MapGet("/v1/conversations/{id}/stream", StreamEndpoint.HandleAsync)
            .RequireRateLimiting(ConversationRateLimits.PolicyName);

        // Attachments are a SEPARATE opt-in from conversations (#308). Without an attachment root
        // these three routes are not mapped at all, so every attachment path is a 404 from the router
        // rather than a handler that decided to refuse — and a non-empty `attachments` array on a
        // submission is refused exactly as it was before this change (AC-27).
        if (attachmentsEnabled)
        {
            app.MapPost("/v1/conversations/{id}/attachments", ReserveAttachmentAsync)
                .RequireRateLimiting(ConversationRateLimits.PolicyName);

            app.MapAttachmentApi();
        }

        app.MapRoomApi();
        app.MapReactionApi();
        app.MapMessageDeletionApi();
        app.MapForwardApi();
        app.MapAvatarProxy();
        return app;
    }

    // ── open ─────────────────────────────────────────────────────────────────

    private static async Task<IResult> OpenAsync(
        HttpContext http, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        var body = await NorthEndpoints.ReadBodyAsync<OpenConversationBody>(http, ct);
        if (body is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);

        if (!IsValidIdentifier(body.ExternalRef))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (body.ClientInstanceId is not null && !IsValidIdentifier(body.ClientInstanceId))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        // The shape every part of the path agrees on: a routing key, a queue segment and a token
        // subject (#530 D9).
        if (!JournalTokens.IsValidSubject(body.Agent))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        // A conversation is opened only with an agent that accepts chat NOW and that the caller is
        // allowed to access. Asked of the orchestrator, which owns both switches.
        if (!caller.CanAccessAgent(body.Agent))
            return Error(ProtocolErrorCode.AgentUnavailable, StatusCodes.Status409Conflict);

        var answer = await NorthEndpoints.CheckAsync(http, signIn, body.Agent, ct);
        if (answer?.Caller is null) return Unauthorized();
        if (!answer.Caller.CanAccessAgent(body.Agent) || answer.AgentChatEnabled != true)
            return Error(ProtocolErrorCode.AgentUnavailable, StatusCodes.Status409Conflict);

        return await GuardAsync(async () =>
        {
            var result = await store.OpenConversationAsync(new OpenConversationRequest
            {
                ChannelId = ClientChannelId,
                ExternalRef = body.ExternalRef!,

                // From the credential, never from the request — a caller-supplied principal on an
                // authenticated route is an authorization bypass wearing a field name.
                PrincipalId = caller.PrincipalId,
                AgentName = body.Agent!,
                ClientInstanceId = body.ClientInstanceId,
            }, ct);

            return Json(new OpenConversationResponse
            {
                ConversationId = result.ConversationId,
                Agent = body.Agent!,
                NextSeq = result.NextSeq,
                RetainedFloorSeq = result.RetainedFloorSeq,
            }, StatusCodes.Status200OK);
        });
    }

    // ── list ─────────────────────────────────────────────────────────────────

    /// <summary>How many conversations one list returns. A person has one per agent in practice.</summary>
    public const int ListLimit = 200;

    private static async Task<IResult> ListAsync(
        HttpContext http, ISignInCheck signIn, IConversationStore store, AvatarClient avatars, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        return await GuardAsync(async () =>
        {
            // The caller's own, by the principal on the credential. A conversation from before
            // conversations named their agent is not listed: nothing can route it.
            var rows = await store.ListConversationsAsync(ClientChannelId, caller.PrincipalId, ListLimit, ct);
            var versions = rows.Any(row => row.Room is not null) ? await avatars.VersionsAsync(ct) : AvatarVersions.None;

            return Json(new ConversationListResponse
            {
                Conversations = rows.Where(row => CanUse(caller, row)).Select(row => ToListItem(row, versions)).ToList(),
            }, StatusCodes.Status200OK);
        });
    }

    internal static ConversationListItem ToListItem(ConversationSummary row, AvatarVersions versions) => new()
    {
        ConversationId = row.ConversationId,
        Agent = row.AgentName,
        ExternalRef = row.ExternalRef,
        NextSeq = row.NextSeq,
        RetainedFloorSeq = row.RetainedFloorSeq,
        LastActivityAt = row.LastActivityAt,
        LastMessage = row.LastMessage is { } last
            ? new ConversationListLastMessage
            {
                From = last.FromUser ? "user" : "agent",
                Text = last.Text,
                Truncated = last.Truncated ? true : null,
            }
            : null,
        Kind = row.Room is null ? null : "room",
        Title = row.Room?.Title,
        Agents = row.Room?.Agents,
        Members = row.Room?.Members,
        Muted = row.Room?.Muted,
        Participants = AvatarProxyEndpoints.Participants(row.Room, versions),
    };

    /// <summary>
    /// Whether the caller may use a conversation the store found for them. Being in a room is all it
    /// takes there (#877); in a direct conversation they must still be allowed its agent.
    /// </summary>
    internal static bool CanUse(AuthenticatedPrincipal caller, ConversationSummary conversation) =>
        conversation.Room is not null || caller.CanAccessAgent(conversation.AgentName);

    /// <summary>
    /// No refusal when the caller may send to conversation <paramref name="id"/>; otherwise the
    /// answer to give instead. The room comes with it when that is what the conversation is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every route that leads to a command asks this BEFORE it writes (#530 MUST NOT 5). The
    /// conversation must be the caller's — someone else's is the same not-found as none — and its
    /// agent must accept chat now, which the orchestrator answers. A room (#877) asks only that the
    /// caller is in it: people talk there whatever its agents are doing.
    /// </para>
    /// <para>
    /// Called inside <see cref="GuardAsync"/>, so a store failure is the usual 503; a sign-in check
    /// that could not be answered passes through it to the north edge.
    /// </para>
    /// </remarks>
    internal static async Task<(IResult? Refusal, RoomInfo? Room)> RefuseUnlessChatAsync(
        HttpContext http, ISignInCheck signIn, IConversationStore store, string id,
        AuthenticatedPrincipal caller, CancellationToken ct, bool requiresReply = false)
    {
        var conversation = await store.FindConversationAsync(id, caller.PrincipalId, ct);
        if (conversation?.Room is { } room) return (null, room);
        if (conversation is null || !caller.CanAccessAgent(conversation.AgentName))
            return (Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound), null);

        return (await RefuseUnlessAgentChatAsync(http, signIn, conversation.AgentName, caller, ct, requiresReply), null);
    }

    internal static async Task<IResult?> RefuseUnlessAgentChatAsync(
        HttpContext http, ISignInCheck signIn, string agent, AuthenticatedPrincipal caller,
        CancellationToken ct, bool requiresReply = false)
    {
        var answer = await NorthEndpoints.CheckAsync(http, signIn, agent, ct, fresh: requiresReply);

        // The same credential, asked again with the agent: it may have been revoked in between.
        if (answer?.Caller is null
            || !string.Equals(answer.Caller.PrincipalId, caller.PrincipalId, StringComparison.Ordinal))
            return Unauthorized();

        if (!answer.Caller.CanAccessAgent(agent))
            return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);

        if (answer.AgentChatEnabled != true)
            return Error(ProtocolErrorCode.AgentUnavailable, StatusCodes.Status409Conflict);
        return requiresReply && answer.AgentReplySupported != true
            ? Error(ProtocolErrorCode.ReplyUnavailable, StatusCodes.Status409Conflict)
            : null;
    }

    // ── catch-up ─────────────────────────────────────────────────────────────

    private static async Task<IResult> CatchUpAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        // Parsed from the raw string rather than bound, so a negative or non-integral value is a
        // client error here instead of a model-binding 400 with an empty body — and, more to the
        // point, so it is rejected BEFORE anything compares it against an unsigned column.
        if (!TryParseCursor(http.Request.Query["afterSeq"], out var afterSeq))
            return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);

        // Backwards (#832): the newest page below beforeSeq, for opening a long conversation at its
        // end and paging up. One direction per request — both cursors at once is a client error,
        // and so is a beforeSeq that names nothing (0, negative, not an integer).
        ulong? beforeSeq = null;
        if (http.Request.Query.ContainsKey("beforeSeq"))
        {
            if (http.Request.Query.ContainsKey("afterSeq")
                || !TryParseCursor(http.Request.Query["beforeSeq"], out var before) || before < 1)
                return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);
            beforeSeq = before;
        }

        // A window around one seq (#833), for jumping to an old message. Exclusive with both.
        ulong? aroundSeq = null;
        if (http.Request.Query.ContainsKey("aroundSeq"))
        {
            if (http.Request.Query.ContainsKey("afterSeq") || http.Request.Query.ContainsKey("beforeSeq")
                || !TryParseCursor(http.Request.Query["aroundSeq"], out var around) || around < 1)
                return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);
            aroundSeq = around;
        }

        // The same window around one event (#978), for a link to a message. Exclusive with all three.
        string? aroundEventId = null;
        if (http.Request.Query.ContainsKey("aroundEventId"))
        {
            aroundEventId = http.Request.Query["aroundEventId"];
            if (http.Request.Query.ContainsKey("afterSeq") || http.Request.Query.ContainsKey("beforeSeq")
                || http.Request.Query.ContainsKey("aroundSeq") || !AttachmentStore.IsSafeId(aroundEventId))
                return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);
        }
        var isWindow = aroundSeq is not null || aroundEventId is not null;

        if (!TryParseLimit(http.Request.Query["limit"], out var limit))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        return await GuardAsync(async () =>
        {
            if (!caller.IsOwner)
            {
                var conversation = await store.FindConversationAsync(id, caller.PrincipalId, ct);
                if (conversation is null || !CanUse(caller, conversation))
                    return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);
            }

            var result = await store.ReadAsync(new ReadConversationRequest
            {
                ConversationId = id,
                AfterSeq = afterSeq,
                BeforeSeq = beforeSeq,
                AroundSeq = aroundSeq,
                AroundEventId = aroundEventId,
                Limit = limit,
                PrincipalId = caller.PrincipalId,
            }, ct);

            return Json(new CatchUpResponse
            {
                Gap = result.Gap,
                Events = result.Events.Select(e => ToEnvelope(e, caller.PrincipalId, id)).ToList(),
                NextAfterSeq = result.NextAfterSeq,
                HasMore = result.HasMore,
                HasOlder = isWindow ? result.HasOlder : null,
                HasNewer = isWindow ? result.HasNewer : null,
                Reactions = result.Reactions ?? new Dictionary<string, IReadOnlyList<MessageReaction>>(),
                ReactionsAsOfSeq = result.NextSeq - 1,
            }, StatusCodes.Status200OK);
        });
    }

    // ── search (#833) ────────────────────────────────────────────────────────

    /// <summary>
    /// The caller's own conversation, searched: messages whose text contains <c>q</c>, newest first.
    /// </summary>
    /// <remarks>
    /// A query that is empty after trimming, or longer than <see cref="CommsLimits.SearchQueryMaxLength"/>,
    /// is refused rather than shortened; so is a <c>limit</c> outside 1 to
    /// <see cref="CommsLimits.SearchLimitMax"/>. The query is matched literally — <c>%</c> and
    /// <c>_</c> are characters, not wildcards — and appears in no log line.
    /// </remarks>
    private static async Task<IResult> SearchAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        var query = ((string?)http.Request.Query["q"])?.Trim() ?? string.Empty;
        if (query.Length == 0 || query.Length > CommsLimits.SearchQueryMaxLength)
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        ulong? beforeSeq = null;
        if (http.Request.Query.ContainsKey("beforeSeq"))
        {
            if (!TryParseCursor(http.Request.Query["beforeSeq"], out var before) || before < 1)
                return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);
            beforeSeq = before;
        }

        var limit = CommsLimits.SearchLimitDefault;
        var rawLimit = (string?)http.Request.Query["limit"];
        if (!string.IsNullOrEmpty(rawLimit)
            && (!int.TryParse(rawLimit, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out limit)
                || limit < 1 || limit > CommsLimits.SearchLimitMax))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        return await GuardAsync(async () =>
        {
            if (!caller.IsOwner)
            {
                var conversation = await store.FindConversationAsync(id, caller.PrincipalId, ct);
                if (conversation is null || !CanUse(caller, conversation))
                    return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);
            }

            var result = await store.SearchAsync(new SearchConversationRequest
            {
                ConversationId = id,
                PrincipalId = caller.PrincipalId,
                Query = query,
                BeforeSeq = beforeSeq,
                Limit = limit,
            }, ct);

            return Json(new SearchResponse
            {
                Matches = result.Matches.Select(m => new SearchMatchBody
                {
                    Seq = m.Seq, EventId = m.EventId, Kind = m.Kind, EmittedAt = m.EmittedAt,
                    Snippet = Snippet(m.Text, query), Actor = m.Actor,
                }).ToList(),
                HasMore = result.HasMore,
            }, StatusCodes.Status200OK);
        });
    }

    /// <summary>
    /// The words around the first match: some before, more after, on one line, with an ellipsis
    /// where it was cut, and never through a character.
    /// </summary>
    internal static string Snippet(string text, string query)
    {
        const int Before = 40, After = 100;
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var at = Math.Max(0, flat.IndexOf(query, StringComparison.OrdinalIgnoreCase));
        var start = Math.Max(0, at - Before);
        if (start > 0) start = Fleet.Shared.TextTruncation.SafeCutIndex(flat, start);
        var end = Math.Min(flat.Length, at + query.Length + After);
        if (end < flat.Length) end = Fleet.Shared.TextTruncation.SafeCutIndex(flat, end);
        return (start > 0 ? "…" : "") + flat[start..end] + (end < flat.Length ? "…" : "");
    }

    /// <summary>
    /// Rebuild the protocol envelope from a stored row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Shared with the stream, and that sharing is the point: an event delivered over the socket has
    /// to be byte-identical to the same event returned by catch-up, and two construction sites is
    /// how that stops being true.
    /// </para>
    /// <para>
    /// <c>TurnId</c> is absent because <c>conversation_events</c> does not carry one — events are
    /// keyed to an attempt, not a turn. <c>Attempt</c> is 1 because this slice never produces a
    /// second attempt for one submission: nothing is ever automatically re-run.
    /// </para>
    /// </remarks>
    internal static ConversationEvent ToEnvelope(
        StoredEvent stored, string principalId, string conversationId) =>
        new()
        {
            Protocol = ProtocolVersion.Current,
            EventId = stored.EventId,
            Seq = (long)stored.Seq,
            EmittedAt = stored.EmittedAt,
            Kind = stored.Kind,
            Identity = new ConversationIdentity
            {
                PrincipalId = principalId,
                Role = PrincipalRole.Owner,
                ChannelId = ClientChannelId,
                ConversationId = conversationId,
                SubmissionId = stored.SubmissionId ?? string.Empty,
                Attempt = 1,
            },
            Payload = stored.PayloadJson is null ? null : JsonNode.Parse(stored.PayloadJson),
            Actor = stored.Actor,
        };

    // ── submit ───────────────────────────────────────────────────────────────

    private static async Task<IResult> SubmitAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store,
        IOptions<CommsOptions> options, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        var body = await NorthEndpoints.ReadBodyAsync<SubmitBody>(http, ct);
        if (body is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);

        // An explicit `[]` means the same thing omitting the key means, so it takes the text-only
        // path rather than being an error (#308 AC-26).
        var attachmentIds = new List<string>();

        if (body.Attachments is { Count: > 0 } references)
        {
            // Refused explicitly rather than ignored, exactly as before #308 when the feature did not
            // exist at all. A silently dropped attachment array is a client that believes it sent
            // something the agent will never see.
            if (!options.Value.AttachmentsEnabled)
                return Error(ProtocolErrorCode.UnsupportedAttachments, StatusCodes.Status400BadRequest);

            if (references.Count > ProtocolLimits.MaxAttachmentsPerSubmission)
                return Error(ProtocolErrorCode.AttachmentLimit, StatusCodes.Status400BadRequest);

            foreach (var reference in references)
            {
                // A ULID, and nothing else. This is the value that reaches an `IN` list and,
                // downstream, a filesystem path.
                if (!AttachmentStore.IsSafeId(reference.AttachmentId))
                    return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status400BadRequest);

                attachmentIds.Add(reference.AttachmentId!);
            }

            // A list naming the same id twice is MALFORMED, not a missing attachment — so it is
            // refused here, before the transaction, rather than reaching the store and being read as
            // a shortfall. The store compares against the distinct count as defence in depth.
            if (attachmentIds.Distinct(StringComparer.Ordinal).Count() != attachmentIds.Count)
                return Error(ProtocolErrorCode.AttachmentLimit, StatusCodes.Status400BadRequest);
        }

        var kind = body.Type switch
        {
            "create" => ConversationEventKind.SubmissionCreate,
            "steer" => ConversationEventKind.SubmissionSteer,
            _ => null,
        };

        if (kind is null || !IsValidIdentifier(body.SubmissionId) || body.Text is null)
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (body.IdempotencyKey is not null && !IsValidIdentifier(body.IdempotencyKey))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        // An event id is a ULID and nothing else. Anything that is not one cannot name a message,
        // and is answered exactly as an id that names none.
        if (body.ReplyToEventId is not null && !AttachmentStore.IsSafeId(body.ReplyToEventId))
            return Error(ProtocolErrorCode.ReplyTargetNotFound, StatusCodes.Status400BadRequest);

        // Measured in BYTES, not characters: the bound is a wire bound, and a character count would
        // admit roughly four times the payload for text outside the Basic Latin block.
        if (System.Text.Encoding.UTF8.GetByteCount(body.Text) > ProtocolLimits.MaxInboundTextBytes)
            return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);

        return await GuardAsync(async () =>
        {
            var (refusal, room) = await RefuseUnlessChatAsync(
                http, signIn, store, id, caller, ct, requiresReply: body.ReplyToEventId is not null);
            if (refusal is not null) return refusal;
            if (room is not null) return await SubmitToRoomAsync(http, id, caller, store, body, kind, attachmentIds, ct);

            // A reply is confirmed before anything is made durable, and refused whole when what
            // it answers cannot be found: a message the agent reads without knowing what it
            // answers is a different message. The conversation is the caller's own by now, and
            // the lookup is by conversation, so another conversation's event id reads as unknown.
            ReplyTarget? replyTarget = null;
            if (body.ReplyToEventId is { } replyTo)
            {
                replyTarget = await store.FindReplyTargetAsync(id, replyTo, ct);
                if (replyTarget is null)
                    return Error(ProtocolErrorCode.ReplyTargetNotFound, StatusCodes.Status400BadRequest);
            }

            // Dictated text (#831). Only true travels: false and absent are one answer, so a typed
            // message's transcript entry and command are the ones they always were.
            bool? transcribed = body.Transcribed == true ? true : null;

            // Made here so the command can name the message to the agent (#878).
            var eventId = Ulid.NewUlid();

            var result = await store.AcceptSubmissionAsync(new AcceptSubmissionRequest
            {
                ConversationId = id,
                ExternalSubmissionId = body.SubmissionId!,
                // The ordered attachment ids are part of the fingerprint (#308 D2). Without them the
                // same key with a DIFFERENT photo replays the first submission's result and the
                // client believes the second image was delivered.
                PayloadFingerprint = PayloadFingerprint.Compute(
                    body.Text, body.ReplyToEventId, id, attachmentIds),
                IdempotencyKey = body.IdempotencyKey,
                CommandKind = kind,
                CommandPayloadJson = CommandPayload(
                    kind, caller, id, body.SubmissionId!, body.IdempotencyKey, body.Text,
                    body.ReplyToEventId, attachmentIds, replyTarget, transcribed, eventId),
                AttachmentIds = attachmentIds.Count > 0 ? attachmentIds : null,

                // #305. Every refusal above returns before this point, so a submission that is not
                // durable has no transcript entry — an over-cap 413, an idempotency 409 and a
                // malformed 400 all leave the conversation exactly as they found it.
                TranscriptText = body.Text,
                TranscriptEventId = eventId,
                ReplyToEventId = body.ReplyToEventId,
                Transcribed = transcribed,
            }, ct);

            return SubmitAnswer(result, body.SubmissionId!);
        });
    }

    internal static IResult SubmitAnswer(AcceptSubmissionResult result, string submissionId) =>
        result.Outcome switch
        {
            AcceptOutcome.Conflict => Error(
                ProtocolErrorCode.IdempotencyConflict, StatusCodes.Status409Conflict),

            AcceptOutcome.ReplyTargetNotFound => Error(
                ProtocolErrorCode.ReplyTargetNotFound, StatusCodes.Status400BadRequest),

            AcceptOutcome.ReplayPending => Json(new SubmitPendingResponse
            {
                SubmissionId = result.ExternalSubmissionId ?? submissionId,
            }, StatusCodes.Status202Accepted),

            // Accepted and Replay answer identically, which is what makes a replay
            // byte-identical to the response it replays.
            _ => Json(new SubmitAcceptedResponse
            {
                SubmissionId = result.ExternalSubmissionId ?? submissionId,
                AcceptedSeq = result.AcceptedSeq!.Value,
            }, StatusCodes.Status201Created),
        };

    /// <summary>
    /// A message to a room (#877). The store decides which agents it is for, inside the transaction
    /// that writes it, and everyone else in the room is told.
    /// </summary>
    private static async Task<IResult> SubmitToRoomAsync(
        HttpContext http, string id, AuthenticatedPrincipal caller, IConversationStore store, SubmitBody body,
        string kind, IReadOnlyList<string> attachmentIds, CancellationToken ct)
    {
        var author = new EventActor(EventActor.User, caller.PrincipalId, NameOf(caller));
        bool? transcribed = body.Transcribed == true ? true : null;

        var result = await store.AcceptRoomMessageAsync(new AcceptRoomMessageRequest
        {
            RoomId = id,
            Author = author,
            ExternalSubmissionId = body.SubmissionId!,
            IdempotencyKey = body.IdempotencyKey,
            PayloadFingerprint = PayloadFingerprint.Compute(body.Text!, body.ReplyToEventId, id, attachmentIds),
            Text = body.Text!,
            ReplyToEventId = body.ReplyToEventId,
            Transcribed = transcribed,
            AttachmentIds = attachmentIds.Count > 0 ? attachmentIds : null,
            CommandKind = kind,
            CommandPayloadJson = dispatch => CommandPayload(
                kind, caller, id, dispatch.SubmissionId, idempotencyKey: null, body.Text!,
                body.ReplyToEventId, attachmentIds, dispatch.ReplyTo, transcribed, dispatch.EventId, dispatch),
        }, ct);

        if (result.Outcome == AcceptOutcome.Accepted)
            await RoomNotices.NotifyAsync(
                http.RequestServices.GetService<IChatReplyNotifier>(), store,
                http.RequestServices.GetRequiredService<ILoggerFactory>(),
                id, result.AcceptedSeq!.Value, author, proactive: false, ct);

        return SubmitAnswer(result, body.SubmissionId!);
    }

    /// <summary>What others in a room are shown for a person: their name, or their id when they have none.</summary>
    internal static string NameOf(AuthenticatedPrincipal caller)
    {
        const int Max = 128; // conversation_events.actor_name
        var name = string.IsNullOrWhiteSpace(caller.DisplayName) ? caller.PrincipalId : caller.DisplayName.Trim();
        return name.Length <= Max ? name : name[..Fleet.Shared.TextTruncation.SafeCutIndex(name, Max)];
    }

    // ── reserve an attachment ────────────────────────────────────────────────

    /// <summary>
    /// Reserve a slot and issue the one-time upload capability (#308 D2).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Reserve-then-PUT rather than multipart on the submission</b>, for three reasons that all
    /// point the same way: a failed 8 MiB upload must not cost the text, a retry must not re-send it,
    /// and the submission body stays small JSON so the idempotency fingerprint keeps covering the
    /// whole payload cheaply rather than hashing megabytes. It also lets the client show upload
    /// progress separately from send, which is the difference between a usable and an unusable phone
    /// UI.
    /// </para>
    /// <para>
    /// ⚠️ The capability's plaintext is generated here and returned once. Only its SHA-256 is stored,
    /// so nothing — not this process, not the database, not a log — can produce it again.
    /// </para>
    /// </remarks>
    private static async Task<IResult> ReserveAttachmentAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store,
        ILoggerFactory loggers, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        var body = await NorthEndpoints.ReadBodyAsync<ReserveAttachmentBody>(http, ct);
        if (body is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);

        // An image (the default) or any other file. Nothing else is a kind.
        var isFile = string.Equals(body.Kind, AttachmentFiles.FileKind, StringComparison.Ordinal);

        // An image must say which of the four types it is, because that is checked against its
        // bytes. A file's declared type is not needed and is never used: see AttachmentFiles.
        if ((body.ContentType is null && !isFile) || body.ByteSize is null || body.Sha256 is null)
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        // 64 lowercase hex, checked here so a malformed digest is a client error rather than an
        // ArgumentException the store throws and the guard reports as 503.
        if (!IsLowerHexDigest(body.Sha256))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        // `image` (or nothing, which a client from before files existed sends) and `file`. Any other
        // word is refused with the same code an unaccepted image type gets.
        if (body.Kind is not (null or "image") && !isFile)
            return Error(ProtocolErrorCode.UnsupportedMediaType, StatusCodes.Status415UnsupportedMediaType);

        // 32 CSPRNG bytes, base64url. The one moment this value exists outside the client.
        var uploadToken = Base64UrlSecret();

        return await GuardAsync(async () =>
        {
            // An attachment is only ever sent in a submission, so it is refused on the same terms.
            var (refusal, _) = await RefuseUnlessChatAsync(http, signIn, store, id, caller, ct);
            if (refusal is not null) return refusal;

            var result = await store.ReserveAttachmentAsync(new ReserveAttachmentRequest
            {
                ConversationId = id,

                // Derived from the device record, never from the body — the same rule every other
                // authenticated route here follows.
                PrincipalId = caller.PrincipalId,
                Kind = isFile ? AttachmentKind.Other : AttachmentKind.Image,

                // A file's declared type goes no further than this line.
                ContentType = isFile ? AttachmentFiles.GenericContentType : body.ContentType!,
                ByteSize = body.ByteSize.Value,
                Sha256 = body.Sha256.ToLowerInvariant(),
                FileName = body.FileName,
                UploadTokenSha256 = Convert.ToHexStringLower(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(uploadToken))),
            }, ct);

            switch (result.Outcome)
            {
                case ReserveOutcome.TooLarge:
                    Count("too_large");
                    return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);

                case ReserveOutcome.UnsupportedType:
                    Count("unsupported_type");
                    return Error(
                        ProtocolErrorCode.UnsupportedMediaType,
                        StatusCodes.Status415UnsupportedMediaType);

                case ReserveOutcome.QuotaExceeded:
                    Count(result.DeploymentCap ? "quota_deployment" : "quota_conversation");

                    if (result.DeploymentCap)
                    {
                        // The one refusal here that is an OPERATOR condition rather than a client
                        // one: the volume is filling and nobody has noticed. Same status to the
                        // client, a warning and a distinct counter to whoever runs this.
                        loggers.CreateLogger(typeof(ConversationEndpoints)).LogWarning(
                            "attachment reservation refused: the per-deployment live-byte cap is "
                            + "reached. Attachment storage needs an operator.");
                    }

                    return Error(ProtocolErrorCode.AttachmentLimit, StatusCodes.Status409Conflict);

                default:
                    return Json(new ReserveAttachmentResponse
                    {
                        AttachmentId = result.AttachmentId!,
                        UploadUrl = AttachmentEndpoints.UploadUrlFor(result.AttachmentId!),
                        UploadToken = uploadToken,
                        ExpiresAt = result.ExpiresAt!.Value,
                        MaxBytes = ProtocolLimits.MaxAttachmentBytes,
                    }, StatusCodes.Status201Created);
            }
        });

        static void Count(string result) => ConversationMetrics.AttachmentReserve.Add(
            1, new KeyValuePair<string, object?>("result", result));
    }

    /// <summary>32 CSPRNG bytes, base64url, unpadded. Never derived from anything.</summary>
    private static string Base64UrlSecret() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool IsLowerHexDigest(string value) =>
        value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // ── cancel ───────────────────────────────────────────────────────────────

    private static async Task<IResult> CancelAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        var body = await NorthEndpoints.ReadBodyAsync<CancelBody>(http, ct);
        if (body is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);

        var scope = body.Scope is "current" or "all" ? body.Scope : null;
        if (scope is null
            || (body.Agent is not null && !JournalTokens.IsValidSubject(body.Agent))
            || (body.TargetSubmissionId is not null && !IsValidIdentifier(body.TargetSubmissionId)))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        return await GuardAsync(async () =>
        {
            // A cancel is a submission like any other: it goes through TX1a so the command reaches
            // the agent through the same outbox, in the same transaction, with the same durability.
            // Its own identifier is derived rather than client-supplied, because a client does not
            // name a cancel.
            //
            // It carries NO TranscriptText (#305): a cancel is a control action, not something the
            // user said, and an entry for it would put a button press into the transcript.
            var (refusal, room) = await RefuseUnlessChatAsync(http, signIn, store, id, caller, ct);
            if (refusal is not null) return refusal;

            if (room is not null)
            {
                // The store finds what the caller may stop and queues one cancel per agent working
                // on it. Nothing to stop queues nothing, and is the same answer.
                await store.CancelRoomTurnsAsync(new CancelRoomTurnsRequest
                {
                    RoomId = id,
                    PrincipalId = caller.PrincipalId,
                    IsOwner = caller.IsOwner,
                    AgentName = body.Agent,
                    TargetSubmissionId = body.TargetSubmissionId,
                    PayloadFingerprint = PayloadFingerprint.Compute(scope, null, id),
                    CommandPayloadJson = cancel => CancelPayload(caller, id, cancel.SubmissionId, scope, room, cancel),
                }, ct);
                return Json(new CancelResponse(), StatusCodes.Status200OK);
            }

            var submissionId = Ulid.NewUlid();

            await store.AcceptSubmissionAsync(new AcceptSubmissionRequest
            {
                ConversationId = id,
                ExternalSubmissionId = submissionId,
                PayloadFingerprint = PayloadFingerprint.Compute(scope, null, id),
                CommandKind = ConversationEventKind.SubmissionCancel,
                CommandPayloadJson = CancelPayload(caller, id, submissionId, scope),
            }, ct);

            // Accepted, and nothing more. `hadRunningTask` is knowable only by the agent runtime and
            // arrives later as a `control.ack` event over the stream and catch-up.
            return Json(new CancelResponse(), StatusCodes.Status200OK);
        });
    }

    // ── cursor ───────────────────────────────────────────────────────────────

    private static async Task<IResult> CursorAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Unauthorized();

        var body = await NorthEndpoints.ReadBodyAsync<CursorBody>(http, ct);
        if (body is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);

        if (!IsValidIdentifier(body.ClientInstanceId) || body.DeliveredSeq is null)
            return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);

        // A read cursor ahead of the delivered one is incoherent — a client cannot have read an
        // event it was never handed — so it is refused rather than reconciled.
        if (body.ReadSeq is { } read && read > body.DeliveredSeq)
            return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);

        return await GuardAsync(async () =>
        {
            if (!caller.IsOwner)
            {
                var conversation = await store.FindConversationAsync(id, caller.PrincipalId, ct);
                if (conversation is null || !CanUse(caller, conversation))
                    return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);
            }

            // The principal is checked before the write, so a cursor cannot be advanced on someone
            // else's conversation — and the refusal is the same not-found every other cross-principal
            // read produces.
            await store.ReadAsync(new ReadConversationRequest
            {
                ConversationId = id,
                AfterSeq = 0,
                Limit = 1,
                PrincipalId = caller.PrincipalId,
            }, ct);

            await store.AckCursorAsync(new AckCursorRequest
            {
                ClientInstanceId = body.ClientInstanceId!,
                ConversationId = id,
                DeliveredSeq = body.DeliveredSeq.Value,
                ReadSeq = body.ReadSeq,
            }, ct);

            return Results.StatusCode(StatusCodes.Status204NoContent);
        });
    }

    // ── shared ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Translate the store's refusals into the documented statuses, and everything else into `503`.
    /// </summary>
    /// <remarks>
    /// <para>
    /// `503`, not `500`. §5.2 reserves `500` for a fault inside this boundary; a database that is
    /// unreachable, out of disk or mid-failover is a dependency failure, and telling a client "the
    /// server is broken, report this" over a transient outage is the wrong instruction.
    /// </para>
    /// <para>
    /// The body is the fixed constant either way, so no exception text ever reaches a client.
    /// </para>
    /// </remarks>
    internal static async Task<IResult> GuardAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (ConversationNotFoundException)
        {
            return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);
        }
        catch (InvalidCursorException)
        {
            return Error(ProtocolErrorCode.InvalidCursor, StatusCodes.Status400BadRequest);
        }
        catch (EventNotFoundException)
        {
            return Error(ProtocolErrorCode.EventNotFound, StatusCodes.Status404NotFound);
        }
        catch (Exception e) when (e is SignInUnavailableException or SignInBusyException)
        {
            // Not a store failure. The north edge answers these 503 and 429.
            throw;
        }
        catch (AttachmentNotBindableException)
        {
            // The accept transaction rolled back whole: no submission row, no transcript entry, no
            // command. One indistinguishable answer for unknown, foreign, unsealed, expired and
            // already-bound, so the route is not an existence oracle (#308 D2, MUST NOT 3).
            return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status400BadRequest);
        }
        catch (Exception)
        {
            return Error(ProtocolErrorCode.Internal, StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// The command envelope the agent consumes, built server-side.
    /// </summary>
    /// <remarks>
    /// It carries the server-derived <c>principalId</c> and no binding token: the server has already
    /// authenticated the caller, so putting a shared secret into a durable broker queue would add a
    /// credential to a new surface and buy nothing. It carries no <c>attemptId</c> either —
    /// publishing one before anyone owns it hands a redelivery an identifier another process is
    /// mid-way through using. The claim returns it, which is where ownership actually transfers.
    /// </remarks>
    /// <param name="room">
    /// Set for a message to a room (#877): it marks the command as one, and carries what the room
    /// said before. The principal is then the one who wrote THIS message.
    /// </param>
    internal static string CommandPayload(
        string kind, AuthenticatedPrincipal caller, string conversationId, string submissionId,
        string? idempotencyKey, string text, string? replyToEventId,
        IReadOnlyList<string> attachmentIds, ReplyTarget? replyTarget, bool? transcribed, string eventId,
        RoomDispatch? room = null) =>
        JsonSerializer.Serialize(new
        {
            kind,
            principalId = caller.PrincipalId,
            principalDisplayName = string.IsNullOrWhiteSpace(caller.DisplayName) ? null : caller.DisplayName,
            principalRole = caller.Role,
            channelId = ClientChannelId,
            conversationId,
            submissionId,
            idempotencyKey,

            // The message's own event, which the agent names to react to it (#878). An agent built
            // before this ignores it.
            eventId,

            // ATTACHMENT IDS ONLY — never bytes and never a path (#308 D7, protocol Constraints 4
            // and 5). The agent fetches the bytes over the SOUTH listener it already talks to, with
            // the south bearer; it must never hold a device session bearer.
            //
            // Null when there are none, so a text-only command is byte-identical to the pre-#308
            // envelope and an agent built before this change binds it unchanged.
            payload = new
            {
                text,
                replyToEventId,
                attachments = attachmentIds.Count > 0 ? attachmentIds : null,

                // What the reply answers, in a few words, for the agent's prompt: the agent holds
                // no map from event ids to text and no route to read one. Null when the message
                // answers nothing, so that command is the envelope it always was.
                replyTo = ReplyQuote(replyTarget),

                // The words were dictated (#831): the agent marks them as speech-to-text. Null for
                // typed text, so that command is the envelope it always was.
                transcribed,
            },

            room = room is null ? null : new { title = room.RoomTitle },
            recentMessages = room is { Recent.Count: > 0 } ? room.Recent : null,
        }, FleetProtocolJson.Options);

    /// <summary>
    /// The start of the replied-to message and who wrote it. A pointer, not a second copy: the
    /// message is already in the conversation the agent is in.
    /// </summary>
    private static object? ReplyQuote(ReplyTarget? target)
    {
        if (target is null) return null;

        var text = target.Text;
        var truncated = text.Length > ProtocolLimits.MaxReplyQuoteChars;
        if (truncated)
            text = text[..Fleet.Shared.TextTruncation.SafeCutIndex(text, ProtocolLimits.MaxReplyQuoteChars)];

        return new
        {
            from = target.FromUser ? "user" : "agent", text, truncated = truncated ? true : (bool?)null,

            // In a room (#877), whose message it is: "the agent" there is not always the one reading.
            id = target.Actor?.Id, name = target.Actor?.Name,
        };
    }

    /// <param name="cancel">
    /// Set in a room (#877): what this cancel is tied to, and who asked. The agent compares both with
    /// the turn it is running when the cancel reaches it.
    /// </param>
    private static string CancelPayload(
        AuthenticatedPrincipal caller, string conversationId, string submissionId, string scope,
        RoomInfo? room = null, RoomCancel? cancel = null) =>
        JsonSerializer.Serialize(new
        {
            kind = ConversationEventKind.SubmissionCancel,
            principalId = caller.PrincipalId,
            principalDisplayName = string.IsNullOrWhiteSpace(caller.DisplayName) ? null : caller.DisplayName,
            principalRole = caller.Role,
            channelId = ClientChannelId,
            conversationId,
            submissionId,
            payload = new
            {
                scope,
                targetSubmissionId = cancel?.TargetSubmissionId,
                targetAttemptId = cancel?.TargetAttemptId,
                requesterPrincipalId = cancel is null ? null : caller.PrincipalId,
                requesterRole = cancel is null ? null : caller.Role,
            },
            room = room is null ? null : new { title = room.Title },
        }, FleetProtocolJson.Options);

    /// <summary>
    /// A cursor that is absent, negative, non-integral or larger than the column can hold.
    /// </summary>
    /// <remarks>
    /// Parsed as an unsigned value from the raw string, so `-1` is rejected as a client fault rather
    /// than wrapping to a very large number and being compared against `next_seq` — which is the
    /// specific way an over-range cursor turns into a silent empty page.
    /// </remarks>
    private static bool TryParseCursor(string? raw, out ulong value)
    {
        value = 0;
        if (string.IsNullOrEmpty(raw)) return true;

        return ulong.TryParse(raw, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// The page size: default 200, maximum 1000, and <b>never clamped</b>.
    /// </summary>
    private static bool TryParseLimit(string? raw, out int value)
    {
        value = CommsLimits.CatchUpLimitDefault;
        if (string.IsNullOrEmpty(raw)) return true;

        if (!int.TryParse(raw, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        return value >= 1 && value <= CommsLimits.CatchUpLimitMax;
    }

    /// <summary>
    /// One rule for every client-chosen identifier (§4): non-empty, bounded, and printable ASCII
    /// without whitespace.
    /// </summary>
    internal static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= CommsLimits.IdentifierMaxLength
        && value.All(c => c is > (char)0x20 and < (char)0x7F);

    private static IResult Unauthorized() =>
        Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status401Unauthorized);

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Json(ErrorResponse.For(code), status);

    private static IResult Json<T>(T body, int status) =>
        Results.Json(body, FleetProtocolJson.Options, statusCode: status);
}
