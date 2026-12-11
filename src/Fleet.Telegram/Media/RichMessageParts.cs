using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Telegram.Bot.Types;

namespace Fleet.Telegram.Media;

/// <summary>One validated element of <c>send_message</c>'s <c>parts</c>, in the caller's order.</summary>
public abstract record RichMessagePart;

/// <summary>A text part: one literal paragraph, never parsed as Markdown or HTML.</summary>
public sealed record RichTextPart(string Text) : RichMessagePart;

/// <summary>The photo part: decoded bytes that passed the PNG or JPEG structure check.</summary>
public sealed record RichPhotoPart(byte[] Bytes, string FileName) : RichMessagePart;

/// <summary>
/// The <c>parts</c> argument of <c>send_message</c> (#660), checked strictly before anything is sent:
/// 1..<see cref="MaxParts"/> objects, exactly one <c>{"type":"file","kind":"photo","file_b64":"…"}</c> and
/// otherwise <c>{"type":"text","text":"…"}</c>, nothing else. One validated PNG or JPEG of at most
/// <see cref="MaxPhotoBytes"/> decoded bytes in canonical padded base64, and at most
/// <see cref="MaxTextUnits"/> UTF-16 code units of text in total.
/// </summary>
/// <remarks>
/// There is no URL, path or file id form: a value that is not canonical base64 of a structurally valid
/// image is refused, as is any other key. Parsing never echoes, logs or keeps the input beyond the result.
/// </remarks>
public sealed class RichMessageParts
{
    public const int MaxParts = 8;
    public const int MaxTextUnits = 4096;
    public const int MaxPhotoBytes = 262_144;

    /// <summary>Canonical padded base64 of <see cref="MaxPhotoBytes"/>: <c>4 * ceil(262144 / 3)</c>.</summary>
    public const int MaxPhotoBase64Chars = (MaxPhotoBytes + 2) / 3 * 4;

    private RichMessageParts(IReadOnlyList<RichMessagePart> parts) => Parts = parts;

    /// <summary>The parts in the caller's order.</summary>
    public IReadOnlyList<RichMessagePart> Parts { get; }

    /// <summary>
    /// Validates <paramref name="parts"/>. False for anything but the exact shape described on the type;
    /// the reason is deliberately not reported (the answer is <c>invalid_parts</c> either way).
    /// </summary>
    public static bool TryParse(JsonElement parts, [NotNullWhen(true)] out RichMessageParts? parsed)
    {
        parsed = null;
        try
        {
            return TryParseCore(parts, out parsed);
        }
        catch (InvalidOperationException)
        {
            // A string that cannot be read as UTF-16 (a lone surrogate escape): not a valid part.
            return false;
        }
    }

    private static bool TryParseCore(JsonElement parts, [NotNullWhen(true)] out RichMessageParts? parsed)
    {
        parsed = null;
        if (parts.ValueKind != JsonValueKind.Array) return false;

        var count = parts.GetArrayLength();
        if (count is < 1 or > MaxParts) return false;

        var result = new List<RichMessagePart>(count);
        var textUnits = 0;
        var photos = 0;

        foreach (var element in parts.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetType(element, out var type)) return false;

            switch (type)
            {
                case "text":
                    if (!HasExactly(element, "type", "text")
                        || !element.TryGetProperty("text", out var text)
                        || text.ValueKind != JsonValueKind.String)
                        return false;
                    var value = text.GetString()!;
                    if (value.Length == 0) return false;
                    textUnits += value.Length;
                    if (textUnits > MaxTextUnits) return false;
                    result.Add(new RichTextPart(value));
                    break;

                case "file":
                    if (++photos > 1
                        || !HasExactly(element, "type", "kind", "file_b64")
                        || !element.TryGetProperty("kind", out var kind)
                        || kind.ValueKind != JsonValueKind.String || kind.GetString() != "photo"
                        || !element.TryGetProperty("file_b64", out var file)
                        || file.ValueKind != JsonValueKind.String)
                        return false;
                    var photo = TryDecodePhoto(file.GetString()!);
                    if (photo is null) return false;
                    result.Add(photo);
                    break;

                default:
                    return false;
            }
        }

