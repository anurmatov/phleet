using System.Security.Cryptography;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The pictures of people and agents (#878). Everyone signed in sets their own; the owner sets any.
/// </summary>
/// <remarks>
/// <para>
/// <b>A read needs a verified caller wherever sign-in is on, and this is where that is asked.</b>
/// <see cref="OrchestratorAuth.Decide"/> lets reads from the internal network through without one.
/// </para>
/// <para>
/// A member may read their own and those of the agents they are allowed. Anything else is the same
/// <c>404</c> as a picture nobody set, so the route does not say who or what exists. Whom they share
/// a room with they see through the chat service, which knows who is in it.
/// </para>
/// </remarks>
public static class AvatarEndpoints
{
    public static IEndpointRouteBuilder MapAvatarEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPut("/api/avatars/me", async (HttpContext http, [FromServices] CallerAuthenticator authenticator,
            [FromServices] AuthService auth, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            await SelfAsync(http, authenticator, auth, ct) is { } userId
                ? await SetAsync(http, scopes, Avatars.User, userId, ct)
                : Unauthorized());

        app.MapDelete("/api/avatars/me", async (HttpContext http, [FromServices] CallerAuthenticator authenticator,
            [FromServices] AuthService auth, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            await SelfAsync(http, authenticator, auth, ct) is { } userId
                ? await ClearAsync(scopes, Avatars.User, userId, ct)
                : Unauthorized());

        app.MapPut("/api/avatars/users/{userId}", async (string userId, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            RefuseNonOwner(http, authenticator)
            ?? (await auth.FindUserAsync(userId, ct) is null
                ? NotFound()
                : await SetAsync(http, scopes, Avatars.User, userId, ct)));

        app.MapDelete("/api/avatars/users/{userId}", async (string userId, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            RefuseNonOwner(http, authenticator)
            ?? (await auth.FindUserAsync(userId, ct) is null
                ? NotFound()
                : await ClearAsync(scopes, Avatars.User, userId, ct)));

        app.MapPut("/api/avatars/agents/{name}", async (string name, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AgentRegistry registry,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            RefuseNonOwner(http, authenticator)
            ?? (await AgentExistsAsync(scopes, name, ct)
                ? await SetAsync(http, scopes, Avatars.Agent, name, ct, registry)
                : NotFound()));

        app.MapDelete("/api/avatars/agents/{name}", async (string name, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AgentRegistry registry,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            RefuseNonOwner(http, authenticator)
            ?? (await AgentExistsAsync(scopes, name, ct)
                ? await ClearAsync(scopes, Avatars.Agent, name, ct, registry)
                : NotFound()));

        app.MapGet("/api/avatars/users/{userId}", (string userId, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            ReadAsync(http, authenticator, auth, scopes, Avatars.User, userId, ct));

        app.MapGet("/api/avatars/agents/{name}", (string name, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            ReadAsync(http, authenticator, auth, scopes, Avatars.Agent, name, ct));

        // ── the chat service, for the people and agents of a room ────────────
        // Internal, never proxied, and gated by its token alone. Whether the person it asks for may
        // see a picture is decided there: only it knows who is in a room.

        app.MapGet(Avatars.InternalPath, async (HttpContext http, [FromServices] JournalTokenService tokens,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (!ChatSendEndpoints.IsChatService(http, tokens)) return ChatSendEndpoints.TokenRefused();

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
            return Results.Ok(new
            {
                users = await VersionsAsync(db, Avatars.User, ct),
                agents = await VersionsAsync(db, Avatars.Agent, ct),
            });
        });

        app.MapGet(Avatars.InternalPath + "/{kind}/{id}", async (string kind, string id, HttpContext http,
            [FromServices] JournalTokenService tokens, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
            ChatSendEndpoints.IsChatService(http, tokens)
                ? await ServeAsync(http, scopes, kind, id, ct)
                : ChatSendEndpoints.TokenRefused());

        return app;
    }

    /// <summary>The version of every picture of this kind by whose it is; nobody without one is in it.</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> VersionsAsync(
        OrchestratorDbContext? db, string kind, CancellationToken ct) =>
        db is null
            ? new Dictionary<string, string>()
            : (await db.Avatars.AsNoTracking().Where(a => a.OwnerKind == kind)
                    .Select(a => new { a.OwnerId, a.Sha256 }).ToListAsync(ct))
                .ToDictionary(a => a.OwnerId, a => Avatars.VersionOf(a.Sha256), StringComparer.Ordinal);

    // ── who may ──────────────────────────────────────────────────────────────

    /// <summary>The active user a request sets its own picture for, or null. With nothing gated, the owner.</summary>
    private static async Task<string?> SelfAsync(
        HttpContext http, CallerAuthenticator authenticator, AuthService auth, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(http);
        var userId = caller.Kind == CallerKind.None && !authenticator.IsRequired ? UserRecord.OwnerId : caller.PrincipalId;
        return userId is not null && await auth.FindUserAsync(userId, ct) is { IsActive: true } ? userId : null;
    }

    private static IResult? RefuseNonOwner(HttpContext http, CallerAuthenticator authenticator)
    {
        var caller = CallerIdentity.Of(http);
        if (caller.Kind == CallerKind.None) return authenticator.IsRequired ? Unauthorized() : null;
        return caller.IsOwner ? null : Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);
    }

    private static async Task<bool> AgentExistsAsync(IServiceScopeFactory scopes, string name, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        // Ordinal after the query: the database compares names without regard to case.
        return scope.ServiceProvider.GetService<OrchestratorDbContext>() is { } db
            && (await db.Agents.AsNoTracking().Where(a => a.Name == name).Select(a => a.Name).ToListAsync(ct))
                .Contains(name, StringComparer.Ordinal);
    }

    private static async Task<IResult> ReadAsync(
        HttpContext http, CallerAuthenticator authenticator, AuthService auth, IServiceScopeFactory scopes,
        string kind, string id, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(http);
        if (caller.Kind == CallerKind.None)
        {
            if (authenticator.IsRequired) return Unauthorized();
        }
        else if (!caller.IsOwner)
        {
            var theirs = caller.PrincipalId is { } me && (kind == Avatars.User
                ? string.Equals(id, me, StringComparison.Ordinal)
                : (await auth.ListUserAgentsAsync(me, ct)).Contains(id, StringComparer.Ordinal));
            if (!theirs) return NotFound();
        }

        return await ServeAsync(http, scopes, kind, id, ct);
    }

    // ── the pictures ─────────────────────────────────────────────────────────

    private static async Task<IResult> ServeAsync(
        HttpContext http, IServiceScopeFactory scopes, string kind, string id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db) return NotFound();

        var avatar = await db.Avatars.AsNoTracking().FirstOrDefaultAsync(a => a.OwnerKind == kind && a.OwnerId == id, ct);
        if (avatar is null || !string.Equals(avatar.OwnerId, id, StringComparison.Ordinal)) return NotFound();

        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = Avatars.ContentSecurityPolicy;
        http.Response.Headers.CacheControl = Avatars.CacheControl;
        // Answers If-None-Match with 304.
        return Results.Bytes(avatar.Data, avatar.ContentType, entityTag: new EntityTagHeaderValue($"\"{avatar.Sha256}\""));
    }

    private static async Task<IResult> SetAsync(
        HttpContext http, IServiceScopeFactory scopes, string kind, string id, CancellationToken ct,
        AgentRegistry? registry = null)
    {
        if (await ReadBodyAsync(http.Request, ct) is not { } bytes)
            return Results.Json(new { error = "avatar_too_large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
        if (Avatars.AcceptedType(bytes) is not { } contentType)
            return Results.Json(new { error = "avatar_unsupported" }, statusCode: StatusCodes.Status422UnprocessableEntity);

        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
            return Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var avatar = await db.Avatars.FindAsync([kind, id], ct);
        if (avatar is null)
        {
            avatar = new Avatar { OwnerKind = kind, OwnerId = id, ContentType = contentType, Sha256 = sha256, Data = bytes };
            db.Avatars.Add(avatar);
        }

        (avatar.ContentType, avatar.Sha256, avatar.Data, avatar.UpdatedAt) = (contentType, sha256, bytes, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);

        var avatarVersion = Avatars.VersionOf(sha256);
        registry?.SetAvatarVersion(id, avatarVersion);
        if (kind == Avatars.Agent)
            await AgentAvatarFiles.SyncAgentAsync(scopes, id);
        return Results.Ok(new { avatarVersion });
    }

    private static async Task<IResult> ClearAsync(
        IServiceScopeFactory scopes, string kind, string id, CancellationToken ct, AgentRegistry? registry = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
            return Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

        await db.Avatars.Where(a => a.OwnerKind == kind && a.OwnerId == id).ExecuteDeleteAsync(ct);
        registry?.SetAvatarVersion(id, null);
        if (kind == Avatars.Agent)
            await AgentAvatarFiles.SyncAgentAsync(scopes, id);
        return Results.NoContent();
    }

    /// <summary>The body, or null when it is larger than a picture may be. No more than that is read.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > Avatars.MaxBytes) return null;

        var buffer = new byte[Avatars.MaxBytes + 1];
        var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return count > Avatars.MaxBytes ? null : buffer[..count];
    }

    private static IResult Unauthorized() =>
        Results.Json(new { error = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

    private static IResult NotFound() =>
        Results.Json(new { error = "avatar_not_found" }, statusCode: StatusCodes.Status404NotFound);
}
