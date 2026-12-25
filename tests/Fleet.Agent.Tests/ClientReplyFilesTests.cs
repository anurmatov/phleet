using System.Security.Cryptography;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Models;
using Fleet.Protocol;

namespace Fleet.Agent.Tests;

/// <summary>
/// Which files a first-party reply's markers send, and the fingerprint the upload checks (#847).
/// </summary>
public sealed class ClientReplyFilesTests : IDisposable
{
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), "client-reply-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _refusals = [];

    public ClientReplyFilesTests() => Directory.CreateDirectory(_workDir);

    public void Dispose()
    {
        if (Directory.Exists(_workDir)) Directory.Delete(_workDir, recursive: true);
    }

    private async Task<string> FileAsync(string name, byte[] bytes)
    {
        var path = Path.Combine(_workDir, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private Task<(IReadOnlyList<ReplyMedia> Files, IReadOnlyList<string> Notices)> ExtractAsync(
        string text, IReadOnlyList<McpReplyImage>? images = null) =>
        ClientReplyFiles.ExtractAsync(text, _workDir, _refusals.Add, CancellationToken.None, images);

    /// <summary>
    /// AC1: each accepted marker is a file in marker order, with its kind, real path and the
    /// fingerprint of the bytes read now.
    /// </summary>
    [Fact]
    public async Task AcceptedMarkers_AreFilesInOrder_WithTheirFingerprint()
    {
        byte[] clip = [0, 0, 0, 0x18, .. "ftypisom"u8];
        var video = await FileAsync("clip.mp4", clip);
        var image = await FileAsync("chart.png", [0x89, 0x50]);
        var pdf = await FileAsync("report.pdf", "%PDF-1.4"u8.ToArray());

        var (files, notices) = await ExtractAsync(
            $"Here. [VIDEO:{video}] and [IMAGE: {image} ] and [FILE:{pdf}]");

        Assert.Empty(notices);
        Assert.Equal(
            [(AttachmentKind.Video, video), (AttachmentKind.Image, image), (AttachmentKind.Document, pdf)],
            files.Cast<LocalReplyMedia>().Select(f => (f.Kind, f.Path)));
        Assert.Equal(clip.Length, Assert.IsType<LocalReplyMedia>(files[0]).ByteSize);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(clip)), files[0].Sha256);
    }

    [Fact]
    public async Task GifReplyMarkers_ExtractExactBytesForBothImageAndFileMarkers()
    {
        byte[] gif = [.. "GIF89a"u8, 0x02, 0x00, 0x02, 0x00, 0x80, 0x00, 0x00, 0x3B];
        var imgGif = await FileAsync("wave.gif", gif);
        var fileGif = await FileAsync("loop.gif", gif);

        var (files, notices) = await ExtractAsync($"[IMAGE:{imgGif}] and [FILE:{fileGif}]");

        Assert.Empty(notices);
        Assert.Equal(2, files.Count);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(gif));
        Assert.All(files.Cast<LocalReplyMedia>(), f =>
        {
            Assert.Equal(gif.Length, f.ByteSize);
            Assert.Equal(expectedSha, f.Sha256);
        });
    }

    [Fact]
    public async Task ToolImagesAndLocalFiles_StayInMarkerOrder()
    {
        var image = await FileAsync("chart.png", [1]);
        var document = await FileAsync("report.txt", [2]);
        McpReplyImage first = new([3], "mcp-image.png");
        McpReplyImage latest = new([4], "mcp-image.webp");

        var (files, notices) = await ExtractAsync(
            $"[IMAGE:mcp] [IMAGE:{image}] [image:MCP:1] [FILE:{document}] [IMAGE:mcp:2]", [first, latest]);

        Assert.Empty(notices);
        Assert.Collection(files,
            file => Assert.Same(latest.Bytes, Assert.IsType<InMemoryReplyImage>(file).Bytes),
            file => Assert.Equal(image, Assert.IsType<LocalReplyMedia>(file).Path),
            file => Assert.Same(first.Bytes, Assert.IsType<InMemoryReplyImage>(file).Bytes),
            file => Assert.Equal(document, Assert.IsType<LocalReplyMedia>(file).Path));
        Assert.Equal(2, Directory.GetFiles(_workDir, "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>
    /// AC2: outside the allowed directories, a link out of them, an empty file, one over the 8 MiB
    /// chat cap, a missing one, a relative path — each is the fixed sentence for its kind, and no
    /// sentence names a path.
    /// </summary>
    [Fact]
    public async Task RefusedMarkers_AreTheFixedSentence_AndNeverAFile()
    {
        var link = Path.Combine(_workDir, "escape.pdf");
        File.CreateSymbolicLink(link, "/etc/passwd");
        var empty = await FileAsync("empty.mp4", []);
        var large = await FileAsync("large.bin", new byte[ProtocolLimits.MaxAttachmentBytes + 1]);

        var (files, notices) = await ExtractAsync(
            $"[FILE:/etc/passwd] [FILE:{link}] [VIDEO:{empty}] [FILE:{large}] [IMAGE:{_workDir}/missing.png] [FILE:relative.pdf]");

        Assert.Empty(files);
        Assert.Equal(
            [
                AgentTransport.FileUnconfirmedNotice, AgentTransport.FileUnconfirmedNotice, AgentTransport.VideoUnconfirmedNotice,
                AgentTransport.FileUnconfirmedNotice, AgentTransport.PhotoUnconfirmedNotice, AgentTransport.FileUnconfirmedNotice,
            ],
            notices);
        Assert.Equal(6, _refusals.Count);
        Assert.DoesNotContain(notices, n => n.Contains('/'));
    }

    /// <summary>The bytes the upload sends are the ones fingerprinted, read once.</summary>
    [Fact]
    public async Task AnUnchangedFile_IsReadBack()
    {
        var path = await FileAsync("clip.mp4", [1, 2, 3, 4]);
        var file = Assert.IsType<LocalReplyMedia>(Assert.Single((await ExtractAsync($"[VIDEO:{path}]")).Files));

        Assert.Equal([1, 2, 3, 4], await ClientReplyFiles.ReadUnchangedAsync(file, _workDir, CancellationToken.None));
    }

    /// <summary>
    /// AC2: a file that changed after the turn ended is not sent — a same-size replacement whose
    /// SHA-256 no longer matches, an emptied file, a swap for a link out of the allowed directories,
    /// and a file that is gone.
    /// </summary>
    [Theory]
    [InlineData("same-size")]
    [InlineData("emptied")]
    [InlineData("swapped")]
    [InlineData("deleted")]
    public async Task AChangedFile_IsNotReadBack(string change)
    {
        var path = await FileAsync("report.pdf", [1, 2, 3, 4]);
        var file = Assert.IsType<LocalReplyMedia>(Assert.Single((await ExtractAsync($"[FILE:{path}]")).Files));

        switch (change)
        {
            case "same-size": await File.WriteAllBytesAsync(path, [4, 3, 2, 1]); break;
            case "emptied": await File.WriteAllBytesAsync(path, []); break;
            case "swapped": File.Delete(path); File.CreateSymbolicLink(path, "/etc/passwd"); break;
            default: File.Delete(path); break;
        }

        Assert.Null(await ClientReplyFiles.ReadUnchangedAsync(file, _workDir, CancellationToken.None));
    }
}
