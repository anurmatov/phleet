using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Fleet.Telegram.Services;

/// <summary>
/// Fetches files from internal MinIO for <c>send_message</c>.
/// Accepts MinIO keys (<c>share/agent/file.png</c>, <c>fleet/share/agent/file.png</c>),
/// internal MinIO URLs (<c>http://fleet-minio:9000/share/...</c>), or the configured
/// <c>Minio:PublicUrl</c>, and rewrites them strictly to the configured internal endpoint.
/// Arbitrary external hosts, redirects, and path traversal are rejected.
/// </summary>
public sealed class MinioFileFetcher
{
    public const string HttpClientName = "MinioFileFetcher";
    public const string DefaultEndpoint = "http://fleet-minio:9000";
    public const string DefaultBucketName = "share";

    /// <summary>Telegram Bot API upload limits: 10 MiB for photos, 50 MiB for videos and documents.</summary>
    public const int MaxPhotoBytes = 10 * 1024 * 1024;
    public const int MaxVideoBytes = 50 * 1024 * 1024;
    public const int MaxDocumentBytes = 50 * 1024 * 1024;

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".webm",
    };

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly Uri? _publicUrl;
    private readonly string _defaultBucket;
    private readonly ILogger<MinioFileFetcher> _logger;

    public MinioFileFetcher(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<MinioFileFetcher> logger)
        : this(
            httpClientFactory.CreateClient(HttpClientName),
            configuration["Minio:Endpoint"] ?? configuration["MINIO_ENDPOINT"] ?? DefaultEndpoint,
            configuration["Minio:PublicUrl"] ?? configuration["MINIO_PUBLIC_URL"],
            configuration["Minio:DefaultBucket"] ?? configuration["MINIO_DEFAULT_BUCKET"] ?? DefaultBucketName,
            logger)
    {
    }

    public MinioFileFetcher(
        HttpClient httpClient,
        string endpoint,
        string? publicUrl,
        string defaultBucket,
        ILogger<MinioFileFetcher> logger)
    {
        _http = httpClient;
        _logger = logger;
        _defaultBucket = string.IsNullOrWhiteSpace(defaultBucket) ? DefaultBucketName : defaultBucket.Trim('/');

        if (!Uri.TryCreate(endpoint.TrimEnd('/') + "/", UriKind.Absolute, out var parsedEndpoint)
            || (parsedEndpoint.Scheme != Uri.UriSchemeHttp && parsedEndpoint.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"Invalid Minio:Endpoint '{endpoint}'", nameof(endpoint));
        _endpoint = parsedEndpoint;

        if (!string.IsNullOrWhiteSpace(publicUrl)
            && Uri.TryCreate(publicUrl.TrimEnd('/') + "/", UriKind.Absolute, out var parsedPublic)
            && (parsedPublic.Scheme == Uri.UriSchemeHttp || parsedPublic.Scheme == Uri.UriSchemeHttps))
        {
            _publicUrl = parsedPublic;
        }
    }

    /// <summary>
    /// Resolves <paramref name="fileUrl"/> to an internal MinIO URI under the configured endpoint.
    /// Rejects non-MinIO hosts, query strings, fragments, backslashes, and <c>.</c>/<c>..</c> segments.
    /// </summary>
    public bool TryResolve(string? fileUrl, out Uri? internalUri, out string fileName, out string error)
    {
        internalUri = null;
        fileName = "file";
        error = string.Empty;

        var raw = fileUrl?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            error = "file_url is empty";
            return false;
        }

        if (raw.IndexOfAny(['?', '#', '\\']) >= 0 || raw.Any(char.IsControl))
        {
            error = "file_url contains invalid characters";
            return false;
        }

        string relativePath;
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var parsed)
                || !string.IsNullOrEmpty(parsed.UserInfo)
                || !string.IsNullOrEmpty(parsed.Query)
                || !string.IsNullOrEmpty(parsed.Fragment))
            {
                error = "file_url is not a valid URL";
                return false;
            }

            if (SameOrigin(parsed, _endpoint))
            {
                relativePath = ExtractRawPath(raw).TrimStart('/');
            }
            else if (_publicUrl is not null && SameOrigin(parsed, _publicUrl))
            {
                var path = ExtractRawPath(raw).TrimStart('/');
                relativePath = path.StartsWith(_defaultBucket + "/", StringComparison.OrdinalIgnoreCase)
                    ? path
                    : $"{_defaultBucket}/{path}";
            }
            else
            {
                error = $"file_url must point to internal MinIO (e.g. {_defaultBucket}/agent/file.png or {_endpoint}{_defaultBucket}/...)";
                return false;
            }
        }
        else if (raw.Contains("://", StringComparison.Ordinal))
        {
            error = "file_url scheme is not allowed";
            return false;
        }
        else
        {
            relativePath = raw.TrimStart('/');
            // Agents commonly copy mc paths like "fleet/share/agent/file.png"
            if (relativePath.StartsWith("fleet/", StringComparison.OrdinalIgnoreCase))
                relativePath = relativePath["fleet/".Length..];
        }

        var segments = relativePath.Split('/', StringSplitOptions.None);
        if (segments.Length < 2)
        {
            error = $"file_url must include bucket and object key (e.g. {_defaultBucket}/agent/file.png)";
            return false;
        }

        var normalizedSegments = new string[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (string.IsNullOrEmpty(seg))
            {
                error = "file_url path contains empty segments";
                return false;
            }

            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(seg);
            }
            catch (UriFormatException)
            {
                error = "file_url contains malformed percent-encoding";
                return false;
            }

            if (decoded is "." or ".."
                || decoded.Contains('/')
                || decoded.Contains('\\')
                || decoded.Any(char.IsControl))
            {
                error = "file_url path traversal is not allowed";
                return false;
            }

            normalizedSegments[i] = Uri.EscapeDataString(decoded);
        }

        internalUri = new Uri(_endpoint, string.Join('/', normalizedSegments));
        var lastDecoded = Uri.UnescapeDataString(segments[^1]);
        fileName = string.IsNullOrWhiteSpace(lastDecoded) ? "file" : lastDecoded;
        return true;
    }

    public async Task<MinioFetchResult> FetchAsync(string fileUrl, string? fileType, CancellationToken ct)
    {
        var normalizedType = string.IsNullOrWhiteSpace(fileType) ? "auto" : fileType.Trim().ToLowerInvariant();
        if (normalizedType is not ("auto" or "photo" or "video" or "document"))
            return MinioFetchResult.Fail($"Invalid file_type '{fileType}' — expected 'auto', 'photo', 'video', or 'document'");

        if (!TryResolve(fileUrl, out var uri, out var fileName, out var resolveError))
            return MinioFetchResult.Fail(resolveError);

        var maxBytes = normalizedType switch
        {
            "photo" => MaxPhotoBytes,
            "video" => MaxVideoBytes,
            _ => MaxDocumentBytes,
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(FetchTimeout);

        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(uri!, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to fetch {Uri} from MinIO", uri);
            return MinioFetchResult.Fail($"Failed to fetch file from MinIO: {ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                return MinioFetchResult.Fail($"MinIO returned HTTP {(int)response.StatusCode} for {uri!.AbsolutePath.TrimStart('/')}");

            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
                return MinioFetchResult.Fail($"File size ({contentLength} bytes) exceeds {maxBytes / (1024 * 1024)} MiB limit for {normalizedType}");

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            long total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk, timeoutCts.Token);
                if (read == 0) break;
                total += read;
                if (total > maxBytes)
                    return MinioFetchResult.Fail($"File size exceeds {maxBytes / (1024 * 1024)} MiB limit for {normalizedType}");
                buffer.Write(chunk, 0, read);
            }

            if (total == 0)
                return MinioFetchResult.Fail("File in MinIO is empty (0 bytes)");

            var bytes = buffer.ToArray();
            var kind = normalizedType switch
            {
                "photo" => TelegramAttachmentKind.Photo,
                "video" => TelegramAttachmentKind.Video,
                "document" => TelegramAttachmentKind.Document,
                _ => DetectKind(fileName, bytes.Length),
            };

            return MinioFetchResult.Ok(bytes, fileName, kind);
        }
    }

    private static string ExtractRawPath(string rawUrl)
    {
        var schemeEnd = rawUrl.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return string.Empty;
        var pathStart = rawUrl.IndexOf('/', schemeEnd + 3);
        return pathStart < 0 ? string.Empty : rawUrl[pathStart..];
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    private static TelegramAttachmentKind DetectKind(string fileName, int length)
    {
        var extension = Path.GetExtension(fileName);
        if (PhotoExtensions.Contains(extension) && length <= MaxPhotoBytes) return TelegramAttachmentKind.Photo;
        if (VideoExtensions.Contains(extension) && length <= MaxVideoBytes) return TelegramAttachmentKind.Video;
        return TelegramAttachmentKind.Document;
    }
}

/// <summary>Which Bot API method an attachment is sent with.</summary>
public enum TelegramAttachmentKind
{
    Document,
    Photo,
    Video,
}

public sealed record MinioFetchResult(
    bool Success, byte[]? Bytes, string FileName, TelegramAttachmentKind Kind, string? Error)
{
    public static MinioFetchResult Ok(byte[] bytes, string fileName, TelegramAttachmentKind kind) =>
        new(true, bytes, fileName, kind, null);

    public static MinioFetchResult Fail(string error) =>
        new(false, null, string.Empty, TelegramAttachmentKind.Document, error);
}
