using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

public static class ProjectIntegrationEndpoints
{
    public static IEndpointRouteBuilder MapProjectIntegrationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/projects", async (ProjectCatalog catalog, CancellationToken ct) =>
            Results.Ok(await catalog.ListAsync(ct))).AddEndpointFilter(Guard);

        app.MapPost("/api/projects", async (ProjectChange input, ProjectCatalog catalog, CancellationToken ct) =>
        {
            await catalog.ChangeAsync(input, WriteCaller.Rest, ct);
            return Results.NoContent();
        }).AddEndpointFilter(Guard);

        app.MapGet("/api/integrations/github", async (GitHubConnections github, CancellationToken ct) =>
            Results.Ok(await github.ListAsync(ct))).AddEndpointFilter(RequireGitHubOwner);
        app.MapPost("/api/integrations/github/connect", async (GitHubManualInput input, GitHubConnections github, CancellationToken ct) =>
            Results.Ok(await github.ConnectAsync(input, ct))).AddEndpointFilter(RequireGitHubOwner);
        app.MapPost("/api/integrations/github/manifest", (HttpContext http, GitHubManifestStart input, IntegrationRequests requests) =>
        {
            if (input.Origin != http.Request.Headers.Origin.ToString()) throw new CatalogError("Unexpected dashboard origin.", 403);
            return Results.Ok(requests.Start(input, CallerIdentity.Of(http).CredentialId!));
        }).AddEndpointFilter(RequireGitHubOwner);
        app.MapPost("/api/integrations/github/complete", async (HttpContext http, GitHubManifestReturn input,
            IntegrationRequests requests, GitHubConnections github, CancellationToken ct) =>
        {
            requests.Consume(input.State, CallerIdentity.Of(http).CredentialId!, http.Request.Headers.Origin.ToString());
            return Results.Ok(await github.ConvertAsync(input.Code, ct));
        }).AddEndpointFilter(RequireGitHubOwner);
        app.MapPost("/api/integrations/github/{id:long}/activate", async (long id, GitHubConnections github, CancellationToken ct) =>
        {
            await github.ActivateAsync(id, ct);
            return Results.NoContent();
        }).AddEndpointFilter(RequireGitHubOwner);
        app.MapDelete("/api/integrations/github/{id:long}", async (long id, GitHubConnections github, CancellationToken ct) =>
        {
            await github.DisconnectAsync(id, ct);
            return Results.NoContent();
        }).AddEndpointFilter(RequireGitHubOwner);
        app.MapPost("/api/integrations/github/import", async (GitHubImport input, ProjectCatalog catalog,
            GitHubConnections github, CancellationToken ct) => Results.Ok(await github.ImportAsync(catalog, input, ct)))
            .AddEndpointFilter(RequireGitHubOwner);
        app.MapGet("/api/integrations/requests/{id}", (string id, IntegrationRequests requests) =>
            Results.Ok(requests.Get(id))).AddEndpointFilter(RequireGitHubOwner);
        app.MapPost("/api/integrations/requests/{id}", async (HttpContext http, string id, IntegrationDecision input,
            IntegrationRequests requests, ProjectCatalog catalog, CancellationToken ct) =>
            Results.Ok(await requests.FinishAsync(id, input, catalog, http.RequestServices, ct))).AddEndpointFilter(RequireGitHubOwner);

        return app;
    }

    internal static ValueTask<object?> RequireGitHubOwner(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        if (!http.RequestServices.GetRequiredService<CallerAuthenticator>().IsRequired ||
            SetupEndpoints.BrowserOwnerSession(CallerIdentity.Of(http)) is null ||
            (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers[OrchestratorAuth.RequestHeader] != "1"))
            return ValueTask.FromResult<object?>(Results.Json(new { error = "Sign in as the owner to manage GitHub." }, statusCode: 403));
        return Guard(context, next);
    }

    private static async ValueTask<object?> Guard(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (CatalogError e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
        catch (DbUpdateException) { return Results.Conflict(new { error = "Conflict saving the record. Refresh and check the name." }); }
        catch (Exception) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new { error = "Could not complete the request. Check GitHub connectivity and local storage." }, statusCode: 503);
        }
    }
}
