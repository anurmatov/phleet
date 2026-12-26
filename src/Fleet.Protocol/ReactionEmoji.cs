using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Fleet.Protocol;

/// <summary>What counts as a reaction (#878): exactly one emoji, as a reader sees one.</summary>
public static partial class ReactionEmoji
{
    /// <summary>
    /// The emoji without the space around it, or null when it is not one: empty, more than one
    /// character as a reader counts them, over <see cref="ProtocolLimits.MaxReactionEmojiBytes"/>, or
    /// with no pictograph in it — letters, digits and punctuation are text.
    /// </summary>
    public static string? Normalize(string? value)
    {
        var emoji = value?.Trim();
        if (string.IsNullOrEmpty(emoji)) return null;
        if (Encoding.UTF8.GetByteCount(emoji) > ProtocolLimits.MaxReactionEmojiBytes) return null;
        if (StringInfo.GetNextTextElementLength(emoji) != emoji.Length) return null;

        return IsPictograph(emoji.EnumerateRunes().First()) || KeycapOrFlag().IsMatch(emoji) ? emoji : null;
    }

    /// <summary>
    /// Whether Unicode calls this character <c>Extended_Pictographic</c>: every emoji starts with one,
    /// but for <see cref="KeycapOrFlag"/>. .NET has no property to ask for this, but it knows: nothing
    /// else is joined to another picture by U+200D into one text element (UAX #29, GB11).
    /// </summary>
    private static bool IsPictograph(Rune rune)
    {
        var joined = $"{rune}\u200D\u2764";
        return StringInfo.GetNextTextElementLength(joined) == joined.Length;
    }

    /// <summary>The emoji made of characters that are only text by themselves: 1️⃣, and the two letters of a flag.</summary>
    [GeneratedRegex(@"^(?:[0-9#*]\uFE0F?\u20E3|(?:\uD83C[\uDDE6-\uDDFF]){2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeycapOrFlag();
}
