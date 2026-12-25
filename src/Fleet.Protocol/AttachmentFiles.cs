namespace Fleet.Protocol;

/// <summary>
/// Attachments that are not one of the four image types: any other file a person sends.
/// </summary>
/// <remarks>
/// <para>
/// An image is sniffed, bounded by pixels and handed to a model as a picture. A file is none of
/// those things: the chat service stores its bytes without reading them, records a type it chose
/// itself, and the agent gets it as a path it may open with its own tools.
/// </para>
/// <para>
/// <b>Nothing the client declared is ever stored or served as a type.</b> A file is one of
/// <see cref="ServedTypes"/>, chosen by <see cref="SniffFileType"/> from its first bytes, and
/// <see cref="GenericContentType"/> when they are not recognised (#847). The download route adds <c>Content-Disposition: attachment</c>,
/// <c>nosniff</c> and a sandboxing policy, so a file is saved, never rendered, in the one origin
/// that holds the owner's session.
/// </para>
/// <para>
/// The file's NAME is the one client-supplied thing that travels, and only two reduced forms of it
/// leave: the extension, when it is on <see cref="Extensions"/>, so the agent's tools know what
/// they are opening; and a name with every separator and control character removed, for the saved
/// download. Neither ever reaches a filesystem path on the server, which is named by the
/// attachment's id alone.
/// </para>
/// </remarks>
public static class AttachmentFiles
{
    /// <summary>The <c>kind</c> a client reserves a non-image file with.</summary>
    public const string FileKind = "file";

    /// <summary>What every file is recorded and served as, unless its bytes are a PDF's.</summary>
    public const string GenericContentType = "application/octet-stream";

    public const string PdfContentType = "application/pdf";

    /// <summary>
    /// South response header carrying the extension the agent names its copy with. Always a member
    /// of <see cref="Extensions"/> or <see cref="UnknownExtension"/>, and checked again on arrival.
    /// </summary>
    public const string ExtensionHeader = "X-Fleet-Attachment-Extension";

    /// <summary>
    /// South request header an agent sends when it knows what to do with a file that is not an
    /// image. An agent built before files hands everything it fetches to the model as a picture,
    /// so the chat service serves it images only: to that agent a file is "not available", which
    /// it already reports to the person, instead of a turn that fails on a picture that is not one.
    /// </summary>
    public const string AcceptsFilesHeader = "X-Fleet-Accepts-Files";

    /// <summary>
    /// South request header carrying the lowercase hex SHA-256 of an agent's reply-file upload
    /// (#847). The service hashes what arrives and refuses a mismatch.
    /// </summary>
    public const string ContentSha256Header = "X-Content-SHA256";

    /// <summary>The extension of a file whose own is not on the list.</summary>
    public const string UnknownExtension = ".bin";

