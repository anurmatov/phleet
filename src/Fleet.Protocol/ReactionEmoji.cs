using System.Globalization;
using System.Text;

namespace Fleet.Protocol;

/// <summary>What counts as a reaction (#878): exactly one emoji, as a reader sees one.</summary>
public static class ReactionEmoji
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

        foreach (var rune in emoji.EnumerateRunes())
            if (IsPictograph(rune.Value)) return emoji;
        return null;
    }

    /// <summary>
    /// Whether a scalar draws a picture: the blocks Unicode keeps its <c>Extended_Pictographic</c>
    /// characters in, the two letters a flag is made of, and the box around a keycap. .NET has no
    /// property to ask for this.
    /// </summary>
    private static bool IsPictograph(int scalar) => scalar
        is 0x00A9 or 0x00AE                    // © ®
        or 0x203C or 0x2049 or 0x2122 or 0x2139 // ‼ ⁉ ™ ℹ
        or 0x20E3                              // the box of 1️⃣
        or (>= 0x2194 and <= 0x21AA)           // arrows
        or (>= 0x2300 and <= 0x23FF)           // ⌚ ⏰
        or 0x24C2                              // Ⓜ
        or (>= 0x25AA and <= 0x25FE)           // ▶ ◻
        or (>= 0x2600 and <= 0x27BF)           // ☀ ❤ ✅
        or 0x2934 or 0x2935
        or (>= 0x2B05 and <= 0x2B55)           // ⬅ ⭐
        or 0x3030 or 0x303D or 0x3297 or 0x3299
        or (>= 0x1F000 and <= 0x1FAFF);        // everything since, flags included
}
