using Fleet.Orchestrator.Services;
using Fleet.Shared;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// <c>POST /api/local-models/check</c> (#755): before a save, or on Test, asks the local model server
/// whether it answers and has the model tag. A POST because it makes the orchestrator send requests,
/// so it needs a credential on every path. It saves nothing and changes nothing.
/// </summary>
public static class LocalModelCheckEndpoints
{
    public sealed record LocalModelCheckBody(string? Provider, string? Model, string? LocalBaseUrl);

    public static IEndpointRouteBuilder MapLocalModelCheckEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/local-models/check", async (LocalModelCheckBody body, LocalModelCheck check, CancellationToken ct) =>
        {
            var provider = (body.Provider ?? "").Trim();
            var model = (body.Model ?? "").Trim();
            var url = body.LocalBaseUrl ?? "";
            if (url.Trim().Length == 0)
                return Results.BadRequest(new { error = "Set the local server URL first." });
            // The rules a save applies (L1, L2, the tag rules): an address a save would refuse is never asked.
            if (LocalModel.DescribeConfigFault(provider, url, model, effort: null) is { } fault)
                return Results.BadRequest(new { error = fault });

            var (server, tag) = provider == "codex" ? CodexLocalModelProviders.Split(model) : (null, model);
            return Results.Ok(await check.CheckAsync(LocalModel.CanonicalizeBaseUrl(url), server, tag, ct));
        });

        return app;
    }
}
