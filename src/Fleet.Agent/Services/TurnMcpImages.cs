using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Models;

namespace Fleet.Agent.Services;

/// <summary>One provider turn's bounded, in-memory image buffer.</summary>
internal sealed class TurnMcpImages(ILogger logger)
{
    internal const int MaxImages = 4;
    internal const int MaxBytes = 10 * 1024 * 1024;
    private List<McpReplyImage>? _images;
    private bool _warned;

    internal IReadOnlyList<McpReplyImage>? Images => _images;

    internal void Capture(JsonArray? content)
    {
        if (content is null) return;
        foreach (var node in content)
        {
            if (node is JsonObject block && StringOf(block["type"]) == "image")
                Add(StringOf(block["mimeType"]), StringOf(block["data"]));
        }
    }

    internal void CaptureClaude(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Array) return;
        foreach (var block in content.EnumerateArray())
        {
            if (Property(block, "type") != "image") continue;
            if (block.TryGetProperty("source", out var source) && Property(source, "type") == "base64")
                Add(Property(source, "media_type"), Property(source, "data"));
            else
                Add(Property(block, "mimeType"), Property(block, "data"));
        }
    }

    private void Add(string? mimeType, string? data)
    {
        var extension = mimeType switch
        {
            "image/png" => "png",
            "image/jpeg" => "jpg",
            "image/webp" => "webp",
            _ => null,
        };
        if (extension is null || _images?.Count >= MaxImages || string.IsNullOrEmpty(data)
            || data.Length > (MaxBytes + 2) / 3 * 4
            || !Base64.IsValid(data.AsSpan(), out var length) || length is <= 0 or > MaxBytes)
        {
            // No tool result fields or exception text in logs.
            if (!_warned) logger.LogWarning("Dropped an invalid MCP image or one exceeding the turn limits");
            _warned = true;
            return;
        }

        var bytes = new byte[length];
        if (Convert.TryFromBase64Chars(data.AsSpan(), bytes, out _))
            (_images ??= []).Add(new McpReplyImage(bytes, $"mcp-image.{extension}"));
    }

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? Property(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
