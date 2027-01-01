using System.Security.Cryptography;
using System.Text;
using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.Extensions.Options;

namespace Fleet.Comms.Routes;

/// <summary>
/// Forwarding one message into another chat (#996), with its files: whoever may read it may pass it
/// on to wherever they may write.
/// </summary>
/// <remarks>
/// What arrives is a message of the target's own. Its files are copies with rows and bytes of their
/// own, so its readers need no access to the source and deleting the source takes nothing from it.
/// Where it came from is not stored, sent or logged.
/// </remarks>
public static class ForwardEndpoint
{
    private const string Pattern = "/v1/conversations/{id}/forwards";

    public static readonly IReadOnlyList<string> Routes = [$"POST {Pattern}"];

    public static IEndpointRouteBuilder MapForwardApi(this IEndpointRouteBuilder app)
    {
        app.MapPost(Pattern, ForwardAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        return app;
    }

    private static async Task<IResult> ForwardAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store,
        IOptions<CommsOptions> options, ILoggerFactory loggers, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status401Unauthorized);

        var body = await NorthEndpoints.ReadBodyAsync<ForwardBody>(http, ct);
        if (body is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);
        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);
        if (!ConversationEndpoints.IsValidIdentifier(body.SubmissionId))
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        var note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
        if (note?.Length > ProtocolLimits.MaxForwardNoteChars)
            return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);

        return await ConversationEndpoints.GuardAsync(async () =>
        {
            var (refusal, room) = await ConversationEndpoints.RefuseUnlessChatAsync(http, signIn, store, id, caller, ct);
            if (refusal is not null) return refusal;

            // Over what was asked for, not over the copies: those have new ids on every attempt. And
            // answered before the source is read, which may be gone by the time of a retry.
            var fingerprint = PayloadFingerprint.Compute(
                note ?? "", body.SourceEventId, id, [body.SourceConversationId ?? ""]);
            if (await store.FindReplayAsync(id, room is null ? null : caller.PrincipalId, body.SubmissionId!, fingerprint, ct)
                is { } replay)
                return ConversationEndpoints.SubmitAnswer(replay, body.SubmissionId!);

            if (await FindSourceAsync(store, caller, body, note, ct) is not { } source)
                return Error(ProtocolErrorCode.EventNotFound, StatusCodes.Status404NotFound);

            // The agent refuses more than this, so it is refused here, while nothing is stored yet.
            var agentText = AgentText(source.Forwarded, source.Words);
            if (Encoding.UTF8.GetByteCount(agentText) > ProtocolLimits.MaxInboundTextBytes)
                return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);
            if (source.AttachmentIds.Count > 0 && !options.Value.AttachmentsEnabled)
                return Error(ProtocolErrorCode.AttachmentGone, StatusCodes.Status410Gone);

            var files = source.AttachmentIds.Count > 0 ? http.RequestServices.GetRequiredService<AttachmentStore>() : null;
            var copies = new List<string>();
            var sent = false;
            try
            {
                foreach (var attachmentId in source.AttachmentIds)
                    if (await CopyAsync(store, files!, loggers, body.SourceConversationId!, attachmentId, id, caller, copies, ct)
                        is { } failed)
                        return failed;

                var result = await AcceptAsync(store, caller, id, room is not null, body.SubmissionId!, fingerprint, source, agentText, copies, ct);
                sent = result.Outcome == AcceptOutcome.Accepted;
                if (sent && room is not null)
                    await RoomNotices.NotifyAsync(
                        http.RequestServices.GetService<IChatReplyNotifier>(), store, loggers,
                        id, result.AcceptedSeq!.Value, AuthorOf(caller), proactive: false, ct);
                return ConversationEndpoints.SubmitAnswer(result, body.SubmissionId!);
            }
            finally
            {
                if (!sent && copies.Count > 0) await DiscardAsync(store, files!, loggers, copies);
            }
        });
    }

    private static EventActor AuthorOf(AuthenticatedPrincipal caller) =>
        new(EventActor.User, caller.PrincipalId, ConversationEndpoints.NameOf(caller));

    // ── the message to pass on ───────────────────────────────────────────────

    private sealed record Source(ForwardedMessage Forwarded, string Words, IReadOnlyList<string> AttachmentIds);

    /// <summary>
    /// The message, or null: the one answer for everything the caller may not or cannot forward, so
    /// it says nothing of what exists.
    /// </summary>
    private static async Task<Source?> FindSourceAsync(
        IConversationStore store, AuthenticatedPrincipal caller, ForwardBody body, string? note, CancellationToken ct)
    {
        if (!AttachmentStore.IsSafeId(body.SourceConversationId) || !AttachmentStore.IsSafeId(body.SourceEventId)) return null;

        // As it is to read: in a direct conversation its agent may have chat turned off.
        var conversation = await store.FindConversationAsync(body.SourceConversationId!, caller.PrincipalId, ct);
        if (conversation is null || !ConversationEndpoints.CanUse(caller, conversation)) return null;

        if (await store.FindReplyTargetAsync(conversation.ConversationId, body.SourceEventId!, ct) is not { } message) return null;

        // One that was itself forwarded is passed on as its author's, without the note it came with.
        var forwarded = message.Forwarded is { } earlier
            ? earlier with { Note = note }
            : new ForwardedMessage
            {
                FromKind = message.FromUser ? EventActor.User : EventActor.Agent,
                // No actor in a direct conversation: there it is the agent or the caller.
                FromName = message.Actor?.Name
                    ?? (message.FromUser ? ConversationEndpoints.NameOf(caller) : conversation.AgentName),
                Note = note,
            };
        var words = message.Forwarded?.WordsIn(message.Text) ?? message.Text;
        if (string.IsNullOrWhiteSpace(words))
        {
            if (message.AttachmentIds.Count == 0) return null;
            words = "";
        }

        return new Source(forwarded, words, message.AttachmentIds);
    }

    /// <summary>
    /// What an agent reads: whose words they are, the words, each line marked as a quotation so none
    /// can be read as a header or as the person's own, and then the person's note.
    /// </summary>
    internal static string AgentText(ForwardedMessage forwarded, string words)
    {
        var from = forwarded.PlainName() + (forwarded.FromKind == EventActor.Agent ? " (agent)" : "");
        var message = words.Length == 0
            ? $"[Forwarded message from {from}, which had no text.]"
            : $"[Forwarded message from {from}:]\n> "
              + words.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\n> ");
        return forwarded.Note is { } note ? $"{message}\n\n{note}" : message;
    }

    private static Task<AcceptSubmissionResult> AcceptAsync(
        IConversationStore store, AuthenticatedPrincipal caller, string id, bool isRoom, string submissionId,
        string fingerprint, Source source, string agentText, IReadOnlyList<string> copies, CancellationToken ct)
    {
        const string Kind = ConversationEventKind.SubmissionCreate;
        var text = source.Forwarded.TextWith(source.Words);

        if (isRoom)
            return store.AcceptRoomMessageAsync(new AcceptRoomMessageRequest
            {
                RoomId = id,
                Author = AuthorOf(caller),
                ExternalSubmissionId = submissionId,
                IdempotencyKey = submissionId,
                PayloadFingerprint = fingerprint,
                Text = text,
                Forwarded = source.Forwarded,
                AttachmentIds = copies,
                CommandKind = Kind,
                CommandPayloadJson = dispatch => ConversationEndpoints.CommandPayload(
                    Kind, caller, id, dispatch.SubmissionId, idempotencyKey: null, agentText,
                    replyToEventId: null, copies, replyTarget: null, transcribed: null, dispatch.EventId, dispatch),
            }, ct);

        var eventId = Ulid.NewUlid();
        return store.AcceptSubmissionAsync(new AcceptSubmissionRequest
        {
            ConversationId = id,
            ExternalSubmissionId = submissionId,
            IdempotencyKey = submissionId,
            PayloadFingerprint = fingerprint,
            TranscriptText = text,
            TranscriptEventId = eventId,
            Forwarded = source.Forwarded,
            AttachmentIds = copies,
            CommandKind = Kind,
            CommandPayloadJson = ConversationEndpoints.CommandPayload(
                Kind, caller, id, submissionId, submissionId, agentText,
                replyToEventId: null, copies, replyTarget: null, transcribed: null, eventId),
        }, ct);
    }

    // ── its files ────────────────────────────────────────────────────────────

    /// <summary>
    /// One file of the source as a sealed upload of the target, added to <paramref name="copies"/> as
    /// soon as it has a row. A refusal when it could not be made.
    /// </summary>
    private static async Task<IResult?> CopyAsync(
        IConversationStore store, AttachmentStore files, ILoggerFactory loggers, string sourceConversationId,
        string attachmentId, string targetId, AuthenticatedPrincipal caller, List<string> copies, CancellationToken ct)
    {
        var row = await store.GetAttachmentAsync(attachmentId, ct);
        if (row is not { State: AttachmentState.Bound } || row.ConversationId != sourceConversationId) return Gone();
        await using var bytes = files.OpenRead(attachmentId);
        if (bytes is null) return Gone();

        var isImage = ProtocolLimits.AcceptedAttachmentTypes.Contains(row.ContentType);
        var reserved = await store.ReserveAttachmentAsync(new ReserveAttachmentRequest
        {
            ConversationId = targetId,
            PrincipalId = caller.PrincipalId,
            Kind = isImage ? AttachmentKind.Image : AttachmentKind.Other,
            ContentType = isImage ? row.ContentType : AttachmentFiles.GenericContentType,
            ByteSize = row.ByteSize,
            Sha256 = row.Sha256,
            FileName = row.FileName,

            // Nobody uploads to this one: the digest of bytes that are not kept.
            UploadTokenSha256 = Convert.ToHexStringLower(SHA256.HashData(RandomNumberGenerator.GetBytes(32))),

            // Not given up with the client: a row whose id never came back could not be taken back.
        }, CancellationToken.None);

        if (reserved.Outcome != ReserveOutcome.Reserved)
        {
            if (reserved.DeploymentCap)
                loggers.CreateLogger(typeof(ForwardEndpoint)).LogWarning(
                    "forward refused: the per-deployment live-byte cap is reached. Attachment storage needs an operator.");
            return reserved.Outcome == ReserveOutcome.QuotaExceeded
                ? Error(ProtocolErrorCode.AttachmentLimit, StatusCodes.Status409Conflict)
                : Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);
        }

        var copyId = reserved.AttachmentId!;
        copies.Add(copyId);

        var write = await files.WriteAsync(copyId, bytes, row.ByteSize, ct);
        if (write.VolumeUnavailable) return Error(ProtocolErrorCode.Internal, StatusCodes.Status507InsufficientStorage);

        // What is on the disk is not the file the message was sent with.
        if (!write.Succeeded || write.ByteSize != row.ByteSize || write.Sha256 != row.Sha256) return Gone();

        // The source's own type: it was read from these same bytes when they were uploaded.
        return await store.SealAttachmentAsync(new SealAttachmentRequest
        {
            AttachmentId = copyId, ByteSize = write.ByteSize, Sha256 = write.Sha256, SniffedContentType = row.ContentType,
        }, ct)
            ? null
            : Error(ProtocolErrorCode.Internal, StatusCodes.Status503ServiceUnavailable);

        static IResult Gone() => Error(ProtocolErrorCode.AttachmentGone, StatusCodes.Status410Gone);
    }

    /// <summary>
    /// Takes back the copies of an attempt that sent nothing, so they do not count against the caps
    /// until the sweep. Done even when the client has hung up. The rows go first: a copy that a
    /// message does hold keeps its row, and so its bytes.
    /// </summary>
    private static async Task DiscardAsync(
        IConversationStore store, AttachmentStore files, ILoggerFactory loggers, IReadOnlyList<string> copies)
    {
        try
        {
            foreach (var id in await store.DiscardAttachmentsAsync(copies, CancellationToken.None)) files.Delete(id);
        }
        catch (Exception e)
        {
            // The answer to give is the attempt's own, and the sweep collects what is left here.
            loggers.CreateLogger(typeof(ForwardEndpoint)).LogWarning(
                "the copies of a refused forward were left to the sweep: {Error}", e.GetType().Name);
        }
    }

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Results.Json(ErrorResponse.For(code), FleetProtocolJson.Options, statusCode: status);
}
