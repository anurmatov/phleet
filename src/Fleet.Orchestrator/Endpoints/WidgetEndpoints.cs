using Fleet.Orchestrator.Services;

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

        return app;
    }

    private static IResult Reply(WidgetWriteResult result) => result.Status switch
    {
        200 => Results.Ok(result.Card),
        204 => Results.NoContent(),
        _ => Results.Json(new { error = result.Error }, statusCode: result.Status),
    };
}
