namespace Fleet.Contracts;

/// <summary>
/// Agent-managed Temporal schedules (#670). The temporal bridge creates an agent's schedule under
/// <c>agent:{owner}:{id}</c> and records the owner in the schedule memo. No other create path (the
/// orchestrator's REST API, the seed file, a service MCP caller, another agent) may use an id in
/// this space, so an id whose owner a delete has checked cannot be re-created by anyone else before
/// that delete runs. Agent names cannot contain <c>:</c>, so one owner's scope never contains another's.
/// </summary>
public static class AgentSchedules
{
    public const string IdPrefix = "agent:";

    /// <summary>The schedule memo key holding the owner. Temporal offers no update for a schedule's memo.</summary>
    public const string OwnerMemo = "FleetScheduleOwner";

    public static string ScopeOf(string owner) => $"{IdPrefix}{owner}:";

    /// <summary>The id an owner's schedule is created under; an id already in the owner's scope is kept.</summary>
    public static string IdFor(string owner, string id) => IsInScope(id, owner) ? id : ScopeOf(owner) + id;

    public static bool IsInScope(string id, string owner) => id.StartsWith(ScopeOf(owner), StringComparison.Ordinal);

    /// <summary>Whether a create path other than the owner's must refuse this id. Matched without case.</summary>
    public static bool IsReserved(string id) => id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase);
}