    /// <summary>
    /// Extensions an agent's copy may carry. A list, not a pattern: an extension decides which tool
    /// opens a file and how a shell treats it, so only ones someone chose are passed on.
    /// </summary>
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.Ordinal)
    {
        // text and data
        ".txt", ".md", ".log", ".csv", ".tsv", ".json", ".jsonl", ".ndjson", ".xml", ".yaml", ".yml",
        ".toml", ".ini", ".conf", ".diff", ".patch", ".tex", ".rst",
        // documents
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".rtf", ".odt", ".ods", ".odp", ".epub",
        // code
        ".html", ".htm", ".css", ".js", ".mjs", ".ts", ".tsx", ".jsx", ".py", ".ipynb", ".cs", ".csproj",
        ".go", ".rs", ".java", ".kt", ".swift", ".rb", ".php", ".sh", ".sql", ".c", ".h", ".cpp", ".hpp",
        ".proto", ".tf", ".gradle", ".lua", ".r",
        // archives
        ".zip", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".7z",
        // media a model cannot be shown here but a tool can open
        ".mp3", ".wav", ".m4a", ".ogg", ".oga", ".flac", ".mp4", ".mov", ".webm", ".mkv",
        ".heic", ".heif", ".svg", ".bmp", ".tif", ".tiff", ".avif",
    };

    /// <summary>
    /// The extension of <paramref name="fileName"/>, lower-cased, when it is on the list; otherwise
    /// <see cref="UnknownExtension"/>.
    /// </summary>
    public static string SafeExtension(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return UnknownExtension;

        var dot = fileName.LastIndexOf('.');
        if (dot < 0 || dot == fileName.Length - 1) return UnknownExtension;

        var extension = fileName[dot..].ToLowerInvariant();
        return Extensions.Contains(extension) ? extension : UnknownExtension;
    }

    /// <summary>
    /// <paramref name="extension"/> when it is one this system issues; otherwise
    /// <see cref="UnknownExtension"/>. What the receiving side applies to a header it did not write.
    /// </summary>
    public static string KnownExtensionOrUnknown(string? extension) =>
        extension is not null && Extensions.Contains(extension) ? extension : UnknownExtension;

    /// <summary>
    /// A name safe to offer a browser for the saved file: no path, no control characters, no quotes,
    /// at most 120 characters. Null when nothing usable is left.
    /// </summary>
    public static string? SafeDownloadName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        // The last path segment only: a name is not a place.
        var name = fileName[(fileName.LastIndexOfAny(['/', '\\']) + 1)..];

        var kept = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsControl(c) || c is '"' or '\'' or ';' or '%' or '<' or '>' or ':' or '|' or '?' or '*') continue;
            kept.Append(c);
        }

        var cleaned = kept.ToString().Trim().TrimStart('.');
        if (cleaned.Length == 0) return null;

        return cleaned.Length <= 120 ? cleaned : cleaned[..120];
    }

    /// <summary>True when the bytes begin as a PDF does.</summary>
    public static bool LooksLikePdf(ReadOnlySpan<byte> prefix) => prefix.StartsWith("%PDF-"u8);

    /// <summary>
    /// Every type an attachment is ever recorded or served as (#847): the four images, the media a
    /// browser plays, PDF, and <see cref="GenericContentType"/> for everything else. Never HTML,
    /// never SVG, never a type a client or an agent named.
    /// </summary>
    public static readonly IReadOnlySet<string> ServedTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif",
        "video/mp4", "video/webm",
        "audio/mpeg", "audio/ogg", "audio/wav", "audio/mp4",
        PdfContentType, GenericContentType,
    };

    /// <summary>
    /// The type of a file that is not one of the four images, from its first bytes alone (#847).
    /// </summary>
    /// <remarks>
    /// Container magic only, never a decode. What is not recognised is
    /// <see cref="GenericContentType"/>: HTML, SVG and Matroska included, so the one origin that
    /// holds the owner's session never renders them. The caller sniffs images first.
    /// </remarks>
    public static string SniffFileType(ReadOnlySpan<byte> prefix)
    {
        if (LooksLikePdf(prefix)) return PdfContentType;

        // ISO base media: a box size, "ftyp", then the major brand. HEIF and AVIF images share the
        // container and are not a video.
        if (prefix.Length >= 12 && prefix.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = prefix.Slice(8, 4);
            if (brand.SequenceEqual("M4A "u8) || brand.SequenceEqual("M4B "u8)) return "audio/mp4";
            foreach (var image in ImageBrands)
                if (brand.SequenceEqual(image)) return GenericContentType;
            return "video/mp4";
        }

        // EBML: WebM and Matroska share it and differ by the header's DocType. Only WebM is a type
        // a browser is promised to play.
        if (EbmlDocType(prefix) is { } docType)
            return docType.AsSpan().SequenceEqual("webm"u8) ? "video/webm" : GenericContentType;

        if (prefix.StartsWith("OggS"u8)) return "audio/ogg";

        if (prefix.Length >= 12 && prefix.StartsWith("RIFF"u8) && prefix.Slice(8, 4).SequenceEqual("WAVE"u8))
            return "audio/wav";

        // MP3: an ID3 tag, or an MPEG audio frame sync with a defined version and layer (layer 00
        // is AAC's ADTS, which is not MPEG audio).
        if (prefix.StartsWith("ID3"u8)) return "audio/mpeg";
        if (prefix.Length >= 2 && prefix[0] == 0xFF && (prefix[1] & 0xE0) == 0xE0
            && ((prefix[1] >> 3) & 0x3) != 0x1 && ((prefix[1] >> 1) & 0x3) != 0x0)
            return "audio/mpeg";

        return GenericContentType;
    }

    private static readonly byte[][] ImageBrands =
        ["heic"u8.ToArray(), "heix"u8.ToArray(), "mif1"u8.ToArray(), "msf1"u8.ToArray(), "avif"u8.ToArray(), "avis"u8.ToArray()];

    /// <summary>The EBML header's DocType, or null when the bytes are not EBML or it is not in reach.</summary>
    private static byte[]? EbmlDocType(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < 5 || !prefix.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])) return null;

        var at = 4;
        if (!TryReadVint(prefix, ref at, out _)) return null;

        // The header's children all have two-byte ids starting 0x42; anything else ends the walk.
        while (at + 2 < prefix.Length && prefix[at] == 0x42)
        {
            var id = prefix[at + 1];
            at += 2;
            if (!TryReadVint(prefix, ref at, out var size) || size > prefix.Length - at) return null;
            if (id == 0x82) return prefix.Slice(at, (int)size).ToArray();
            at += (int)size;
        }

        return null;
    }

    /// <summary>An EBML variable-length integer: its length is the leading zero bits of the first byte, plus one.</summary>
    private static bool TryReadVint(ReadOnlySpan<byte> bytes, ref int at, out long value)
    {
        value = 0;
        if (at >= bytes.Length || bytes[at] == 0) return false;

        var length = System.Numerics.BitOperations.LeadingZeroCount((uint)bytes[at]) - 23;
        if (at + length > bytes.Length) return false;

        value = bytes[at] & (0xFF >> length);
        for (var i = 1; i < length; i++) value = (value << 8) | bytes[at + i];
        at += length;
        return true;
    }
}
