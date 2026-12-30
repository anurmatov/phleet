using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <param name="PinnedOnDashboard">Null (omitted) keeps the stored value, as do the three after it (#771).</param>
/// <param name="RefreshPrompt">Null keeps it; <c>""</c> clears it.</param>
/// <param name="RefreshAgent">Null keeps it; <c>""</c> clears it (the creator refreshes).</param>
public sealed record WidgetWrite(
    string? Title, string? Layout, JsonElement Payload, string? Subtitle = null, string? Accent = null, string? Icon = null,
    bool? PinnedOnDashboard = null, int? DashboardOrder = null, string? RefreshPrompt = null, string? RefreshAgent = null);

/// <summary>Dashboard and refresh settings only (#771): the payload and <c>updatedAt</c> stay as they are.</summary>
public sealed record WidgetPatch(
    bool? PinnedOnDashboard = null, int? DashboardOrder = null, string? RefreshPrompt = null, string? RefreshAgent = null);

public sealed record WidgetWriteResult(int Status, string? Error = null, WidgetCard? Card = null);

/// <summary>How a refresh request ended: 200 (the live built-in card), 202 (started) or a refusal.</summary>
public sealed record WidgetRefreshResult(
    int Status, string? Error = null, WidgetCard? Card = null, string? WorkflowId = null, string? TargetAgent = null,
    int? RetryAfterSeconds = null);

/// <summary>Starts the workflow that asks an agent to refresh a card. Tests substitute it.</summary>
public interface IWidgetRefreshStarter
{
    bool IsConfigured { get; }
    Task StartAsync(string workflowId, string inputJson, string title, CancellationToken ct);
}

/// <summary>A <c>FireAndForgetTaskWorkflow</c> in the <c>fleet</c> namespace and task queue.</summary>
public sealed class TemporalWidgetRefreshStarter(TemporalClientRegistry temporal) : IWidgetRefreshStarter
{
    public bool IsConfigured => temporal.IsConfigured;

    public Task StartAsync(string workflowId, string inputJson, string title, CancellationToken ct) =>
        temporal.StartWorkflowAsync("FireAndForgetTaskWorkflow", workflowId, "fleet", "fleet", inputJson, ct, title);
}

/// <summary>Shared by the REST and MCP adapters. Only the orchestrator writes the table.</summary>
public sealed partial class WidgetCards(IServiceScopeFactory scopes, AgentRegistry registry, TimeProvider time)
{
    public const string ProviderQuotasId = "provider-quotas";
    private const int Capacity = 50;
    private const int MaxPayloadBytes = 4096;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
    };

    // Serialize count-and-insert across both adapters in the single orchestrator.
    private readonly SemaphoreSlim _write = new(1, 1);

    /// <summary>The least time between two refreshes of one card.</summary>
    public static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(60);
    private const int MaxRefreshPrompt = 500;
    private const int MaxRefreshAgent = 64;
    private readonly Lock _refreshGate = new();
    private readonly Dictionary<string, long> _refreshedAt = new(StringComparer.Ordinal);

    public async Task<WidgetCardsResponse> ListAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        var rows = db is null ? [] : await db.WidgetCards.AsNoTracking().OrderBy(w => w.Id).ToListAsync(ct);
        return new([ProviderQuotas(), .. rows.Select(ToCard)]);
    }

    public async Task<WidgetCard?> GetAsync(string id, CancellationToken ct)
    {
        if (id == ProviderQuotasId) return ProviderQuotas();
        if (!Slug().IsMatch(id)) return null;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        var row = db is null ? null : await db.WidgetCards.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        return row is null ? null : ToCard(row);
    }

    /// <param name="mayRefreshOthers">
    /// True for the operator and the CTO agent: they may name another agent as the refresh agent. Any
    /// other agent may name only itself.
    /// </param>
    public async Task<WidgetWriteResult> UpsertAsync(
        string id, WidgetWrite body, string creator, CancellationToken ct, bool mayRefreshOthers = true)
    {
        if (id == ProviderQuotasId) return new(409, "widget_read_only");
        if (!Slug().IsMatch(id)) return new(400, "widget_id_invalid");
        if (Validate(body, out var payloadJson) is { } error) return new(400, error);
        var settings = new WidgetPatch(body.PinnedOnDashboard, body.DashboardOrder, body.RefreshPrompt, body.RefreshAgent);
        if (SettingsFault(settings, creator, mayRefreshOthers) is { } settingsFault) return settingsFault;

        await _write.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
            if (db is null) return new(503, "widget_storage_unavailable");
            if (await RefreshAgentFaultAsync(db, settings.RefreshAgent, ct) is { } agentFault) return agentFault;
            var row = await db.WidgetCards.FindAsync([id], ct);
            if (!mayRefreshOthers && RefreshTargetFault(row, settings, creator) is { } targetFault) return targetFault;
            if (row is null)
            {
                if (await db.WidgetCards.CountAsync(ct) >= Capacity) return new(409, "widget_capacity_reached");
                row = new WidgetCardEntity { Id = id, CreatedByAgent = creator };
                db.WidgetCards.Add(row);
            }
            row.Title = body.Title!.Trim();
            row.Subtitle = body.Subtitle;
            row.Accent = body.Accent ?? "blue";
            row.Icon = body.Icon;
            row.Layout = body.Layout!;
            row.PayloadJson = payloadJson!;
            row.UpdatedAt = time.GetUtcNow().UtcDateTime;
            Apply(row, settings);
            await db.SaveChangesAsync(ct);
            return new(200, Card: ToCard(row));
        }
        finally { _write.Release(); }
    }

    /// <summary>Changes only the dashboard and refresh settings the patch names (#771).</summary>
    public async Task<WidgetWriteResult> PatchAsync(string id, WidgetPatch patch, CancellationToken ct)
    {
        if (id == ProviderQuotasId) return new(409, "widget_read_only");
        if (!Slug().IsMatch(id)) return new(404, "widget_not_found");
        if (SettingsFault(patch, "operator", mayRefreshOthers: true) is { } fault) return fault;

        await _write.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
            if (db is null) return new(503, "widget_storage_unavailable");
            var row = await db.WidgetCards.FindAsync([id], ct);
            if (row is null) return new(404, "widget_not_found");
            if (await RefreshAgentFaultAsync(db, patch.RefreshAgent, ct) is { } agentFault) return agentFault;
            Apply(row, patch);
            await db.SaveChangesAsync(ct);
            return new(200, Card: ToCard(row));
        }
        finally { _write.Release(); }
    }

    /// <summary>
    /// Asks the card's refresh agent (or its creator) to fetch fresh data and write the card again,
    /// through a <c>FireAndForgetTaskWorkflow</c>. At most once per <see cref="RefreshCooldown"/> per card.
    /// The built-in quotas card is live already and is simply returned.
    /// </summary>
    public async Task<WidgetRefreshResult> RefreshAsync(string id, IWidgetRefreshStarter starter, CancellationToken ct)
    {
        if (id == ProviderQuotasId) return new(200, Card: ProviderQuotas());
        if (!Slug().IsMatch(id)) return new(404, "widget_not_found");

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
        if (db is null) return new(503, "widget_storage_unavailable");
        var row = await db.WidgetCards.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        if (row is null) return new(404, "widget_not_found");
        if (string.IsNullOrWhiteSpace(row.RefreshPrompt)) return new(400, "widget_refresh_prompt_missing");
        var target = string.IsNullOrEmpty(row.RefreshAgent) ? row.CreatedByAgent : row.RefreshAgent;
        if (!await IsEnabledAgentAsync(db, target, ct)) return new(400, "widget_refresh_agent_unavailable");
        if (!starter.IsConfigured) return new(503, "widget_refresh_unavailable");

        var now = time.GetTimestamp();
        lock (_refreshGate)
        {
            if (_refreshedAt.TryGetValue(id, out var last) && time.GetElapsedTime(last, now) < RefreshCooldown)
                return new(429, "widget_refresh_cooldown",
                    RetryAfterSeconds: (int)Math.Ceiling((RefreshCooldown - time.GetElapsedTime(last, now)).TotalSeconds));
            _refreshedAt[id] = now;
        }

        var workflowId = $"widget-refresh-{id}-{time.GetUtcNow():yyyyMMddHHmmss}";
        var input = JsonSerializer.Serialize(new { TargetAgent = target, TaskDescription = RefreshInstruction(row) });
        try
        {
            await starter.StartAsync(workflowId, input, $"Refresh widget: {id}", ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Not started: the next press may try again at once.
            lock (_refreshGate)
                if (_refreshedAt.TryGetValue(id, out var mine) && mine == now) _refreshedAt.Remove(id);
            return new(503, "widget_refresh_start_failed");
        }
        return new(202, WorkflowId: workflowId, TargetAgent: target);
    }

    private static string RefreshInstruction(WidgetCardEntity row) =>
        $"Refresh the widget card \"{row.Id}\" ({row.Title}).\n\n{row.RefreshPrompt!.Trim()}\n\n"
        + $"Fetch the fresh data as described, then call upsert_widget_card with id \"{row.Id}\", title \"{row.Title}\" "
        + $"and layout \"{row.Layout}\", with the new values in payload_json. Leave its pinning and refresh settings out "
        + "so they stay as they are. Never put a secret in a widget card.";

    private static WidgetWriteResult? SettingsFault(WidgetPatch patch, string caller, bool mayRefreshOthers)
    {
        if (patch.RefreshPrompt is { } prompt && prompt.Trim().Length > MaxRefreshPrompt)
            return new(400, "widget_refresh_prompt_invalid");
        if (patch.RefreshAgent is { Length: > 0 } agent)
        {
            if (agent.Trim().Length is 0 or > MaxRefreshAgent) return new(400, "widget_refresh_agent_invalid");
            if (!mayRefreshOthers && !string.Equals(agent.Trim(), caller, StringComparison.Ordinal))
                return new(403, "widget_refresh_agent_forbidden");
        }
        return null;
    }

    /// <summary>
    /// A caller who is not the operator or the CTO agent may change refresh settings only when the
    /// agent that would then refresh the card is itself: what the write leaves, not just what it names.
    /// Clearing the refresh agent falls back to the creator, and a new prompt goes to whoever refreshes,
    /// so both are checked against the merged result. A payload-only write (neither sent) is not.
    /// </summary>
    private static WidgetWriteResult? RefreshTargetFault(WidgetCardEntity? row, WidgetPatch settings, string caller)
    {
        if (settings.RefreshAgent is null && settings.RefreshPrompt is null) return null;
        var agent = settings.RefreshAgent is { } named ? (named.Trim().Length == 0 ? null : named.Trim()) : row?.RefreshAgent;
        var target = agent ?? row?.CreatedByAgent ?? caller;
        return string.Equals(target, caller, StringComparison.Ordinal) ? null : new(403, "widget_refresh_agent_forbidden");
    }

    private static async Task<WidgetWriteResult?> RefreshAgentFaultAsync(
        OrchestratorDbContext db, string? agent, CancellationToken ct) =>
        agent is { Length: > 0 } && !await IsEnabledAgentAsync(db, agent.Trim(), ct)
            ? new(400, "widget_refresh_agent_unknown") : null;

    private static async Task<bool> IsEnabledAgentAsync(OrchestratorDbContext db, string name, CancellationToken ct) =>
        (await db.Agents.AsNoTracking().Where(a => a.Name == name && a.IsEnabled).Select(a => a.Name).ToListAsync(ct))
            .Contains(name, StringComparer.Ordinal);

    private static void Apply(WidgetCardEntity row, WidgetPatch patch)
    {
        if (patch.PinnedOnDashboard is { } pinned) row.PinnedOnDashboard = pinned;
        if (patch.DashboardOrder is { } order) row.DashboardOrder = order;
        if (patch.RefreshPrompt is { } prompt) row.RefreshPrompt = prompt.Trim().Length == 0 ? null : prompt.Trim();
        if (patch.RefreshAgent is { } agent) row.RefreshAgent = agent.Trim().Length == 0 ? null : agent.Trim();
    }

    public async Task<WidgetWriteResult> DeleteAsync(string id, CancellationToken ct)
    {
        if (id == ProviderQuotasId) return new(409, "widget_read_only");
        if (!Slug().IsMatch(id)) return new(400, "widget_id_invalid");

        await _write.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
            if (db is null) return new(503, "widget_storage_unavailable");
            var row = await db.WidgetCards.FindAsync([id], ct);
            if (row is null) return new(404, "widget_not_found");
            db.WidgetCards.Remove(row);
            await db.SaveChangesAsync(ct);
            return new(204);
        }
        finally { _write.Release(); }
    }

    private static string? Validate(WidgetWrite body, out string? payloadJson)
    {
        payloadJson = null;
        if (string.IsNullOrWhiteSpace(body.Title) || body.Title.Length > 60) return "widget_title_invalid";
        if (body.Subtitle is { Length: > 80 }) return "widget_subtitle_invalid";
        if (!ValidAccent(body.Accent)) return "widget_accent_invalid";
        if (body.Icon is not null && !IconName().IsMatch(body.Icon)) return "widget_icon_invalid";
        if (body.Layout is not ("metric" or "list" or "progress" or "grid" or "table")) return "widget_layout_invalid";
        if (body.Payload.ValueKind != JsonValueKind.Object) return "widget_payload_invalid";
        if (JsonSerializer.SerializeToUtf8Bytes(body.Payload, Json).Length > MaxPayloadBytes) return "widget_payload_too_large";

        WidgetPayload? payload;
        try { payload = body.Payload.Deserialize<WidgetPayload>(Json); }
        catch (JsonException) { return "widget_payload_invalid"; }
        if (payload is null || payload.Value is { Length: > 32 } || payload.Delta is { Length: > 40 }
            || !ValidProgress(payload.Progress) || payload.Rows is { Count: > 6 })
            return "widget_payload_invalid";
        if (payload.Rows?.Any(r => r is null || string.IsNullOrWhiteSpace(r.Label) || r.Label.Length > 40
            || r.Value is { Length: > 40 } || !ValidProgress(r.Progress)
            || !ValidTone(r.Tone)) == true)
            return "widget_row_invalid";
        if (body.Layout == "grid" && payload.Rows is not { Count: > 0 }) return "widget_payload_invalid";
        if (VisualsFault(payload, body.Layout) is { } fault) return fault;

        var json = JsonSerializer.Serialize(payload, Json);
        if (Encoding.UTF8.GetByteCount(json) > MaxPayloadBytes) return "widget_payload_too_large";
        payloadJson = json;
        return null;
    }

    /// <summary>The sparkline, segments and table (#992), and what older clients show in their place.</summary>
    private static string? VisualsFault(WidgetPayload payload, string layout)
    {
        if (payload.Sparkline is { } points
            ? points.Count is < 2 or > 40 || !points.All(ValidNumber) || payload.SparklineTone is { } tone && !ValidTone(tone)
            : payload.SparklineTone is not null)
            return "widget_sparkline_invalid";
        if (payload.Segments is { } segments && (segments.Count is < 1 or > 8
            || segments.Any(s => s is null || string.IsNullOrWhiteSpace(s.Label) || s.Label.Length > 40
                || s.Value <= 0 || !ValidNumber(s.Value) || !ValidAccent(s.Accent))))
            return "widget_segments_invalid";
        if ((payload.Table is not null) != (layout == "table") || payload.Table is { } table && !ValidTable(table))
            return "widget_table_invalid";
        // A client that knows none of them shows the rows, or the value without rows: never a blank card.
        return (payload.Sparkline is not null || payload.Segments is not null || payload.Table is not null)
            && string.IsNullOrWhiteSpace(payload.Value) && payload.Rows is not { Count: > 0 }
                ? "widget_fallback_required" : null;
    }

    private static bool ValidTable(WidgetTable table) =>
        table.Columns is { Count: >= 1 and <= 4 } columns && table.Rows is { Count: >= 1 and <= 6 } rows
        && columns.All(c => c is not null && ValidCell(c.Label) && c.Align is "left" or "center" or "right")
        && rows.All(r => r?.Cells is not null && r.Cells.Count == columns.Count && r.Cells.All(ValidCell) && ValidTone(r.Tone));

    private static bool ValidCell(string? text) => text is { Length: <= 24 };

    /// <summary>JSON's <c>1e999</c> reads as infinity, which cannot be written back.</summary>
    private static bool ValidNumber(double number) => Math.Abs(number) <= 1e15;

    private static bool ValidAccent(string? accent) =>
        accent is null or "neutral" or "blue" or "green" or "amber" or "red" or "purple";

    private static bool ValidTone(string? tone) => tone is "neutral" or "good" or "warn" or "bad";

    private static bool ValidProgress(double? progress) =>
        progress is null || progress is >= 0 and <= 1;

    private static WidgetCard ToCard(WidgetCardEntity row) => new(
        row.Id, row.Title, row.Subtitle, row.Accent, row.Icon, row.Layout, false, row.CreatedByAgent,
        new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc)),
        JsonSerializer.Deserialize<WidgetPayload>(row.PayloadJson, Json)!,
        row.PinnedOnDashboard, row.DashboardOrder, row.RefreshPrompt, row.RefreshAgent);

    private WidgetCard ProviderQuotas()
    {
        var snapshots = registry.Quotas.Snapshot();
        var now = time.GetUtcNow();
        // Give every reported provider a row before spending the remaining slots on extra windows.
        var rows = snapshots.SelectMany((quota, providerIndex) =>
            (quota.Windows ?? []).OfType<ProviderQuotaWindow>().DefaultIfEmpty(new ProviderQuotaWindow("", null, null))
            .Select((window, windowIndex) => (quota, window, providerIndex, windowIndex)))
            .OrderBy(item => item.windowIndex).Take(6).OrderBy(item => item.providerIndex)
            .Select(item => QuotaRow(item.quota, item.window, now)).ToArray();
        return new WidgetCard(ProviderQuotasId, "Provider Quotas",
            snapshots.Count == 1 ? "1 provider" : $"{snapshots.Count} providers",
            "blue", "gauge.with.dots.needle.67percent", "list", true, "system",
            snapshots.Count == 0 ? now : snapshots.Max(q => q.ObservedAt).ToUniversalTime(),
            new WidgetPayload(Rows: rows.Length == 0 ? [new WidgetRow("Waiting for heartbeats")] : rows));
    }

    private static WidgetRow QuotaRow(ProviderQuota quota, ProviderQuotaWindow window, DateTimeOffset now)
    {
        var provider = quota.Provider switch { "claude" => "Claude", "codex" => "Codex", _ => "Gemini" };
        var suffix = window.Kind switch
        {
            "five_hour" => " 5h", "seven_day" => " 7d", "seven_day_opus" => " 7d Opus",
            "seven_day_sonnet" => " 7d Sonnet", "primary" => " primary", "secondary" => " secondary",
            "limit" => " limit", "individual_limit" => " monthly", _ => "",
        };
        double? progress = window.UsedPercent is { } used && double.IsFinite(used)
            ? Math.Clamp(100 - used, 0, 100) / 100 : null;
        var limited = quota.Status == ProviderQuota.Limited;
        var value = limited ? "limited" : progress is { } left
            ? (left * 100).ToString("0", CultureInfo.InvariantCulture) + "% left" : "unknown";
        if (!limited && window.ResetsAt is { } reset && reset > now)
        {
            var span = reset - now;
            value += span.TotalDays >= 1 ? $" · {(int)span.TotalDays}d"
                : span.TotalHours >= 1 ? $" · {(int)span.TotalHours}h" : $" · {Math.Max(1, (int)span.TotalMinutes)}m";
        }
        return new(provider + suffix, value, progress,
            limited || progress < 0.15 ? "bad" : progress < 0.40 ? "warn" : progress is null ? "neutral" : "good");
    }

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\z")]
    private static partial Regex Slug();

    [GeneratedRegex(@"\A[a-z0-9.]{1,40}\z")]
    private static partial Regex IconName();
}
