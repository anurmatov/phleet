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
/// Who is in a room (#877), on the NORTH listener beside the conversation routes. What is said in
/// one goes through those, like any conversation.
/// </summary>
/// <remarks>
/// Only the owner makes, changes and closes a room: <c>401</c> without a credential, <c>403</c> for
/// anyone else. A member has one switch of their own, whether the room notifies them.
/// </remarks>
public static class RoomEndpoints
{
    public static readonly IReadOnlyList<string> Routes =
    [
        "POST /v1/rooms",
        "PATCH /v1/rooms/{id}",
        "DELETE /v1/rooms/{id}",
        "PUT /v1/rooms/{id}/mute",
    ];

    public static IEndpointRouteBuilder MapRoomApi(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/rooms", CreateAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        app.MapPatch("/v1/rooms/{id}", UpdateAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        app.MapDelete("/v1/rooms/{id}", CloseAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        app.MapPut("/v1/rooms/{id}/mute", MuteAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        return app;
    }

    private static async Task<IResult> CreateAsync(
        HttpContext http, ISignInCheck signIn, IRoomParticipantCheck participants, IConversationStore store,
        AvatarClient avatars, CancellationToken ct)
    {
        var (owner, refusal) = await OwnerAsync(http, signIn, ct);
        if (owner is null) return refusal!;

        var (room, malformed) = await ReadAsync(http, owner, ct);
        if (room is null) return malformed!;
        if (room.Title is null) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        return await ConversationEndpoints.GuardAsync(async () =>
        {
            // The owner is in every room, so a body that names nobody is a room with them alone.
            var members = room.Members ?? [owner.PrincipalId];
            var agents = room.Agents ?? [];
            if (await RefuseParticipantsAsync(participants, owner, members, agents, ct) is { } refused) return refused;

            var id = await store.CreateRoomAsync(new CreateRoomRequest
            {
                ChannelId = ConversationEndpoints.ClientChannelId,
                Title = room.Title, Members = members, Agents = agents,
            }, ct);
            return await AnswerAsync(store, avatars, id, owner, StatusCodes.Status201Created, ct);
        });
    }

    private static async Task<IResult> UpdateAsync(
        HttpContext http, string id, ISignInCheck signIn, IRoomParticipantCheck participants, IConversationStore store,
        AvatarClient avatars, CancellationToken ct)
    {
        var (owner, refusal) = await OwnerAsync(http, signIn, ct);
        if (owner is null) return refusal!;

        var (room, malformed) = await ReadAsync(http, owner, ct);
        if (room is null) return malformed!;

        return await ConversationEndpoints.GuardAsync(async () =>
        {
            if ((await store.FindConversationAsync(id, owner.PrincipalId, ct))?.Room is not { } now) return NotFound();

            // Only who is new to the room. Someone whose access has since been revoked is still
            // listed in it, and must not stand in the way of a change of title.
            if (await RefuseParticipantsAsync(
                    participants, owner,
                    (room.Members ?? []).Except(now.Members, StringComparer.Ordinal).ToList(),
                    (room.Agents ?? []).Except(now.Agents, StringComparer.Ordinal).ToList(), ct) is { } refused)
                return refused;

            var gone = await store.UpdateRoomAsync(new UpdateRoomRequest
            {
                RoomId = id, Title = room.Title, Members = room.Members, Agents = room.Agents,
            }, ct);
            if (gone is null) return NotFound();

            foreach (var principalId in gone) await StreamEndpoint.ClosePrincipalStreamsAsync(id, principalId);
            return await AnswerAsync(store, avatars, id, owner, StatusCodes.Status200OK, ct);
        });
    }

    private static async Task<IResult> CloseAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var (owner, refusal) = await OwnerAsync(http, signIn, ct);
        if (owner is null) return refusal!;

