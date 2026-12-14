using System.ComponentModel;
using System.Text.Json;
using Fleet.Orchestrator.Services;
using Fleet.Shared.Mcp;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

[McpServerToolType]
public sealed class WidgetCardTools(WidgetCards widgets, IHttpContextAccessor http)
{
    [McpServerTool(Name = "upsert_widget_card")]
    [Description("Create or update a declarative widget card. Cards may be visible on lock and home screens. Never put secrets in any field. Returns the card or an error.")]
    public async Task<string> UpsertAsync(
        [Description("Lowercase slug, at most 64 characters")] string id,
        [Description("Widget title, at most 60 characters")] string title,
        [Description("metric, list, or progress")] string layout,
        [Description("JSON object with optional value, delta, progress (0–1), and up to six rows")] string payload_json,
        string? subtitle = null, string? accent = null, string? icon = null, CancellationToken ct = default)
    {
        if (AgentCallerHttp.AgentNameOf(http) is not { } agent) return Error("widget_agent_required");
        JsonElement payload;
        try { payload = JsonSerializer.Deserialize<JsonElement>(payload_json, WidgetCards.Json); }
        catch (JsonException) { return Error("widget_payload_invalid"); }
        var result = await widgets.UpsertAsync(id, new WidgetWrite(title, layout, payload, subtitle, accent, icon), agent, ct);
        return result.Card is { } card ? JsonSerializer.Serialize(card, WidgetCards.Json) : Error(result.Error!);
    }

    [McpServerTool(Name = "list_widget_cards")]
    [Description("List widget cards, including the built-in live provider quotas card.")]
    public async Task<string> ListAsync(CancellationToken ct = default) =>
        AgentCallerHttp.AgentNameOf(http) is not null
            ? JsonSerializer.Serialize(await widgets.ListAsync(ct), WidgetCards.Json) : Error("widget_agent_required");

    [McpServerTool(Name = "delete_widget_card")]
    [Description("Delete a stored widget card by ID. The built-in provider quotas card cannot be deleted.")]
    public async Task<string> DeleteAsync(string id, CancellationToken ct = default)
    {
        if (AgentCallerHttp.AgentNameOf(http) is null) return Error("widget_agent_required");
        var result = await widgets.DeleteAsync(id, ct);
        return result.Status == 204 ? "{\"deleted\":true}" : Error(result.Error!);
    }

    private static string Error(string error) => JsonSerializer.Serialize(new { error });
}
