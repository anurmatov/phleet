using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fleet.Shared;

/// <summary>What <see cref="HarnessDefaults.Build"/> reads. Mode is derived by the caller, never stored.</summary>
/// <remarks>
/// <see cref="Local"/>: the agent has a local server URL (Codex local provider, or
/// <see cref="ClaudeLocalModel.IsEnabled"/>). A hosted Codex provider is cloud.
/// <see cref="LocalBaseUrl"/>, <see cref="Model"/> and <see cref="Effort"/> are read only for a Claude
/// agent in local mode, where they form today's local-model environment.
/// </remarks>
public sealed record HarnessInput
{
    public required string? Provider { get; init; }
    public required bool Local { get; init; }
    public int? ContextWindow { get; init; }
    public IReadOnlyList<string> AllowedTools { get; init; } = [];
    public string? HarnessExtra { get; init; }
    public string? LocalBaseUrl { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
}

/// <summary>One Codex setting: a dotted key and a <c>string</c>, <c>bool</c>, <c>int</c> or <c>long</c> value.</summary>
public sealed record HarnessSetting(string Name, object Value, bool IsOverride = false);

/// <summary>
/// The effective harness settings for one agent (#460 Part 3a).
/// </summary>
public sealed record HarnessPlan(
    string Provider,
    string Mode,
    string? CodexRootToml,
    IReadOnlyList<HarnessSetting>? CodexThreadConfig,
    IReadOnlyList<string>? ClaudeArgs,
    IReadOnlyList<KeyValuePair<string, string>>? ClaudeEnv,
    string ExtraState,
    string? ExtraReason,
    IReadOnlyList<string> Replaced,
    string PlanSha256)
{
    /// <summary>The line the agent prints once at startup, matching the effective-settings view.</summary>
    public string StartupLine => $"harness: mode={Mode} plan={PlanSha256} extra={ExtraState}";

    /// <summary>
    /// The model id a Codex agent's family alias (<c>sol</c>, <c>terra</c>, <c>luna</c>) resolves to, or
    /// null when its model is not an alias (a dated id, a local or a hosted model is sent as stored).
    /// Part of <see cref="PlanSha256"/>: a new mapping is a different plan.
    /// </summary>
    public string? CodexModel { get; init; }

    /// <summary>Extra CLI arguments appended to <c>agy acp</c> for Gemini agents.</summary>
    public IReadOnlyList<string>? GeminiArgs { get; init; }

    /// <summary>Extra environment variables applied to the <c>agy</c> child process for Gemini agents.</summary>
    public IReadOnlyList<KeyValuePair<string, string>>? GeminiEnv { get; init; }

    /// <summary>
    /// Warnings about accepted extra lines the operator should notice. Shown in the view and logged
    /// by provisioning and the agent; not part of <see cref="PlanSha256"/>.
    /// </summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// The one place harness settings are computed (#460): opinionated Codex and Claude Code defaults per
/// local/cloud mode, plus pass-through <c>harnessExtra</c> parameters for Claude, Codex, and Gemini.
/// </summary>
public static class HarnessDefaults
{
    public const string ModeCloud = "cloud";
    public const string ModeLocal = "local";
    public const string ExtraNone = "none";
    public const string ExtraApplied = "applied";
    public const string ExtraIgnored = "ignored";

    /// <summary>The generated file, under the agent's <c>.generated/</c> directory.</summary>
    public const string CodexRootTomlFileName = "codex-root.toml";

    /// <summary>
    /// Where provisioning mounts <see cref="CodexRootTomlFileName"/> (read-only, Codex agents only) and
    /// where <c>entrypoint.sh</c> reads it. One path for both sides.
    /// </summary>
    public const string CodexRootTomlContainerPath = "/app/codex-root.toml";

    /// <summary>Env values shown as <see cref="MaskedValue"/> in the view and never logged.</summary>
    public static IReadOnlyList<string> MaskedEnvNames { get; } = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"];
    public const string MaskedValue = "***";

    /// <summary>Built-in tools <c>--tools</c> always keeps when narrowing via <c>--tools</c>.</summary>
    public static IReadOnlyList<string> KeptTools { get; } =
        ["Agent", "Task", "ToolSearch", "Skill", "TodoWrite", "TaskStop", "SendMessage"];

    /// <summary>The agent's own <c>AllowedTools</c> default (<c>AgentOptions</c>).</summary>
    public static IReadOnlyList<string> AgentDefaultAllowedTools { get; } = ["Read", "Write", "Edit", "Bash", "Glob", "Grep"];

    /// <summary>Codex cloud family aliases → the model id they run.</summary>
    public static IReadOnlyDictionary<string, string> CodexModelAliases { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sol"] = "gpt-6.2-sol",
            ["terra"] = "gpt-5.6-terra",
            ["luna"] = "gpt-6-luna",
        };

    /// <summary>The id a Codex alias resolves to, or null when <paramref name="model"/> is not an alias.</summary>
    public static string? ResolveCodexAlias(string? model) =>
        model is not null && CodexModelAliases.TryGetValue(model, out var id) ? id : null;

    /// <summary>Kept as well in cloud mode only.</summary>
    public static IReadOnlyList<string> CloudKeptTools { get; } = ["WebFetch", "WebSearch"];

    /// <summary><c>tool_output_token_limit</c> and <c>MAX_MCP_OUTPUT_TOKENS</c> in local mode, or null
    /// when the context window is unset.</summary>
    public static int? OutputTokenLimit(int? contextWindow) =>
        contextWindow is int window ? Math.Clamp(window / 16, 4_000, 25_000) : null;

    /// <summary>The value the view shows for <paramref name="name"/>.</summary>
    public static string DisplayValue(string name, string value) =>
        MaskedEnvNames.Contains(name, StringComparer.Ordinal) ? MaskedValue : value;

    /// <summary>The base names of the built-in tools an <c>AllowedTools</c> list names.</summary>
    public static IReadOnlyList<string> AllowedBuiltInTools(IEnumerable<string> allowedTools) =>
        allowedTools
            .Where(t => !t.StartsWith("mcp__", StringComparison.Ordinal))
            .Select(t => (t.IndexOf('(') is var paren and >= 0 ? t[..paren] : t).Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Computes the plan. Throws for an unknown provider.</summary>
    public static HarnessPlan Build(HarnessInput input)
    {
        var provider = AgentProviders.Normalize(input.Provider);
        if (!HarnessExtra.IsSupportedProvider(provider))
            throw new ArgumentException($"Harness defaults apply to claude, codex, and gemini, not '{provider}'.", nameof(input));

        var local = provider != AgentProviders.Gemini && input.Local;
        var limit = local ? OutputTokenLimit(input.ContextWindow) : null;

        var parse = HarnessExtra.Parse(input.HarnessExtra, provider, local);
        var extras = parse.Fault is null ? parse.Lines : [];
        var state = parse.Fault is not null ? ExtraIgnored : extras.Count == 0 ? ExtraNone : ExtraApplied;
        var replaced = new List<string>();
        var notes = new List<string>();

        string? rootToml = null;
        string? codexModel = null;
        List<HarnessSetting>? thread = null;
        List<string>? args = null;
        List<KeyValuePair<string, string>>? env = null;
        List<string>? geminiArgs = null;
        List<KeyValuePair<string, string>>? geminiEnv = null;

        if (provider == AgentProviders.Codex)
        {
            codexModel = local ? null : ResolveCodexAlias(input.Model);
            var root = new List<HarnessSetting>
            {
                new("check_for_update_on_startup", false),
                new("analytics.enabled", false),
                new("history.persistence", "none"),
            };
            thread = [];
            if (local)
            {
                thread.Add(new("web_search", "disabled"));
                thread.Add(new("features.view_image", false));
                thread.Add(new("model_reasoning_summary", "none"));
                if (limit is int tokens) thread.Add(new("tool_output_token_limit", tokens));
            }
            thread.Add(new("features.apps", false));
            thread.Add(new("features.remote_plugin", false));
            thread.Add(new("features.skill_mcp_dependency_install", false));

            foreach (var extra in extras)
                Merge(extra.Target == HarnessExtraTarget.CodexRoot ? root : thread,
                    new HarnessSetting(extra.Name, extra.Value!, IsOverride: true), replaced);

            rootToml = RenderToml(root);
        }
        else if (provider == AgentProviders.Claude)
        {
            List<string>? tools = null;
            string? disallowedTools = local ? "WebSearch" : null;
            int? disableSlashCommandsLine = null;
            var excludeDynamic = true;
            var strictMcp = true;
            var extraFlags = new List<(string Flag, string? Value)>();

            env = [];
            if (local)
                env.AddRange(ClaudeLocalModel.BuildEnvironment(
                    ClaudeLocalModel.CanonicalizeBaseUrl(input.LocalBaseUrl ?? ""), input.Model ?? "", input.Effort));
            env.Add(new(HarnessExtra.NonessentialTrafficEnv, "1"));
            if (limit is int tokens)
                env.Add(new(HarnessExtra.MaxMcpOutputTokensEnv, tokens.ToString(CultureInfo.InvariantCulture)));

            foreach (var extra in extras)
            {
                switch (extra.Target)
                {
                    case HarnessExtraTarget.ClaudeFlag when extra.Name == HarnessExtra.ToolsFlag:
                        if (!string.IsNullOrWhiteSpace(extra.Value as string))
                        {
                            tools = [.. KeptTools, .. local ? [] : CloudKeptTools];
                            foreach (var name in AllowedBuiltInTools(input.AllowedTools)
                                .Concat(((string)extra.Value!).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
                                if (!tools.Contains(name, StringComparer.Ordinal)) tools.Add(name);
                            notes.Add($"harnessExtra line {extra.Line}: '{HarnessExtra.ToolsFlag}' narrows this agent's "
                                + "built-in tools to the kept set, its AllowedTools built-ins and the listed names; "
                                + "every other built-in is removed.");
                        }
                        break;
                    case HarnessExtraTarget.ClaudeFlag when extra.Name == HarnessExtra.DisallowedToolsFlag:
                        if (disallowedTools is not null) replaced.Add(HarnessExtra.DisallowedToolsFlag);
                        disallowedTools = extra.Value as string ?? "WebSearch";
                        break;
                    case HarnessExtraTarget.ClaudeFlag when extra.Name == HarnessExtra.DisableSlashCommandsFlag:
                        disableSlashCommandsLine = extra.Line;
                        break;
                    case HarnessExtraTarget.ClaudeFlag when extra.Name == HarnessExtra.ExcludeDynamicSectionsFlag:
                        excludeDynamic = true;
                        break;
                    case HarnessExtraTarget.ClaudeFlag when extra.Name == HarnessExtra.StrictMcpConfigFlag:
                        strictMcp = true;
                        break;
                    case HarnessExtraTarget.ClaudeFlag:
                        extraFlags.Add((extra.Name, extra.Value as string));
                        replaced.Add(extra.Name);
                        break;
                    case HarnessExtraTarget.ClaudeFlagRemoved:
                        switch (extra.Name)
                        {
                            case HarnessExtra.ExcludeDynamicSectionsFlag:
                                excludeDynamic = false;
                                replaced.Add(HarnessExtra.ExcludeDynamicSectionsFlag);
                                break;
                            case HarnessExtra.StrictMcpConfigFlag:
                                strictMcp = false;
                                replaced.Add(HarnessExtra.StrictMcpConfigFlag);
                                break;
                            case HarnessExtra.DisallowedToolsFlag:
                                disallowedTools = null;
                                replaced.Add(HarnessExtra.DisallowedToolsFlag);
                                break;
                            default:
                                replaced.Add(extra.Name);
                                break;
                        }
                        break;
                    case HarnessExtraTarget.ClaudeEnv:
                        MergeEnv(env, extra.Name, (string)extra.Value!, replaced);
                        break;
                }
            }

            if (disableSlashCommandsLine is int slashLine && (tools is null || tools.Contains("Workflow", StringComparer.Ordinal)))
                notes.Add($"harnessExtra line {slashLine}: '{HarnessExtra.DisableSlashCommandsFlag}' with the Workflow "
                    + "tool kept: Claude Code expands the Workflow description from about 5.5 KB to about 22.9 KB "
                    + $"when skills are disabled; add a '{HarnessExtra.ToolsFlag}' line that leaves out Workflow.");

            args = [];
            if (tools is not null) args.AddRange([HarnessExtra.ToolsFlag, string.Join(',', tools)]);
            if (disallowedTools is not null) args.AddRange([HarnessExtra.DisallowedToolsFlag, disallowedTools]);
            if (disableSlashCommandsLine is not null) args.Add(HarnessExtra.DisableSlashCommandsFlag);
            if (excludeDynamic) args.Add(HarnessExtra.ExcludeDynamicSectionsFlag);
            if (strictMcp) args.Add(HarnessExtra.StrictMcpConfigFlag);
            foreach (var (flag, value) in extraFlags)
            {
                args.Add(flag);
                if (value is not null) args.Add(value);
            }
        }
        else // Gemini
        {
            geminiArgs = [];
            geminiEnv = [];
            foreach (var extra in extras)
            {
                switch (extra.Target)
                {
                    case HarnessExtraTarget.GeminiFlag:
                        geminiArgs.Add(extra.Name);
                        if (extra.Value is string v) geminiArgs.Add(v);
                        replaced.Add(extra.Name);
                        break;
                    case HarnessExtraTarget.GeminiEnv:
                        MergeEnv(geminiEnv, extra.Name, (string)extra.Value!, replaced);
                        break;
                }
            }
        }

        var mode = local ? ModeLocal : ModeCloud;
        var sha = Sha256(provider, mode, rootToml, thread, args, env, geminiArgs, geminiEnv, state, codexModel);
        return new HarnessPlan(provider, mode, rootToml, thread, args, env, state,
            parse.Fault?.Message, replaced, sha)
        {
            Notes = notes,
            CodexModel = codexModel,
            GeminiArgs = geminiArgs,
            GeminiEnv = geminiEnv,
        };
    }

    private static void MergeEnv(List<KeyValuePair<string, string>> env, string name, string value, List<string> replaced)
    {
        var index = env.FindIndex(e => e.Key == name);
        if (index >= 0)
        {
            env[index] = new(name, value);
            replaced.Add(name);
        }
        else
        {
            env.Add(new(name, value));
        }
    }

    private static void Merge(List<HarnessSetting> settings, HarnessSetting extra, List<string> replaced)
    {
        var index = settings.FindIndex(s => s.Name == extra.Name);
        if (index < 0)
        {
            settings.Add(extra);
            return;
        }
        settings[index] = extra;
        replaced.Add(extra.Name);
    }

    /// <summary>
    /// Root keys first, then one table per dotted prefix in first-seen order. A root key written
    /// after a table header would belong to that table, so the order is load-bearing.
    /// </summary>
    internal static string RenderToml(IReadOnlyList<HarnessSetting> settings)
    {
        var sb = new StringBuilder();
        foreach (var s in settings.Where(s => !s.Name.Contains('.')))
            sb.Append(s.Name).Append(" = ").Append(TomlValue(s.Value)).Append('\n');

        foreach (var table in settings.Where(s => s.Name.Contains('.')).GroupBy(s => s.Name[..s.Name.IndexOf('.')]))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append('[').Append(table.Key).Append("]\n");
            foreach (var s in table)
                sb.Append(s.Name[(table.Key.Length + 1)..]).Append(" = ").Append(TomlValue(s.Value)).Append('\n');
        }
        return sb.ToString();
    }

    private static string TomlValue(object value) => value switch
    {
        bool b => b ? "true" : "false",
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        _ => throw new ArgumentException($"Unsupported TOML value type {value.GetType().Name}."),
    };

    private static string Sha256(string provider, string mode, string? rootToml, IReadOnlyList<HarnessSetting>? thread,
        IReadOnlyList<string>? args, IReadOnlyList<KeyValuePair<string, string>>? env,
        IReadOnlyList<string>? geminiArgs, IReadOnlyList<KeyValuePair<string, string>>? geminiEnv,
        string extraState, string? codexModel)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteString("provider", provider);
            w.WriteString("mode", mode);
            w.WriteString("codexRootToml", rootToml);
            w.WritePropertyName("codexThreadConfig");
            if (thread is null) w.WriteNullValue();
            else
            {
                w.WriteStartArray();
                foreach (var s in thread)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(s.Name);
                    WriteScalar(w, s.Value);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
            }
            w.WritePropertyName("claudeArgs");
            if (args is null) w.WriteNullValue();
            else
            {
                w.WriteStartArray();
                foreach (var a in args) w.WriteStringValue(a);
                w.WriteEndArray();
            }
            w.WritePropertyName("claudeEnv");
            if (env is null) w.WriteNullValue();
            else
            {
                w.WriteStartArray();
                foreach (var e in env)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(e.Key);
                    w.WriteStringValue(e.Value);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
            }
            if (geminiArgs is not null)
            {
                w.WritePropertyName("geminiArgs");
                w.WriteStartArray();
                foreach (var a in geminiArgs) w.WriteStringValue(a);
                w.WriteEndArray();
            }
            if (geminiEnv is not null)
            {
                w.WritePropertyName("geminiEnv");
                w.WriteStartArray();
                foreach (var e in geminiEnv)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(e.Key);
                    w.WriteStringValue(e.Value);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
            }
            w.WriteString("extraState", extraState);
            if (codexModel is not null) w.WriteString("codexModel", codexModel);
            w.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    /// <summary>Writes a <see cref="HarnessSetting.Value"/> as a JSON scalar.</summary>
    public static void WriteScalar(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case bool b: writer.WriteBooleanValue(b); break;
            case int i: writer.WriteNumberValue(i); break;
            case long l: writer.WriteNumberValue(l); break;
            case string s: writer.WriteStringValue(s); break;
            default: throw new ArgumentException($"Unsupported setting value type {value.GetType().Name}.");
        }
    }
}
