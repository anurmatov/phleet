using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The chat service's question before it writes a message an agent sends first (#868): may this
/// agent send with this tool now, and to whom?
/// </summary>
/// <remarks>
/// Internal, never proxied, and carries the chat service's own token. Read from the database on
/// every call, so a revoked user, a removed agent and a disabled grant all apply to the next one.
/// </remarks>
public static class ChatSendEndpoints
{
    /// <param name="UserId">Whom <c>send_to_user</c> names. Not read for <c>send_to_owner</c>.</param>
    public sealed record SendTargetBody(string? Agent, string? Tool, string? UserId);

    public static IEndpointRouteBuilder MapChatSendEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(SignIn.SendTargetPath, async (HttpContext http, [FromBody] SendTargetBody? body,
            [FromServices] JournalTokenService tokens, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var presented = CallerAuthenticator.BearerOf(http.Request.Headers.Authorization.FirstOrDefault());
            if (!tokens.TryVerify(presented, SignIn.CheckTokenPurpose, out var subject)
                || !string.Equals(subject, SignIn.CheckTokenSubject, StringComparison.Ordinal))
                return Results.Json(new { error = "check_token_invalid" }, statusCode: StatusCodes.Status403Forbidden);

            if (body?.Agent is not { } name || body.Tool is not (SignIn.SendToOwnerTool or SignIn.SendToUserTool))
                return Results.BadRequest(new { error = "body_invalid" });

            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
                return Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

            // Ordinal after the query: the database compares names without regard to case.
            var agent = (await db.Agents.AsNoTracking().Include(a => a.Tools)
                    .Where(a => a.Name == name)
                    .ToListAsync(ct))
                .FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal));

            if (agent is null || !AgentToolGrants.Allows(
                    agent.Tools.Where(t => t.IsEnabled).Select(t => t.ToolName), SignIn.SendServer, body.Tool))
                return Refuse(SignIn.SendNotGranted);

            if (!ChatAgents.IsEffective(agent, tokens))
                return Refuse(SignIn.SendChatUnavailable);

            // Only the tool decides that the owner is meant. A send_to_user that names nobody
            // reaches nobody.
            var principalId = body.Tool == SignIn.SendToOwnerTool ? UserRecord.OwnerId : body.UserId;

            return await ChatAgents.IsReachableAsync(db, principalId, agent.Name, ct)
                ? Results.Ok(new { principalId })
                : Refuse(SignIn.SendUserNotReachable);
        });

        return app;
    }

    private static IResult Refuse(string refusal) => Results.Ok(new { refusal });
}
