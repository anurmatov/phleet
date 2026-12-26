namespace Fleet.Shared;

/// <summary>
/// What the orchestrator, which stores the pictures of people and agents, and the chat service,
/// which hands them on to a room, have to agree on (#878).
/// </summary>
public static class Avatars
{
    /// <summary>Whose picture it is: the two kinds an owner can be.</summary>
    public const string User = "user";
    public const string Agent = "agent";

    /// <summary>The most bytes one may have. Clients scale to 256×256 first, which is far below it.</summary>
    public const int MaxBytes = 512 * 1024;

    /// <summary>The most pixels its header may declare.</summary>
    public const long MaxPixels = 2048 * 2048;

    /// <summary>
    /// Where the chat service reads them, with its <see cref="SignIn.CheckTokenPurpose"/> token:
    /// here the version of each, and one picture at <c>/{kind}/{id}</c>.
    /// </summary>
    public const string InternalPath = "/internal/avatars";

    // What every answer with a picture carries. It is never a document: nothing in it runs, and
    // nobody but the person who asked keeps a copy.
    public const string ContentSecurityPolicy = "default-src 'none'; sandbox";
    public const string CacheControl = "private, max-age=300, must-revalidate";

    /// <summary>The types a picture is stored and served as.</summary>
    public static bool IsServed(string? contentType) => contentType is "image/png" or "image/jpeg" or "image/webp";

    /// <summary>The mounted file names an agent's own picture can take in its read-only skills directory (#899).</summary>
    public static readonly IReadOnlyList<string> FileNames = ["avatar.png", "avatar.jpg", "avatar.webp"];

    /// <summary>The mounted file name for a served avatar content type, or null.</summary>
    public static string? FileNameFor(string? contentType) => contentType switch
    {
        "image/png" => "avatar.png",
        "image/jpeg" => "avatar.jpg",
        "image/webp" => "avatar.webp",
        _ => null,
    };

    /// <summary>
    /// The type of <paramref name="bytes"/>, or null when they may not be a picture here: anything but
    /// a PNG, a JPEG or a WebP, and one whose header does not say how large it is or says too large.
    /// </summary>
    /// <remarks>Reads headers only; the picture is never decoded.</remarks>
    public static string? AcceptedType(byte[] bytes)
    {
        var sniffed = ImageSniffer.Sniff(bytes);
        if (!IsServed(sniffed.ContentType)) return null;

        var pixels = sniffed.ContentType == "image/jpeg"
            ? ImageSniffer.TryReadJpegPixels(new MemoryStream(bytes, writable: false))
            : sniffed.Pixels;
        return pixels is > 0 and <= MaxPixels ? sniffed.ContentType : null;
    }

    /// <summary>What a client puts in <c>?v=</c>, so a new picture is not read from its cache.</summary>
    public static string VersionOf(string sha256) => sha256[..12];
}
