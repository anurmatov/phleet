using System.Buffers.Binary;

namespace Fleet.Telegram.Media;

internal static class MediaFormat
{
    internal static string? ContentType(string kind, string name, ReadOnlySpan<byte> data) =>
        (kind, Path.GetExtension(name).ToLowerInvariant()) switch
        {
            ("photo" or "document", ".png") when Png(data) => "image/png",
            ("photo" or "document", ".jpg" or ".jpeg") when Jpeg(data) => "image/jpeg",
            ("video", ".mp4") when Mp4(data, 0, out _) => "video/mp4",
            ("audio", ".mp3") when Mp3(data) => "audio/mpeg",
            ("document", ".pdf") when Pdf(data) => "application/pdf",
            _ => null
        };

    private static bool Dimensions(uint width, uint height) =>
        width is > 0 and <= 10000 && height is > 0 and <= 10000 &&
        width + height <= 10000 && Math.Max(width, height) <= 20 * Math.Min(width, height);

    private static bool Png(ReadOnlySpan<byte> data)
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

    private static bool Jpeg(ReadOnlySpan<byte> data)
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

    // Only descend the moov/trak/mdia chain. Unknown boxes are skipped by their checked size.
    private static bool Mp4(ReadOnlySpan<byte> data, int level, out bool video)
    {
        video = false;
        var brand = false;
        var payload = false;
        while (!data.IsEmpty)
        {
            if (data.Length < 8) return false;
            ulong size = U32(data);
            var tag = data.Slice(4, 4);
            var header = 8;
            if (size == 1)
            {
                if (data.Length < 16) return false;
                header = 16;
                size = BinaryPrimitives.ReadUInt64BigEndian(data[8..]);
            }
            else if (size == 0) size = (ulong)data.Length;
            if (size < (ulong)header || size > (ulong)data.Length) return false;
            var body = data[header..(int)size];
            if ((level == 0 && tag.SequenceEqual("moov"u8)) ||
                (level == 1 && tag.SequenceEqual("trak"u8)) ||
                (level == 2 && tag.SequenceEqual("mdia"u8)))
            {
                if (!Mp4(body, level + 1, out var found)) return false;
                video |= found;
            }
            if (level == 3 && tag.SequenceEqual("hdlr"u8))
            {
                if (body.Length < 24 || body[0] != 0) return false;
                video |= body.Slice(8, 4).SequenceEqual("vide"u8);
            }
            brand |= level == 0 && tag.SequenceEqual("ftyp"u8) && body.Length >= 8 && body.Length % 4 == 0;
            payload |= level == 0 && tag.SequenceEqual("mdat"u8) && !body.IsEmpty;
            data = data[(int)size..];
        }
        return level != 0 || brand && payload && video;
    }

    private static bool Mp3(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("ID3"u8))
        {
            if (data.Length < 10 || data[3] is < 2 or > 4 ||
                ((data[6] | data[7] | data[8] | data[9]) & 0x80) != 0) return false;
            var size = 10 + (data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9]);
            if (data[3] == 4 && (data[5] & 0x10) != 0) size += 10;
            if (size > data.Length) return false;
            data = data[size..];
        }
        var first = FrameLength(data, out var format);
        return first > 0 && first <= data.Length && FrameLength(data[first..], out var next) is var second &&
            second > 0 && second <= data.Length - first && format == next;
    }

    private static int FrameLength(ReadOnlySpan<byte> data, out uint format)
    {
        format = 0;
        if (data.Length < 4) return 0;
        var h = U32(data);
        var version = (h >> 19) & 3;
        var rateIndex = (int)((h >> 10) & 3);
        var bitIndex = (int)((h >> 12) & 15);
        if ((h & 0xffe60000) != 0xffe20000 || version == 1 || rateIndex == 3 || bitIndex is 0 or 15 || (h & 3) == 2)
            return 0;
        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        ReadOnlySpan<int> v1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        ReadOnlySpan<int> v2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        var rate = rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        format = h & 0x00180c00;
        return (version == 3 ? 144000 * v1[bitIndex] : 72000 * v2[bitIndex]) / rate + (int)((h >> 9) & 1);
    }

    private static bool Pdf(ReadOnlySpan<byte> data)
    {
        if (data.Length < 14 || !data.StartsWith("%PDF-"u8) ||
            data[5] is not ((byte)'1' or (byte)'2') || data[6] != '.' ||
            data[7] is < (byte)'0' or > (byte)'9' || data[8] is not (10 or 13)) return false;
        while (!data.IsEmpty && data[^1] is 0 or 9 or 10 or 12 or 13 or 32) data = data[..^1];
        return data.EndsWith("%%EOF"u8) && data.Length > 5 && data[^6] is 10 or 13;
    }

    private static uint U32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32BigEndian(value);
    private static ushort U16(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value);
}