        return await ConversationEndpoints.GuardAsync(async () =>
        {
            if (!await store.CloseRoomAsync(id, ct)) return NotFound();
            await StreamEndpoint.ClosePrincipalStreamsAsync(id);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });
    }

    private static async Task<IResult> MuteAsync(
        HttpContext http, string id, ISignInCheck signIn, IConversationStore store, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status401Unauthorized);

        var body = await NorthEndpoints.ReadBodyAsync<MuteRoomBody>(http, ct);
        if (body?.Muted is not { } muted) return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);
        if (!ProtocolVersion.IsSupported(body.Protocol))
            return Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest);

        return await ConversationEndpoints.GuardAsync(async () =>
            await store.MuteRoomAsync(id, caller.PrincipalId, muted, ct)
                ? Results.StatusCode(StatusCodes.Status204NoContent)
                : NotFound());
    }

    // ── shared ───────────────────────────────────────────────────────────────

    private static async Task<(AuthenticatedPrincipal? Owner, IResult? Refusal)> OwnerAsync(
        HttpContext http, ISignInCheck signIn, CancellationToken ct)
    {
        var caller = await NorthEndpoints.AuthenticateAsync(http, signIn, ct);
        if (caller is null) return (null, Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status401Unauthorized));
        return caller.IsOwner
            ? (caller, null)
            : (null, Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status403Forbidden));
    }

    private sealed record Wanted(string? Title, IReadOnlyList<string>? Members, IReadOnlyList<string>? Agents);

    /// <summary>The body, checked. A list that is there has the owner first and names nobody twice.</summary>
    private static async Task<(Wanted? Room, IResult? Malformed)> ReadAsync(
        HttpContext http, AuthenticatedPrincipal owner, CancellationToken ct)
    {
        var malformed = Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        var body = await NorthEndpoints.ReadBodyAsync<RoomBody>(http, ct);
        if (body is null) return (null, malformed);
        if (!ProtocolVersion.IsSupported(body.Protocol))
            return (null, Error(ProtocolErrorCode.UnsupportedProtocol, StatusCodes.Status400BadRequest));

        var title = body.Title?.Trim();
        if (title is { Length: 0 or > ProtocolLimits.MaxRoomTitleChars } || title?.Any(char.IsControl) == true)
            return (null, malformed);

        var members = body.MemberIds?.Prepend(owner.PrincipalId).Distinct(StringComparer.Ordinal).ToList();
        if (members is { Count: > ProtocolLimits.MaxRoomMembers }
            || members?.All(id => ConversationEndpoints.IsValidIdentifier(id) && id.Length <= MaxPrincipalChars) == false)
            return (null, malformed);

        var agents = body.AgentNames?.Distinct(StringComparer.Ordinal).ToList();
        if (agents is { Count: > ProtocolLimits.MaxRoomAgents } || agents?.All(JournalTokens.IsValidSubject) == false)
            return (null, malformed);

        return (new Wanted(title, members, agents), null);
    }

    /// <summary><c>conversation_members.principal_id</c>.</summary>
    private const int MaxPrincipalChars = 64;

    private static async Task<IResult?> RefuseParticipantsAsync(
        IRoomParticipantCheck participants, AuthenticatedPrincipal owner,
        IReadOnlyList<string> members, IReadOnlyList<string> agents, CancellationToken ct)
    {
        // The owner just signed in; nobody needs asking about them.
        var others = members.Where(id => !string.Equals(id, owner.PrincipalId, StringComparison.Ordinal)).ToList();
        if (others.Count == 0 && agents.Count == 0) return null;

        return await participants.CheckAsync(others, agents, ct) switch
        {
            RoomParticipants.Allowed => null,
            RoomParticipants.MemberUnavailable => Error(ProtocolErrorCode.MemberUnavailable, StatusCodes.Status409Conflict),
            RoomParticipants.AgentUnavailable => Error(ProtocolErrorCode.AgentUnavailable, StatusCodes.Status409Conflict),
            _ => Error(ProtocolErrorCode.Internal, StatusCodes.Status503ServiceUnavailable),
        };
    }

    private static async Task<IResult> AnswerAsync(
        IConversationStore store, AvatarClient avatars, string id, AuthenticatedPrincipal owner, int status,
        CancellationToken ct) =>
        await store.FindConversationAsync(id, owner.PrincipalId, ct) is { } room
            ? Results.Json(
                new RoomResponse { Room = ConversationEndpoints.ToListItem(room, await avatars.VersionsAsync(ct)) },
                FleetProtocolJson.Options, statusCode: status)
            : NotFound();

    private static IResult NotFound() =>
        Error(ProtocolErrorCode.ConversationNotFound, StatusCodes.Status404NotFound);

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Results.Json(ErrorResponse.For(code), FleetProtocolJson.Options, statusCode: status);
}
