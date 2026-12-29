using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Fleet.Comms.Routes;

/// <summary>
/// Emoji reactions (#878), on the NORTH listener beside the conversation routes, for a direct
/// conversation and a room alike.
/// </summary>
/// <remarks>
/// Whoever may read the conversation may react in it. Both routes may be repeated: they say how the
/// message should be, and answer with how it is. A change reaches everyone as a
/// <c>reaction.updated</c> event on the stream they already have.
/// </remarks>
public static class ReactionEndpoints
{
    private const string Pattern = "/v1/conversations/{id}/events/{eventId}/reactions";

    public static readonly IReadOnlyList<string> Routes = [$"PUT {Pattern}", $"DELETE {Pattern}"];

    public static IEndpointRouteBuilder MapReactionApi(this IEndpointRouteBuilder app)
    {
        app.MapPut(Pattern, AddAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        app.MapDelete(Pattern, RemoveAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        return app;
    }

    private static async Task<IResult> AddAsync(
        HttpContext http, string id, string eventId, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return await RefuseAsync(http, signIn, ct);

        var body = await NorthEndpoints.ReadBodyAsync<ReactionBody>(http, ct);
        if (body is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);
        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);

        return await SetAsync(http, signIn, store, caller, id, eventId, body.Emoji, ReactionAction.Add, ct);
    }

    private static async Task<IResult> RemoveAsync(
        HttpContext http, string id, string eventId, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return await RefuseAsync(http, signIn, ct);

        return await SetAsync(http, signIn, store, caller, id, eventId, http.Request.Query["emoji"], ReactionAction.Remove, ct);
    }

    private static Task<IResult> SetAsync(
        HttpContext http, ISignInCheck signIn, IConversationStore store, AuthenticatedPrincipal caller,
        string id, string eventId, string? emoji,
        ReactionAction action, CancellationToken ct) => ConversationEndpoints.GuardAsync(async () =>
    {
        // A direct conversation with an agent the caller may no longer use is not found, as it is to
        // read. A closed room is not found here either, and the store says which of the two it is.
        var conversation = await store.FindConversationAsync(id, caller.PrincipalId, ct);
        if (conversation is not null && !ConversationEndpoints.CanUse(caller, conversation))
            return Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);

        // An event id is a ULID and nothing else; anything that is not one names no message.
        if (!AttachmentStore.IsSafeId(eventId))
            return Error(ProtocolErrorCode.ReactionTargetNotFound, StatusCodes.Status404NotFound);

        if (action == ReactionAction.Add && conversation is { Room: null }
            && await ConversationEndpoints.RefuseUnlessAgentChatAsync(http, signIn, conversation.AgentName, caller, ct)
                is { } refusal)
            return refusal;

        var result = await store.SetReactionAsync(new SetReactionRequest
        {
            ConversationId = id,
            EventId = eventId,
            Emoji = emoji,
            Action = action,
            Actor = new EventActor(EventActor.User, caller.PrincipalId, ConversationEndpoints.NameOf(caller)),
            HumanRole = caller.Role,
        }, ct);

        return result.Outcome switch
        {
            ReactionOutcome.Done => Results.Json(
                new ReactionsResponse
                {
                    EventId = eventId, Reactions = result.Reactions, ReactionsAsOfSeq = result.AsOfSeq,
                }, FleetProtocolJson.Options),
            ReactionOutcome.ConversationClosed => Error(ProtocolErrorCode.ConversationClosed, StatusCodes.Status409Conflict),
            ReactionOutcome.TargetNotFound => Error(ProtocolErrorCode.ReactionTargetNotFound, StatusCodes.Status404NotFound),
            ReactionOutcome.InvalidEmoji => Error(ProtocolErrorCode.InvalidEmoji, StatusCodes.Status400BadRequest),
            ReactionOutcome.LimitReached => Error(ProtocolErrorCode.ReactionLimit, StatusCodes.Status422UnprocessableEntity),
            _ => Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound),
        };
    });

    /// <summary>
    /// <c>401</c>, or <c>403</c> when the credential does name someone: what was missing is then the
    /// header a browser's write must carry.
    /// </summary>
    internal static async Task<IResult> RefuseAsync(HttpContext http, ISignInCheck signIn, CancellationToken ct)
    {
        var isSignedIn = PresentedCredential.Of(http.Request) is { } credential
            && (await signIn.CheckAsync(credential, agent: null, fresh: false, ct)).Outcome == SignInOutcome.Signed;
        return Error(
            ProtocolErrorCode.Unauthorized,
            isSignedIn ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized);
    }

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Results.Json(ErrorResponse.For(code), FleetProtocolJson.Options, statusCode: status);
}
