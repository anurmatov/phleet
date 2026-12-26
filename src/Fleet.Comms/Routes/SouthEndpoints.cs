using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Fleet.Comms.Routes;

/// <summary>
/// The agent-facing store surface, served on the SOUTH listener and nowhere else.
/// </summary>
/// <remarks>
/// <para>
/// These are never mapped on the north listener. The north surface is a client contract; this is an
/// administrative one, and the two must not be reachable from the same address — a client that could
/// reach <c>/turns:commit</c> could write a terminal for someone else's turn.
/// </para>
/// <para>
/// The agent holds <b>no database credential</b>. Everything it needs — including writing a delivery
/// claim, which #276 §8.7 originally showed the consumer inserting directly — happens through these
/// endpoints, because that direct insert and "the agent holds no credential" cannot both be true.
/// </para>
/// <para>
/// <b>Each agent holds its own token</b> (#530 D8, D9): <c>cj1.south.&lt;agent name&gt;</c>, minted by
/// the orchestrator at provisioning under the key the two services share. Every call names what it
/// acts on — a command, a submission, an attempt, a conversation or an attachment — and is refused,
/// as an unknown conversation, unless that belongs to a conversation with the token's agent. One
/// agent's token cannot act on another agent's conversation (#530 MUST NOT 5). In a room (#877),
/// which has several agents, what was sent to one of them is that one's alone.
/// </para>
/// <para>
/// The one exception is <see cref="SendTools.Path"/>, which takes the agent's
/// <c>cj1.send.&lt;agent name&gt;</c> token and refuses this one (#868): that token sits in an MCP
/// config, so it must open nothing else here.
/// </para>
/// </remarks>
public static class SouthEndpoints
{
    /// <param name="attachments">
    /// The byte store, when attachments are configured. Null leaves <c>/attachments/…</c> unmapped,
    /// so an install without a root answers 404 from the router rather than from a handler.
    /// </param>
    /// <param name="replies">
    /// Told when an agent's answer commits and no client is attached, so the phone is notified.
    /// Null sends nothing.
    /// </param>
    public static void Map(
        WebApplication app, IConversationStore store, CommsOptions options,
        AttachmentStore? attachments = null, IChatReplyNotifier? replies = null)
    {
        var keys = options.Journal.Keys();

        // MIDDLEWARE, not an endpoint filter, and the difference is not stylistic.
        //
        // An endpoint filter runs AFTER argument binding. An unauthenticated caller whose body did
        // not parse therefore got the framework's empty-bodied 400 and never reached this check at
        // all — so the "absent and wrong are indistinguishable" property held only for requests that
        // happened to deserialize, and an anonymous caller could probe body shapes by watching 400
        // turn into 401. Measured, not reasoned about: it is what the two disposition endpoints did
        // before this suite sent a request at them.
        //
        // As middleware the credential is checked before routing resolves anything and before a
        // single byte of body is parsed, on EVERY path — including one that matches no endpoint, so
        // the surface does not answer "that route exists" either.
        app.Use(async (context, next) =>
        {
            // StartsWithSegments, because it ignores case and a trailing slash exactly as routing does.
            var purpose = context.Request.Path.StartsWithSegments(SendTools.Path)
                ? SignIn.SendTokenPurpose
                : SignIn.AgentTokenPurpose;

            if (AgentOf(context, purpose, keys) is { } agent)
            {
                context.Items[AgentItem] = agent;
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                FleetProtocolJson.Serialize(ErrorResponse.For(ProtocolErrorCode.Unauthorized)));
        });

        app.MapMcp(SendTools.Path);

        var group = app.MapGroup(string.Empty);

        group.MapPost("/deliveries:claim", async Task<IResult> (HttpContext http, ClaimDeliveryRequest request, CancellationToken ct) =>
            await RefuseForeignAsync(http, store, ct, (AgentTargetKind.Message, request.MessageId))
            ?? Results.Json(await store.ClaimDeliveryAsync(request, ct), FleetProtocolJson.Options));

        group.MapPost("/submissions:disposition", async Task<IResult> (HttpContext http, RecordDispositionRequest request, CancellationToken ct) =>
        {
            if (await RefuseForeignAsync(http, store, ct,
                    (AgentTargetKind.Message, request.MessageId),
                    (AgentTargetKind.Submission, request.SubmissionId),
                    (AgentTargetKind.Attempt, request.AttemptId)) is { } refusal)
                return refusal;

            try
            {
                return Results.Json(await store.RecordDispositionAsync(request, ct), FleetProtocolJson.Options);
            }
            catch (ArgumentException)
            {
                // queue_full and dropped belong to /deliveries:complete. Recording a disposition in
                // both would append submission.accepted twice for one submission.
                return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);
            }
        });

