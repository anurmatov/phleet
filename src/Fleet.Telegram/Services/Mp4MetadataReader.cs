using System.Buffers.Binary;

namespace Fleet.Telegram.Services;

/// <summary>Display size in pixels, rotation applied, and whole seconds when the file states them.</summary>
public readonly record struct Mp4Metadata(int Width, int Height, int? Duration);

/// <summary>
/// Reads the size and duration of an MP4 or MOV from its header boxes. Telegram draws a video sent
/// without them as a near-square on iOS.
/// </summary>
/// <remarks>
/// Never throws: anything it cannot read is <c>null</c>, and the video is sent without a size. The
/// path to each box is fixed, so there is no recursion, and every box read consumes at least its
/// own header, so a corrupt size cannot loop.
/// </remarks>
public static class Mp4MetadataReader
{
    public static Mp4Metadata? TryRead(ReadOnlySpan<byte> file)
    {
        if (!TryFind(file, "moov"u8, out var moov)) return null;

        var rest = moov;
        while (TryReadBox(ref rest, out var type, out var trak))
        {
            if (type.SequenceEqual("trak"u8) && ReadVideoSize(trak) is var (width, height))
                return new Mp4Metadata(width, height, ReadDuration(moov));
        }
        return null;
    }

    private static (int Width, int Height)? ReadVideoSize(ReadOnlySpan<byte> trak)
    {
        // hdlr: version/flags, pre_defined, then handler_type.
        if (!TryFind(trak, "mdia"u8, out var mdia) || !TryFind(mdia, "hdlr"u8, out var hdlr)
            || hdlr.Length < 12 || !hdlr.Slice(8, 4).SequenceEqual("vide"u8)
            || !TryFind(trak, "tkhd"u8, out var tkhd) || tkhd.IsEmpty)
            return null;

        // The 3x3 matrix, then the 16.16 width and height. Version 1 has 64-bit times before them.
        var start = tkhd[0] == 1 ? 52 : 40;
        if (tkhd.Length < start + 44) return null;
        var matrix = tkhd.Slice(start, 36);
        var width = Pixels(tkhd[(start + 36)..]);
        var height = Pixels(tkhd[(start + 40)..]);
        if (width == 0 || height == 0) return null;

        // [a b u; c d v; x y w]: a quarter turn has nothing on the a/d diagonal.
        var quarterTurn = Cell(matrix, 0) == 0 && Cell(matrix, 4) == 0 && Cell(matrix, 1) != 0 && Cell(matrix, 3) != 0;
        return quarterTurn ? (height, width) : (width, height);

        static int Pixels(ReadOnlySpan<byte> value) => (int)((BinaryPrimitives.ReadUInt32BigEndian(value) + 0x8000L) >> 16);
        static int Cell(ReadOnlySpan<byte> matrix, int index) => BinaryPrimitives.ReadInt32BigEndian(matrix[(index * 4)..]);
    }

    private static int? ReadDuration(ReadOnlySpan<byte> moov)
    {
        if (!TryFind(moov, "mvhd"u8, out var mvhd) || mvhd.IsEmpty) return null;

        var wide = mvhd[0] == 1;
        if (mvhd.Length < (wide ? 32 : 20)) return null;
        var timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd[(wide ? 20 : 12)..]);
        var duration = wide
            ? BinaryPrimitives.ReadUInt64BigEndian(mvhd[24..])
            : BinaryPrimitives.ReadUInt32BigEndian(mvhd[16..]);
        // All ones means the writer did not know the duration.
        if (timescale == 0 || duration == 0 || duration == (wide ? ulong.MaxValue : uint.MaxValue)) return null;

        var seconds = Math.Max(1, Math.Round((double)duration / timescale));
        return seconds <= int.MaxValue ? (int)seconds : null;
    }

    private static bool TryFind(ReadOnlySpan<byte> container, ReadOnlySpan<byte> wanted, out ReadOnlySpan<byte> body)
    {
        while (TryReadBox(ref container, out var type, out body))
        {
            if (type.SequenceEqual(wanted)) return true;
        }
        return false;
    }

    /// <summary>Takes the first box off <paramref name="rest"/>. False at the end or on a size that does not fit.</summary>
    private static bool TryReadBox(
        scoped ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> body)
    {
        type = body = default;
        if (rest.Length < 8) return false;

        var header = 8;
        ulong size = BinaryPrimitives.ReadUInt32BigEndian(rest);
        if (size == 1)
        {
            if (rest.Length < 16) return false;
            header = 16;
            size = BinaryPrimitives.ReadUInt64BigEndian(rest[8..]);
        }
        else if (size == 0)
        {
            size = (ulong)rest.Length; // To the end of the container.
        }
        if (size < (ulong)header || size > (ulong)rest.Length) return false;

        type = rest.Slice(4, 4);
        body = rest[header..(int)size];
        rest = rest[(int)size..];
        return true;
    }
}
