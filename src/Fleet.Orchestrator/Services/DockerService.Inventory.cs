using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Fleet.Orchestrator.Services;

public sealed partial class DockerService
{
    // Read just the fields we need. Neither inspect nor stats JSON is an API response.
    internal sealed record Inspection(string Id, string Name, ContainerConfig Config,
        ContainerState State, int RestartCount, Mount[]? Mounts);
    internal sealed record ContainerConfig(string Image, Dictionary<string, string>? Labels, string[]? Env);
    internal sealed record ContainerState(string Status, DateTimeOffset? StartedAt, HealthCheck? Health);
    internal sealed record HealthCheck(string Status);
    internal sealed record Mount(string Type, string Source, string Destination, bool? RW);

    private sealed record ListedContainer(string Id);

    internal async Task<string[]> ListComposeIdsAsync(string project, CancellationToken ct)
    {
        var filters = JsonSerializer.Serialize(new { label = new[] { $"com.docker.compose.project={project}" } });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var list = await _http.GetFromJsonAsync<ListedContainer[]>(
            $"/{DockerApiVer}/containers/json?all=true&filters={Uri.EscapeDataString(filters)}", timeout.Token);
        return (list ?? []).Select(item => item.Id).Where(ContainerInventory.ValidId).Distinct().ToArray();
    }

    internal async Task<Inspection?> ReadContainerAsync(string target, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await _http.GetAsync($"/{DockerApiVer}/containers/{Uri.EscapeDataString(target)}/json", timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Inspection>(ct);
    }

    private sealed record Sample(ulong Usage, ulong System);

    // A one-shot request avoids keeping a Docker stats stream open per container. Use two
    // successive samples for CPU. A new container or counter reset needs a fresh baseline.
    internal async Task<FleetContainer> WithStatsAsync(FleetContainer row, IMemoryCache samples, CancellationToken ct)
    {
        if (row.State != "running") return row;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var stats = await _http.GetFromJsonAsync<JsonDocument>(
                $"/{DockerApiVer}/containers/{row.Id}/stats?stream=false&one-shot=true", timeout.Token);
            if (stats is null) return row;
            var root = stats.RootElement;
            long? memory = null;
            if (root.TryGetProperty("memory_stats", out var mem) && mem.TryGetProperty("usage", out var usage))
            {
                var bytes = usage.GetInt64();
                if (mem.TryGetProperty("stats", out var counters) &&
                    (counters.TryGetProperty("total_inactive_file", out var cache) ||
                     counters.TryGetProperty("inactive_file", out cache)) &&
                    cache.TryGetInt64(out var inactive) && inactive >= 0 && inactive <= bytes)
                    bytes -= inactive;
                memory = bytes;
            }
            row = row with { MemoryBytes = memory };
            var cpu = root.GetProperty("cpu_stats");
            var times = cpu.GetProperty("cpu_usage");
            var cores = cpu.TryGetProperty("online_cpus", out var n) ? n.GetInt32() : 0;
            if (cores == 0 && times.TryGetProperty("percpu_usage", out var perCpu))
                cores = perCpu.GetArrayLength();
            var sample = new Sample(times.GetProperty("total_usage").GetUInt64(),
                cpu.GetProperty("system_cpu_usage").GetUInt64());
            var key = (row.Id, row.StartedAt);
            var previous = samples.Get<Sample>(key);
            samples.Set(key, sample, TimeSpan.FromMinutes(2));
            if (previous is null || sample.System <= previous.System || sample.Usage < previous.Usage || cores < 1)
                return row;
            var percent = (sample.Usage - previous.Usage) * 100d * cores / (sample.System - previous.System);
            return row with { CpuPercent = Math.Round(percent, 2) };
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return row; // A missing cgroup counter must not hide the container or its controls.
        }
    }
}
