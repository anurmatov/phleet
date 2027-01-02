using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// <c>/api/auth</c>: how a browser signs in, how an app is enrolled, and how devices are listed
/// and revoked (docs/sign-in.md).
/// </summary>
/// <remarks>
/// <para>
/// Three routes need no credential, because they are how one is obtained: signing a browser in,
/// registering a device with a one-time code, and minting an access token. They are rate limited
/// (<see cref="RateLimitPolicy"/>). Each failure on them is one answer, <c>401</c>, whatever was
/// wrong.
/// </para>
/// <para>
/// Managing devices — issuing a code, listing, revoking another device — is for a signed-in
/// browser or the service bearer. An enrolled app may revoke itself and nothing else: a phone that
/// is lost must not be able to enroll its replacement or sign the other devices out.
/// </para>
/// <para>
/// No route returns a secret after the response that issues it, and nothing here logs one.
/// </para>
/// </remarks>
public static class AuthEndpoints
{
    /// <summary>Where the chat service asks who a caller is. Not proxied; carries its own bearer.</summary>
    public const string CheckPath = SignIn.CheckPath;

    /// <summary>The fixed-window limit on the routes that take no credential.</summary>
    public const string RateLimitPolicy = "auth-public";

    /// <summary>The purpose and subject of the token the chat service presents on <see cref="CheckPath"/>.</summary>
    public const string CheckTokenPurpose = SignIn.CheckTokenPurpose;
    public const string CheckTokenSubject = SignIn.CheckTokenSubject;

    public sealed record BrowserSessionBody(string? Token, string? DeviceName, string? Code = null);
    public sealed record EnrollmentBody(string? DeviceName);
    public sealed record RegisterDeviceBody(string? EnrollmentCode, string? DeviceName);
    public sealed record TokenBody(string? DeviceId, string? DeviceSecret);
    public sealed record CheckBody(string? Authorization, string? Cookie, string? Agent);
    public sealed record CreateUserBody(string? DisplayName, string[]? Agents = null, string[]? AllowedAgents = null,
        JsonElement Notes = default, JsonElement TelegramUserId = default);

    /// <summary>A field that is left out is not changed; <c>null</c> removes the notes or the Telegram id.</summary>
    public sealed record UpdateUserBody(string? DisplayName, string[]? Agents = null, string[]? AllowedAgents = null,
        JsonElement Notes = default, JsonElement TelegramUserId = default);

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // ── who am I ─────────────────────────────────────────────────────────

        app.MapGet("/api/auth/session", async (HttpContext http, [FromServices] CallerAuthenticator authenticator,
            [FromServices] AuthService auth, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var caller = CallerIdentity.Of(http);
            if (caller.Kind == CallerKind.None)
            {
                // With nothing gated there is nothing to be refused: the page is told it may carry
                // on, and that it has no session of its own yet.
                return authenticator.IsRequired
                    ? Results.Json(new { error = "Unauthorized", authRequired = true }, statusCode: StatusCodes.Status401Unauthorized)
                    : Results.Ok(new { authRequired = false, signedIn = false });
            }

            var user = caller.PrincipalId is null ? null : await auth.FindUserAsync(caller.PrincipalId, ct);
            if (caller.Kind is CallerKind.App or CallerKind.Browser && (user is null || !user.IsActive))
            {
                return authenticator.IsRequired
                    ? Results.Json(new { error = "Unauthorized", authRequired = true }, statusCode: StatusCodes.Status401Unauthorized)
                    : Results.Ok(new { authRequired = false, signedIn = false });
            }

            var role = user?.Role ?? (caller.Kind == CallerKind.Service ? UserRole.Owner : null);
            var allowedAgents = string.Equals(role, UserRole.Member, StringComparison.Ordinal) && caller.PrincipalId is not null
                ? await auth.ListUserAgentsAsync(caller.PrincipalId, ct)
                : null;

            return Results.Ok(new
            {
                authRequired = authenticator.IsRequired,
                signedIn = true,
                kind = KindName(caller.Kind),
                userId = caller.PrincipalId,
                displayName = user?.DisplayName,
                role,
                allowedAgents,
                deviceId = caller.DeviceId,
                avatarVersion = caller.PrincipalId is null
                    ? null
                    : (await UserAvatarVersionsAsync(scopes, ct)).GetValueOrDefault(caller.PrincipalId),
            });
        });

