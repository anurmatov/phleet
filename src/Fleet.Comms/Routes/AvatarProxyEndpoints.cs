using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace Fleet.Comms.Routes;

/// <summary>
/// The pictures of the people and agents of a room (#878), on the NORTH listener. The orchestrator
/// stores them and shows a member only their own; that two people share a room is known here.
/// </summary>
/// <remarks>
/// <b>Both must be in the room now: whoever asks, and whoever is asked about.</b> The internal route
/// this reads from answers for anyone, so a check of the caller alone would show a member everyone.
/// Every way it can fail is one <c>404</c>, the same as for a picture nobody set.
/// </remarks>
public static class AvatarProxyEndpoints
{
    private const string Pattern = "/v1/conversations/{id}/avatars/{kind}/{actorId}";

    public static readonly IReadOnlyList<string> Routes = [$"GET {Pattern}"];

    public static IEndpointRouteBuilder MapAvatarProxy(this IEndpointRouteBuilder app)
    {
        app.MapGet(Pattern, ReadAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        return app;
    }

    private static async Task<IResult> ReadAsync(
        HttpContext http, string id, string kind, string actorId, ISignInCheck signIn, IConversationStore store,
        AvatarClient avatars, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status401Unauthorized);

        return await ConversationEndpoints.GuardAsync(async () =>
        {
            // Null unless it is an open room the caller is in.
            var room = (await store.FindConversationAsync(id, caller.PrincipalId, ct))?.Room;
            var there = kind switch { Avatars.User => room?.Members, Avatars.Agent => room?.Agents, _ => null };
            if (there?.Contains(actorId, StringComparer.Ordinal) != true) return NotFound();

            var picture = await avatars.ReadAsync(kind, actorId, ct);
            if (picture is null) return Error(ProtocolErrorCode.Internal, StatusCodes.Status503ServiceUnavailable);
            if (picture.Bytes is null) return NotFound();

            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = Avatars.ContentSecurityPolicy;
            http.Response.Headers.CacheControl = Avatars.CacheControl;
            // Answers If-None-Match with 304.
            return Results.Bytes(picture.Bytes, picture.ContentType, entityTag: new EntityTagHeaderValue($"\"{picture.Sha256}\""));
        });
    }

    /// <summary>
    /// Everyone in a room with the version of their picture, for the summary of it. Null outside a room.
    /// </summary>
    internal static IReadOnlyList<RoomParticipant>? Participants(RoomInfo? room, AvatarVersions versions)
    {
        RoomParticipant Of(string kind, string id) => new() { Kind = kind, Id = id, AvatarVersion = versions.Of(kind, id) };
        return room is null ? null : [.. room.Members.Select(m => Of(Avatars.User, m)), .. room.Agents.Select(a => Of(Avatars.Agent, a))];
    }

    private static IResult NotFound() =>
        Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Results.Json(ErrorResponse.For(code), FleetProtocolJson.Options, statusCode: status);
}
