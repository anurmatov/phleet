using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using static Fleet.Orchestrator.Application.SkillOperations;

namespace Fleet.Orchestrator.Endpoints;

internal static class SkillEndpoints
{
    public static void MapSkillEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/skills", Task<IResult> (HttpContext http) => Run(http, SkillOperations.List));
        app.MapGet("/api/skills/{slug}", (HttpContext http, string slug) =>
            Run(http, db => SkillOperations.Get(db, slug)));
        app.MapPost("/api/skills", (HttpContext http, SkillBody body) =>
            Run(http, db => SkillOperations.Create(db, body)));
        app.MapPatch("/api/skills/{slug}", (HttpContext http, string slug, SkillBody body) =>
            Run(http, db => SkillOperations.Update(http.RequestServices, db, slug, body)));
        app.MapPost("/api/skills/{slug}/rollback", (HttpContext http, string slug, RollbackBody body) =>
            Run(http, db => SkillOperations.Rollback(http.RequestServices, db, slug, body)));
        app.MapDelete("/api/skills/{slug}", (HttpContext http, string slug) =>
            Run(http, db => SkillOperations.Archive(http.RequestServices, db, slug)));
        app.MapGet("/api/agents/{agent}/skills", (HttpContext http, string agent) =>
            Run(http, db => SkillOperations.GetAssigned(http.RequestServices, db, agent)));
        app.MapPut("/api/agents/{agent}/skills/{slug}", (HttpContext http, string agent, string slug) =>
            Run(http, db => Assign(http.RequestServices, db, agent, slug, add: true)));
        app.MapDelete("/api/agents/{agent}/skills/{slug}", (HttpContext http, string agent, string slug) =>
            Run(http, db => Assign(http.RequestServices, db, agent, slug, add: false)));
    }

    private static async Task<IResult> Run(HttpContext http, Func<OrchestratorDbContext, Task<IResult>> action)
    {
        var write = !HttpMethods.IsGet(http.Request.Method);
        if (CallerIdentity.Of(http) is not { Kind: CallerKind.Browser, PrincipalId: UserRecord.OwnerId }
            || write && !http.Request.Headers.ContainsKey(OrchestratorAuth.RequestHeader))
            return Results.Unauthorized();
        return await SkillOperations.Run(http.RequestServices, write, action, http.RequestAborted);
    }

}