        group.MapPost("/deliveries:complete", async Task<IResult> (HttpContext http, CompleteDeliveryRequest request, CancellationToken ct) =>
        {
            if (await RefuseForeignAsync(http, store, ct,
                    (AgentTargetKind.Message, request.MessageId),
                    (AgentTargetKind.Submission, request.SubmissionId),
                    (AgentTargetKind.Attempt, request.AttemptId)) is { } refusal)
                return refusal;

            try
            {
                return Results.Json(await store.CompleteDeliveryAsync(request, ct), FleetProtocolJson.Options);
            }
            catch (ArgumentException)
            {
                return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);
            }
        });

        group.MapPost("/turns:start", async Task<IResult> (HttpContext http, StartTurnRequest request, CancellationToken ct) =>
        {
            if (await RefuseForeignAsync(http, store, ct,
                    [(AgentTargetKind.Attempt, request.AttemptId), .. Submissions(request.MergedSubmissionIds)]) is { } refusal)
                return refusal;

            try
            {
                return Results.Json(await store.StartTurnAsync(request, ct), FleetProtocolJson.Options);
            }
            catch (InvalidOperationException)
            {
                // A different turnId on an already-running attempt. Refused rather than silently
                // accepted: two turns for one attempt is what that would record.
                return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status409Conflict);
            }
        });

        group.MapPost("/turns:commit", async Task<IResult> (HttpContext http, CommitTerminalRequest request, CancellationToken ct) =>
        {
            if (IsReserved(request.TerminalEvent)) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

            if (await RefuseForeignAsync(http, store, ct,
                    [(AgentTargetKind.Attempt, request.AttemptId), .. Submissions(request.MergedSubmissionIds)]) is { } refusal)
                return refusal;

            var result = await store.CommitTerminalAsync(request, ct);

            // An answer, committed for the first time, that nobody is watching: tell the phone
            // (#530 step 9). A replay was already announced; an error, a cancel or an unknown
            // outcome is not a reply, and neither is a turn that only reacted (#878).
            if (replies is not null && !result.Replayed
                && request.TerminalEvent.Kind == ConversationEventKind.TurnFinal
                && !IsReactionOnly(request)
                && await store.FindConversationIdAsync(AgentTargetKind.Attempt, request.AttemptId, ct) is { } conversationId)
            {
                var agent = (string)http.Items[AgentItem]!;
                if (result.PrincipalId == ConversationIdentity.RoomPrincipalId)
                    await RoomNotices.NotifyAsync(
                        replies, store, http.RequestServices.GetRequiredService<ILoggerFactory>(),
                        conversationId, result.Seq, EventActor.ForAgent(agent), proactive: false, ct);
                else if (!StreamEndpoint.HasLiveStream(conversationId))
                    replies.Replied(agent, conversationId, result.Seq, result.PrincipalId);
            }

            return Results.Json(result, FleetProtocolJson.Options);
        });

        group.MapPost("/events:append", async Task<IResult> (HttpContext http, AppendBatchRequest request, CancellationToken ct) =>
            (request.Events ?? []).Any(e => IsReserved(e.Event))
            ? Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest)
            : await RefuseForeignAsync(http, store, ct,
                [
                    (AgentTargetKind.Conversation, request.ConversationId),
                    .. (request.Events ?? []).Select(e => (AgentTargetKind.Submission, e.SubmissionId)),
                    .. (request.Events ?? []).Select(e => (AgentTargetKind.Attempt, e.AttemptId)),
                ])
            ?? Results.Json(
                await store.AppendBatchAsync(request with { AgentName = (string)http.Items[AgentItem]! }, ct),
                FleetProtocolJson.Options));

        group.MapPost("/leases:heartbeat", async Task<IResult> (HttpContext http, HeartbeatRequest request, CancellationToken ct) =>
            await RefuseForeignAsync(http, store, ct,
                [.. (request.AttemptIds ?? []).Select(id => (AgentTargetKind.Attempt, (string?)id))])
            ?? Results.Json(await store.HeartbeatAsync(request, ct), FleetProtocolJson.Options));

        // ── attachment bytes, for the agent (#308 D7) ────────────────────────
        //
        // SOUTH and not north, and that is the whole reason this route exists here rather than being
        // reused from the client surface: the agent must never hold a device session bearer. Giving
        // it one inverts the boundary the entire design rests on (MUST NOT 10).
        //
        // It sits inside the pre-routing middleware above, so it inherits the indistinguishable 401
        // for free — an unauthenticated caller cannot even learn that the route exists.
        //
        // An agent reads only attachments in its own conversations: a foreign one is the same
        // not-found as one that does not exist.
        if (attachments is not null)
        {
            group.MapGet("/attachments/{attachmentId}/content",
                async Task<IResult> (HttpContext http, string attachmentId, CancellationToken ct) =>
                {
                    if (!AttachmentStore.IsSafeId(attachmentId))
                        return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status404NotFound);

                    if (await store.BelongsToAgentAsync(
                            AgentTargetKind.Attachment, attachmentId, (string)http.Items[AgentItem]!, ct) != true)
                        return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status404NotFound);

                    var row = await store.GetAttachmentAsync(attachmentId, ct);

                    // Only rows with verified bytes. A reserved or failed row has none, and reports
                    // the same not-found an unknown id does.
                    if (row is null || row.State is not (AttachmentState.Sealed or AttachmentState.Bound))
                        return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status404NotFound);

                    // A file that is not an image goes only to an agent that said it takes them. One
                    // built before files would give it to the model as a picture and fail the turn;
                    // "not available" is something it already knows how to say.
                    if (row.Kind != AttachmentKind.Image && !http.Request.Headers.ContainsKey(AttachmentFiles.AcceptsFilesHeader))
                        return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status404NotFound);

                    var bytes = attachments.OpenRead(attachmentId);

                    // The row is authoritative; the volume disagreeing with it is the gone state, not
                    // a 500 (MUST NOT 11). The agent turns this into a turn.notice naming the
                    // unavailable image rather than answering as though none was sent.
                    if (bytes is null)
                        return Error(ProtocolErrorCode.AttachmentGone, StatusCodes.Status410Gone);

                    // What the agent names its copy of a file with, so its tools know what they are
                    // opening: the name's extension when it is on the list, `.bin` otherwise. An
                    // image is named from its sniffed type by the agent and needs none.
                    if (row.Kind != AttachmentKind.Image)
                        http.Response.Headers[AttachmentFiles.ExtensionHeader] = AttachmentFiles.SafeExtension(row.FileName);

                    // The SNIFFED type from the row. There is no other type in this system.
                    return Results.Stream(bytes, row.ContentType);
                });

            // ── reply files, from the agent (#847) ───────────────────────────
            //
            // The agent's answer names files; it uploads each here before its /turns:commit, and
            // the commit binds the ids. The row is origin='agent', so no submission can take it.
            group.MapPut("/conversations/{conversationId}/attachments",
                (HttpContext http, string conversationId, string? fileName, ILoggerFactory loggers, CancellationToken ct) =>
                    UploadReplyFileAsync(http, store, attachments, conversationId, fileName, loggers, ct));
        }
    }

    /// <summary>
    /// A kind this service alone writes. A <c>reaction.updated</c> (#878) names who reacted and clients
    /// believe it, so one from an agent could speak for anyone. An agent reacts with
    /// <c>set_reaction</c>, which checks its grant and writes the reaction and the event together.
    /// </summary>
    private static bool IsReserved(EventDescriptor e) => e.Kind == ConversationEventKind.ReactionUpdated;

    /// <summary>
    /// Verify, type and store one reply file for the calling agent's own conversation (#847).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read whole into memory, bounded by the 8 MiB cap, so everything is checked before a row
    /// exists: the digest the agent declared, the sniffed type, and an image's pixel bound. Only then
    /// is the row reserved — under the same per-conversation and deployment caps a client upload
    /// meets — written through <see cref="AttachmentStore"/> and sealed.
    /// </para>
    /// <para>
    /// The type is the service's own, from the bytes. The file name is a label, stored and echoed,
    /// and never a path.
    /// </para>
    /// </remarks>
    private static async Task<IResult> UploadReplyFileAsync(
        HttpContext http, IConversationStore store, AttachmentStore files, string conversationId,
        string? fileName, ILoggerFactory loggers, CancellationToken ct)
    {
        if (await store.BelongsToAgentAsync(
                AgentTargetKind.Conversation, conversationId, (string)http.Items[AgentItem]!, ct) != true)
            return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);

        var declared = http.Request.Headers[AttachmentFiles.ContentSha256Header].ToString();
        if (declared.Length != 64 || !declared.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        if (http.Request.ContentLength > ProtocolLimits.MaxAttachmentBytes
            || await ReadBoundedAsync(http.Request.Body, ProtocolLimits.MaxAttachmentBytes, ct) is not { } bytes)
        {
            Count("too_large");
            return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);
        }

        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))),
                System.Text.Encoding.ASCII.GetBytes(declared)))
        {
            Count("digest_mismatch");
            return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status422UnprocessableEntity);
        }

        var (contentType, pixels) = AttachmentEndpoints.SniffServed(
            bytes.AsSpan(0, Math.Min(bytes.Length, ImageSniffer.PrefixBytes)));

        if (AttachmentEndpoints.IsImage(contentType))
        {
            pixels ??= contentType == "image/jpeg"
                ? ImageSniffer.TryReadJpegPixels(new MemoryStream(bytes, writable: false))
                : null;

            if (pixels > ProtocolLimits.MaxAttachmentPixels)
            {
                Count("too_many_pixels");
                return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status422UnprocessableEntity);
            }
        }

        var reserved = await store.ReserveAgentAttachmentAsync(new ReserveAgentAttachmentRequest
        {
            ConversationId = conversationId,
            Kind = KindOf(contentType),
            ContentType = contentType,
            ByteSize = bytes.LongLength,
            Sha256 = declared,
            FileName = fileName,
        }, ct);

        switch (reserved.Outcome)
        {
            case ReserveOutcome.Reserved:
                break;

            case ReserveOutcome.QuotaExceeded:
                Count(reserved.DeploymentCap ? "quota_deployment" : "quota_conversation");
                if (reserved.DeploymentCap)
                {
                    loggers.CreateLogger(typeof(SouthEndpoints)).LogWarning(
                        "agent reply file refused: the per-deployment live-byte cap is reached. "
                        + "Attachment storage needs an operator.");
                }
                return Error(ProtocolErrorCode.AttachmentLimit, StatusCodes.Status409Conflict);

            default:
                Count("too_large");
                return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);
        }

        var attachmentId = reserved.AttachmentId!;
        var write = await files.WriteAsync(attachmentId, new MemoryStream(bytes, writable: false), bytes.LongLength, ct);

        if (!write.Succeeded)
        {
            // The volume refused it: an attachment condition, never a turn failure (MUST NOT 17).
            await store.FailAttachmentAsync(attachmentId, ct);
            Count("volume_unavailable");
            return Error(ProtocolErrorCode.Internal, StatusCodes.Status507InsufficientStorage);
        }

        var sealed_ = await store.SealAttachmentAsync(new SealAttachmentRequest
        {
            AttachmentId = attachmentId,
            ByteSize = write.ByteSize,
            Sha256 = write.Sha256,
            SniffedContentType = contentType,
        }, ct);

        if (!sealed_)
        {
            files.Delete(attachmentId);
            return Error(ProtocolErrorCode.AttachmentNotFound, StatusCodes.Status409Conflict);
        }

        Count("agent_sealed");
        return Results.Json(new AgentAttachmentResult
        {
            AttachmentId = attachmentId,
            ContentType = contentType,
            ByteSize = write.ByteSize,
        }, FleetProtocolJson.Options, statusCode: StatusCodes.Status201Created);

        static void Count(string result) => ConversationMetrics.AttachmentSeal.Add(
            1, new KeyValuePair<string, object?>("result", result));
    }

    /// <summary>The row kind for a sniffed type: what the file is, not what the marker said.</summary>
    internal static AttachmentKind KindOf(string contentType) => contentType switch
    {
        _ when contentType.StartsWith("image/", StringComparison.Ordinal) => AttachmentKind.Image,
        _ when contentType.StartsWith("video/", StringComparison.Ordinal) => AttachmentKind.Video,
        _ when contentType.StartsWith("audio/", StringComparison.Ordinal) => AttachmentKind.Audio,
        AttachmentFiles.PdfContentType => AttachmentKind.Document,
        _ => AttachmentKind.Other,
    };

    /// <summary>The body, or null when it is longer than <paramref name="max"/>. Never reads past max + 1.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream body, long max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];

        while (true)
        {
            var read = await body.ReadAsync(chunk, ct);
            if (read == 0) return buffer.ToArray();
            if (buffer.Length + read > max) return null;
            buffer.Write(chunk, 0, read);
        }
    }

    /// <summary>Where the middleware leaves the calling agent's name for the routes.</summary>
    internal const string AgentItem = "south.agent";

    private static IEnumerable<(AgentTargetKind, string?)> Submissions(IReadOnlyList<string>? ids) =>
        (ids ?? []).Select(id => (AgentTargetKind.Submission, (string?)id));

    /// <summary>
    /// Null when nothing named belongs to another agent's conversation; otherwise the answer to give.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asked BEFORE the store acts. A target that belongs to another agent — or to a conversation
    /// from before conversations named their agent — is answered as an unknown conversation, so the
    /// route is not an oracle for what other agents are doing.
    /// </para>
    /// <para>
    /// A target that does not exist at all passes, and the store gives its ordinary answer: an
    /// attempt is named here before the disposition that creates it, and refusing it would refuse
    /// the agent's own first call.
    /// </para>
    /// </remarks>
    private static async Task<IResult?> RefuseForeignAsync(
        HttpContext http, IConversationStore store, CancellationToken ct,
        params (AgentTargetKind Kind, string? Id)[] targets)
    {
        var agent = (string)http.Items[AgentItem]!;

        foreach (var (kind, id) in targets.Distinct())
        {
            if (string.IsNullOrEmpty(id)) continue;

            if (await store.BelongsToAgentAsync(kind, id, agent, ct) == false)
                return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);
        }

        return null;
    }

    /// <summary>
    /// Whether the turn answered with a reaction and nothing else (#878). Text or a file beside the
    /// flag makes it an ordinary answer, which is announced.
    /// </summary>
    private static bool IsReactionOnly(CommitTerminalRequest request)
    {
        if (request.AttachmentIds is { Count: > 0 } || request.TerminalEvent.PayloadJson is not { } json) return false;

        // The turn is already stored: a payload of some other shape is an ordinary answer, not an error.
        try
        {
            return FleetProtocolJson.Deserialize<TurnFinalPayload>(json) is { ReactionOnly: true } final
                && string.IsNullOrWhiteSpace(final.Text);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Results.Json(ErrorResponse.For(code), FleetProtocolJson.Options, statusCode: status);

    /// <summary>
    /// The agent a request's token names, or null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A wrong credential and an absent one are deliberately indistinguishable: both take the same
    /// path and produce the same body, so a caller learns nothing from which it got.
    /// </para>
    /// <para>
    /// The MAC is checked even when the header is missing, against an empty candidate, so the absent
    /// case cannot be timed apart from the wrong one. A journal token, the chat service's own
    /// sign-in token and any other purpose verify as nothing here.
    /// </para>
    /// </remarks>
    private static string? AgentOf(HttpContext context, string purpose, IReadOnlyList<byte[]> keys)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var presented = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : "";

        return JournalTokens.TryVerify(presented, purpose, keys, out var agent) ? agent : null;
    }
}
