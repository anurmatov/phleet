using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fleet.Agent.Configuration;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// Sends one reply media file to the shared Telegram service (<c>fleet-telegram</c>,
/// <c>POST /v1/media</c>), which uploads it with this agent's own bot (#648). One request per call,
/// 45 seconds, no redirect, no cookie, no retry. Never throws: every result is an outcome code.
/// </summary>
/// <remarks>
/// <para>
/// The destination is bound to the operator-owned anchor file provisioning mounts read-only at
/// <see cref="AnchorPath"/>, read here on every send and never through configuration.
/// <c>Telegram:MediaServiceUrl</c> must name the same scheme, host and port, and the request goes
/// to the anchor's origin plus <see cref="RoutePath"/> only. A missing or mismatched anchor, URL or
/// token is <see cref="ServiceUnconfigured"/> and no request: the bearer never leaves for a
/// destination the operator did not approve.
/// </para>
/// <para>
/// Nothing here logs. A caller may log the outcome code; never the file name, caption, token or a
/// response body.
/// </para>
/// </remarks>
public sealed class TelegramMediaClient : IDisposable
{
    internal const string AnchorPath = "/app/telegram-media-origin";
    internal const string RoutePath = "/v1/media";
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(45);

    private const int MaxMetaBytes = 4096;
    private const int MaxCaptionChars = 1024;
    private const int MaxResponseBytes = 64 * 1024;
    private const int MaxAnchorBytes = 2048;

    // Outcomes the agent decides itself.
    internal const string ServiceUnconfigured = "service_unconfigured";
    internal const string ServiceUnavailable = "service_unavailable";

    // Outcomes of the route (C1). The agent also uses invalid_request and invalid_media for what it
    // refuses before a request, and delivery_unknown for a request with no usable answer.
    internal const string Sent = "sent";
    internal const string InvalidRequest = "invalid_request";
    internal const string AgentCallerRequired = "agent_caller_required";
    internal const string ChatDenied = "chat_denied";
    internal const string BotUnavailable = "bot_unavailable";
    internal const string InvalidMedia = "invalid_media";
    internal const string TelegramRejected = "telegram_rejected";
    internal const string DestinationUnverified = "destination_unverified";
    internal const string DeliveryUnknown = "delivery_unknown";

    /// <summary>The route's outcomes, as the agent's own strings: a body's text is never passed on.</summary>
    private static readonly IReadOnlyDictionary<string, string> RouteOutcomes = new[]
    {
        Sent, InvalidRequest, AgentCallerRequired, ChatDenied, BotUnavailable, InvalidMedia,
        TelegramRejected, DestinationUnverified, DeliveryUnknown,
    }.ToDictionary(o => o, StringComparer.Ordinal);

    private static readonly JsonWriterOptions MetaJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string? _configuredUrl;
    private readonly string? _token;
    private readonly string _anchorPath;
    private readonly TimeSpan _deadline;
    private readonly HttpClient _http;

    public TelegramMediaClient(IOptions<TelegramOptions> telegram) : this(telegram.Value, AnchorPath, handler: null) { }

    /// <summary>
    /// Tests: <paramref name="anchorPath"/> stands in for the mounted anchor and
    /// <paramref name="handler"/> for the network (it is not disposed with the client).
    /// </summary>
    internal TelegramMediaClient(TelegramOptions telegram, string anchorPath, HttpMessageHandler? handler, TimeSpan? deadline = null)
    {
        _configuredUrl = telegram.MediaServiceUrl;
        _token = telegram.MediaServiceToken;
        _anchorPath = anchorPath;
        _deadline = deadline ?? Deadline;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            // A new connection per request: the handler never re-sends a request on a reused one.
            PooledConnectionLifetime = TimeSpan.Zero,
        }, disposeHandler: handler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>
    /// The request URI: the anchor's origin plus <see cref="RoutePath"/>, when the anchor, the
    /// configured URL and the token all agree. Null is <see cref="ServiceUnconfigured"/>.
    /// </summary>
    internal Uri? Endpoint()
    {
        if (!IsToken(_token) || !TryOrigin(_configuredUrl, out var configured)) return null;
        string anchorText;
        try
        {
            var info = new FileInfo(_anchorPath);
            if (!info.Exists || info.Length > MaxAnchorBytes) return null;
            anchorText = File.ReadAllText(_anchorPath, new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true));
        }
        catch (Exception)
        {
            return null;
        }

