using System.Globalization;
using System.Text.RegularExpressions;

namespace Fleet.Shared;

/// <summary>Where one <see cref="HarnessExtra"/> line lands in the <see cref="HarnessPlan"/>.</summary>
public enum HarnessExtraTarget
{
    /// <summary>A Codex <c>config.toml</c> root key or root table key (<c>codex-root.toml</c>).</summary>
    CodexRoot,
    /// <summary>A Codex <c>thread/start</c> <c>config</c> entry.</summary>
    CodexThread,
    /// <summary>A Claude CLI flag that is added or set (<c>--flag</c> or <c>--flag value</c>).</summary>
    ClaudeFlag,
    /// <summary>A default Claude flag turned off (<c>!--flag</c>).</summary>
    ClaudeFlagRemoved,
    /// <summary>A Claude child environment entry (<c>NAME=value</c>).</summary>
    ClaudeEnv,
    /// <summary>A Gemini (<c>agy</c>) CLI flag (<c>--flag</c> or <c>--flag value</c>).</summary>
    GeminiFlag,
    /// <summary>A Gemini (<c>agy</c>) child environment entry (<c>NAME=value</c>).</summary>
    GeminiEnv,
}

/// <summary>
/// One accepted <c>harnessExtra</c> line. <see cref="Value"/> is a <c>string</c>, <c>bool</c>,
/// <c>int</c> or <c>long</c> for Codex keys, the flag value (or null for a bare switch) for CLI
/// flags, and the text after <c>=</c> for environment entries.
/// </summary>
public sealed record HarnessExtraLine(int Line, HarnessExtraTarget Target, string Name, object? Value);

/// <summary>
/// Why a <c>harnessExtra</c> value is refused. <see cref="Code"/> is
/// <see cref="HarnessExtra.UnsupportedProviderCode"/>, <see cref="HarnessExtra.TooLargeCode"/> or
/// <see cref="HarnessExtra.InvalidLineCode"/>; <see cref="Message"/> names the field, the line and
/// the reason.
/// </summary>
public sealed record HarnessExtraFault(string Code, int? Line, string Message);

/// <summary>The accepted lines, or the first fault (then no line applies).</summary>
public sealed record HarnessExtraParse(IReadOnlyList<HarnessExtraLine> Lines, HarnessExtraFault? Fault);

/// <summary>
/// Per-agent extra harness parameters (<c>harnessExtra</c>): arbitrary pass-through settings for
/// Claude, Codex, and Gemini without an allowlist or forbidden-key list.
/// </summary>
/// <remarks>
/// <para>
/// Blank lines and <c>#</c> comment lines are ignored.
/// </para>
/// <list type="bullet">
/// <item><b>Codex:</b> <c>key = value</c> (or <c>section.key = value</c>). Booleans (<c>true</c>/<c>false</c>),
/// integers, quoted strings, and bare strings are accepted. Root <c>config.toml</c> keys merge into
/// <c>codex-root.toml</c>; all other keys are passed in <c>thread/start</c> and <c>thread/resume</c>
/// <c>config</c>.</item>
/// <item><b>Claude:</b> <c>--flag [value]</c>, <c>--flag=value</c>, <c>!--flag</c> (removes a default flag),
/// or <c>NAME=value</c> (child env var).</item>
/// <item><b>Gemini:</b> <c>--flag [value]</c>, <c>--flag=value</c>, or <c>NAME=value</c> (child env var).</item>
/// </list>
/// </remarks>
public static partial class HarnessExtra
{
    public const int MaxChars = 4_096;
    public const int MaxLines = 50;

    public const string UnsupportedProviderCode = "unsupported_provider";
    public const string TooLargeCode = "too_large";
    public const string InvalidLineCode = "invalid_line";

    public const string ToolsFlag = "--tools";
    public const string DisallowedToolsFlag = "--disallowedTools";
    public const string DisableSlashCommandsFlag = "--disable-slash-commands";
    public const string ExcludeDynamicSectionsFlag = "--exclude-dynamic-system-prompt-sections";
    public const string StrictMcpConfigFlag = "--strict-mcp-config";
    public const string MaxMcpOutputTokensEnv = "MAX_MCP_OUTPUT_TOKENS";
    public const string NonessentialTrafficEnv = "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC";

