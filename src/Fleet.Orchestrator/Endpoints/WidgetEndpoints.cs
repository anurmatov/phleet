using Fleet.Orchestrator.Services;
using Microsoft.AspNetCore.Mvc;

namespace Fleet.Orchestrator.Endpoints;

public static class WidgetEndpoints
{
    public static IEndpointRouteBuilder MapWidgetEndpoints(this IEndpointRouteBuilder app)
    {
        // Ordinary control API: no auth exemptions, and no caller-supplied creator.
        app.MapGet("/api/widgets", async (WidgetCards widgets, CancellationToken ct) =>
            Results.Ok(await widgets.ListAsync(ct)));

        app.MapGet("/api/widgets/{id}", async (string id, WidgetCards widgets, CancellationToken ct) =>
            await widgets.GetAsync(id, ct) is { } card ? Results.Ok(card) : Results.NotFound());

        app.MapPut("/api/widgets/{id}", async (string id, WidgetWrite body, WidgetCards widgets, CancellationToken ct) =>
            Reply(await widgets.UpsertAsync(id, body, "operator", ct)));

        app.MapDelete("/api/widgets/{id}", async (string id, WidgetCards widgets, CancellationToken ct) =>
            Reply(await widgets.DeleteAsync(id, ct)));

        // #771: dashboard and refresh settings only; the payload and updatedAt are left as they are.
        app.MapPatch("/api/widgets/{id}", async (string id, WidgetPatch body, WidgetCards widgets, CancellationToken ct) =>
            Reply(await widgets.PatchAsync(id, body, ct)));

        // #771: asks the card's refresh agent for fresh data. 202 once the workflow has started.
        app.MapPost("/api/widgets/{id}/refresh", async (
            string id, HttpContext http, WidgetCards widgets, [FromServices] IWidgetRefreshStarter starter, CancellationToken ct) =>
        {
            var result = await widgets.RefreshAsync(id, starter, ct);
            if (result.RetryAfterSeconds is { } retryAfter)
                http.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return result.Status switch
            {
                200 => Results.Ok(result.Card),
                202 => Results.Json(new { status = "refreshing", workflowId = result.WorkflowId, targetAgent = result.TargetAgent },
                    statusCode: 202),
                _ => Results.Json(new { error = result.Error }, statusCode: result.Status),
            };
        });

        return app;
    }

    private static IResult Reply(WidgetWriteResult result) => result.Status switch
    {
        200 => Results.Ok(result.Card),
        204 => Results.NoContent(),
        _ => Results.Json(new { error = result.Error }, statusCode: result.Status),
    };
}
