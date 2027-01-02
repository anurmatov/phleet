namespace Fleet.Orchestrator.Services;

/// <summary>
/// The one place that says what runs the agents: <c>AgentRuntime:Backend</c> is <c>docker</c>, the
/// default and so far the only one. Everything that acts on an agent is given an
/// <see cref="IAgentRuntime"/>.
/// </summary>
public static class AgentRuntimeRegistration
{
    private const string BackendKey = "AgentRuntime:Backend";
    private const string Docker = "docker";

    /// <summary>Compose hands an unset variable over as an empty string: that is the default too.</summary>
    private static string Backend(IConfiguration configuration) =>
        configuration[BackendKey]?.Trim().ToLowerInvariant() is { Length: > 0 } given ? given : Docker;

    /// <summary>What makes the runtime setting unusable, or null. It names the setting, never its value.</summary>
    public static string? DescribeFault(IConfiguration configuration) =>
        Backend(configuration) == Docker ? null : $"{BackendKey} is not {Docker}.";

    /// <summary>
    /// Registers the runtime. Ask <see cref="DescribeFault"/> first: a setting it finds unusable throws
    /// here, so an unknown runtime is never taken for the default.
    /// </summary>
    public static IServiceCollection AddAgentRuntime(this IServiceCollection services, IConfiguration configuration)
    {
        if (DescribeFault(configuration) is { } fault) throw new InvalidOperationException(fault);

        return services.AddSingleton<IAgentRuntime, DockerAgentRuntime>();
    }
}