        // Only a single trailing newline is forgiven; nothing else is trimmed.
        if (anchorText.EndsWith('\n')) anchorText = anchorText[..^1];
        if (!TryOrigin(anchorText, out var anchor) ||
            !string.Equals(anchor.Scheme, configured.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(anchor.IdnHost, configured.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            anchor.Port != configured.Port)
            return null;
        return new UriBuilder(anchor.Scheme, anchor.IdnHost, anchor.Port, RoutePath).Uri;
    }

    /// <summary>
    /// Sends <paramref name="bytes"/> (the snapshot the outbox read) once. Every argument is checked
    /// against the route's rules first, and a request that would be refused is not made.
    /// </summary>
    internal async Task<TelegramMediaResult> SendAsync(long chatId, string kind, string fileName, byte[] bytes,
        string? caption, CancellationToken ct)
    {
        var endpoint = Endpoint();
        if (endpoint is null) return new(ServiceUnconfigured);
        if (!MediaMarkers.IsValidChatId(chatId) ||
            kind is not (MediaMarkers.Photo or MediaMarkers.Video or MediaMarkers.Audio or MediaMarkers.Document) ||
            !TelegramMediaOutbox.IsBasename(fileName) ||
            caption is { Length: 0 or > MaxCaptionChars })
            return new(InvalidRequest);
        if (bytes.Length is 0 or > TelegramMediaOutbox.Limit) return new(InvalidMedia);
        if (!TryMeta(chatId, kind, fileName, caption, out var meta)) return new(InvalidRequest);
        if (ct.IsCancellationRequested) return new(ServiceUnavailable);

        var boundary = Guid.NewGuid().ToString("N");
        using var form = new MultipartFormDataContent(boundary);
        // An unquoted token boundary: every multipart parser reads it.
        form.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);
        var metaPart = new ByteArrayContent(meta);
        metaPart.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        metaPart.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"meta\"" };
        form.Add(metaPart);
        var filePart = new ByteArrayContent(bytes);
        filePart.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        filePart.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"file\"",
            FileName = "\"" + fileName + "\"",
        };
        form.Add(filePart);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = form,
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        // The effective URI is compared again before the bearer is attached.
        if (request.RequestUri is not { } effective || !IsRoute(effective, endpoint))
            return new(ServiceUnconfigured);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.ConnectionClose = true;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_deadline);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            // No connection was made, so nothing was sent.
            return new(ServiceUnavailable);
        }
        catch (Exception)
        {
            // A timeout, a reset or anything else after the request may have reached the service.
            return new(DeliveryUnknown);
        }

        using (response)
        {
            byte[]? body;
            try
            {
                body = await ReadBoundedAsync(response.Content, budget.Token);
            }
            catch (Exception)
            {
                body = null;
            }

            if (Outcome(body) is { } parsed) return parsed;
            return response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                ? new(ServiceUnavailable)
                : new(DeliveryUnknown);
        }
    }

    /// <summary>
    /// The outcome a JSON body names, or null when it names none. <c>sent</c> counts only with every
    /// field the route returns for it; an unknown code may still have uploaded, so it is unknown.
    /// </summary>
    private static TelegramMediaResult? Outcome(byte[]? body)
    {
        if (body is null || body.Length == 0) return null;
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("outcome", out var outcome) ||
                outcome.ValueKind != JsonValueKind.String)
                return null;
            if (!RouteOutcomes.TryGetValue(outcome.GetString()!, out var code) || code == DeliveryUnknown)
                return new(DeliveryUnknown);
            if (code != Sent) return new(code);

            return root.TryGetProperty("message_id", out var id) && id.ValueKind == JsonValueKind.Number &&
                   id.TryGetInt64(out var messageId) && messageId > 0 &&
                   root.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.Number &&
                   date.TryGetInt64(out var unix) && unix is >= 0 and <= 253402300799 &&
                   root.TryGetProperty("file_id", out var fileId) && fileId.ValueKind == JsonValueKind.String &&
                   fileId.GetString() is { Length: > 0 } fileIdText &&
                   root.TryGetProperty("file_unique_id", out var unique) && unique.ValueKind == JsonValueKind.String &&
                   unique.GetString() is { Length: > 0 } uniqueText
                ? new(Sent, messageId, unix, fileIdText, uniqueText)
                : new(DeliveryUnknown);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) return buffer.ToArray();
            if (buffer.Length + read > MaxResponseBytes) return null;
            buffer.Write(chunk, 0, read);
        }
    }

    /// <summary>The <c>meta</c> part (C1): exactly these keys, at most 4 KiB.</summary>
    private static bool TryMeta(long chatId, string kind, string fileName, string? caption, out byte[] meta)
    {
        meta = [];
        try
        {
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output, MetaJson))
            {
                writer.WriteStartObject();
                writer.WriteString("chat_id", chatId.ToString(CultureInfo.InvariantCulture));
                writer.WriteString("kind", kind);
                writer.WriteString("file_name", fileName);
                if (caption is not null) writer.WriteString("caption", caption);
                writer.WriteEndObject();
            }
            if (output.Length > MaxMetaBytes) return false;
            meta = output.ToArray();
            return true;
        }
        catch (Exception)
        {
            // An unpaired surrogate in a caption: refused here rather than sent.
            return false;
        }
    }

    /// <summary>
    /// An absolute http(s) origin: no user info, query or fragment, and no path but "/".
    /// </summary>
    private static bool TryOrigin(string? text, out Uri origin)
    {
        origin = null!;
        if (string.IsNullOrEmpty(text) || text.Length > MaxAnchorBytes ||
            text.Any(c => c <= ' ' || c >= 0x7f || c is '?' or '#' or '@' or '\\'))
            return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.HostNameType == UriHostNameType.Unknown ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/")
            return false;
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return false;
        var path = text.IndexOf('/', scheme + 3);
        if (path >= 0 && path != text.Length - 1) return false;
        origin = uri;
        return true;
    }

    private static bool IsRoute(Uri effective, Uri endpoint) =>
        effective.IsAbsoluteUri &&
        string.Equals(effective.Scheme, endpoint.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(effective.IdnHost, endpoint.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        effective.Port == endpoint.Port &&
        effective.AbsolutePath == RoutePath && effective.Query.Length == 0 && effective.Fragment.Length == 0 &&
        effective.UserInfo.Length == 0;

    /// <summary>A bearer value a header can carry: visible ASCII only.</summary>
    private static bool IsToken(string? token) =>
        token is { Length: > 0 and <= 4096 } && token.All(c => c is > ' ' and < (char)0x7f);

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// One send's outcome code and, for <c>sent</c>, what the route returned about the Telegram message.
/// </summary>
internal sealed record TelegramMediaResult(string Outcome, long MessageId = 0, long Date = 0, string? FileId = null, string? FileUniqueId = null);
