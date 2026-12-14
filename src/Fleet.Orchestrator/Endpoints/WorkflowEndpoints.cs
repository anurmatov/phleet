using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http.Features;
using System.Globalization;
using Temporalio.Exceptions;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The REST surface over Temporal workflows: the running list, cancel, terminate, restart, history,
/// recent failures and completions, the workflow types that can be started, and starting one. Also
/// the small lookups the same views need: signals, namespaces and search attributes.
/// </summary>
/// <remarks>Sending a signal is <see cref="WorkflowSignalEndpoints"/>.</remarks>
public static class WorkflowEndpoints
{
    public static IEndpointRouteBuilder MapWorkflowEndpoints(this IEndpointRouteBuilder app)
    {
        // REST: active workflows across all Temporal namespaces
        app.MapGet("/api/workflows", (WorkflowStore workflows) =>
            Results.Ok(workflows.GetAll()));

        // REST: cancel a running Temporal workflow (graceful shutdown)
        app.MapPost("/api/workflows/{ns}/cancel/{**id}", async (string ns, string id, HttpRequest request, TemporalClientRegistry temporal) =>
        {
            if (!temporal.IsConfigured)
                return Results.Json(new { error = "Temporal is not configured on this orchestrator" }, statusCode: 503);

            var runId = request.Query["runId"].FirstOrDefault();
            var workflowId = Uri.UnescapeDataString(id);

            try
            {
                var ok = await temporal.CancelWorkflowAsync(ns, workflowId, runId);
                return ok
                    ? Results.Ok(new { message = $"Workflow '{workflowId}' cancel requested" })
                    : Results.NotFound(new { error = $"No client for namespace '{ns}'" });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Failed to cancel workflow: {ex.Message}" }, statusCode: 500);
            }
        });

        // REST: terminate a running Temporal workflow (force kill)
        app.MapPost("/api/workflows/{ns}/terminate/{**id}", async (string ns, string id, HttpRequest request, TemporalClientRegistry temporal) =>
        {
            if (!temporal.IsConfigured)
                return Results.Json(new { error = "Temporal is not configured on this orchestrator" }, statusCode: 503);

            var runId = request.Query["runId"].FirstOrDefault();
            var workflowId = Uri.UnescapeDataString(id);

            try
            {
                var ok = await temporal.TerminateWorkflowAsync(ns, workflowId, runId);
                return ok
                    ? Results.Ok(new { message = $"Workflow '{workflowId}' terminated" })
                    : Results.NotFound(new { error = $"No client for namespace '{ns}'" });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Failed to terminate workflow: {ex.Message}" }, statusCode: 500);
            }
        });

        // REST: restart a Temporal workflow — reads original type + input from history, starts fresh execution
        app.MapPost("/api/workflows/{ns}/restart/{**id}", async (string ns, string id, HttpRequest request, TemporalClientRegistry temporal) =>
        {
            if (!temporal.IsConfigured)
                return Results.Json(new { error = "Temporal is not configured on this orchestrator" }, statusCode: 503);

            var runId = request.Query["runId"].FirstOrDefault();
            var terminateExisting = request.Query["terminateExisting"].FirstOrDefault() == "true";
            var workflowId = Uri.UnescapeDataString(id);

            try
            {
                var (newWorkflowId, newRunId) = await temporal.RestartWorkflowAsync(ns, workflowId, runId, terminateExisting);
                return Results.Ok(new { message = $"Workflow restarted as '{newWorkflowId}'", newWorkflowId, newRunId });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Failed to restart workflow: {ex.Message}" }, statusCode: 500);
            }
        });

        // REST: workflow execution history for detail view — GET /api/workflows/{ns}/history/{**id}
        // Uses /history/ prefix before the catch-all so ASP.NET Core routing resolves correctly.
        app.MapGet("/api/workflows/{ns}/history/{**id}", async (string ns, string id, string? runId, TemporalClientRegistry temporal, CancellationToken ct) =>
        {
            if (!temporal.IsConfigured)
                return Results.Problem("Temporal is not configured on this orchestrator");

            var workflowId = Uri.UnescapeDataString(id);
            try
            {
                var events = await temporal.FetchWorkflowEventsAsync(ns, workflowId, runId: runId, ct);
                return Results.Ok(events);
            }
            catch (Exception ex)
            {
                return Results.Problem($"Error fetching workflow history: {ex.Message}");
            }
        });

        // On-demand raw values are separate from the bounded history preview above.
        app.MapGet("/api/workflows/{ns}/event-value/{**id}", async (
            string ns, string? id, HttpContext context, TemporalClientRegistry temporal) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var query = context.Request.Query;
            string? Single(string key) => query[key].Count == 1 ? query[key][0] : null;
            var runId = Single("runId");
            var field = Single("field");

            // Routing leaves encoded slashes intact but decodes other escapes. Decode the raw
            // catch-all once instead, so both a slash and the literal text "%2F" keep their identity.
            const string marker = "/event-value/";
            var rawPath = context.Features.Get<IHttpRequestFeature>()?.RawTarget?.Split('?', 2)[0];
            var prefixLength = context.Request.PathBase.ToUriComponent().Length + "/api/workflows/".Length;
            var markerIndex = rawPath is not null && rawPath.Length >= prefixLength
                ? rawPath.IndexOf(marker, prefixLength, StringComparison.OrdinalIgnoreCase) : -1;
            var workflowId = markerIndex >= 0 ? Uri.UnescapeDataString(rawPath![(markerIndex + marker.Length)..]) : id;
            if (string.IsNullOrWhiteSpace(workflowId) || string.IsNullOrWhiteSpace(runId)
                || field is not ("input" or "output" or "failure")
                || !long.TryParse(Single("eventId"), NumberStyles.None, CultureInfo.InvariantCulture, out var eventId) || eventId <= 0)
                return Results.BadRequest(new { error = "invalid_request" });

            try
            {
                return Results.Ok(await temporal.FetchWorkflowEventValueAsync(
                    ns, workflowId, runId, eventId, field, context.RequestAborted));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "not_found" }); }
            catch (RpcException ex) when (ex.Code == RpcException.StatusCode.NotFound)
            { return Results.NotFound(new { error = "not_found" }); }
            catch (WorkflowEventValueTimeoutException)
            { return Results.Json(new { error = "history_timeout" }, statusCode: 503); }
            catch (Exception)
            { return Results.Json(new { error = "history_unavailable" }, statusCode: 503); }
        });

        // REST: recently failed/terminated/canceled workflows (last 1 hour by default)
        app.MapGet("/api/workflows/failures", async (TemporalClientRegistry temporal) =>
        {
            if (!temporal.IsConfigured)
                return Results.Ok(Array.Empty<object>());

            var failures = await temporal.ListRecentFailuresAsync(TimeSpan.FromHours(1));
            return Results.Ok(failures);
        });

        // REST: recently closed workflows — GET /api/workflows/completed?hours=24
        app.MapGet("/api/workflows/completed", async (TemporalClientRegistry temporal, int? hours) =>
        {
            if (!temporal.IsConfigured)
                return Results.Ok(Array.Empty<object>());

            var h = Math.Min(hours ?? 24, 72);
            var closed = await temporal.ListRecentlyClosedAsync(TimeSpan.FromHours(h));
            return Results.Ok(closed);
        });

        // REST: workflow type registry — hardcoded C# types merged with active UWE DB types
        app.MapGet("/api/workflow-types", async (IServiceScopeFactory scopeFactory) =>
        {
            var types = new List<object>(WorkflowTypeRegistry.HardcodedTypes
                .Select(t => new { t.Name, t.Description, t.Namespace, t.TaskQueue, t.InputSchema }));

            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetService<Fleet.Orchestrator.Data.OrchestratorDbContext>();
                if (db is not null)
                {
                    var hardcodedNames = new HashSet<string>(WorkflowTypeRegistry.HardcodedTypes.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
                    var uweTypes = await db.WorkflowDefinitions
                        .Where(d => d.IsActive)
                        .AsNoTracking()
                        .Select(d => new { d.Name, Description = "UWE: " + d.Name, d.Namespace, d.TaskQueue, d.Definition })
                        .ToListAsync();
                    var inputExprRegex = new System.Text.RegularExpressions.Regex(@"\{\{input\.([A-Za-z0-9_]+)\}\}");
                    var filtered = uweTypes.Where(t => !hardcodedNames.Contains(t.Name));
                    foreach (var t in filtered)
                    {
                        var matches = inputExprRegex.Matches(t.Definition);
                        var fields = matches.Select(m => m.Groups[1].Value).Distinct().ToList();
                        var supportsAutonomous = (SignalRegistry.Get(t.Name) ?? [])
                            .Any(s => string.Equals(s.Name, Fleet.Contracts.GateSignal.GoAutonomous, StringComparison.OrdinalIgnoreCase));
                        string? inputSchema = null;
                        if (fields.Count > 0 || supportsAutonomous)
                        {
                            var propEntries = fields
                                .Where(f => !string.Equals(f, "Autonomous", StringComparison.OrdinalIgnoreCase))
                                .Select(f => $"\"{f}\":{{\"type\":\"string\"}}")
                                .ToList();
                            if (supportsAutonomous)
                                propEntries.Add("\"Autonomous\":{\"type\":\"boolean\",\"description\":\"Run delivery gates autonomously without waiting for a human.\"}");
                            inputSchema = $"{{\"type\":\"object\",\"properties\":{{{string.Join(",", propEntries)}}}}}";
                        }
                        if (t.Name == "UweHumanInputWorkflow")
                            inputSchema = """{"type":"object","additionalProperties":false,"required":["Question","Context","AnswerMode"],"properties":{"Question":{"type":"string","minLength":1},"Context":{"type":"string","minLength":1},"AnswerMode":{"enum":["choice","text","approve-reject"]},"Choices":{"type":"array"}}}""";
                        types.Add(new { t.Name, t.Description, t.Namespace, t.TaskQueue, InputSchema = inputSchema });
                    }
                }
            }
            catch
            {
                // DB unavailable — return hardcoded only
            }

            return Results.Ok(types);
        });

        // REST: start a new Temporal workflow
        app.MapPost("/api/workflows/start", StartWorkflowAsync);
        app.MapPost("/api/workflows/{ns}/start", StartWorkflowAsync);

        static async Task<IResult> StartWorkflowAsync(HttpRequest request, TemporalClientRegistry temporal)
        {
            if (!temporal.IsConfigured)
                return Results.Json(new { error = "Temporal is not configured on this orchestrator" }, statusCode: 503);

            using var body = await System.Text.Json.JsonDocument.ParseAsync(request.Body);
            var root = body.RootElement;

            if (!root.TryGetProperty("workflowType", out var wfTypeEl) || wfTypeEl.GetString() is not string workflowType || string.IsNullOrWhiteSpace(workflowType))
                return Results.BadRequest(new { error = "workflowType is required" });

            var @namespace = request.RouteValues["ns"] as string
                ?? (root.TryGetProperty("namespace", out var nsEl) && nsEl.ValueKind == System.Text.Json.JsonValueKind.String ? nsEl.GetString() : null);
            if (string.IsNullOrWhiteSpace(@namespace))
                return Results.BadRequest(new { error = "namespace is required" });

            var taskQueue = root.TryGetProperty("taskQueue", out var tqEl) ? tqEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(taskQueue)) taskQueue = @namespace;

            var customId    = root.TryGetProperty("workflowId", out var idEl) ? idEl.GetString() : null;
            var workflowId  = string.IsNullOrWhiteSpace(customId)
                ? $"{workflowType}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}"
                : customId!;

            string? inputJson = null;
            if (root.TryGetProperty("input", out var inputEl) && inputEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                inputJson = inputEl.GetRawText();
                // Treat {} as no input
                if (inputJson.Replace(" ", "") == "{}") inputJson = null;
            }

            try
            {
                var title = root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? titleEl.GetString() : null;
                var newId = await temporal.StartWorkflowAsync(workflowType, workflowId, @namespace, taskQueue, inputJson, title: title);
                return Results.Ok(new { workflowId = newId, workflowNamespace = @namespace });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Failed to start workflow: {ex.Message}" }, statusCode: 500);
            }
        }

        // REST: signal registry — static mapping of workflow type → available signals
        app.MapGet("/api/signals", () => Results.Ok(SignalRegistry.All));

        app.MapGet("/api/namespaces", (TemporalClientRegistry temporal) =>
        {
            if (!temporal.IsConfigured) return Results.Ok(Array.Empty<string>());
            return Results.Ok(temporal.GetNamespaces());
        });

        app.MapGet("/api/search-attributes", () =>
            Results.Ok(Fleet.Shared.SearchAttributeTypeRegistry.GetNames()));

        return app;
    }
}