        if (photos != 1) return false;
        parsed = new RichMessageParts(result);
        return true;
    }

    /// <summary>
    /// The blocks of one <c>sendRichMessage</c>, in order: a literal paragraph per text part and an embedded
    /// photo block whose file is uploaded in the same multipart request (<c>attach://</c>). Built afresh on
    /// each call because the upload stream is consumed by the send.
    /// </summary>
    public InputRichMessage ToInputRichMessage() => new()
    {
        Blocks = Parts.Select<RichMessagePart, InputRichBlock>(part => part switch
        {
            RichTextPart text => new InputRichBlockParagraph { Text = new RichTextText { Text = text.Text } },
            RichPhotoPart photo => new InputRichBlockPhoto
            {
                Photo = new InputMediaPhoto
                {
                    Media = InputFile.FromStream(new MemoryStream(photo.Bytes, writable: false), photo.FileName),
                },
            },
            _ => throw new InvalidOperationException("unknown part"),
        }).ToList(),
    };

    /// <summary>
    /// Whether <paramref name="sent"/> is this message: a positive id, the same chat, and exactly the
    /// expected blocks in order (a paragraph with the requested text per text part, a photo with at least
    /// one size for the file). Any other answer is not proof of this message.
    /// </summary>
    public bool IsDeliveredAs(Message? sent, long chatId)
    {
        if (sent is null || sent.Id <= 0 || sent.Chat is null || sent.Chat.Id != chatId) return false;
        if (sent.RichMessage?.Blocks is not { } blocks || blocks.Length != Parts.Count) return false;

        for (var i = 0; i < blocks.Length; i++)
        {
            var expected = Parts[i] switch
            {
                RichTextPart text => blocks[i] is RichBlockParagraph paragraph && SameText(PlainText(paragraph.Text), text.Text),
                RichPhotoPart => blocks[i] is RichBlockPhoto { Photo: { Length: > 0 } },
                _ => false,
            };
            if (!expected) return false;
        }
        return true;
    }

    /// <summary>
    /// The visible text of a returned paragraph. Telegram may wrap parts it recognises (links, e-mail
    /// addresses, phone numbers, hashtags, cashtags, commands, mentions, card numbers) in entities, so
    /// those wrappers and arrays are read through; any other node is not plain text and reads as null.
    /// </summary>
    internal static string? PlainText(RichText? rich) => rich switch
    {
        RichTextText t => t.Text,
        RichTextArray { Array: { } items } => items.Select(PlainText).ToList() is var texts && texts.All(x => x is not null)
            ? string.Concat(texts)
            : null,
        RichTextUrl x => PlainText(x.Text),
        RichTextEmailAddress x => PlainText(x.Text),
        RichTextPhoneNumber x => PlainText(x.Text),
        RichTextHashtag x => PlainText(x.Text),
        RichTextCashtag x => PlainText(x.Text),
        RichTextBotCommand x => PlainText(x.Text),
        RichTextMention x => PlainText(x.Text),
        RichTextBankCardNumber x => PlainText(x.Text),
        _ => null,
    };

    /// <summary>The same text, allowing only the line-ending and edge-whitespace normalisation Telegram applies.</summary>
    private static bool SameText(string? returned, string requested) =>
        returned is not null &&
        string.Equals(returned.Replace("\r\n", "\n").Trim(), requested.Replace("\r\n", "\n").Trim(), StringComparison.Ordinal);

    private static bool TryGetType(JsonElement element, [NotNullWhen(true)] out string? type)
    {
        type = null;
        if (!element.TryGetProperty("type", out var value) || value.ValueKind != JsonValueKind.String) return false;
        type = value.GetString();
        return type is not null;
    }

    /// <summary>Exactly these property names, each once, compared ordinally.</summary>
    private static bool HasExactly(JsonElement element, params string[] names)
    {
        var seen = 0;
        foreach (var property in element.EnumerateObject())
        {
            var index = Array.IndexOf(names, property.Name);
            if (index < 0 || (seen & (1 << index)) != 0) return false;
            seen |= 1 << index;
        }
        return seen == (1 << names.Length) - 1;
    }

    private static RichPhotoPart? TryDecodePhoto(string base64)
    {
        // Canonical padded base64 only: the alphabet, a multiple of four, and re-encoding gives the same
        // text (which rules out whitespace, the URL-safe alphabet, missing padding and stray low bits).
        if (base64.Length is 0 or > MaxPhotoBase64Chars || base64.Length % 4 != 0) return null;
        foreach (var c in base64)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return null;

        var bytes = new byte[base64.Length / 4 * 3];
        if (!Convert.TryFromBase64String(base64, bytes, out var written)) return null;
        if (written is < 1 or > MaxPhotoBytes) return null;
        bytes = bytes[..written];
        if (!string.Equals(Convert.ToBase64String(bytes), base64, StringComparison.Ordinal)) return null;

        if (PhotoFormat.Png(bytes)) return new RichPhotoPart(bytes, "photo.png");
        if (PhotoFormat.Jpeg(bytes)) return new RichPhotoPart(bytes, "photo.jpg");
        return null;
    }
}

