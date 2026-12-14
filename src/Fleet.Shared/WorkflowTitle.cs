using System.Text;
using System.Text.Json;

namespace Fleet.Shared;

/// <summary>Optional, display-only Temporal workflow memo shared by starters and readers.</summary>
public static class WorkflowTitle
{
    public const string MemoKey = "Title";
    public const int MaxLength = 120;

    public static string? FromInput(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(MemoKey, out var title)
            ? FromValue(title) : null;

    public static string? FromValue(object? value) => value switch
    {
        string text => Normalize(text),
        JsonElement { ValueKind: JsonValueKind.String } json => Normalize(json.GetString()),
        _ => null,
    };

    public static string? Normalize(string? title)
    {
        if (title is null) return null;
        var result = new StringBuilder(MaxLength);
        var space = false;
        foreach (var rune in title.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                space = result.Length > 0;
                continue;
            }
            if (result.Length + (space ? 1 : 0) + rune.Utf16SequenceLength > MaxLength)
                break;
            if (space) result.Append(' ');
            space = false;
            result.Append(rune.ToString());
        }
        return result.Length > 0 ? result.ToString() : null;
    }
}
