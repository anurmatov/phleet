using System.Text.Json;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Services;

namespace Fleet.Orchestrator.Endpoints;

public static class ContainerEndpoints
{
    public static IEndpointRouteBuilder MapContainerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/containers", async (ContainerInventory inventory, CancellationToken ct) =>
        {
            var rows = await inventory.ListAsync(ct);
            return rows.Length == 0 ? Unavailable() : Results.Ok(rows);
        }).AddEndpointFilter(RequireOwner);

        app.MapPost("/api/containers/{id}/{action}", async (string id, string action,
            ContainerInventory inventory, HttpContext http, DockerService docker, CancellationToken ct) =>
        {
            var target = await inventory.FindAsync(id, ct);
            if (target is null) return Missing();
            if (!target.Row.Actions.Contains(action, StringComparer.Ordinal))
                return Results.Conflict(new { error = "Action unavailable for this container or its current state. Refresh the list." });

            if (target.Agent is { } agent)
            {
                var lifecycle = http.RequestServices.GetRequiredService<AgentLifecycle>();
                var outcome = action switch
                {
                    "stop" => await lifecycle.StopAsync(agent, id),
                    "start" => await lifecycle.StartAsync(agent, id),
                    "restart" => await lifecycle.RestartAsync(agent, id),
                    _ => throw new InvalidOperationException("Unsupported agent action."),
                };
                return WriteHttp.Answer(outcome, _ => Results.NoContent());
            }

            var ok = action switch
            {
                "start" => await docker.StartContainerAsync(id),
                "stop" => await docker.StopContainerAsync(id),
                "restart" => await docker.RestartContainerAsync(id),
                _ => false,
            };
            return ok ? Results.NoContent() : Results.Problem("Docker could not complete the action.", statusCode: 502);
        }).AddEndpointFilter(RequireOwner);

        app.MapGet("/ws/containers/{id}/logs", async (string id, HttpContext http,
            ContainerInventory inventory, DockerService docker, CancellationToken ct) =>
        {
            if (!http.WebSockets.IsWebSocketRequest) return Results.BadRequest();
            var target = await inventory.FindAsync(id, ct);
            if (target is null) return Missing();
            await LiveSocketEndpoints.SendLogsAsync(http, target.Row.Name, target.Environment,
                stop => docker.StreamContainerLogsAsync(target.Row.Id, 200, stop));
            return Results.Empty;
        }).AddEndpointFilter(RequireOwner);

        return app;
    }

    private static IResult Missing() => Results.NotFound(new { error = "Container no longer available. Refresh the list." });
    private static IResult Unavailable() => Results.Problem("Could not verify the Phleet containers. Check Docker and the installation directory.", statusCode: 503);

    private static async ValueTask<object?> RequireOwner(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var auth = http.RequestServices.GetRequiredService<CallerAuthenticator>();
        if (!auth.IsRequired || SetupEndpoints.BrowserOwnerSession(CallerIdentity.Of(http)) is null)
            return Results.Json(new { error = "Container management requires a signed-in owner and configured authentication." }, statusCode: 403);

        if (HttpMethods.IsPost(http.Request.Method) && http.Request.Headers[OrchestratorAuth.RequestHeader] != "1")
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        try { return await next(context); }
        catch (Exception ex) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or IOException or TimeoutException or OperationCanceledException)
        {
            return Unavailable();
        }
    }
}