/// <summary>
/// Structural PNG and JPEG checks, copied from the retired agent-local <c>MediaFormat</c> (#644,
/// removed in #660): the signature, a sane header with
/// dimensions Telegram accepts for a photo, well-formed chunks or segments, and image data.
/// </summary>
internal static class PhotoFormat
{
    private static bool Dimensions(uint width, uint height) =>
        width is > 0 and <= 10000 && height is > 0 and <= 10000 &&
        width + height <= 10000 && Math.Max(width, height) <= 20 * Math.Min(width, height);

    internal static bool Png(ReadOnlySpan<byte> data)
    {
        if (data.Length < 33 || !data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            U32(data[8..]) != 13 || !data.Slice(12, 4).SequenceEqual("IHDR"u8) ||
            !Dimensions(U32(data[16..]), U32(data[20..])) || !PngDepth(data[24], data[25]) || data[26] != 0 || data[27] != 0 || data[28] > 1)
            return false;

        var pixels = false;
        data = data[33..];
        while (data.Length >= 12)
        {
            var size = U32(data);
            if (size > data.Length - 12) return false;
            var tag = data.Slice(4, 4);
            if (tag.SequenceEqual("IEND"u8)) return pixels && size == 0 && data.Length == 12;
            if (tag.SequenceEqual("IHDR"u8)) return false;
            pixels |= tag.SequenceEqual("IDAT"u8) && size > 0;
            data = data[(12 + (int)size)..];
        }
        return false;
    }

    private static bool PngDepth(byte depth, byte color) => color switch
    {
        0 => depth is 1 or 2 or 4 or 8 or 16,
        2 or 4 or 6 => depth is 8 or 16,
        3 => depth is 1 or 2 or 4 or 8,
        _ => false,
    };

    internal static bool Jpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || U16(data) != 0xffd8 || U16(data[^2..]) != 0xffd9) return false;
        data = data[2..];
        var dimensions = false;
        while (data.Length >= 4 && data[0] == 0xff)
        {
            if (data[1] == 0xff) { data = data[1..]; continue; }
            var marker = data[1];
            var length = U16(data[2..]);
            if (length < 2 || length > data.Length - 2) return false;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (length < 11 || data[9] == 0 || length != 8 + 3 * data[9] ||
                    !Dimensions(U16(data[7..]), U16(data[5..]))) return false;
                dimensions = true;
            }
            if (marker == 0xda) return dimensions && length >= 8 && data.Length > length + 4;
            if (marker is 0 or 0xd8 or 0xd9 or >= 0xd0 and <= 0xd7) return false;
            data = data[(2 + length)..];
        }
        return false;
    }

    private static uint U32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32BigEndian(value);
    private static ushort U16(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value);
}
