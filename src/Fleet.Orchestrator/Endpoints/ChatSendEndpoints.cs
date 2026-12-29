using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// What the chat service asks before it writes: may this agent send with this tool now, and to
/// whom (#868), may it reach conversations that are not its own (#986), and may these people and
/// agents be put in a room (#877)?
/// </summary>
/// <remarks>
/// Internal, never proxied, and carries the chat service's own token. Read from the database on
/// every call, so a revoked user, a removed agent and a disabled grant all apply to the next one.
/// </remarks>
public static class ChatSendEndpoints
{
    /// <param name="UserId">
    /// Whom <c>send_to_user</c> names, or whose direct conversation <c>set_reaction</c> is in; that
    /// one leaves it out in a room. Not read for the other tools.
    /// </param>
    public sealed record SendTargetBody(string? Agent, string? Tool, string? UserId);

    public sealed record CrossChatBody(string? Agent, string? Tool);

    public sealed record RoomParticipantsBody(IReadOnlyList<string>? MemberIds, IReadOnlyList<string>? AgentNames);

    /// <summary>More names than any room holds is not a question about a room.</summary>
    public const int MaxParticipants = 100;

    public static IEndpointRouteBuilder MapChatSendEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(SignIn.SendTargetPath, async (HttpContext http, [FromBody] SendTargetBody? body,
            [FromServices] JournalTokenService tokens, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (!IsChatService(http, tokens))
                return TokenRefused();

            if (body?.Agent is not { } name
                || body.Tool is not (SignIn.SendToOwnerTool or SignIn.SendToUserTool or SignIn.SendToRoomTool
                    or SignIn.SetReactionTool))
                return Results.BadRequest(new { error = "body_invalid" });

            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
                return Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

            if (await FindGrantedAsync(db, name, SignIn.SendServer, body.Tool, ct) is not { } agent)
                return Refuse(SignIn.SendNotGranted);

            if (!ChatAgents.IsEffective(agent, tokens))
                return Refuse(SignIn.SendChatUnavailable);

            // A room belongs to the owner, and the chat service knows which agents are in it.
            if (body.Tool == SignIn.SendToRoomTool || body is { Tool: SignIn.SetReactionTool, UserId: null })
                return Results.Ok(new { principalId = UserRecord.OwnerId });

            // Only the tool decides that the owner is meant. A send_to_user that names nobody
            // reaches nobody.
            var principalId = body.Tool == SignIn.SendToOwnerTool ? UserRecord.OwnerId : body.UserId;

            return await ChatAgents.IsReachableAsync(db, principalId, agent.Name, ct)
                ? Results.Ok(new { principalId })
                : Refuse(SignIn.SendUserNotReachable);
        });

        // Two permissions, each its own switch, and never one for the other.
        app.MapPost(SignIn.CrossChatPath, async (HttpContext http, [FromBody] CrossChatBody? body,
            [FromServices] JournalTokenService tokens, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (!IsChatService(http, tokens))
                return TokenRefused();

            (string Server, Func<Agent, bool> IsOn)? permission = body?.Tool switch
            {
                SignIn.SearchChatMessagesTool or SignIn.GetChatMessageTool => (SignIn.HistoryServer, a => a.AllowCrossChatSearch),
                SignIn.DeleteChatMessageTool => (SignIn.SendServer, a => a.AllowCrossChatDelete),
                _ => null,
            };
            if (body?.Agent is not { } name || permission is not var (server, isOn))
                return Results.BadRequest(new { error = "body_invalid" });

            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
                return Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

            return await FindGrantedAsync(db, name, server, body.Tool, ct) is not { } agent ? Refuse(SignIn.SendNotGranted)
                : isOn(agent) ? Results.Ok(new { allowed = true })
                : Refuse(SignIn.CrossChatNotAllowed);
        });

        app.MapPost(SignIn.RoomParticipantsPath, async (HttpContext http, [FromBody] RoomParticipantsBody? body,
            [FromServices] JournalTokenService tokens, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (!IsChatService(http, tokens))
                return TokenRefused();

            if (body is not { MemberIds: { Count: <= MaxParticipants } memberIds, AgentNames: { Count: <= MaxParticipants } agentNames }
                || memberIds.Concat(agentNames).Any(string.IsNullOrEmpty))
                return Results.BadRequest(new { error = "body_invalid" });

            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
                return Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

            // Ordinal after each query: the database compares without regard to case.
            var active = (await db.AuthUsers.AsNoTracking()
                    .Where(u => memberIds.Contains(u.UserId) && u.RevokedAt == null)
                    .Select(u => u.UserId)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var effective = (await db.Agents.AsNoTracking()
                    .Where(a => agentNames.Contains(a.Name))
                    .ToListAsync(ct))
                .Where(a => ChatAgents.IsEffective(a, tokens))
                .Select(a => a.Name)
                .ToHashSet(StringComparer.Ordinal);

            return Results.Ok(new { members = memberIds.All(active.Contains), agents = agentNames.All(effective.Contains) });
        });

        return app;
    }

    /// <summary>The agent, when it exists and this tool is granted to it now.</summary>
    private static async Task<Agent?> FindGrantedAsync(
        OrchestratorDbContext db, string name, string server, string tool, CancellationToken ct)
    {
        // Ordinal after the query: the database compares names without regard to case.
        var agent = (await db.Agents.AsNoTracking().Include(a => a.Tools)
                .Where(a => a.Name == name)
                .ToListAsync(ct))
            .FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal));

        return agent is not null && AgentToolGrants.Allows(
                agent.Tools.Where(t => t.IsEnabled).Select(t => t.ToolName), server, tool)
            ? agent
            : null;
    }

    /// <summary>Whether the request carries the chat service's own token.</summary>
    internal static bool IsChatService(HttpContext http, JournalTokenService tokens) =>
        tokens.TryVerify(
            CallerAuthenticator.BearerOf(http.Request.Headers.Authorization.FirstOrDefault()), SignIn.CheckTokenPurpose, out var subject)
        && string.Equals(subject, SignIn.CheckTokenSubject, StringComparison.Ordinal);

    internal static IResult TokenRefused() =>
        Results.Json(new { error = "check_token_invalid" }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult Refuse(string refusal) => Results.Ok(new { refusal });
}
