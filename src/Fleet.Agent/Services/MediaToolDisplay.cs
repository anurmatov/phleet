using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fleet.Agent.Services;

/// <summary>
/// What a provider's tool call may show of its arguments (#660). A call to the shared Telegram
/// <c>send_message</c> tool (server <c>fleet-telegram</c>) can carry a whole photo as base64 and the
/// text sent with it in <c>parts</c>. When its arguments have a <c>parts</c> key, or cannot be read
/// as an arguments object, every argument is replaced by <see cref="Placeholder"/> before anything
/// is built from them: the executor's log line, the tool-use progress value (its summary and
/// arguments), and so the chat's tool lines and final tool block that are built from that value.
/// Raw provider lines that name the tool are not logged either (<see cref="Line"/>). The MCP call
/// itself is never touched, and every other call is shown exactly as before.
/// </summary>
internal static class MediaToolDisplay
{
    /// <summary>What a sensitive call shows in place of its arguments.</summary>
    public const string Placeholder = """{"arguments":"[redacted]"}""";

    /// <summary>What a log shows in place of a raw provider line that names the tool.</summary>
    public const string RedactedLine = "[redacted]";

    private const string Server = "fleet-telegram";
    private const string Tool = "send_message";
    private const string PartsKey = "parts";

    /// <summary>
    /// A call named by server and tool, as Codex reports an <c>mcpToolCall</c>. Without a server the
    /// tool name alone decides, as in <see cref="IsSharedSendMessage(string?)"/>.
    /// </summary>
    public static bool IsSharedSendMessage(string? server, string? tool) =>
        string.IsNullOrEmpty(server)
            ? IsSharedSendMessage(tool)
            : server.Equals(Server, StringComparison.OrdinalIgnoreCase) && Tool.Equals(tool, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A call named by one string: Claude's <c>mcp__fleet-telegram__send_message</c>, or a Gemini
    /// ACP name, whose separators are not fixed and which may be the bare tool name. Any case.
    /// </summary>
    public static bool IsSharedSendMessage(string? name)
    {
        if (name is null || !name.EndsWith(Tool, StringComparison.OrdinalIgnoreCase))
            return false;
        var server = name.AsSpan(0, name.Length - Tool.Length);
        if (server.IsEmpty)
            return true;
        return server[^1] is '_' or '-' or '.' or '/' or ':' or ' '
            && (server.Contains(Server, StringComparison.OrdinalIgnoreCase)
                || server.Contains("fleet_telegram", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether the arguments of a call to the shared tool must not be shown: JSON text with a
    /// top-level <c>parts</c> key (any case), or text that is not a JSON object at all. No
    /// arguments (null) is nothing to hide.
    /// </summary>
    public static bool IsSensitiveArguments(string? arguments)
    {
        if (arguments is null)
            return false;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.EnumerateObject().Any(property => IsPartsKey(property.Name));
        }
        catch (JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// A Gemini ACP <c>tool_call</c> update whose arguments must not be shown. The tool is the one
    /// in <c>name</c>; with no name it may be any tool, so a title that names the tool or
    /// arguments with <c>parts</c> count. The arguments are <c>args</c> or <c>rawInput</c>; when
    /// neither is an object, what is shown is the title, which may carry them.
    /// </summary>
    public static bool IsSensitiveAcpToolCall(JsonObject update)
    {
        var name = StringOf(update["name"]);
        var title = StringOf(update["title"]);
        var input = update["args"] ?? update["rawInput"];
        var hasParts = input is JsonObject arguments && arguments.Any(property => IsPartsKey(property.Key));

        var shared = string.IsNullOrWhiteSpace(name)
            ? hasParts || title?.Contains(Tool, StringComparison.OrdinalIgnoreCase) == true
            : IsSharedSendMessage(name);
        if (!shared)
            return false;
        return input switch
        {
            JsonObject => hasParts,
            null => !string.IsNullOrEmpty(title),
            _ => true,
        };
    }

    /// <summary>
    /// A raw provider line for a log: a stdout frame that could not be parsed, or a stderr line.
    /// One that names the tool may hold a multipart call's arguments and is not shown.
    /// </summary>
    public static string Line(string line) =>
        line.Contains(Tool, StringComparison.OrdinalIgnoreCase) ? RedactedLine : line;

    private static bool IsPartsKey(string name) => name.Equals(PartsKey, StringComparison.OrdinalIgnoreCase);

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