    private static readonly HashSet<string> CodexRootKeys = new(StringComparer.Ordinal)
    {
        "check_for_update_on_startup",
        "analytics.enabled",
        "history.persistence",
    };

    /// <summary>The providers the field applies to: claude, codex, and gemini.</summary>
    public static bool IsSupportedProvider(string? provider) =>
        AgentProviders.Normalize(provider) is AgentProviders.Claude or AgentProviders.Codex or AgentProviders.Gemini;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*$")]
    private static partial Regex CodexKeyPattern();

    [GeneratedRegex(@"^-{1,2}[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex CliFlagPattern();

    /// <summary>
    /// Parses <paramref name="text"/> for an agent with <paramref name="provider"/>. <c>null</c> or
    /// <c>""</c> is no extra. Blank lines and lines starting with <c>#</c> are ignored.
    /// </summary>
    public static HarnessExtraParse Parse(string? text, string? provider, bool local = false)
    {
        _ = local;
        if (string.IsNullOrEmpty(text))
            return new([], null);

        var normalized = AgentProviders.Normalize(provider);
        if (!IsSupportedProvider(normalized))
            return Refuse(UnsupportedProviderCode, null,
                $"{UnsupportedProviderCode}: harnessExtra applies to claude, codex, and gemini agents, not "
                + $"'{normalized}'; clear it (send an empty string).");

        if (text.Contains('\0'))
            return Refuse(InvalidLineCode, null, "harnessExtra must not contain NUL bytes.");

        if (text.Length > MaxChars)
            return Refuse(TooLargeCode, null,
                $"harnessExtra is {text.Length} characters; the limit is {MaxChars}.");

        var lines = text.Split('\n');
        var lineCount = text.EndsWith('\n') ? lines.Length - 1 : lines.Length;
        if (lineCount > MaxLines)
            return Refuse(TooLargeCode, null,
                $"harnessExtra has {lineCount} lines; the limit is {MaxLines}.");

        var accepted = new List<HarnessExtraLine>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < lineCount; i++)
        {
            var number = i + 1;
            var line = lines[i].TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var (parsed, reason) = normalized switch
            {
                AgentProviders.Codex => ReadCodexLine(number, line),
                AgentProviders.Claude => ReadCliOrEnvLine(number, line, allowRemove: true,
                    HarnessExtraTarget.ClaudeFlag, HarnessExtraTarget.ClaudeEnv),
                AgentProviders.Gemini => ReadCliOrEnvLine(number, line, allowRemove: false,
                    HarnessExtraTarget.GeminiFlag, HarnessExtraTarget.GeminiEnv),
                _ => (null, $"unsupported provider '{normalized}'."),
            };

            if (parsed is null)
                return Refuse(InvalidLineCode, number, $"harnessExtra line {number}: {reason}");

            if (seen.TryGetValue(parsed.Name, out var first))
                return Refuse(InvalidLineCode, number,
                    $"harnessExtra line {number}: '{parsed.Name}' is already set on line {first}.");
            seen[parsed.Name] = number;
            accepted.Add(parsed);
        }

        return new(accepted, null);
    }

    private static HarnessExtraParse Refuse(string code, int? line, string message) =>
        new([], new HarnessExtraFault(code, line, message));

    private static (HarnessExtraLine? Line, string? Reason) ReadCodexLine(int number, string line)
    {
        var eq = line.IndexOf('=');
        if (eq <= 0)
            return (null, "expected 'key = value' (e.g. model_verbosity = \"low\").");

        var name = line[..eq].Trim();
        var raw = line[(eq + 1)..].Trim();
        if (!CodexKeyPattern().IsMatch(name))
            return (null, $"'{name}' is not a valid Codex key name (use letters, digits, '_', '-', and '.' for sections).");

        if (raw.Length == 0)
            return (null, $"'{name}' requires a value after '='.");

        var (value, fault) = ReadCodexScalar(raw);
        if (value is null)
            return (null, $"'{name}' {fault}.");

        var target = CodexRootKeys.Contains(name) ? HarnessExtraTarget.CodexRoot : HarnessExtraTarget.CodexThread;
        return (new HarnessExtraLine(number, target, name, value), null);
    }

    private static (HarnessExtraLine? Line, string? Reason) ReadCliOrEnvLine(
        int number, string line, bool allowRemove, HarnessExtraTarget flagTarget, HarnessExtraTarget envTarget)
    {
        if (allowRemove && line.StartsWith('!'))
        {
            var flag = line[1..].Trim();
            return CliFlagPattern().IsMatch(flag)
                ? (new HarnessExtraLine(number, HarnessExtraTarget.ClaudeFlagRemoved, flag, null), null)
                : (null, $"'!{flag}' is not a valid CLI flag name.");
        }

        if (line.StartsWith('-'))
        {
            string flag;
            string? value;

            var wsIdx = IndexOfWhitespace(line);
            var eqIdx = line.IndexOf('=');
            if (eqIdx > 0 && (wsIdx < 0 || eqIdx < wsIdx))
            {
                flag = line[..eqIdx].Trim();
                var rawVal = line[(eqIdx + 1)..].Trim();
                var (unquoted, fault) = UnquoteCliValue(rawVal);
                if (fault is not null)
                    return (null, $"'{flag}' {fault}.");
                value = unquoted;
            }
            else if (wsIdx > 0)
            {
                flag = line[..wsIdx].Trim();
                var rawVal = line[wsIdx..].Trim();
                var (unquoted, fault) = UnquoteCliValue(rawVal);
                if (fault is not null)
                    return (null, $"'{flag}' {fault}.");
                value = unquoted;
            }
            else
            {
                flag = line;
                value = null;
            }

            if (!CliFlagPattern().IsMatch(flag))
                return (null, $"'{flag}' is not a valid CLI flag.");

            return (new HarnessExtraLine(number, flagTarget, flag, value), null);
        }

        var eq = line.IndexOf('=');
        if (eq <= 0)
            return (null, allowRemove
                ? "expected '--flag [value]', '!--flag', or 'NAME=value'."
                : "expected '--flag [value]' or 'NAME=value'.");

        var name = line[..eq].Trim();
        var raw = line[(eq + 1)..].Trim();
        if (!EnvNamePattern().IsMatch(name))
            return (null, $"'{name}' is not a valid environment variable name.");

        var (envVal, envFault) = UnquoteCliValue(raw);
        if (envFault is not null)
            return (null, $"'{name}' {envFault}.");

        return (new HarnessExtraLine(number, envTarget, name, envVal ?? ""), null);
    }

    private static int IndexOfWhitespace(string s)
    {
        for (var i = 0; i < s.Length; i++)
            if (char.IsWhiteSpace(s[i])) return i;
        return -1;
    }

    private static (string? Value, string? Fault) UnquoteCliValue(string raw)
    {
        if (raw.Length == 0)
            return ("", null);

        if (raw[0] == '"')
        {
            if (raw.Length < 2 || raw[^1] != '"')
                return (null, "has an unterminated double-quoted value");
            return (UnescapeDoubleQuoted(raw[1..^1]), null);
        }

        if (raw[0] == '\'')
        {
            if (raw.Length < 2 || raw[^1] != '\'')
                return (null, "has an unterminated single-quoted value");
            return (raw[1..^1], null);
        }

        return (raw, null);
    }

    private static (object? Value, string? Fault) ReadCodexScalar(string raw)
    {
        if (raw == "true") return (true, null);
        if (raw == "false") return (false, null);

        if (raw[0] == '"')
        {
            if (raw.Length < 2 || raw[^1] != '"')
                return (null, "has an unterminated double-quoted string");
            return (UnescapeDoubleQuoted(raw[1..^1]), null);
        }

        if (raw[0] == '\'')
        {
            if (raw.Length < 2 || raw[^1] != '\'')
                return (null, "has an unterminated single-quoted string");
            return (raw[1..^1], null);
        }

        if (int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var intVal))
            return (intVal, null);

        if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var longVal))
            return (longVal, null);

        return (raw, null);
    }

    private static string UnescapeDoubleQuoted(string inner) =>
        inner.Replace("\\\"", "\"").Replace("\\\\", "\\");
}
