using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The owner's activity feed (docs/activity.md): the cards, one card's steps, and in
/// <see cref="LiveSocketEndpoints"/> the socket that says what changed.
/// </summary>
/// <remarks>
/// Every handler asks <see cref="Refuse"/> first. The shared gate lets a read from the internal
/// network through without a credential, and any container could otherwise read what every agent was
/// asked and answered.
/// </remarks>
public static class ActivityEndpoints
{
    private const int MaxTurnsOfRun = 200;

    public static IEndpointRouteBuilder MapActivityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/activity", async (
            HttpContext http, string? filter, string? agent, long? before, int? limit, CancellationToken ct) =>
        {
            if (Refuse(http) is { } refused) return refused;
            var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
            if (Query(db, filter ?? "all", agent, before) is not { } query)
                return Results.BadRequest(new { error = "filter must be all, active, workflows, relays or errors" });

            var take = Math.Clamp(limit ?? 50, 1, 100);
            var items = await query.Take(take + 1).ToListAsync(ct);
            var page = items.Take(take).Select(ActivityCard.Of).ToList();
            return Results.Ok(new { items = page, nextBefore = items.Count > take ? page[^1].Id : (long?)null });
        });

        app.MapGet("/api/activity/{id:long}/steps", async (
            long id, HttpContext http, int? after, int? limit, CancellationToken ct) =>
        {
            if (Refuse(http) is { } refused) return refused;
            var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
            var item = await db.ActivityItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
            if (item is null) return Results.NotFound(new { error = "not_found" });

            var take = Math.Clamp(limit ?? 200, 1, 200);
            var from = after ?? -1;
            var steps = await db.ActivitySteps.AsNoTracking().Where(s => s.ItemId == id && s.Seq > from)
                .OrderBy(s => s.Seq).Take(take + 1).ToListAsync(ct);
            // The turns of a run are its own by namespace and run id. A workflow id repeats across both.
            var turns = item is { Kind: ActivityFeedService.RunKind, RunId: not null }
                ? await db.ActivityItems.AsNoTracking()
                    .Where(i => i.Namespace == item.Namespace && i.RunId == item.RunId && i.Kind == ActivityFeedService.TurnKind)
                    .OrderBy(i => i.Id).Take(MaxTurnsOfRun).ToListAsync(ct)
                : [];
            return Results.Ok(new
            {
                item = ActivityCard.Of(item),
                steps = steps.Take(take).Select(s => new { s.Seq, s.Kind, s.Text, s.Truncated, At = ActivityCard.Utc(s.At) }),
                turns = turns.Select(ActivityCard.Of),
                nextAfter = steps.Count > take ? steps[take - 1].Seq : (int?)null,
            });
        });

        return app;
    }

    /// <summary>The cards of one filter, newest first. Null for a filter that does not exist.</summary>
    internal static IQueryable<ActivityItem>? Query(OrchestratorDbContext db, string filter, string? agent, long? before)
    {
        var items = db.ActivityItems.AsNoTracking();
        switch (filter)
        {
            case "all": break;
            case "active": items = items.Where(i => i.Status == ActivityStatus.Running || i.Status == ActivityStatus.Waiting); break;
            case "errors": items = items.Where(i => i.Status == ActivityStatus.Failed || i.Status == ActivityStatus.Unknown); break;
            case "workflows": items = items.Where(i => i.Origin == AgentActivityOrigin.Workflow); break;
            case "relays": items = items.Where(i => i.Origin == AgentActivityOrigin.Relay); break;
            default: return null;
        }

        if (!string.IsNullOrEmpty(agent)) items = items.Where(i => i.Agent == agent);
        // A turn that had nothing to say is worth a row only to someone who looks at one agent.
        else items = items.Where(i => i.Status != ActivityStatus.Idle);
        if (before is { } id) items = items.Where(i => i.Id < id);
        return items.OrderByDescending(i => i.Id);
    }

    /// <summary>
    /// Null when the caller may read the feed: the owner, by browser, app or service bearer. Without
    /// <c>Orchestrator:AuthToken</c> nothing is gated, like every other read.
    /// </summary>
    internal static IResult? Refuse(HttpContext http)
    {
        if (http.RequestServices.GetRequiredService<CallerAuthenticator>().IsRequired)
        {
            var caller = CallerIdentity.Of(http);
            if (caller.Kind == CallerKind.None)
                return Results.Json(new { error = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
            if (!caller.IsOwner)
                return Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);
        }

        // The feed lives in the orchestrator database, and without one there is no feed.
        return http.RequestServices.GetService<ActivityFeedService>() is null
            ? Results.Json(new { error = "activity_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : null;
    }
}
