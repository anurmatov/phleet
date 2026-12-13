using System.Text.Json;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Auth;
using Microsoft.AspNetCore.Mvc;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The REST surface the dashboard's setup banner uses: setup status, and validating and saving the
/// Telegram and GitHub App settings.
/// </summary>
public static class SetupEndpoints
{
    public static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/setup/status", (SetupService setup) =>
            Results.Ok(setup.GetStatus()));

        // #700: each provider's latest token refresh, so a revoked refresh token shows instead of
        // failing silently. Empty when Temporal is not configured or cannot be read.
        app.MapGet("/api/setup/providers/refresh", async (TemporalClientRegistry temporal, CancellationToken ct) =>
        {
            if (!temporal.IsConfigured)
                return Results.Ok(Array.Empty<ProviderRefreshOutcome>());
            try
            {
                return Results.Ok(await temporal.ListProviderRefreshOutcomesAsync(TimeSpan.FromDays(7), ct));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Results.Ok(Array.Empty<ProviderRefreshOutcome>());
            }
        });

        // #726: each cloud provider's latest rate-limit snapshot, as agents reported it on their
        // heartbeats. Passive: it ages while no agent on the provider runs a turn.
        app.MapGet("/api/setup/providers/quota", (AgentRegistry registry) =>
            Results.Ok(registry.Quotas.Snapshot()));

        app.MapPost("/api/setup/providers/relogin", async (HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await ReloginSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            var request = await ReadReloginBodyAsync<ReloginStart>(ctx, ct);
            if (request?.Provider is not ("claude" or "codex" or "gemini")) return Results.BadRequest();
            return login.Start(session, request.Provider) is { } status
                ? Results.Ok(status) : Results.Conflict(new { error = "relogin_unavailable_or_busy" });
        });
        app.MapGet("/api/setup/providers/relogin/{id}", async (string id, HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await ReloginSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            return login.Status(session, id) is { } status ? Results.Ok(status) : Results.NotFound();
        });
        app.MapPost("/api/setup/providers/relogin/{id}/code", async (string id, HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await ReloginSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            var request = await ReadReloginBodyAsync<ReloginCode>(ctx, ct);
            return login.Submit(session, id, request?.Code) ? Results.NoContent() : Results.BadRequest();
        });
        app.MapDelete("/api/setup/providers/relogin/{id}", async (string id, HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await ReloginSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            return login.Cancel(session, id) ? Results.NoContent() : Results.NotFound();
        });

        app.MapPost("/api/setup/telegram/validate", async (
            HttpRequest request, SetupService setup, CancellationToken ct) =>
        {
            TelegramSetupRequest? req;
            try { req = await request.ReadFromJsonAsync<TelegramSetupRequest>(ct); }
            catch { return Results.BadRequest(new { error = "invalid_json" }); }
            if (req is null) return Results.BadRequest(new { error = "empty_body" });

            var result = await setup.ValidateTelegramAsync(req, ct);
            if (!result.Valid)
                return Results.BadRequest(new { error = result.ErrorCode, detail = result.ErrorDetail });
            await setup.UpdateLastValidatedAsync("telegram");
            return Results.Ok(new { valid = true, ctoBot = result.CtoBot, notifierBot = result.NotifierBot, groupChat = result.GroupChat, warnings = result.Warnings });
        });

        app.MapPost("/api/setup/telegram/save", async (
            HttpRequest request, SetupService setup, ConfigService config, CancellationToken ct) =>
        {
            TelegramSetupRequest? req;
            try { req = await request.ReadFromJsonAsync<TelegramSetupRequest>(ct); }
            catch { return Results.BadRequest(new { error = "invalid_json" }); }
            if (req is null) return Results.BadRequest(new { error = "empty_body" });

            try { await setup.SaveTelegramAsync(req, config, ct); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            return Results.Ok(new { saved = true });
        });

        app.MapPost("/api/setup/github/validate", async (
            HttpRequest request, SetupService setup, CancellationToken ct) =>
        {
            GitHubSetupRequest? req;
            try { req = await request.ReadFromJsonAsync<GitHubSetupRequest>(ct); }
            catch { return Results.BadRequest(new { error = "invalid_json" }); }
            if (req is null) return Results.BadRequest(new { error = "empty_body" });

            var result = await setup.ValidateGitHubAsync(req, ct);
            if (!result.Valid)
                return Results.BadRequest(new { error = result.ErrorCode, detail = result.ErrorDetail });
            await setup.UpdateLastValidatedAsync("github");
            return Results.Ok(new { valid = true, appId = result.AppId, appName = result.AppName, warnings = result.Warnings });
        });

        // POST /api/setup/github/save — writes GITHUB_APP_ID + GITHUB_APP_PEM to .env.
        // GITHUB_APP_PEM is on the config-API denylist (prevents general agents from reading it back),
        // so it cannot go through PUT /api/config/values. This dedicated setup endpoint bypasses the
        // denylist for the two GitHub App keys only. Auth-gated by ORCHESTRATOR_AUTH_TOKEN.
        app.MapPost("/api/setup/github/save", async (
            HttpRequest request, SetupService setup, ConfigService configService, CancellationToken ct) =>
        {
            GitHubSetupRequest? req;
            try { req = await request.ReadFromJsonAsync<GitHubSetupRequest>(ct); }
            catch { return Results.BadRequest(new { error = "invalid_json" }); }
            if (req is null) return Results.BadRequest(new { error = "empty_body" });

            try
            {
                await setup.SaveGitHubAsync(req.AppId, req.PrivateKeyPem);
                // Reload to invalidate cache and broadcast config.changed for non-denylisted changes
                // (GITHUB_APP_ID will be broadcast; GITHUB_APP_PEM is denylisted so it is never broadcast).
                var changed = await configService.ReloadAsync(ct);
                return Results.Ok(new { saved = true, changedKeys = changed });
            }
            catch (Exception ex)
            {
                return Results.Problem($"Save failed: {ex.Message}", statusCode: 500);
            }
        });

        return app;
    }

    private sealed record ReloginStart(string Provider);
    private sealed record ReloginCode(string Code);

    private static async Task<T?> ReadReloginBodyAsync<T>(HttpContext ctx, CancellationToken ct) where T : class
    {
        // Bound body bytes before deserializing, even if an operator's browser is compromised.
        if (!ctx.Request.HasJsonContentType() || ctx.Request.ContentLength > 8192) return null;
        var buffer = new byte[8193];
        try
        {
            var length = await ctx.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            return length > 8192 ? null : JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), JsonSerializerOptions.Web);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        finally { Array.Clear(buffer); }
    }

    private static async Task<string?> ReloginSessionAsync(HttpContext ctx, CallerAuthenticator auth, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!auth.IsRequired || !HttpMethods.IsGet(ctx.Request.Method)
            && ctx.Request.Headers[OrchestratorAuth.RequestHeader] != "1") return null;
        // Recheck this credential rather than trusting a cached session from FleetAccess.
        try
        {
            var caller = await auth.ResolveAsync(ctx.Request.Headers.Authorization, ctx.Request.Headers.Cookie, ct, fresh: true);
            return BrowserOwnerSession(caller);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    internal static string? BrowserOwnerSession(CallerIdentity caller) =>
        caller is { Kind: CallerKind.Browser, PrincipalId: UserRecord.OwnerId } ? caller.CredentialId : null;

}
