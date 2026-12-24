using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// Turns what each provider CLI already reports during a turn into a <see cref="ProviderQuota"/>
/// (#726). Passive only: nothing here asks a provider for anything. Every field is optional, so a
/// changed or partial payload gives a smaller snapshot, or none, and never an exception.
/// </summary>
internal static class ProviderQuotaReader
{
    /// <summary>A window at or above this share used makes a Codex snapshot a warning.</summary>
    internal const double CodexWarningPercent = 80;

    /// <summary>
    /// A Codex <c>RateLimitSnapshot</c>, from <c>account/rateLimits/updated</c> or
    /// <c>account/rateLimits/read</c> (protocols/codex-app-server-v2). Null when it names a bucket
    /// other than <c>codex</c>, or carries no window and no reached limit. A usage-based account
    /// reports no <c>primary</c>/<c>secondary</c> window, only its monthly spend limit
    /// (<c>individualLimit</c>, #820); <c>spendControlReached</c> true is a reached limit.
    /// </summary>
    public static ProviderQuota? FromCodex(JsonObject? snapshot, DateTimeOffset observedAt)
    {
        if (snapshot is null || !IsCodexBucket(snapshot))
            return null;

        var windows = new List<ProviderQuotaWindow>();
        AddCodexWindow(windows, snapshot["primary"] as JsonObject, "primary");
        AddCodexWindow(windows, snapshot["secondary"] as JsonObject, "secondary");
        AddCodexSpendLimit(windows, snapshot["individualLimit"] as JsonObject);
        var spendReached = BoolOf(snapshot["spendControlReached"]);
        var reached = StringOf(snapshot["rateLimitReachedType"]) is not null || spendReached == true;
        // An explicit false is a recovered spend control (#820), even on an unlimited cap with no window:
        // an ok snapshot replaces the limited one. Null is unavailable and says nothing.
        if (windows.Count == 0 && !reached && spendReached != false)
            return null;

        var status = reached || windows.Any(w => w.UsedPercent >= 100) ? ProviderQuota.Limited
            : windows.Any(w => w.UsedPercent >= CodexWarningPercent) ? ProviderQuota.Warning
            : ProviderQuota.Ok;
        var plan = StringOf(snapshot["planType"]) is { } p && p != "unknown" ? p : null;
        return new ProviderQuota(AgentProviders.Codex, status, plan, [.. windows], observedAt);
    }

    /// <summary>A snapshot of the <c>codex</c> bucket, or of no named bucket (the historical payload).</summary>
    public static bool IsCodexBucket(JsonObject snapshot) =>
        StringOf(snapshot["limitId"]) is not { } limitId || limitId == "codex";

    /// <summary>The <c>account/rateLimits/read</c> result: its <c>codex</c> bucket, else the single-bucket view.</summary>
    public static JsonObject? CodexReadBucket(JsonObject result) =>
        (result["rateLimitsByLimitId"] as JsonObject)?["codex"] as JsonObject ?? result["rateLimits"] as JsonObject;

    /// <summary>
    /// Folds a Codex snapshot into the last one kept. Updates can be sparse: a window, a window field,
    /// the spend limit or the plan the update leaves out (or sends as null) keeps its last value, so a
    /// primary-only update cannot drop a weekly window at its limit. Whether a rate limit is reached
    /// is the update's alone, since codex leaves it out once it is not; <c>spendControlReached</c>
    /// null means unavailable, not recovered, so it keeps its last value too (#820).
    /// </summary>
    public static JsonObject MergeCodex(JsonObject? previous, JsonObject update)
    {
        var merged = (JsonObject)update.DeepClone();
        if (previous is null)
            return merged;

        foreach (var slot in new[] { "primary", "secondary", "individualLimit" })
        {
            if (previous[slot] is not JsonObject before)
                continue;
            if (merged[slot] is not JsonObject after)
            {
                merged[slot] = before.DeepClone();
                continue;
            }
            foreach (var (key, value) in before)
            {
                if (after[key] is null)
                    after[key] = value?.DeepClone();
            }
        }

        if (StringOf(merged["planType"]) is null && previous["planType"] is { } plan)
            merged["planType"] = plan.DeepClone();
        if (BoolOf(merged["spendControlReached"]) is null && BoolOf(previous["spendControlReached"]) is { } spend)
            merged["spendControlReached"] = spend;
        return merged;
    }

