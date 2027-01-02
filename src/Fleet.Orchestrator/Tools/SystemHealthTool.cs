using System.ComponentModel;
using System.Globalization;
using System.Text;
using Fleet.Orchestrator.Services;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

[McpServerToolType]
public sealed class SystemHealthTool(AgentRegistry registry, IRabbitMqStatus rabbitMqStatus)
{
    [McpServerTool(Name = "system_health")]
    [Description("Get overall fleet health: agent counts by status, RabbitMQ connectivity, a per-agent summary, and each cloud provider's latest rate-limit status.")]
    public string GetSystemHealth()
    {
        var agents = registry.GetAll();

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in agents)
        {
            var s = a.EffectiveStatus;
            counts[s] = counts.TryGetValue(s, out var v) ? v + 1 : 1;
        }

        var healthy = (counts.GetValueOrDefault("active") + counts.GetValueOrDefault("idle") + counts.GetValueOrDefault("busy"));
        var stale   = counts.GetValueOrDefault("stale");
        var dead    = counts.GetValueOrDefault("dead");
        var total   = agents.Count;

        var overallStatus = dead > 0 ? "DEGRADED" : stale > 0 ? "WARNING" : total == 0 ? "NO_AGENTS" : "HEALTHY";

        var sb = new StringBuilder();
        sb.AppendLine($"## Fleet System Health — {overallStatus}");
        sb.AppendLine();
        sb.AppendLine($"**{rabbitMqStatus.BrokerName}**: {(rabbitMqStatus.IsConnected ? "connected" : "disconnected")}");
        sb.AppendLine($"**Agents total**: {total}");
        sb.AppendLine($"**Healthy (active/idle/busy)**: {healthy}");
        if (stale > 0) sb.AppendLine($"**Stale (60–90s silent)**: {stale}");
        if (dead  > 0) sb.AppendLine($"**Dead (>90s silent)**: {dead}");
        sb.AppendLine();

        if (total > 0)
        {
            sb.AppendLine("### Agent Summary");
            foreach (var a in agents)
            {
                var age = (int)(DateTimeOffset.UtcNow - a.LastSeen).TotalSeconds;
                var marker = a.EffectiveStatus is "dead" ? "💀" : a.EffectiveStatus is "stale" ? "⚠️" : "✓";
                sb.AppendLine($"- {marker} **{a.AgentName}**: {a.EffectiveStatus} (last seen {age}s ago)");
            }
        }

        var quotas = registry.Quotas.Snapshot();
        if (quotas.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            sb.AppendLine();
            sb.AppendLine("### Provider Quota");
            foreach (var q in quotas)
                sb.AppendLine(FormatQuota(q, now));
        }

        return sb.ToString();
    }

    /// <summary>
    /// One provider's latest rate-limit snapshot (#726) as one line: status, each window's share
    /// used and left and its reset, and the snapshot's age, which grows while no agent on it works.
    /// </summary>
    internal static string FormatQuota(ProviderQuota q, DateTimeOffset now)
    {
        var plan = q.Plan is null ? "" : $" ({q.Plan})";
        var windows = q.Windows.Select(w =>
        {
            var text = w.Kind;
            if (w.UsedPercent is { } used)
                text += string.Create(CultureInfo.InvariantCulture, $" {used:0}% used ({100 - used:0}% left)");
            if (w.ResetsAt is { } resets)
                text += resets > now ? $", resets in {Span(resets - now)}" : ", reset time passed";
            return text;
        }).ToList();
        var detail = windows.Count > 0 ? " — " + string.Join("; ", windows) : "";
        return $"- **{q.Provider}**{plan}: {q.Status}{detail} (as of {Span(now - q.ObservedAt)} ago)";
    }

    private static string Span(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d{t.Hours}h"
            : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes}m"
            : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m"
            : $"{(int)t.TotalSeconds}s";
    }
}
