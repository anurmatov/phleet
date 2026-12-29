using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Fleet.Comms.Routes;

/// <summary>
/// Deleting one message for good (#986), on the NORTH listener beside the reaction routes, for a
/// direct conversation and a room alike.
/// </summary>
/// <remarks>
/// The owner deletes anyone's message in a conversation they are in; everyone else only their own.
/// It reaches everyone as an <c>event.deleted</c> on the stream they already have.
/// </remarks>
public static class MessageDeletionEndpoint
{
    private const string Pattern = "/v1/conversations/{id}/events/{eventId}";

    public static readonly IReadOnlyList<string> Routes = [$"DELETE {Pattern}"];

    public static IEndpointRouteBuilder MapMessageDeletionApi(this IEndpointRouteBuilder app)
    {
        app.MapDelete(Pattern, DeleteAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        return app;
    }

    private static async Task<IResult> DeleteAsync(
        HttpContext http, string id, string eventId, ISignInCheck signIn, IConversationStore store,
        IOptions<CommsOptions> options, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return await ReactionEndpoints.RefuseAsync(http, signIn, ct);

        return await ConversationEndpoints.GuardAsync(async () =>
        {
            // Not found, as it is to read: someone else's, a closed room, or a direct conversation
            // with an agent the caller may no longer use.
            var conversation = await store.FindConversationAsync(id, caller.PrincipalId, ct);
            if (conversation is null || !ConversationEndpoints.CanUse(caller, conversation))
                return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);

            // An event id is a ULID and nothing else; anything that is not one names no message.
            if (!AttachmentStore.IsSafeId(eventId))
                return Error(ProtocolErrorCode.EventNotFound, StatusCodes.Status404NotFound);

            var result = await store.DeleteMessageAsync(new DeleteMessageRequest
            {
                ConversationId = id,
                EventId = eventId,
                Actor = new EventActor(EventActor.User, caller.PrincipalId, ConversationEndpoints.NameOf(caller)),
                IsOwner = caller.IsOwner,
            }, ct);

            if (result.AttachmentIds.Count > 0 && options.Value.AttachmentsEnabled)
                DeleteFiles(http.RequestServices.GetRequiredService<AttachmentStore>(), result);

            return result.Outcome switch
            {
                DeleteMessageOutcome.Deleted => Results.NoContent(),
                DeleteMessageOutcome.MessageNotFound => Error(ProtocolErrorCode.EventNotFound, StatusCodes.Status404NotFound),
                DeleteMessageOutcome.NotYours => Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status403Forbidden),
                _ => Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound),
            };
        });
    }

    /// <summary>
    /// The bytes of a deleted message's files. After the commit, because a file cannot be put back; one
    /// that is left behind has no row, so nobody can fetch it and the next sweep collects it.
    /// </summary>
    internal static void DeleteFiles(AttachmentStore? files, DeleteMessageResult deleted)
    {
        foreach (var id in deleted.AttachmentIds) files?.Delete(id);
    }

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Results.Json(ErrorResponse.For(code), FleetProtocolJson.Options, statusCode: status);
}
