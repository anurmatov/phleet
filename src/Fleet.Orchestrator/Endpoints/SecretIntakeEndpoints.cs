using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.AspNetCore.Mvc;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The owner's side of secret intake (#751): read a proposal, then save its value. All are
/// same-origin JSON POSTs from the dashboard, with the configured origin and
/// <see cref="OrchestratorAuth.RequestHeader"/>. A link alone is never enough: preview and redeem need
/// the owner's own browser session, checked afresh, or (#758, opt-in) the link's six-digit code that
/// only the owner's Telegram received. An app token or the service bearer is refused either way, and
/// nothing here issues a session or a cookie. There is no GET: a link is never read or used up by one.
/// </summary>
public static class SecretIntakeEndpoints
{
    // A 16 KiB value, JSON-escaped, and the token.
    private const int MaxBodyBytes = 128 * 1024;

    /// <summary>The three routes a signed-out browser may call (<see cref="OrchestratorAuth.Decide"/>).</summary>
    public static readonly string[] Paths =
        ["/api/secret-intake/request-code", "/api/secret-intake/preview", "/api/secret-intake/redeem"];

    private sealed record CodeBody(string? Token);
    private sealed record PreviewBody(string? Token, string? Code);
    private sealed record RedeemBody(string? Token, string? Value, string? Code);

    private enum Caller { Refused, Owner, Anonymous }

    public static IEndpointRouteBuilder MapSecretIntakeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/secret-intake/request-code", async (HttpContext ctx, [FromServices] SecretIntakeService intake,
            [FromServices] CallerAuthenticator auth, [FromServices] IConfiguration config, CancellationToken ct) =>
        {
            if (await CallerOfAsync(ctx, auth, config, ct) == Caller.Refused)
                return Refused();
            if (await ReadBodyAsync<CodeBody>(ctx, ct) is not { } body)
                return Results.BadRequest(new { error = "secret_intake_request_invalid" });
            var status = await intake.RequestCodeAsync(body.Token, auth.IsRequired, ct);
            return status == StatusCodes.Status204NoContent ? Results.NoContent() : Results.Json(new
            {
                error = status switch
                {
                    StatusCodes.Status403Forbidden => "secret_intake_code_disabled",
                    StatusCodes.Status404NotFound => "secret_intake_not_found",
                    StatusCodes.Status429TooManyRequests => "secret_intake_code_limit",
                    _ => "secret_intake_code_unavailable",
                },
            }, statusCode: status);
        });

        app.MapPost("/api/secret-intake/preview", async (HttpContext ctx, [FromServices] SecretIntakeStore store,
            [FromServices] CallerAuthenticator auth, [FromServices] IConfiguration config, CancellationToken ct) =>
        {
            var caller = await CallerOfAsync(ctx, auth, config, ct);
            if (caller == Caller.Refused)
                return Refused();
            if (await ReadBodyAsync<PreviewBody>(ctx, ct) is not { } body)
                return Results.BadRequest(new { error = "secret_intake_request_invalid" });

            SecretIntakeStore.Record? record;
            if (caller == Caller.Owner)
            {
                if ((record = store.FindPending(body.Token)) is null)
                    return Results.NotFound(new { error = "secret_intake_not_found" });
            }
            else
            {
                if (CodePathRefusal(config, auth) is { } refusal)
                    return refusal;
                (record, var status) = store.CheckCode(body.Token, body.Code, claim: false);
                if (record is null)
                    return status == StatusCodes.Status404NotFound
                        ? Results.NotFound(new { error = "secret_intake_not_found" })
                        : Results.Json(new { error = "secret_intake_code_invalid" }, statusCode: status);
            }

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
            var caller = await CallerOfAsync(ctx, auth, config, ct);
            if (caller == Caller.Refused)
                return Refused();
            if (caller == Caller.Anonymous && CodePathRefusal(config, auth) is { } refusal)
                return refusal;
            if (await ReadBodyAsync<RedeemBody>(ctx, ct) is not { } body)
                return Results.BadRequest(new { error = "secret_intake_request_invalid" });

            var outcome = await intake.RedeemAsync(body.Token, body.Value, ct, byCode: caller == Caller.Anonymous, body.Code);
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

    private static IResult Refused() =>
        Results.Json(new { error = "secret_intake_owner_required" }, statusCode: StatusCodes.Status403Forbidden);

    /// <summary>Null when a signed-out browser may use a code here; otherwise why not (403 off, 503 unusable).</summary>
    private static IResult? CodePathRefusal(IConfiguration config, CallerAuthenticator auth) =>
        SecretIntakeTelegram.Read(config, auth.IsRequired) switch
        {
            (false, _) => Refused(),
            (true, null) => Results.Json(new { error = "secret_intake_code_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => null,
        };

    /// <summary>
    /// Who is calling: the owner's browser, checked afresh; a browser that is not signed in and
    /// presents no bearer (the code path); or anyone else, refused. Every call needs configured sign-in,
    /// the configured origin and <see cref="OrchestratorAuth.RequestHeader"/>.
    /// </summary>
    private static async Task<Caller> CallerOfAsync(HttpContext ctx, CallerAuthenticator auth, IConfiguration config, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!auth.IsRequired || ctx.Request.Headers[OrchestratorAuth.RequestHeader] != "1")
            return Caller.Refused;
        if (SecretIntakeRules.PublicOrigin(config) is not { } origin
            || !string.Equals(ctx.Request.Headers.Origin.ToString(), origin, StringComparison.Ordinal))
            return Caller.Refused;
        // This credential is checked again rather than trusted from the pipeline's cached session.
        try
        {
            var caller = await auth.ResolveAsync(ctx.Request.Headers.Authorization, ctx.Request.Headers.Cookie, ct, fresh: true);
            if (SetupEndpoints.BrowserOwnerSession(caller) is not null)
                return Caller.Owner;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return Caller.Refused; }
        // An app token or the service bearer is never a way in here, valid or not.
        return ctx.Request.Headers.Authorization.Count == 0 ? Caller.Anonymous : Caller.Refused;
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
