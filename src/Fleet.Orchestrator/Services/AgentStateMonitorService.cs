namespace Fleet.Orchestrator.Services;

/// <summary>
/// Background service that periodically scans all registered agents and pushes
/// state-change WebSocket events when an agent transitions to Stale or Dead.
/// Also refreshes container start times from the agent runtime every 60 seconds.
/// </summary>
public sealed class AgentStateMonitorService : BackgroundService
{
    private static readonly TimeSpan CheckInterval        = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ContainerRefreshInterval = TimeSpan.FromSeconds(60);

    private readonly AgentRegistry _registry;
    private readonly IAgentRuntime _runtime;
    private readonly ILogger<AgentStateMonitorService> _logger;

    private DateTimeOffset _lastContainerRefresh = DateTimeOffset.MinValue;

    /// <summary>Time between checks. Shortened in tests.</summary>
    internal TimeSpan Interval { get; init; } = CheckInterval;

    /// <summary>One check. Replaced in tests; null means <see cref="CheckOnceAsync"/>.</summary>
    internal Func<CancellationToken, Task>? Check { get; init; }

    public AgentStateMonitorService(AgentRegistry registry, IAgentRuntime runtime, ILogger<AgentStateMonitorService> logger)
    {
        _registry = registry;
        _runtime  = runtime;
        _logger   = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AgentStateMonitorService started (check interval: {Interval}s)", CheckInterval.TotalSeconds);

        var check = Check ?? CheckOnceAsync;

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(Interval, stoppingToken);

            try
            {
                await check(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // An exception that leaves ExecuteAsync stops the host, and with it the whole
                // orchestrator. One bad check is not worth that: say so and check again.
                _logger.LogError(ex, "Agent state check failed; the next one runs in {Interval}s", Interval.TotalSeconds);
            }
        }
    }

    internal async Task CheckOnceAsync(CancellationToken stoppingToken)
    {
        foreach (var agent in _registry.GetAll())
        {
            var effective = agent.EffectiveStatus;

            if (effective is "stale" or "dead")
            {
                _logger.LogDebug("Agent {Agent} is {Status} (last seen {LastSeen:s}Z)", agent.AgentName, effective, agent.LastSeen);
                _registry.BroadcastStateIfChanged(agent);
            }
        }

        // Refresh container start times periodically
        if (DateTimeOffset.UtcNow - _lastContainerRefresh >= ContainerRefreshInterval)
        {
            _lastContainerRefresh = DateTimeOffset.UtcNow;
            await RefreshContainerStartTimesAsync(stoppingToken);
        }
    }

    private async Task RefreshContainerStartTimesAsync(CancellationToken ct)
    {
        foreach (var agent in _registry.GetAll())
        {
            if (string.IsNullOrEmpty(agent.ContainerName)) continue;
            try
            {
                var startedAt = await _runtime.GetStartedAtAsync(agent.ContainerName);
                _registry.UpdateContainerStartedAt(agent.AgentName, startedAt);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to refresh container start time for {Agent}", agent.AgentName);
            }
            if (ct.IsCancellationRequested) break;
        }
    }
}
