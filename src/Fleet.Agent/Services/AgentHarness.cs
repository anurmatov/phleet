using System.Globalization;
using Fleet.Agent.Configuration;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// The harness plan this agent starts with (#460): <see cref="HarnessDefaults.Build"/> over the
/// agent's own generated config, computed once. <see cref="ClaudeExecutor"/> and
/// <see cref="CodexExecutor"/> apply it, and <see cref="OrchestratorHeartbeatService"/> reports its
/// sha so the effective-settings view can flag a pending reprovision.
/// </summary>
/// <remarks>
/// <para>
/// Gemini without native tuning keeps its existing behavior and reports no plan SHA.
/// </para>
/// <para>
/// The input mirrors the orchestrator's <c>HarnessInputFor</c>: the same mode rule, the context window
/// only in local mode, the <c>AllowedTools</c> the agent actually holds. A Claude local agent's window
/// arrives as <see cref="ContextWindow.EnvVar"/> in the container env, not in <c>appsettings.json</c>.
/// </para>
/// </remarks>
public sealed class AgentHarness
{
    private readonly HarnessInput? _input;
    private readonly ILogger _logger;
    private int _fellBack;

    public AgentHarness(IOptions<AgentOptions> options, ILogger<AgentHarness> logger)
        : this(options.Value, Environment.GetEnvironmentVariable, logger)
    {
    }

    internal AgentHarness(AgentOptions options, Func<string, string?> readEnv, ILogger logger)
    {
        _logger = logger;
        _input = InputFor(options, readEnv);
        if (_input is null || (_input.Provider == AgentProviders.Gemini && !HarnessExtra.IsNative(_input.HarnessExtra)))
            return;

        Plan = HarnessDefaults.Build(_input);
        // Preserve legacy fallback. InputFor refuses malformed native fragments before building the plan.
        if (Plan.ExtraState == HarnessDefaults.ExtraIgnored)
            logger.LogWarning("harnessExtra ignored, mode defaults apply: {Reason}", Plan.ExtraReason);
        foreach (var note in Plan.Notes)
            logger.LogWarning("{Note}", note);
        logger.LogInformation("{StartupLine}", Plan.StartupLine);
    }

    /// <summary>The plan the executor starts with, or null for a provider without harness defaults.</summary>
    public HarnessPlan? Plan { get; private set; }

    /// <summary>
    /// Claude only (#460 Part 3b, failure at start): the CLI exited before <c>system/init</c> while
    /// extras were applied. Switches once to the mode defaults without the extra, logs one error
    /// naming <c>harnessExtra</c>, and returns true. False when no extra is applied or it already
    /// happened. The started sha changes with it, so the view shows the agent as pending.
    /// </summary>
    public bool FallBackWithoutExtras()
    {
        if (_input is null || Plan?.Native != false || Plan.ExtraState != HarnessDefaults.ExtraApplied
            || Interlocked.Exchange(ref _fellBack, 1) == 1)
            return false;

        Plan = HarnessDefaults.Build(_input with { HarnessExtra = null });
        _logger.LogError(
            "harnessExtra: claude exited before system/init with the extra applied; restarting once "
            + "without it on the mode defaults (plan={PlanSha256}). Fix or clear harnessExtra and reprovision.",
            Plan.PlanSha256);
        return true;
    }

    /// <summary>
    /// The <see cref="HarnessDefaults.Build"/> input for this agent's config, or null for an unknown provider.
    /// </summary>
    public static HarnessInput? InputFor(AgentOptions options, Func<string, string?> readEnv)
    {
        if (!HarnessExtra.IsSupportedProvider(options.Provider))
            return null;

        var provider = AgentProviders.Normalize(options.Provider);
        var claude = provider == AgentProviders.Claude;
        var extra = HarnessExtra.IsNative(options.HarnessExtra) ? null : options.HarnessExtra;
        var state = readEnv(HarnessExtra.NativePlanStateEnv);
        if (state is null)
            throw new InvalidOperationException($"native_harness_plan_state_missing: {HarnessExtra.NativePlanStateEnv}");

        var native = readEnv(HarnessExtra.NativeOverridesEnv);
        if (state != HarnessExtra.NativePlanNone || native is not null)
        {
            if (!HarnessExtra.IsNative(native)
                || !string.Equals(state, HarnessExtra.NativePlanState(provider, native), StringComparison.Ordinal)
                || HarnessExtra.Parse(native, provider, false).Fault is not null)
                throw new InvalidOperationException("native_harness_plan_invalid: provisioned state or overrides are invalid.");
            extra = native;
        }

        // Claude: ClaudeLocalModel.IsEnabled, the executor's own switch. Codex: the orchestrator writes
        // Agent:CodexOssBaseUrl only in local mode; a legacy Env Ref agent is cloud on both sides.
        var local = claude
            ? ClaudeLocalModel.IsEnabled(options.Provider, options.AnthropicBaseUrl)
            : provider == AgentProviders.Codex && !string.IsNullOrEmpty(options.CodexOssBaseUrl);
        int? window = !local ? null
            : claude ? ParseWindow(readEnv(ContextWindow.EnvVar))
            : options.ContextWindow;

        return new HarnessInput
        {
            Provider = options.Provider,
            Local = local,
            ContextWindow = window,
            AllowedTools = options.AllowedTools,
            HarnessExtra = extra,
            LocalBaseUrl = local && claude ? options.AnthropicBaseUrl : null,
            Model = options.Model,
            Effort = options.Effort,
        };
    }

    private static int? ParseWindow(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) ? tokens : null;
}
