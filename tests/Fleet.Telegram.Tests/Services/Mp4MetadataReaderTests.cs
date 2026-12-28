using System.Buffers.Binary;
using System.Text;
using Fleet.Telegram.Services;

namespace Fleet.Telegram.Tests.Services;

public sealed class Mp4MetadataReaderTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public void ReadsTheVideoTrack_InBothBoxVersions_WithMoovOnEitherSideOfMdat(byte version, bool moovLast)
    {
        var file = Movie(version, moovLast);

        Assert.Equal(new Mp4Metadata(1920, 1080, 5), Mp4MetadataReader.TryRead(file));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, -1)]
    [InlineData(1, 1)]
    [InlineData(1, -1)]
    public void QuarterTurn_SwapsWidthAndHeight(byte version, int turn) =>
        Assert.Equal(new Mp4Metadata(1080, 1920, 5),
            Mp4MetadataReader.TryRead(Movie(version, matrix: Matrix(0, turn, -turn, 0))));

    [Fact]
    public void HalfTurn_KeepsWidthAndHeight() =>
        Assert.Equal(new Mp4Metadata(1920, 1080, 5), Mp4MetadataReader.TryRead(Movie(matrix: Matrix(-1, 0, 0, -1))));

    [Fact]
    public void ReadsPastA64BitBox_AndABoxThatRunsToTheEnd()
    {
        var mdat = Box("mdat", new byte[40], extendedSize: true);
        var moov = Moov();
        BinaryPrimitives.WriteUInt32BigEndian(moov, 0); // size 0: to the end of the file

        Assert.Equal(new Mp4Metadata(1920, 1080, 5), Mp4MetadataReader.TryRead([.. Ftyp, .. mdat, .. moov]));
    }

    [Theory]
    [InlineData(0, 1000u, 5400ul, 5)]
    [InlineData(0, 1000u, 5600ul, 6)]
    [InlineData(0, 1000u, 200ul, 1)] // Shorter than half a second is still a video.
    [InlineData(0, 1000u, 0ul, null)] // Fragmented files leave it empty.
    [InlineData(0, 0u, 5000ul, null)]
    [InlineData(0, 1000u, (ulong)uint.MaxValue, null)] // Unknown.
    [InlineData(1, 1000u, ulong.MaxValue, null)]
    [InlineData(1, 1u, 1ul << 40, null)]
    public void DurationIsWholeSecondsAboveZero_OrLeftOut(byte version, uint timescale, ulong duration, int? expected) =>
        Assert.Equal(new Mp4Metadata(1920, 1080, expected),
            Mp4MetadataReader.TryRead(Movie(version, timescale: timescale, duration: duration)));

    [Fact]
    public void WithoutAReadableVideoTrack_ReturnsNull()
    {
        byte[][] files =
        [
            [],
            [1, 2, 3],
            Encoding.ASCII.GetBytes("this is not a video, only some text"),
            [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81, 0x01, 0x42, 0xF2, 0x81], // WebM
            Ftyp,
            [.. Ftyp, .. Box("moov", [.. Mvhd(0, 1000, 5000), .. Track(0, "soun", 320, 240, Matrix(1, 0, 0, 1))])],
            [.. Ftyp, .. Box("moov", [.. Mvhd(0, 1000, 5000), .. Track(0, "vide", 0, 1080, Matrix(1, 0, 0, 1))])],
            [.. Ftyp, .. Box("moov", Box("trak", [.. Box("tkhd", [1]), .. Box("mdia", Box("hdlr", [0]))]))],
            [0, 0, 0, 4, .. "moov"u8, .. Moov()], // A size below its own header must not loop.
            [0, 0, 0, 1, .. "mdat"u8, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, .. Moov()],
        ];

        Assert.All(files, file => Assert.Null(Mp4MetadataReader.TryRead(file)));
    }

    [Fact]
    public void CutShortAnywhere_ReturnsNull()
    {
        var file = Movie(moovLast: true);

        for (var length = 0; length < file.Length; length++)
            Assert.Null(Mp4MetadataReader.TryRead(file.AsSpan(0, length)));
    }

    [Fact]
    public void CorruptBytes_NeverThrow()
    {
        var random = new Random(972);
        foreach (var original in new[] { Movie(0), Movie(1, moovLast: true) })
        {
            for (var run = 0; run < 20_000; run++)
            {
                var file = (byte[])original.Clone();
                for (var i = random.Next(1, 6); i > 0; i--)
                    file[random.Next(file.Length)] = (byte)(random.Next(3) switch { 0 => 0, 1 => 0xFF, _ => random.Next(256) });
                Mp4MetadataReader.TryRead(file);
            }
        }
    }

    // ── A minimal MP4: ftyp, mdat, and a moov with an audio track before the video track ──

    internal static byte[] Movie(
        byte version = 0, bool moovLast = false, int[]? matrix = null, uint timescale = 1000, ulong duration = 5000)
    {
        var moov = Moov(version, matrix, timescale, duration);
        var mdat = Box("mdat", new byte[40]);
        return moovLast ? [.. Ftyp, .. mdat, .. moov] : [.. Ftyp, .. moov, .. mdat];
    }

    private static readonly byte[] Ftyp = Box("ftyp", [.. "isom"u8, 0, 0, 2, 0, .. "mp41"u8]);

    private static byte[] Moov(byte version = 0, int[]? matrix = null, uint timescale = 1000, ulong duration = 5000) =>
        Box("moov",
        [
            .. Mvhd(version, timescale, duration),
            .. Track(version, "soun", 320, 240, Matrix(1, 0, 0, 1)), // Sized, so only its handler rules it out.
            .. Track(version, "vide", 1920, 1080, matrix ?? Matrix(1, 0, 0, 1)),
        ]);

    private static byte[] Mvhd(byte version, uint timescale, ulong duration) =>
        Box("mvhd", [version, 0, 0, 0, .. Times(version), .. U32(timescale), .. Time(version, duration), .. new byte[80]]);

    private static byte[] Track(byte version, string handler, uint width, uint height, int[] matrix) =>
        Box("trak",
        [
            // Times, track_ID, reserved, duration, then reserved, layer, group, volume and reserved.
            .. Box("tkhd", [version, 0, 0, 7, .. Times(version), .. U32(1), .. U32(0), .. Time(version, 5000), .. new byte[16],
                .. matrix.SelectMany(cell => U32((uint)cell)), .. U32(width << 16), .. U32(height << 16)]),
            .. Box("mdia", Box("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, .. Encoding.ASCII.GetBytes(handler), .. new byte[13]])),
        ]);

    private static int[] Matrix(int a, int b, int c, int d) => [a << 16, b << 16, 0, c << 16, d << 16, 0, 0, 0, 1 << 30];

    private static byte[] Times(byte version) => [.. Time(version, 1), .. Time(version, 2)];

    private static byte[] Time(byte version, ulong value) => version == 1 ? U64(value) : U32((uint)value);

    private static byte[] Box(string type, byte[] body, bool extendedSize = false) => extendedSize
        ? [.. U32(1), .. Encoding.ASCII.GetBytes(type), .. U64((ulong)body.Length + 16), .. body]
        : [.. U32((uint)body.Length + 8), .. Encoding.ASCII.GetBytes(type), .. body];

    private static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }
}
