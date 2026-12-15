namespace Fleet.Contracts;

/// <summary>Dashboard inventory. A missing sample or health check is distinct from a zero reading.</summary>
public sealed record FleetContainer(
    string Id, string Name, string Group, string Image, string State, string? Health,
    DateTimeOffset? StartedAt, int RestartCount, double? CpuPercent, long? MemoryBytes,
    string[] Actions);
