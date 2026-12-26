using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// Builds a short, secret-scrubbed preview of a non-chat tool invocation for the owner-only
/// activity feed (#893). Formatted purely in memory at tool-start time — no extra I/O, no LLM
/// calls, and never tool outputs.
/// </summary>
internal static class ActivityToolPreview
{
    internal const int MaxPreviewChars = 300;
    private const int MaxScrubInputChars = 2048;
    private const int MaxJsonParseChars = 65_536;
    private const int MaxRedactDepth = 16;

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] SensitiveKeyMarkers =
        ["secret", "token", "password", "passwd", "pwd", "apikey", "authorization", "credential", "cookie"];

    private static readonly Regex PrivateKeyRegex = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex UrlCredentialsRegex = new(
        @"(?<![A-Za-z0-9+.-])([a-zA-Z][a-zA-Z0-9+.-]*://)([^/\s@?#]+)(@)",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static readonly Regex AuthorizationHeaderRegex = new(
        @"(\bAuthorization\s*:\s*)(?:(Bearer|Basic|Token)\s+)?(?:""(?:\\.|[^""\\])*(?:""|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s;&|""'}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex AuthSchemeRegex = new(
        @"\b(Bearer|Basic)\s+(?!\[REDACTED\])[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex KeyValueSecretRegex = new(
        @"(\b(?:[A-Za-z0-9_.-]*(?:password|passwd|pwd|token|secret|credential|cookie|api[_-]?key)[A-Za-z0-9_.-]*|(?:[A-Za-z0-9_.-]*[_-])?key)(?:\\?[""'])?\s*[:=]\s*)(?!\[REDACTED\])(?:\\?""(?:\\.|[^""\\])*(?:\\?""|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s;&|""'}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex LongFlagSecretRegex = new(
        @"(--[A-Za-z0-9_-]*(?:password|passwd|pwd|token|secret|api[_-]?key|key)\s+)(?!\[REDACTED\])(?:""(?:\\.|[^""\\])*(?:""|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s;&|""']+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    // Basic auth credentials via `-u` / `--user` across adjacent quoted (raw or JSON-escaped)
    // and unquoted shell segments (e.g. `-u demo:"secret"`, `--user demo:'my secret'`).
    private static readonly Regex UserCredFlagRegex = new(
        """(?<=^|\s)(?:(["'])(-u|--user=)((?:\\.|(?!\1).)+)(?:\1|$)|(-u\s+|-u|--user(?:\s+|=))((?:\\"(?:\\\\\\"|\\(?!")|[^"\\])*(?:\\"|$)|"(?![,}\]]|$)(?:\\.|[^"\\])*(?:"|$)|'(?:\\.|[^'\\])*(?:'|$)|\\(?!")|[^\s;&|"'\\])+))""",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    // Attached short password flag such as `mysql -u root -psecret` or `mysql "-psecret"` (never space-separated `-p /dir`).
    private static readonly Regex ShortPasswordFlagRegex = new(
        @"(?<=^|\s)(?:([""'])(-p)(?!\[REDACTED\])(?![\s-]|\1)(?:\\.|(?!\1).)+(?:\1|$)|(-p)(?!\[REDACTED\])(?:""(?:\\.|[^""\\])*(?:""|$)|'(?:\\.|[^'\\])*(?:'|$)|(?![\s-])[^\s;&|""']+))",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Formats <c>&lt;tool&gt;: &lt;redacted-preview&gt;</c> bounded to <see cref="MaxPreviewChars"/>,
    /// or returns <paramref name="toolName"/> alone for private send/reaction tools or empty args.
    /// </summary>
    internal static (string Text, bool Truncated) Format(string toolName, string? toolArgs, string? attachmentDir = null)
    {
        if (IsPrivateSendCall(toolName, toolArgs) || string.IsNullOrWhiteSpace(toolArgs))
            return (toolName, false);

        if (toolName.Equals("call_mcp_tool", StringComparison.OrdinalIgnoreCase)
            && TryFormatMcpWrapper(toolArgs, attachmentDir, out var mcpResult))
            return mcpResult;

        var rawPreview = ExtractPreview(toolArgs);
        if (string.IsNullOrWhiteSpace(rawPreview) || rawPreview == "{}")
            return (toolName, false);

        var sanitized = SanitizeInline(rawPreview, attachmentDir);
        if (string.IsNullOrEmpty(sanitized) || sanitized == "{}")
            return (toolName, false);

        return Bound($"{toolName}: {sanitized}");
    }

    private static bool TryFormatMcpWrapper(string toolArgs, string? attachmentDir, out (string Text, bool Truncated) result)
    {
        result = default;
        var trimmed = toolArgs.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '{' || trimmed.Length > MaxJsonParseChars)
            return false;

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(trimmed) as JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }

        if (obj is null || TryGetStringIgnoreCase(obj, "ToolName") is not { } innerTool)
            return false;

        var server = TryGetStringIgnoreCase(obj, "ServerName");
        var rawPrefix = server is not null ? $"{server}/{innerTool}" : innerTool;
        var prefix = SanitizeInline(ScrubSecrets(rawPrefix), attachmentDir);
        if (string.IsNullOrEmpty(prefix))
            return false;

        string? rawPreview = null;
        if (TryGetPropertyIgnoreCase(obj, "Arguments", out var argsNode) && argsNode is not null)
        {
            rawPreview = argsNode switch
            {
                JsonObject argsObj => ExtractObjectPreview(argsObj),
                JsonValue argsVal when argsVal.TryGetValue<string>(out var argsStr) => ExtractPreview(argsStr),
                _ => RedactJsonNode(argsNode, 0)?.ToJsonString(CompactJson),
            };
        }

        var sanitized = string.IsNullOrWhiteSpace(rawPreview) || rawPreview == "{}"
            ? ""
            : SanitizeInline(rawPreview, attachmentDir);

        result = string.IsNullOrEmpty(sanitized) || sanitized == "{}"
            ? Bound(prefix)
            : Bound($"{prefix}: {sanitized}");
        return true;
    }

    private static string SanitizeInline(string text, string? attachmentDir) =>
        ProtocolSanitizer.Sanitize(text, attachmentDir)
            .ReplaceLineEndings(" ")
            .Replace('\t', ' ')
            .Trim();

    private static (string Text, bool Truncated) Bound(string combined)
    {
        if (combined.Length <= MaxPreviewChars)
            return (combined, false);

        var cut = TextTruncation.SafeCutIndex(combined, MaxPreviewChars);
        return (combined[..cut], true);
    }

    private static bool TryGetPropertyIgnoreCase(JsonObject obj, string name, out JsonNode? value)
    {
        foreach (var (key, node) in obj)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = node;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static string? TryGetStringIgnoreCase(JsonObject obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var node)
        && node is JsonValue val
        && val.TryGetValue<string>(out var s)
        && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

    internal static string ScrubSecrets(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var bounded = text.Length > MaxScrubInputChars
            ? text[..TextTruncation.SafeCutIndex(text, MaxScrubInputChars)]
            : text;

        try
        {
            var scrubbed = PrivateKeyRegex.Replace(bounded, "[REDACTED PRIVATE KEY]");
            scrubbed = UrlCredentialsRegex.Replace(scrubbed, "$1[REDACTED]$3");
            scrubbed = AuthorizationHeaderRegex.Replace(scrubbed, m =>
            {
                var scheme = m.Groups[2].Value;
                return string.IsNullOrEmpty(scheme)
                    ? $"{m.Groups[1].Value}[REDACTED]"
                    : $"{m.Groups[1].Value}{scheme} [REDACTED]";
            });
            scrubbed = AuthSchemeRegex.Replace(scrubbed, "$1 [REDACTED]");
            scrubbed = KeyValueSecretRegex.Replace(scrubbed, "$1[REDACTED]");
            scrubbed = LongFlagSecretRegex.Replace(scrubbed, "$1[REDACTED]");
            scrubbed = UserCredFlagRegex.Replace(scrubbed, m =>
            {
                if (m.Groups[1].Success)
                    return m.Groups[3].Value.Contains(':')
                        ? $"{m.Groups[1].Value}{m.Groups[2].Value}[REDACTED]{m.Groups[1].Value}"
                        : m.Value;
                return m.Groups[5].Value.Contains(':')
                    ? $"{m.Groups[4].Value}[REDACTED]"
                    : m.Value;
            });
            scrubbed = ShortPasswordFlagRegex.Replace(scrubbed, m => m.Groups[1].Success
                ? $"{m.Groups[1].Value}-p[REDACTED]{m.Groups[1].Value}"
                : "-p[REDACTED]");
            return scrubbed;
        }
        catch (RegexMatchTimeoutException)
        {
            return "[REDACTED]";
        }
    }

    private static bool IsPrivateSendCall(string toolName, string? toolArgs) =>
        SendToolLog.IsPrivateSendTool(toolName)
        || (IsWrappedToolName(toolName) && SendToolLog.IsPrivateSendTool(toolArgs));

    private static bool IsWrappedToolName(string toolName) =>
        toolName.Equals("call_mcp_tool", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("tool", StringComparison.OrdinalIgnoreCase);

    private static string ExtractPreview(string toolArgs)
    {
        var trimmed = toolArgs.Trim();
        if (trimmed.Length == 0 || trimmed == "{}")
            return "";

        if (trimmed[0] == '{' && trimmed.Length <= MaxJsonParseChars)
        {
            try
            {
                if (JsonNode.Parse(trimmed) is JsonObject obj)
                    return ExtractObjectPreview(obj);
            }
            catch (JsonException)
            {
                // Fall through to raw text scrubbing (e.g. truncated JSON or shell text starting with '{').
            }
        }

        return ScrubSecrets(trimmed);
    }

    private static string ExtractObjectPreview(JsonObject obj)
    {
        if (obj.Count == 0)
            return "";

        if (TryGetString(obj, "CommandLine", "command", "cmd") is { } command)
            return ScrubSecrets(command);

        if (TryGetString(obj, "pattern", "Pattern") is { } pattern)
        {
            var path = TryGetString(obj, "path", "Path", "SearchPath");
            var combined = path is not null ? $"{pattern} ({path})" : pattern;
            return ScrubSecrets(combined);
        }

        if (TryGetString(obj, "file_path", "Path", "path") is { } filePath)
            return ScrubSecrets(filePath);

        if (TryGetString(obj, "query", "Query") is { } query)
            return ScrubSecrets(query);

        if (TryGetString(obj, "url", "Url") is { } url)
            return ScrubSecrets(url);

        return RedactJsonNode(obj, 0)?.ToJsonString(CompactJson) ?? "";
    }

    private static string? TryGetString(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s;
        }
        return null;
    }

    private static JsonNode? RedactJsonNode(JsonNode? node, int depth)
    {
        if (node is null)
            return null;
        if (depth >= MaxRedactDepth)
            return JsonValue.Create("[REDACTED]");

        if (node is JsonObject obj)
        {
            var sanitized = new JsonObject();
            foreach (var (key, value) in obj)
            {
                sanitized[key] = IsSensitiveKey(key)
                    ? JsonValue.Create("[REDACTED]")
                    : RedactJsonNode(value, depth + 1);
            }
            return sanitized;
        }

        if (node is JsonArray arr)
        {
            var sanitized = new JsonArray();
            foreach (var item in arr)
                sanitized.Add(RedactJsonNode(item, depth + 1));
            return sanitized;
        }

        if (node is JsonValue val && val.TryGetValue<string>(out var s))
            return JsonValue.Create(ScrubSecrets(s));

        return node.DeepClone();
    }

    private static bool IsSensitiveKey(string key)
    {
        foreach (var marker in SensitiveKeyMarkers)
        {
            if (key.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return key.Equals("key", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_key", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("-key", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("Key", StringComparison.Ordinal);
    }
}
