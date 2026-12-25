using System.Text;

namespace Fleet.Protocol.Tests;

public class AttachmentFilesTests
{
    /// <summary>
    /// The agent's copy of a file is named with an extension from the list, lower-cased, or `.bin`.
    /// Nothing else about the name survives, so a name cannot choose what a shell or a tool does.
    /// </summary>
    [Theory]
    [InlineData("report.PDF", ".pdf")]
    [InlineData("notes.final.md", ".md")]
    [InlineData("archive.tar.gz", ".gz")]
    [InlineData("run.exe", ".bin")]
    [InlineData("payload.sh;rm -rf", ".bin")]
    [InlineData("noextension", ".bin")]
    [InlineData("trailingdot.", ".bin")]
    [InlineData(".bashrc", ".bin")]
    [InlineData("", ".bin")]
    [InlineData(null, ".bin")]
    public void SafeExtension_IsFromTheListOrUnknown(string? fileName, string expected)
    {
        Assert.Equal(expected, AttachmentFiles.SafeExtension(fileName));
    }

    /// <summary>A header this side did not write is trusted only as far as the list goes.</summary>
    [Theory]
    [InlineData(".pdf", ".pdf")]
    [InlineData(".PDF", ".bin")]
    [InlineData("../x", ".bin")]
    [InlineData(".sh; rm", ".bin")]
    [InlineData(null, ".bin")]
    public void KnownExtensionOrUnknown_AcceptsOnlyListMembers(string? header, string expected)
    {
        Assert.Equal(expected, AttachmentFiles.KnownExtensionOrUnknown(header));
    }

    [Fact]
    public void EveryListedExtension_IsLowerCaseDotAndPlain()
    {
        Assert.All(AttachmentFiles.Extensions, extension =>
        {
            Assert.StartsWith(".", extension);
            Assert.Equal(extension.ToLowerInvariant(), extension);
            Assert.All(extension[1..], c => Assert.True(char.IsAsciiLetterOrDigit(c), extension));
        });
        Assert.DoesNotContain(AttachmentFiles.UnknownExtension, AttachmentFiles.Extensions);
    }

    [Theory]
    [InlineData("C:\\Users\\me\\a.txt", "a.txt")]
    [InlineData("/tmp/b.txt", "b.txt")]
    [InlineData("..hidden", "hidden")]
    [InlineData("   ", null)]
    [InlineData("\u0000\u0007", null)]
    [InlineData(null, null)]
    public void SafeDownloadName_KeepsTheLastSegmentAndDropsWhatCouldBreakAHeader(string? fileName, string? expected)
    {
        Assert.Equal(expected, AttachmentFiles.SafeDownloadName(fileName));
    }

    [Fact]
    public void SafeDownloadName_IsBounded()
    {
        Assert.Equal(120, AttachmentFiles.SafeDownloadName(new string('x', 500))!.Length);
    }

    [Fact]
    public void APdf_IsKnownFromItsFirstBytes()
    {
        Assert.True(AttachmentFiles.LooksLikePdf(Encoding.ASCII.GetBytes("%PDF-1.7\n")));
        Assert.False(AttachmentFiles.LooksLikePdf(Encoding.ASCII.GetBytes("<html>%PDF-")));
        Assert.False(AttachmentFiles.LooksLikePdf([]));
    }

    // ── the served-type sniff (#847) ─────────────────────────────────────────

    public static TheoryData<string, string> Samples() => new()
    {
        { "mp4", "video/mp4" },
        { "mov-brand", "video/mp4" },
        { "webm", "video/webm" },
        { "mp3-id3", "audio/mpeg" },
        { "mp3-frame", "audio/mpeg" },
        { "ogg", "audio/ogg" },
        { "wav", "audio/wav" },
        { "m4a", "audio/mp4" },
        { "pdf", "application/pdf" },
        { "html", "application/octet-stream" },
        { "svg", "application/octet-stream" },
        { "matroska", "application/octet-stream" },
        { "heic", "application/octet-stream" },
        { "aac-adts", "application/octet-stream" },
        { "random", "application/octet-stream" },
        { "empty", "application/octet-stream" },
    };

    /// <summary>
    /// Media a browser plays, and PDF, are known from their container magic; everything else is the
    /// generic type — HTML, SVG and Matroska included, so nothing a browser would render or a
    /// player is not promised to play is ever served as such (AC6).
    /// </summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void AFilesType_IsSniffedFromItsFirstBytes(string sample, string expected)
    {
        var type = AttachmentFiles.SniffFileType(Bytes(sample));

        Assert.Equal(expected, type);
        Assert.Contains(type, AttachmentFiles.ServedTypes);
    }

    [Fact]
    public void TheServedTypes_AreNeverMarkup()
    {
        Assert.DoesNotContain(AttachmentFiles.ServedTypes, t => t.Contains("html", StringComparison.Ordinal) || t.Contains("svg", StringComparison.Ordinal) || t.StartsWith("text/", StringComparison.Ordinal));
    }

    private static byte[] Bytes(string sample) => sample switch
    {
        "mp4" => [0, 0, 0, 0x20, .. "ftypisom"u8, 0, 0, 2, 0, .. "isomiso2avc1mp41"u8],
        "mov-brand" => [0, 0, 0, 0x14, .. "ftypqt  "u8, 0, 0, 2, 0, .. "qt  "u8],
        "m4a" => [0, 0, 0, 0x20, .. "ftypM4A "u8, 0, 0, 0, 0, .. "M4A mp42isom"u8],
        "heic" => [0, 0, 0, 0x18, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1heic"u8],
        "webm" => Ebml("webm"),
        "matroska" => Ebml("matroska"),
        "mp3-id3" => [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 0],
        "mp3-frame" => [0xFF, 0xFB, 0x90, 0x64, 0, 0],
        "aac-adts" => [0xFF, 0xF1, 0x50, 0x80, 0, 0x1F],
        "ogg" => [.. "OggS"u8, 0, 2, 0, 0, 0, 0],
        "wav" => [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WAVEfmt "u8],
        "pdf" => [.. "%PDF-1.7\n"u8],
        "html" => [.. "<!doctype html><script>alert(1)</script>"u8],
        "svg" => [.. "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>"u8],
        "random" => [0x13, 0x37, 0xC0, 0xDE, 0x42, 0x82, 0x84, 0x00, 0x99],
        _ => [],
    };

    /// <summary>An EBML header as a muxer writes it: version fields, then the DocType.</summary>
    private static byte[] Ebml(string docType)
    {
        byte[] body =
        [
            0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81, 0x01, 0x42, 0xF2, 0x81, 0x04, 0x42, 0xF3, 0x81, 0x08,
            0x42, 0x82, (byte)(0x80 | docType.Length), .. Encoding.ASCII.GetBytes(docType),
            0x42, 0x87, 0x81, 0x04, 0x42, 0x85, 0x81, 0x02,
        ];
        return [0x1A, 0x45, 0xDF, 0xA3, (byte)(0x80 | body.Length), .. body, 0x18, 0x53, 0x80, 0x67];
    }
}
