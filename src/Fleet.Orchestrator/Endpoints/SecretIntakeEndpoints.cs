using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.AspNetCore.Mvc;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The owner's side of secret intake (#751): read a proposal, then save its value. Both are
/// same-origin JSON POSTs from the dashboard. A link alone is not enough: each call needs the owner's
/// own browser session, checked afresh, the configured origin and <see cref="OrchestratorAuth.RequestHeader"/>.
/// An app token or the service bearer is refused. There is no GET: a link is never read or used up by one.
/// </summary>
public static class SecretIntakeEndpoints
{
    // A 16 KiB value, JSON-escaped, and the token.
    private const int MaxBodyBytes = 128 * 1024;

    private sealed record PreviewBody(string? Token);
    private sealed record RedeemBody(string? Token, string? Value);

    public static IEndpointRouteBuilder MapSecretIntakeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/secret-intake/preview", async (HttpContext ctx, [FromServices] SecretIntakeStore store,
            [FromServices] CallerAuthenticator auth, [FromServices] IConfiguration config, CancellationToken ct) =>
        {
            if (!await IsOwnerAsync(ctx, auth, config, ct))
                return Results.Json(new { error = "secret_intake_owner_required" }, statusCode: StatusCodes.Status403Forbidden);
            if (await ReadBodyAsync<PreviewBody>(ctx, ct) is not { } body)
                return Results.BadRequest(new { error = "secret_intake_request_invalid" });
            if (store.FindPending(body.Token) is not { } record)
                return Results.NotFound(new { error = "secret_intake_not_found" });

            var p = record.Proposal;
            return Results.Ok(new
            {
                p.EnvKeyName,
                p.Kind,
                p.Hosts,
                HeaderName = p.Kind == SecretBindingRules.KindSshKey ? null : p.HeaderName,
                p.KnownHosts,
                p.AgentAttachable,
                RequestedBy = record.Issuer,
                ExpiresAt = record.ExpiresAtUtc,
            });
        });

        app.MapPost("/api/secret-intake/redeem", async (HttpContext ctx, [FromServices] SecretIntakeService intake,
            [FromServices] CallerAuthenticator auth, [FromServices] IConfiguration config, CancellationToken ct) =>
        {
            if (!await IsOwnerAsync(ctx, auth, config, ct))
                return Results.Json(new { error = "secret_intake_owner_required" }, statusCode: StatusCodes.Status403Forbidden);
            if (await ReadBodyAsync<RedeemBody>(ctx, ct) is not { } body)
                return Results.BadRequest(new { error = "secret_intake_request_invalid" });

            var outcome = await intake.RedeemAsync(body.Token, body.Value, ct);
            return outcome.Status switch
            {
                StatusCodes.Status201Created => Results.Json(new { envKeyName = outcome.EnvKeyName }, statusCode: outcome.Status),
                // Partial state is left for the operator to repair; nothing is in force.
                StatusCodes.Status503ServiceUnavailable => Results.Json(new
                {
                    error = outcome.Error,
                    envKeyName = outcome.EnvKeyName,
                    bindingSaved = outcome.BindingSaved,
                    valueSaved = outcome.ValueSaved,
                    enforced = false,
                }, statusCode: outcome.Status),
                _ => Results.Json(new { error = outcome.Error }, statusCode: outcome.Status),
            };
        });

        return app;
    }

    private static async Task<bool> IsOwnerAsync(HttpContext ctx, CallerAuthenticator auth, IConfiguration config, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!auth.IsRequired || ctx.Request.Headers[OrchestratorAuth.RequestHeader] != "1")
            return false;
        if (SecretIntakeRules.PublicOrigin(config) is not { } origin
            || !string.Equals(ctx.Request.Headers.Origin.ToString(), origin, StringComparison.Ordinal))
            return false;
        // This credential is checked again rather than trusted from the pipeline's cached session.
        try
        {
            var caller = await auth.ResolveAsync(ctx.Request.Headers.Authorization, ctx.Request.Headers.Cookie, ct, fresh: true);
            return SetupEndpoints.BrowserOwnerSession(caller) is not null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpContext ctx, CancellationToken ct) where T : class
    {
        if (!ctx.Request.HasJsonContentType() || ctx.Request.ContentLength > MaxBodyBytes)
            return null;
        var buffer = new byte[MaxBodyBytes + 1];
        try
        {
            var length = await ctx.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            return length > MaxBodyBytes ? null : JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), JsonSerializerOptions.Web);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        finally { Array.Clear(buffer); }
    }
}
