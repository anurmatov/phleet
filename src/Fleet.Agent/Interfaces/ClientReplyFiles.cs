using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Fleet.Agent.Models;
using Fleet.Protocol;

namespace Fleet.Agent.Interfaces;

/// <summary>
/// The attachments a first-party (<c>client</c> channel) reply's <c>[IMAGE:]</c>, <c>[VIDEO:]</c> and
/// <c>[FILE:]</c> markers name, including captured MCP images.
/// </summary>
/// <remarks>
/// <para>
/// A marker is text the model wrote, so a file is confined exactly as a Telegram one is
/// (<see cref="LocalReplyFile.Resolve"/>: the working and temp directories, every link resolved),
/// and is at most the chat service's 8 MiB per-file cap. What is accepted is fingerprinted when the
/// turn ends; the upload reads the file again and sends nothing unless the bytes still match.
/// </para>
/// <para>
/// A file that is refused, or that changes before it is sent, is reported to the person with the
/// same fixed sentence Telegram uses. Never the path, never why: the reason goes to the agent's log.
/// </para>
/// </remarks>
internal static partial class ClientReplyFiles
{
    // The Telegram reply markers' shape (AgentTransport), with the kind and the path captured apart.
    [GeneratedRegex(@"\[(IMAGE|VIDEO|FILE):(.+?)\]")]
    private static partial Regex Marker();

    /// <summary>
    /// The reply's accepted attachments in marker order and their fixed refusal notices.
    /// </summary>
    public static async Task<(IReadOnlyList<ReplyMedia> Files, IReadOnlyList<string> Notices)> ExtractAsync(
        string text, string workDir, Action<string> logRefusal, CancellationToken ct,
        IReadOnlyList<McpReplyImage>? images = null)
    {
        var files = new SortedDictionary<int, ReplyMedia>();
        var notices = new List<string>();

        foreach (var (position, image) in McpImageMarkers.ResolveReferences(text, images ?? []))
        {
            if (image is null || image.Bytes.LongLength is 0 or > ProtocolLimits.MaxAttachmentBytes)
            {
                logRefusal(image is null ? "MCP image reference unavailable" : "MCP image empty or over the 8 MiB chat attachment limit");
                if (!notices.Contains(AgentTransport.PhotoUnconfirmedNotice))
                    notices.Add(AgentTransport.PhotoUnconfirmedNotice);
                continue;
            }

            files.Add(position, new InMemoryReplyImage(image.Bytes, image.FileName, image.ContentType,
                Convert.ToHexStringLower(SHA256.HashData(image.Bytes))));
        }

        foreach (Match marker in Marker().Matches(text))
        {
            var path = marker.Groups[2].Value.Trim();
            var kind = marker.Groups[1].Value switch
            {
                "IMAGE" => AttachmentKind.Image,
                "VIDEO" => AttachmentKind.Video,
                _ => AttachmentKind.Document,
            };

            if (kind == AttachmentKind.Image
                && (path.Equals("mcp", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase)))
                continue;

            var resolved = LocalReplyFile.Resolve(path, Roots(workDir), out var refusal);
            var bytes = resolved is null ? null : await ReadBoundedAsync(resolved, ct);

            if (resolved is null || bytes is null)
            {
                logRefusal(resolved is null ? refusal : "over the 8 MiB chat attachment limit");
                notices.Add(NoticeFor(kind));
                continue;
            }

            files.Add(marker.Index, new LocalReplyMedia(kind, resolved, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }

        return (files.Values.ToArray(), notices);
    }

    /// <summary>
    /// The file's bytes, read once, when it is still the one fingerprinted: the same confined real
    /// path, the same size and the same SHA-256. Null when anything differs — a swapped link, an
    /// emptied file, or a same-size replacement.
    /// </summary>
    public static async Task<byte[]?> ReadUnchangedAsync(LocalReplyMedia file, string workDir, CancellationToken ct)
    {
        if (LocalReplyFile.Resolve(file.Path, Roots(workDir), out _) != file.Path) return null;

        var bytes = await ReadBoundedAsync(file.Path, ct);
        if (bytes is null || bytes.LongLength != file.ByteSize) return null;

        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(bytes))),
            System.Text.Encoding.ASCII.GetBytes(file.Sha256))
            ? bytes
            : null;
    }

    /// <summary>The fixed sentence the chat is told for a file of this kind that was not sent.</summary>
    public static string NoticeFor(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Image => AgentTransport.PhotoUnconfirmedNotice,
        AttachmentKind.Video => AgentTransport.VideoUnconfirmedNotice,
        _ => AgentTransport.FileUnconfirmedNotice,
    };

    private static string[] Roots(string workDir) => [workDir, Path.GetTempPath()];

    /// <summary>The whole file, or null when it is empty, over 8 MiB, or cannot be read.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            if (stream.Length is 0 or > ProtocolLimits.MaxAttachmentBytes) return null;

            // Bounded by the cap and not by the length read a moment ago: a file that grows while it
            // is read is refused, not read past the cap.
            using var buffer = new MemoryStream((int)stream.Length);
            var chunk = new byte[64 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct);
                if (read == 0) break;
                if (buffer.Length + read > ProtocolLimits.MaxAttachmentBytes) return null;
                buffer.Write(chunk, 0, read);
            }

            return buffer.Length == 0 ? null : buffer.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