        // ── browsers ─────────────────────────────────────────────────────────

        app.MapPost("/api/auth/browser-codes", (HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] BrowserSignInCodeStore codes) =>
        {
            var principal = ManagingPrincipal(http, authenticator);
            if (principal is null) return Forbidden();

            var (code, expiresInSeconds) = codes.Issue(principal);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { code, expiresInSeconds });
        });

        app.MapPost("/api/auth/browser-session", async (HttpContext http, [FromBody] BrowserSessionBody? body,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] BrowserSignInCodeStore codes, CancellationToken ct) =>
        {
            var hasToken = !string.IsNullOrWhiteSpace(body?.Token);
            var hasCode = !string.IsNullOrWhiteSpace(body?.Code);
            if (hasToken && hasCode)
                return Unauthorized();

            string principalId;
            if (hasCode)
            {
                if (!codes.TryConsume(body!.Code, out principalId))
                    return Unauthorized();
                if (!authenticator.IsRequired && !string.Equals(principalId, UserRecord.OwnerId, StringComparison.Ordinal))
                    return AuthRequiredForMultiUser();
            }
            else
            {
                // The bootstrap token is the deployment's own secret. With none configured the
                // orchestrator gates nothing for solo owner deployments, and a session is issued to
                // whoever asks. Never issue an anonymous owner session if active member users exist.
                if (!authenticator.IsRequired && await auth.HasActiveNonOwnerUsersAsync(ct))
                    return AuthRequiredForMultiUser();
                if (authenticator.IsRequired && !authenticator.IsServiceToken(body?.Token?.Trim()))
                    return Unauthorized();
                principalId = UserRecord.OwnerId;
            }

            var result = await auth.SignInBrowserAsync(principalId, body?.DeviceName, ct);
            if (!result.Succeeded)
                return result.Error == AuthError.DeviceLimit ? DeviceLimit() : Unauthorized();

            var user = await auth.FindUserAsync(principalId, ct);
            var session = result.Value!;
            SessionCookies.Set(http, session.SessionToken, session.ExpiresAt);
            return Results.Ok(new
            {
                signedIn = true,
                kind = "browser",
                userId = principalId,
                role = user?.Role ?? UserRole.Owner,
                deviceId = session.DeviceId,
            });
        }).RequireRateLimiting(RateLimitPolicy);

        app.MapDelete("/api/auth/browser-session", async (HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth, CancellationToken ct) =>
        {
            var caller = CallerIdentity.Of(http);
            if (caller is { Kind: CallerKind.Browser, PrincipalId: not null, DeviceId: not null })
            {
                await auth.RevokeDeviceAsync(caller.PrincipalId, caller.DeviceId, ct);
                authenticator.Forget();
            }

            // Cleared whether or not the cookie still named a session: the person asked to be
            // signed out of this browser, and a stale cookie is not signed in either.
            SessionCookies.Clear(http);
            return Results.NoContent();
        });

        // ── apps ─────────────────────────────────────────────────────────────

        app.MapPost("/api/auth/enrollments", async (HttpContext http, [FromBody] EnrollmentBody? body,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth, CancellationToken ct) =>
        {
            var principal = ManagingPrincipal(http, authenticator);
            if (principal is null) return Forbidden();

            var result = await auth.IssueEnrollmentCodeAsync(principal, body?.DeviceName, ct);
            if (!result.Succeeded)
                return result.Error == AuthError.DeviceLimit ? DeviceLimit() : Unauthorized();

            return Results.Ok(new
            {
                enrollmentCode = result.Value!.EnrollmentCode,
                expiresInSeconds = result.Value.ExpiresInSeconds,
            });
        });

        app.MapPost("/api/auth/devices", async ([FromBody] RegisterDeviceBody? body,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth, CancellationToken ct) =>
        {
            if (!authenticator.IsRequired && await auth.HasActiveNonOwnerUsersAsync(ct))
                return AuthRequiredForMultiUser();

            var result = await auth.RegisterDeviceAsync(body?.EnrollmentCode, body?.DeviceName, ct);
            if (!result.Succeeded)
                return result.Error == AuthError.DeviceLimit ? DeviceLimit() : Unauthorized();

            return Results.Ok(new { deviceId = result.Value!.DeviceId, deviceSecret = result.Value.DeviceSecret });
        }).RequireRateLimiting(RateLimitPolicy);

        app.MapPost("/api/auth/token", async ([FromBody] TokenBody? body,
            [FromServices] AuthService auth, CancellationToken ct) =>
        {
            var result = await auth.MintTokenAsync(body?.DeviceId, body?.DeviceSecret, ct);
            if (!result.Succeeded)
                return Unauthorized();

            return Results.Ok(new { accessToken = result.Value!.AccessToken, expiresInSeconds = result.Value.ExpiresInSeconds });
        }).RequireRateLimiting(RateLimitPolicy);

        // ── devices ──────────────────────────────────────────────────────────

        app.MapGet("/api/auth/devices", async (HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth, CancellationToken ct) =>
        {
            var principal = ManagingPrincipal(http, authenticator);
            if (principal is null) return Forbidden();

            var caller = CallerIdentity.Of(http);
            var devices = await auth.ListDevicesAsync(principal, ct);
            return Results.Ok(new
            {
                devices = devices.Select(d => new
                {
                    deviceId = d.DeviceId,
                    kind = d.Kind == DeviceKind.Browser ? "browser" : "app",
                    name = d.Name,
                    registeredAt = d.RegisteredAt,
                    lastSeenAt = d.LastSeenAt,
                    revokedAt = d.RevokedAt,
                    current = string.Equals(d.DeviceId, caller.DeviceId, StringComparison.Ordinal),
                }),
            });
        });

        app.MapPost("/api/auth/devices/{deviceId}/revoke", async (string deviceId, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth, CancellationToken ct) =>
        {
            var caller = CallerIdentity.Of(http);
            var principal = ManagingPrincipal(http, authenticator);

            // An app (or a member's own browser) may end its own registration: "sign out of this device".
            if (principal is null
                && caller is { Kind: CallerKind.App or CallerKind.Browser, PrincipalId: not null }
                && string.Equals(caller.DeviceId, deviceId, StringComparison.Ordinal))
            {
                principal = caller.PrincipalId;
            }

            if (principal is null) return Forbidden();

            var revoked = await auth.RevokeDeviceAsync(principal, deviceId, ct);
            authenticator.Forget();
            if (!revoked)
                return Results.NotFound(new { error = "device_not_found" });

            if (caller.Kind == CallerKind.Browser && string.Equals(caller.DeviceId, deviceId, StringComparison.Ordinal))
                SessionCookies.Clear(http);

            return Results.NoContent();
        });

        // ── users (owner-only, authenticated mode only) ──────────────────────

        app.MapGet("/api/auth/users", async (HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;

            var users = await auth.ListUsersAsync(ct);
            var avatars = await UserAvatarVersionsAsync(scopes, ct);
            var items = new List<object>(users.Count);
            foreach (var u in users)
            {
                var devices = await auth.ListDevicesAsync(u.UserId, ct);
                var allowed = string.Equals(u.Role, UserRole.Member, StringComparison.Ordinal)
                    ? await auth.ListUserAgentsAsync(u.UserId, ct)
                    : null;
                items.Add(new
                {
                    userId = u.UserId,
                    displayName = u.DisplayName,
                    role = u.Role,
                    createdAt = u.CreatedAt,
                    revokedAt = u.RevokedAt,
                    allowedAgents = allowed,
                    notes = u.Notes,
                    telegramUserId = u.TelegramUserId,
                    activeDeviceCount = devices.Count(d => d.IsActive),
                    avatarVersion = avatars.GetValueOrDefault(u.UserId),
                });
            }

            return Results.Ok(new { users = items });
        });

        app.MapPost("/api/auth/users", async (HttpContext http, [FromBody] CreateUserBody? body,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;

            var displayName = AuthService.CleanDisplayName(body?.DisplayName);
            if (displayName.Length == 0)
                return Results.BadRequest(new { error = "display_name_required" });

            var requestedAgents = body?.Agents ?? body?.AllowedAgents;
            var (agents, agentError) = await ValidateAllowedAgentsAsync(requestedAgents, scopes, ct);
            if (agentError is not null) return agentError;
            var (notes, telegramUserId, profileError) = ReadProfile(body!.Notes, body.TelegramUserId);
            if (profileError is not null) return profileError;

            UserRecord? created;
            try
            {
                created = await auth.CreateMemberAsync(displayName, agents!, ct, notes, telegramUserId > 0 ? telegramUserId : null);
            }
            catch (TelegramUserLinkedException)
            {
                return TelegramUserLinked();
            }
            if (created is null)
                return Results.BadRequest(new { error = "display_name_required" });

            await UserDirectoryFiles.SyncAllAsync(scopes);
            return Results.Json(new
            {
                userId = created.UserId,
                displayName = created.DisplayName,
                role = created.Role,
                createdAt = created.CreatedAt,
                revokedAt = created.RevokedAt,
                allowedAgents = agents,
                notes = created.Notes,
                telegramUserId = created.TelegramUserId,
                activeDeviceCount = 0,
            }, statusCode: StatusCodes.Status201Created);
        });

        var updateUser = async (string userId, HttpContext http, [FromBody] UpdateUserBody? body,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;

            if (body is null)
                return Results.BadRequest(new { error = "body_required" });

            // The owner has every agent. Theirs are not a list anyone can edit.
            var requestedAgents = body.Agents ?? body.AllowedAgents;
            if (requestedAgents is not null && string.Equals(userId, UserRecord.OwnerId, StringComparison.Ordinal))
                return Results.BadRequest(new { error = "cannot_modify_owner" });

            if (body.DisplayName is not null && AuthService.CleanDisplayName(body.DisplayName).Length == 0)
                return Results.BadRequest(new { error = "display_name_required" });

            var (notes, telegramUserId, profileError) = ReadProfile(body.Notes, body.TelegramUserId);
            if (profileError is not null) return profileError;

            IReadOnlyList<string>? validatedAgents = null;
            if (requestedAgents is not null)
            {
                var (agents, agentError) = await ValidateAllowedAgentsAsync(requestedAgents, scopes, ct);
                if (agentError is not null) return agentError;
                validatedAgents = agents;
            }

            var existing = await auth.FindUserAsync(userId, ct);
            if (existing is null)
                return Results.NotFound(new { error = "user_not_found" });
            if (!existing.IsActive)
                return Results.Conflict(new { error = "user_revoked" });

            UserRecord? updated;
            try
            {
                updated = await auth.UpdateUserAsync(userId, body.DisplayName, validatedAgents, ct, notes, telegramUserId);
            }
            catch (TelegramUserLinkedException)
            {
                return TelegramUserLinked();
            }
            if (updated is null)
                return Results.NotFound(new { error = "user_not_found" });

            await UserDirectoryFiles.SyncAllAsync(scopes);
            var allowed = string.Equals(updated.Role, UserRole.Member, StringComparison.Ordinal)
                ? await auth.ListUserAgentsAsync(userId, ct)
                : null;
            var devices = await auth.ListDevicesAsync(userId, ct);
            return Results.Ok(new
            {
                userId = updated.UserId,
                displayName = updated.DisplayName,
                role = updated.Role,
                createdAt = updated.CreatedAt,
                revokedAt = updated.RevokedAt,
                allowedAgents = allowed,
                notes = updated.Notes,
                telegramUserId = updated.TelegramUserId,
                activeDeviceCount = devices.Count(d => d.IsActive),
            });
        };
        app.MapPatch("/api/auth/users/{userId}", updateUser);
        // The same edit under its first name, for a dashboard or a script from before #891.
        app.MapPut("/api/auth/users/{userId}", updateUser);

        app.MapPost("/api/auth/users/{userId}/revoke", async (string userId, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] BrowserSignInCodeStore codes, [FromServices] IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;
            if (string.Equals(userId, UserRecord.OwnerId, StringComparison.Ordinal))
                return Results.BadRequest(new { error = "cannot_revoke_owner" });

            var revoked = await auth.RevokeUserAsync(userId, ct);
            codes.RevokeForPrincipal(userId);
            authenticator.Forget();
            if (!revoked)
                return Results.NotFound(new { error = "user_not_found" });

            await UserDirectoryFiles.SyncAllAsync(scopes);
            return Results.NoContent();
        });

        app.MapPost("/api/auth/users/{userId}/enrollments", async (string userId, HttpContext http,
            [FromBody] EnrollmentBody? body, [FromServices] CallerAuthenticator authenticator,
            [FromServices] AuthService auth, CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;

            var user = await auth.FindUserAsync(userId, ct);
            if (user is null)
                return Results.NotFound(new { error = "user_not_found" });
            if (!user.IsActive)
                return Results.Conflict(new { error = "user_revoked" });

            var result = await auth.IssueEnrollmentCodeAsync(userId, body?.DeviceName, ct);
            if (!result.Succeeded)
                return result.Error == AuthError.DeviceLimit ? DeviceLimit() : Results.Conflict(new { error = "user_revoked" });

            return Results.Ok(new
            {
                enrollmentCode = result.Value!.EnrollmentCode,
                expiresInSeconds = result.Value.ExpiresInSeconds,
            });
        });

        app.MapPost("/api/auth/users/{userId}/browser-codes", async (string userId, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            [FromServices] BrowserSignInCodeStore codes, CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;

            var (status, code, expiresInSeconds) = await auth.TryIssueBrowserCodeAsync(userId, codes, ct);
            if (status == "not_found")
                return Results.NotFound(new { error = "user_not_found" });
            if (status != "ok" || code is null)
                return Results.Conflict(new { error = "user_revoked" });

            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { code, expiresInSeconds });
        });

        app.MapGet("/api/auth/users/{userId}/devices", async (string userId, HttpContext http,
            [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth, CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;

            var user = await auth.FindUserAsync(userId, ct);
            if (user is null)
                return Results.NotFound(new { error = "user_not_found" });

            var caller = CallerIdentity.Of(http);
            var devices = await auth.ListDevicesAsync(userId, ct);
            return Results.Ok(new
            {
                devices = devices.Select(d => new
                {
                    deviceId = d.DeviceId,
                    kind = d.Kind == DeviceKind.Browser ? "browser" : "app",
                    name = d.Name,
                    registeredAt = d.RegisteredAt,
                    lastSeenAt = d.LastSeenAt,
                    revokedAt = d.RevokedAt,
                    current = string.Equals(d.DeviceId, caller.DeviceId, StringComparison.Ordinal),
                }),
            });
        });

        app.MapPost("/api/auth/users/{userId}/devices/{deviceId}/revoke", async (string userId, string deviceId,
            HttpContext http, [FromServices] CallerAuthenticator authenticator, [FromServices] AuthService auth,
            CancellationToken ct) =>
        {
            if (RequireOwnerInAuthMode(http, authenticator) is { } denied) return denied;

            var revoked = await auth.RevokeDeviceAsync(userId, deviceId, ct);
            authenticator.Forget();
            if (!revoked)
                return Results.NotFound(new { error = "device_not_found" });

            return Results.NoContent();
        });

        // ── the chat service asks who a caller is ────────────────────────────

        app.MapPost(CheckPath, async (HttpContext http, [FromBody] CheckBody? body,
            [FromServices] JournalTokenService tokens, [FromServices] CallerAuthenticator authenticator,
            [FromServices] AuthService auth, [FromServices] IServiceScopeFactory scopes,
            [FromServices] AgentRegistry registry, [FromServices] IAgentRuntime runtime, CancellationToken ct) =>
        {
            var presented = CallerAuthenticator.BearerOf(http.Request.Headers.Authorization.FirstOrDefault());
            // 403, never 401: a 401 here means "the caller in the question is not signed in". A
            // refused service token is the two services holding different keys, and the chat service
            // says that as itself rather than refusing every person as though they signed in wrong.
            if (!tokens.TryVerify(presented, CheckTokenPurpose, out var subject)
                || !string.Equals(subject, CheckTokenSubject, StringComparison.Ordinal))
            {
                return Results.Json(new { error = "check_token_invalid" }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null) return Results.BadRequest(new { error = "body_required" });

            CallerIdentity caller;
            try
            {
                caller = await authenticator.ResolveAsync(body.Authorization, body.Cookie, ct);
            }
            catch (AuthStoreUnavailableException)
            {
                // Said as itself. The chat service answers its own caller 503, never a pass.
                return Results.Json(new { error = "sign_in_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (AuthBusyException)
            {
                return Results.Json(new { error = "too_many_requests" }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            // A device or a browser. The service bearer is the deployment's secret for automation
            // against this API; it names no device, and a conversation belongs to one.
            if (caller.Kind is not (CallerKind.App or CallerKind.Browser) || caller.PrincipalId is null)
                return Unauthorized();

            var user = await auth.FindUserAsync(caller.PrincipalId, ct);
            if (user is null || !user.IsActive)
                return Unauthorized();

            IReadOnlyList<string>? allowedAgents = string.Equals(user.Role, UserRole.Member, StringComparison.Ordinal)
                ? await auth.ListUserAgentsAsync(user.UserId, ct)
                : null;

            // Asked only when the chat service is about to open or use a conversation with an
            // agent. Answered for a verified caller alone, so the route says nothing about which
            // agents exist to anyone else. Null when no agent was named.
            bool? agentChatEnabled = null;
            bool agentReplySupported = false;
            if (!string.IsNullOrEmpty(body.Agent))
            {
                if (allowedAgents is not null && !allowedAgents.Contains(body.Agent, StringComparer.Ordinal))
                {
                    agentChatEnabled = false;
                }
                else
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetService<Data.OrchestratorDbContext>();
                    agentChatEnabled = db is not null
                        && ChatAgents.IsAvailable(tokens)
                        && ChatAgents.IsUsableName(body.Agent)
                        // Ordinal, after the query: the database compares names without regard to
                        // case, and an agent's chat identity is its exact name.
                        && (await db.Agents.AsNoTracking()
                                .Where(a => a.Name == body.Agent && a.ChatEnabled)
                                .Select(a => a.Name)
                                .ToListAsync(ct))
                            .Any(name => string.Equals(name, body.Agent, StringComparison.Ordinal));
                    if (agentChatEnabled == true)
                    {
                        var configured = await db!.Agents.AsNoTracking().Where(a => a.Name == body.Agent)
                            .Select(a => a.ContainerName).FirstOrDefaultAsync(ct);
                        agentReplySupported = await ChatAgents.SupportsReplyAsync(registry.Get(body.Agent), configured, runtime, ct);
                    }
                }
            }

            return Results.Ok(new
            {
                principalId = caller.PrincipalId,
                deviceId = caller.DeviceId,
                credentialId = caller.CredentialId,
                kind = KindName(caller.Kind),
                role = user.Role,
                displayName = user.DisplayName,
                allowedAgents,
                agentChatEnabled,
                agentReplySupported,
            });
        });

        // ── which agents a person can chat with ──────────────────────────────

        app.MapGet("/api/chat/agents", async (HttpContext http, [FromServices] JournalTokenService tokens,
            [FromServices] AuthService auth, [FromServices] IServiceScopeFactory scopes,
            [FromServices] AgentRegistry registry, [FromServices] IAgentRuntime runtime, CancellationToken ct) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetService<Data.OrchestratorDbContext>();
            if (db is null || !ChatAgents.IsAvailable(tokens))
                return Results.Ok(new { available = false, agents = Array.Empty<object>() });

            var caller = CallerIdentity.Of(http);
            HashSet<string>? allowedSet = null;
            if (caller.IsMember && caller.PrincipalId is not null)
            {
                var allowed = await auth.ListUserAgentsAsync(caller.PrincipalId, ct);
                allowedSet = new HashSet<string>(allowed, StringComparer.Ordinal);
            }

            var rows = await db.Agents.AsNoTracking()
                .Where(a => a.ChatEnabled)
                .OrderBy(a => a.Name)
                .Select(a => new { a.Name, a.DisplayName, a.ContainerName })
                .ToListAsync(ct);

            var avatars = await AvatarEndpoints.VersionsAsync(db, Avatars.Agent, ct);
            var agents = new List<object>();
            foreach (var row in rows.Where(a => ChatAgents.IsUsableName(a.Name)
                && (allowedSet is null || allowedSet.Contains(a.Name))))
                agents.Add(new
                {
                    agentName = row.Name,
                    displayName = string.IsNullOrWhiteSpace(row.DisplayName) ? row.Name : row.DisplayName,
                    replySupported = await ChatAgents.SupportsReplyAsync(registry.Get(row.Name), row.ContainerName, runtime, ct),
                    avatarVersion = avatars.GetValueOrDefault(row.Name),
                });
            return Results.Ok(new
            {
                available = true,
                agents,
            });
        });

        return app;
    }

    /// <summary>
    /// The user on whose behalf devices may be managed by this caller, or null when it may not.
    /// A signed-in browser manages its own user's devices; the service bearer, and anyone at all
    /// when nothing is gated, manages the owner's.
    /// </summary>
    private static string? ManagingPrincipal(HttpContext http, CallerAuthenticator authenticator)
    {
        var caller = CallerIdentity.Of(http);
        return caller.Kind switch
        {
            CallerKind.Browser or CallerKind.Service when caller.IsOwner => caller.PrincipalId,
            CallerKind.None when !authenticator.IsRequired => UserRecord.OwnerId,
            _ => null,
        };
    }

    /// <summary>Which picture each user has (#878). Empty without a database, which is where they are.</summary>
    private static async Task<IReadOnlyDictionary<string, string>> UserAvatarVersionsAsync(
        IServiceScopeFactory scopes, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await AvatarEndpoints.VersionsAsync(scope.ServiceProvider.GetService<Data.OrchestratorDbContext>(), Avatars.User, ct);
    }

    private static IResult? RequireOwnerInAuthMode(HttpContext http, CallerAuthenticator authenticator)
    {
        if (!authenticator.IsRequired)
            return AuthRequiredForMultiUser();
        var caller = CallerIdentity.Of(http);
        return caller.Kind is CallerKind.Browser or CallerKind.Service && caller.IsOwner
            ? null
            : Forbidden();
    }

    /// <summary>
    /// The notes and Telegram id of a create or an edit, checked. A field that was left out comes back
    /// null. One that is to be removed comes back as <c>""</c> or 0.
    /// </summary>
    private static (string? Notes, long? TelegramUserId, IResult? Error) ReadProfile(JsonElement notes, JsonElement telegramUserId)
    {
        string? cleaned = null;
        if (notes.ValueKind != JsonValueKind.Undefined)
        {
            if (notes.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                return (null, null, Results.BadRequest(new { error = "invalid_notes" }));
            cleaned = AuthService.CleanNotes(notes.GetString());
            if (cleaned.Length > AuthService.MaxNotesLength)
                return (null, null, Results.BadRequest(new { error = "notes_too_long", max = AuthService.MaxNotesLength }));
        }

        if (telegramUserId.ValueKind == JsonValueKind.Undefined) return (cleaned, null, null);
        if (telegramUserId.ValueKind == JsonValueKind.Null) return (cleaned, 0, null);
        return telegramUserId.ValueKind == JsonValueKind.Number && telegramUserId.TryGetInt64(out var id) && id > 0
            ? (cleaned, id, null)
            : (null, null, Results.BadRequest(new { error = "invalid_telegram_user_id" }));
    }

    private static IResult TelegramUserLinked() =>
        Results.Json(new { error = "telegram_user_already_linked" }, statusCode: StatusCodes.Status409Conflict);

    private static async Task<(IReadOnlyList<string>? Agents, IResult? Error)> ValidateAllowedAgentsAsync(
        string[]? requested, IServiceScopeFactory scopes, CancellationToken ct)
    {
        var cleaned = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in requested ?? [])
        {
            var name = raw?.Trim() ?? "";
            if (!ChatAgents.IsUsableName(name))
                return (null, Results.BadRequest(new { error = "unknown_agent", agent = name }));
            if (seen.Add(name))
                cleaned.Add(name);
        }

        if (cleaned.Count == 0)
            return (cleaned, null);

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<Data.OrchestratorDbContext>();
        if (db is not null)
        {
            var known = new HashSet<string>(
                await db.Agents.AsNoTracking().Select(a => a.Name).ToListAsync(ct),
                StringComparer.Ordinal);
            foreach (var name in cleaned)
            {
                if (!known.Contains(name))
                    return (null, Results.BadRequest(new { error = "unknown_agent", agent = name }));
            }
        }

        cleaned.Sort(StringComparer.Ordinal);
        return (cleaned, null);
    }

    private static string KindName(CallerKind kind) => kind switch
    {
        CallerKind.Browser => "browser",
        CallerKind.App => "app",
        CallerKind.Service => "service",
        _ => "none",
    };

    private static IResult Unauthorized() =>
        Results.Json(new { error = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

    private static IResult Forbidden() =>
        Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult AuthRequiredForMultiUser() =>
        Results.Json(new { error = "auth_required_for_multi_user" }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult DeviceLimit() =>
        Results.Json(new { error = "device_limit" }, statusCode: StatusCodes.Status409Conflict);
}

/// <summary>The session cookie's attributes, in one place.</summary>
public static class SessionCookies
{
    /// <summary>
    /// <c>HttpOnly</c> so page script cannot read it, <c>SameSite=Strict</c> so no other site's
    /// request carries it, and <c>Secure</c> whenever the request arrived over HTTPS — directly,
    /// or as the proxy in front reports it. A dashboard opened over plain HTTP on a private
    /// network still works; its cookie is simply not marked.
    /// </summary>
    public static void Set(HttpContext http, string sessionToken, DateTimeOffset expiresAt) =>
        http.Response.Cookies.Append(CallerAuthenticator.SessionCookie, sessionToken, Options(http, expiresAt));

    public static void Clear(HttpContext http) =>
        http.Response.Cookies.Delete(CallerAuthenticator.SessionCookie, Options(http, null));

    private static CookieOptions Options(HttpContext http, DateTimeOffset? expiresAt) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = http.Request.IsHttps
                 || string.Equals(http.Request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase),
        Path = "/",
        Expires = expiresAt,
        IsEssential = true,
    };
}
