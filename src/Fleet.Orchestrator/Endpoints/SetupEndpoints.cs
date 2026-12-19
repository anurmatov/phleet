using System.Text.Json;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Auth;
using Microsoft.AspNetCore.Mvc;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The REST surface the dashboard's setup banner uses: setup status, and validating and saving the
/// Telegram settings.
/// </summary>
public static class SetupEndpoints
{
    public static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/setup/status", async (SetupService setup, CancellationToken ct) =>
            Results.Ok(await setup.GetStatusAsync(ct)));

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
            Results.Ok(registry.Quotas.SnapshotWithProfiles().Select(e =>
            {
                // #817: a named profile's snapshot carries its profile; the default's is unchanged.
                var node = JsonSerializer.SerializeToNode(e.Quota, JsonSerializerOptions.Web)!.AsObject();
                if (e.Profile is not null) node["profile"] = e.Profile;
                return node;
            })));

        app.MapPost("/api/setup/providers/relogin", async (HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await OwnerSetupSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            var request = await ReadSetupBodyAsync<ReloginStart>(ctx, ct);
            if (request?.Provider is not ("claude" or "codex" or "gemini")) return Results.BadRequest();
            // #817: an optional named profile; null logs in the provider's default credential.
            if (request.Profile is not null && !Fleet.Shared.CredentialProfiles.IsValid(request.Profile))
                return Results.BadRequest(new { error = "credential_profile_invalid" });
            return login.Start(session, request.Provider, request.Profile) is { } status
                ? Results.Ok(status) : Results.Conflict(new { error = "relogin_unavailable_or_busy" });
        });
        // #817: deletes a named profile's login, refused while a saved agent config or a running
        // agent (by its heartbeat) still uses it.
        app.MapDelete("/api/setup/providers/{provider}/profiles/{profile}", async (string provider, string profile,
            HttpContext ctx, [FromServices] CallerAuthenticator auth, [FromServices] AgentRegistry registry,
            [FromServices] IServiceScopeFactory scopes, [FromServices] IConfiguration config, CancellationToken ct) =>
        {
            if (await OwnerSetupSessionAsync(ctx, auth, ct) is not { } _) return Results.StatusCode(403);
            if (provider is not ("claude" or "codex" or "gemini") || !Fleet.Shared.CredentialProfiles.IsValid(profile))
                return Results.BadRequest(new { error = "credential_profile_invalid" });
            var baseDir = Fleet.Orchestrator.Configuration.ProvisioningOptions.From(config).BaseDir;
            if (string.IsNullOrWhiteSpace(baseDir)) return Results.NotFound();

            // Never follow a linked root, provider directory or file out of the state directory.
            var root = Path.Combine(baseDir, Fleet.Shared.CredentialProfiles.DirectoryName);
            var path = Fleet.Shared.CredentialProfiles.PathUnder(root, provider, profile);
            if (IsLink(root) || IsLink(Path.GetDirectoryName(path)!) || IsLink(path))
                return Results.BadRequest(new { error = "credential_profile_invalid" });
            if (!File.Exists(path)) return Results.NotFound();
            // Under the credential's own lock, so a refresh or re-login of it never writes it back. Who
            // uses it is read inside the lock too: an agent that saved or reported it while the delete
            // waited still counts.
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<Fleet.Orchestrator.Data.OrchestratorDbContext>();
            return await Fleet.Shared.ProviderCredentialOrder.RunAsync<IResult>(Path.Combine(baseDir, "temporal-bridge"), provider, async _ =>
            {
                var users = await CredentialProfileUsers.FindAsync(db, registry, provider, profile, ct);
                if (users.Count > 0)
                    return Results.Conflict(new { error = "credential_profile_in_use", agents = users });
                if (!File.Exists(path)) return Results.NotFound();
                File.Delete(path);
                return Results.NoContent();
            }, ct, profile);
        });
        app.MapGet("/api/setup/providers/relogin/{id}", async (string id, HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await OwnerSetupSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            return login.Status(session, id) is { } status ? Results.Ok(status) : Results.NotFound();
        });
        app.MapPost("/api/setup/providers/relogin/{id}/code", async (string id, HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await OwnerSetupSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            var request = await ReadSetupBodyAsync<ReloginCode>(ctx, ct);
            return login.Submit(session, id, request?.Code) ? Results.NoContent() : Results.BadRequest();
        });
        app.MapDelete("/api/setup/providers/relogin/{id}", async (string id, HttpContext ctx, [FromServices] ProviderRelogin login,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await OwnerSetupSessionAsync(ctx, auth, ct) is not { } session) return Results.StatusCode(403);
            return login.Cancel(session, id) ? Results.NoContent() : Results.NotFound();
        });

        app.MapPost("/api/setup/telegram/pairing", async (HttpContext ctx, [FromServices] TelegramPairing service,
            [FromServices] SetupService setup, [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await PairingSessionAsync(ctx, auth, ct) is not { } owner) return Results.StatusCode(403);
            var input = await ReadSetupBodyAsync<PairingStart>(ctx, ct);
            if (input is not { ConfirmUnusedBot: true, CtoBotToken: not null })
                return Results.BadRequest(new { error = "confirm_unused_bot" });
            return await service.StartAsync(owner, input.CtoBotToken.Trim(), setup, ct);
        });
        app.MapPost("/api/setup/telegram/pairing/{id}/poll", async (string id, HttpContext ctx, [FromServices] TelegramPairing service,
            [FromServices] SetupService setup, [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await PairingSessionAsync(ctx, auth, ct) is not { } owner) return Results.StatusCode(403);
            var input = await ReadSetupBodyAsync<PairingPoll>(ctx, ct);
            if (input?.Stage is not ("private" or "group")) return Results.BadRequest();
            return await service.PollAsync(owner, id, input.Stage, setup, ct);
        });
        app.MapDelete("/api/setup/telegram/pairing/{id}", async (string id, HttpContext ctx, [FromServices] TelegramPairing service,
            [FromServices] CallerAuthenticator auth, CancellationToken ct) =>
        {
            if (await PairingSessionAsync(ctx, auth, ct) is not { } owner) return Results.StatusCode(403);
            return await service.CancelAsync(owner, id, ct) ? Results.NoContent() : Results.NotFound();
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
            await setup.UpdateTelegramLastValidatedAsync();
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

        return app;
    }

    private sealed record PairingStart(string? CtoBotToken, bool ConfirmUnusedBot);
    private sealed record PairingPoll(string? Stage);

    private static Task<string?> PairingSessionAsync(HttpContext ctx, CallerAuthenticator auth, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        return ctx.Request.Headers.ContainsKey("Authorization")
            ? Task.FromResult<string?>(null) : OwnerSetupSessionAsync(ctx, auth, ct);
    }

    private sealed record ReloginStart(string Provider, string? Profile = null);

    private static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && new FileInfo(path).LinkTarget is not null;
    private sealed record ReloginCode(string Code);

    private static async Task<T?> ReadSetupBodyAsync<T>(HttpContext ctx, CancellationToken ct) where T : class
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

    private static async Task<string?> OwnerSetupSessionAsync(HttpContext ctx, CallerAuthenticator auth, CancellationToken ct)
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
