using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

public sealed record WidgetWrite(
    string? Title, string? Layout, JsonElement Payload, string? Subtitle = null, string? Accent = null, string? Icon = null);

public sealed record WidgetWriteResult(int Status, string? Error = null, WidgetCard? Card = null);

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

    public async Task<WidgetWriteResult> UpsertAsync(string id, WidgetWrite body, string creator, CancellationToken ct)
    {
        if (id == ProviderQuotasId) return new(409, "widget_read_only");
        if (!Slug().IsMatch(id)) return new(400, "widget_id_invalid");
        if (Validate(body, out var payloadJson) is { } error) return new(400, error);

        await _write.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<OrchestratorDbContext>();
            if (db is null) return new(503, "widget_storage_unavailable");
            var row = await db.WidgetCards.FindAsync([id], ct);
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
            await db.SaveChangesAsync(ct);
            return new(200, Card: ToCard(row));
        }
        finally { _write.Release(); }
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
        if (body.Accent is not (null or "neutral" or "blue" or "green" or "amber" or "red" or "purple"))
            return "widget_accent_invalid";
        if (body.Icon is not null && !IconName().IsMatch(body.Icon)) return "widget_icon_invalid";
        if (body.Layout is not ("metric" or "list" or "progress")) return "widget_layout_invalid";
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
            || r.Tone is not ("neutral" or "good" or "warn" or "bad")) == true)
            return "widget_row_invalid";

        var json = JsonSerializer.Serialize(payload, Json);
        if (Encoding.UTF8.GetByteCount(json) > MaxPayloadBytes) return "widget_payload_too_large";
        payloadJson = json;
        return null;
    }

    private static bool ValidProgress(double? progress) =>
        progress is null || progress is >= 0 and <= 1;

    private static WidgetCard ToCard(WidgetCardEntity row) => new(
        row.Id, row.Title, row.Subtitle, row.Accent, row.Icon, row.Layout, false, row.CreatedByAgent,
        new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc)),
        JsonSerializer.Deserialize<WidgetPayload>(row.PayloadJson, Json)!);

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
            "limit" => " limit", _ => "",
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