    /// <summary>
    /// A numeric <c>SpendControlLimitSnapshot</c> as the <c>individual_limit</c> window: share used
    /// from <c>remainingPercent</c>, with <c>used</c>, <c>limit</c> and <c>unit</c>. An
    /// <c>unlimited</c> cap gives none: its <c>remainingPercent</c> is 100 only for compatibility and
    /// is not for display or warnings.
    /// </summary>
    private static void AddCodexSpendLimit(List<ProviderQuotaWindow> windows, JsonObject? limit)
    {
        if (limit is null || DecimalOf(limit["limit"]) is not { } cap || NumberOf(limit["remainingPercent"]) is not { } remaining)
            return;
        var unit = StringOf(limit["unit"]) ?? "credit";
        windows.Add(new ProviderQuotaWindow("individual_limit", Math.Clamp(100 - remaining, 0, 100),
            UnixSeconds(NumberOf(limit["resetsAt"])), DecimalOf(limit["used"]), cap, unit));
    }

    /// <summary>A decimal amount sent as a string (or a number); null for "unlimited" or anything else.</summary>
    private static double? DecimalOf(JsonNode? node) =>
        NumberOf(node) ?? (StringOf(node) is { } text
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null);

    private static bool? BoolOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var b) ? b : null;

    private static void AddCodexWindow(List<ProviderQuotaWindow> windows, JsonObject? window, string fallbackKind)
    {
        if (window is null || NumberOf(window["usedPercent"]) is not { } used)
            return;
        var kind = NumberOf(window["windowDurationMins"]) switch
        {
            300 => "five_hour",
            10080 => "seven_day",
            _ => fallbackKind,
        };
        windows.Add(new ProviderQuotaWindow(kind, Math.Clamp(used, 0, 100), UnixSeconds(NumberOf(window["resetsAt"]))));
    }

    /// <summary>
    /// The <c>rate_limit_info</c> of a Claude Code stream-json <c>rate_limit_event</c>: an undocumented
    /// message, so every field but <c>status</c> is optional. <c>status</c> is allowed, allowed_warning
    /// or rejected; any other, or none, gives no snapshot. Windows come from <c>unifiedWindows</c> when
    /// present, else from <c>rateLimitType</c>.
    /// </summary>
    public static ProviderQuota? FromClaude(JsonElement info, DateTimeOffset observedAt)
    {
        if (info.ValueKind != JsonValueKind.Object)
            return null;

        // A missing or unknown status says nothing: it must not clear a limit.
        string? status = StringOf(info, "status") switch
        {
            "allowed" => ProviderQuota.Ok,
            "allowed_warning" => ProviderQuota.Warning,
            "rejected" => ProviderQuota.Limited,
            _ => null,
        };
        if (status is null)
            return null;

        var windows = new List<ProviderQuotaWindow>();
        if (info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object)
        {
            foreach (var window in unified.EnumerateObject())
            {
                if (window.Value.ValueKind == JsonValueKind.Object)
                    windows.Add(ClaudeWindow(window.Name, window.Value));
            }
        }

        if (windows.Count == 0
            && (info.TryGetProperty("rateLimitType", out _) || info.TryGetProperty("resetsAt", out _)
                || info.TryGetProperty("utilization", out _)))
        {
            windows.Add(ClaudeWindow(StringOf(info, "rateLimitType") ?? "limit", info));
        }

        return new ProviderQuota(AgentProviders.Claude, status, null, [.. windows], observedAt);
    }

    private static ProviderQuotaWindow ClaudeWindow(string kind, JsonElement window) =>
        new(kind, ClaudePercent(NumberOf(window, "utilization")), UnixSeconds(NumberOf(window, "resetsAt")));

    /// <summary>
    /// Claude Code reports utilization as a fraction of 1 (the rate-limit response headers); a value
    /// above 1 is taken as a percentage already.
    /// </summary>
    private static double? ClaudePercent(double? utilization) => utilization switch
    {
        null => null,
        <= 1 => Math.Clamp(utilization.Value * 100, 0, 100),
        _ => Math.Min(utilization.Value, 100),
    };

    private static readonly Regex GeminiQuotaError = new(
        @"RESOURCE_EXHAUSTED|QUOTA_EXHAUSTED|\b429\b|exhausted your (?:quota|capacity)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex GeminiResetDelay = new(
        @"(?:resets?\s+(?:after|in)|retry\s+(?:after|in))\s+(?<h>\d+h)?(?<m>\d+m(?!s))?(?<s>\d+(?:\.\d+)?s)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// A failed Gemini turn's error text: <c>limited</c> when it is a quota or rate-limit error
    /// (<c>RESOURCE_EXHAUSTED</c>, HTTP 429, "You have exhausted your quota on this model"), with the
    /// reset time when the text gives one as a delay
    /// ("resets after 2h5m", "retry in 30s"). Null for any other error.
    /// </summary>
    public static ProviderQuota? FromGeminiError(string? error, DateTimeOffset observedAt)
    {
        if (string.IsNullOrEmpty(error))
            return null;
        try
        {
            if (!GeminiQuotaError.IsMatch(error))
                return null;
            DateTimeOffset? resetsAt = null;
            if (GeminiResetDelay.Match(error) is { Success: true } m && Delay(m) is { } delay)
                resetsAt = observedAt + delay;
            ProviderQuotaWindow[] windows = resetsAt is null ? [] : [new ProviderQuotaWindow("limit", null, resetsAt)];
            return new ProviderQuota(AgentProviders.Gemini, ProviderQuota.Limited, null, windows, observedAt);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>A Gemini window at or below this fraction remaining makes the snapshot a warning.</summary>
    internal const double GeminiWarningFraction = 0.15;

    /// <summary>
    /// The output of <c>agy -p "/usage" --output-format json</c> (#728): <c>command.data.groups</c>,
    /// the group whose name says Gemini, and each of its <c>buckets</c> (<c>window</c> <c>5h</c> or
    /// <c>weekly</c>, <c>remaining_fraction</c> 0–1, optional ISO-8601 <c>reset_time</c>). Other groups
    /// (Claude and GPT models) are not Gemini's quota. Null for anything else, malformed or empty.
    /// </summary>
    /// <remarks>
    /// agy writes <c>remaining_fraction</c> with <c>omitempty</c>, so a bucket without it has none left;
    /// a bucket whose <c>remaining_fraction</c> is there but not a number is skipped.
    /// </remarks>
    public static ProviderQuota? FromGeminiUsage(string? json, DateTimeOffset observedAt)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return null; }

        var groups = (((root as JsonObject)?["command"] as JsonObject)?["data"] as JsonObject)?["groups"] as JsonArray;
        if (groups?.OfType<JsonObject>().FirstOrDefault(IsGeminiGroup)
            is not { } group || group["buckets"] is not JsonArray buckets)
            return null;

        var windows = new List<ProviderQuotaWindow>();
        var lowest = 1.0;
        foreach (var bucket in buckets.OfType<JsonObject>())
        {
            if (StringOf(bucket["window"]) is not { } window)
                continue;
            // Omitted means none left (omitempty); present but not a number says nothing.
            double remaining;
            if (!bucket.ContainsKey("remaining_fraction"))
                remaining = 0;
            else if (NumberOf(bucket["remaining_fraction"]) is { } fraction)
                remaining = Math.Clamp(fraction, 0, 1);
            else
                continue;
            lowest = Math.Min(lowest, remaining);
            var kind = window.ToLowerInvariant() switch
            {
                "5h" => "five_hour",
                "weekly" => "seven_day",
                var other => other,
            };
            DateTimeOffset? resetsAt = StringOf(bucket["reset_time"]) is { } reset
                && DateTimeOffset.TryParse(reset, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;
            windows.Add(new ProviderQuotaWindow(kind, Math.Clamp(Math.Round((1 - remaining) * 100, 2), 0, 100), resetsAt));
        }

        if (windows.Count == 0)
            return null;
        var status = lowest <= 0 ? ProviderQuota.Limited
            : lowest <= GeminiWarningFraction ? ProviderQuota.Warning
            : ProviderQuota.Ok;
        return new ProviderQuota(AgentProviders.Gemini, status, null, [.. windows], observedAt);
    }

    private static bool IsGeminiGroup(JsonObject group) =>
        group.Any(p => StringOf(p.Value) is { } text && text.Contains("gemini", StringComparison.OrdinalIgnoreCase));

    /// <summary>A Gemini turn that succeeded: not limited now, which clears an earlier <c>limited</c>.</summary>
    public static ProviderQuota GeminiOk(DateTimeOffset observedAt) =>
        new(AgentProviders.Gemini, ProviderQuota.Ok, null, [], observedAt);

    private static TimeSpan? Delay(Match m)
    {
        double Part(string group, double unitSeconds) =>
            m.Groups[group].Success
                ? double.Parse(m.Groups[group].Value.TrimEnd('h', 'm', 's'), CultureInfo.InvariantCulture) * unitSeconds
                : 0;

        var seconds = Part("h", 3600) + Part("m", 60) + Part("s", 1);
        return seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static DateTimeOffset? UnixSeconds(double? seconds) =>
        seconds is { } s && s > 0 && s < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)s) : null;

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    // Read through the JSON text, so a number parsed from the wire and one built in code read alike.
    private static double? NumberOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
        && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string? StringOf(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static double? NumberOf(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;
}
