using System.Globalization;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The owner's activity feed (docs/activity.md): the cards, one card's steps, the steps of every card
/// in order of time, and in <see cref="LiveSocketEndpoints"/> the socket that says what changed.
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
            if (Query(db, filter ?? "all", agent, before) is not { } query) return UnknownFilter();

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

        app.MapGet("/api/activity/stream", async (
            HttpContext http, string? filter, string? agent, string? before, int? limit, CancellationToken ct) =>
        {
            if (Refuse(http) is { } refused) return refused;
            StreamCursor? cursor = null;
            if (before is not null && (cursor = StreamCursor.Parse(before)) is null)
                return Results.BadRequest(new { error = "before must be the nextBefore of an earlier page" });
            var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
            if (Stream(db, filter ?? "all", agent, cursor) is not { } query) return UnknownFilter();

            var take = Math.Clamp(limit ?? 100, 1, 200);
            var entries = await query.Take(take + 1).ToListAsync(ct);
            return Results.Ok(new
            {
                entries = entries.Take(take),
                nextBefore = entries.Count > take ? StreamCursor.Of(entries[take - 1]).ToString() : null,
            });
        });

        return app;
    }

    private static IResult UnknownFilter() =>
        Results.BadRequest(new { error = "filter must be all, active, workflows, relays or errors" });

    /// <summary>The cards of one filter, newest first. Null for a filter that does not exist.</summary>
    internal static IQueryable<ActivityItem>? Query(OrchestratorDbContext db, string filter, string? agent, long? before)
    {
        if (Cards(db, filter, agent) is not { } items) return null;
        if (before is { } id) items = items.Where(i => i.Id < id);
        return items.OrderByDescending(i => i.Id);
    }

    /// <summary>The steps of the same cards that the stream lists, newest first. Null for a filter that does not exist.</summary>
    internal static IQueryable<ActivityStreamEntry>? Stream(OrchestratorDbContext db, string filter, string? agent, StreamCursor? before)
    {
        if (Cards(db, filter, agent) is not { } items) return null;
        var steps = db.ActivitySteps.AsNoTracking().Where(s => ActivityStreamEntry.Kinds.Contains(s.Kind));
        // Steps of one instant are common, so the whole key decides what comes after the cursor.
        if (before is var (at, item, seq))
            steps = steps.Where(s => s.At <= at && (s.At < at || s.ItemId < item || (s.ItemId == item && s.Seq < seq)));
        // Nearly every card is in the plain stream. An inner join would let MySQL start from the cards and
        // sort all their steps for one page; an outer join has to walk the steps by time.
        var rows = filter == "all" && string.IsNullOrEmpty(agent)
            ? from s in steps
              join i in db.ActivityItems on s.ItemId equals i.Id into cards
              from i in cards.DefaultIfEmpty()
              where i == null || i.Status != ActivityStatus.Idle
              select new { Card = i, Step = s }
            : from s in steps
              join i in items on s.ItemId equals i.Id
              select new { Card = i, Step = s };
        return rows.OrderByDescending(r => r.Step.At).ThenByDescending(r => r.Step.ItemId).ThenByDescending(r => r.Step.Seq)
            .Select(r => ActivityStreamEntry.Of(r.Card, r.Step));
    }

    /// <summary>The cards of one filter, in no order.</summary>
    private static IQueryable<ActivityItem>? Cards(OrchestratorDbContext db, string filter, string? agent)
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
        return items;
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

/// <summary>The last step a page of the stream returned. Opaque to clients, which hand it back as they got it.</summary>
internal sealed record StreamCursor(DateTime At, long ItemId, int Seq)
{
    public static StreamCursor Of(ActivityStreamEntry entry) => new(entry.At.UtcDateTime, entry.ItemId, entry.Seq);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{At.Ticks}.{ItemId}.{Seq}");

    /// <summary>Null for anything <see cref="ToString"/> did not write.</summary>
    public static StreamCursor? Parse(string text) =>
        text.Split('.') is [var at, var item, var seq]
        && long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTime.MaxValue.Ticks
        && long.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId)
        && int.TryParse(seq, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? new StreamCursor(new DateTime(ticks), itemId, number)
            : null;
}
