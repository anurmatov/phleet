using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Caching.Memory;

namespace Fleet.Comms.Routes;

internal sealed record LinkPreview(
    string Url, string? CanonicalUrl, string? Title, string? Description, string? SiteName, string? ImageUrl);

internal sealed class LinkPreviewClient(HttpClient http, TimeProvider time) : IDisposable
{
    private const int MaxBody = 512 * 1024;
    private const int MaxUrl = 2048;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 500 });
    private readonly SemaphoreSlim _slots = new(8);

    public static LinkPreviewClient Create(TimeProvider time) => new(new HttpClient(CreateHandler()), time);

    internal static SocketsHttpHandler CreateHandler(
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        MaxResponseDrainSize = 0,
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectCallback = async (context, ct) =>
        {
            var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
            var addresses = IPAddress.TryParse(host, out var literal)
                ? [literal]
                : await (resolve ?? ((name, token) => Dns.GetHostAddressesAsync(name, token)))(host, ct);

            // Fail closed on mixed answers. Pin the connection to a checked address, not the DNS name.
            if (addresses.Length == 0 || addresses.Any(ip => !IsPublic(ip)))
                throw new HttpRequestException("Link preview destination is not public.");

            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException)
                {
                    socket.Dispose();
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw new HttpRequestException("Link preview destination could not be reached.");
        },
    };

    internal static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 or >= 224
                || b[0] == 100 && b[1] is >= 64 and <= 127
                || b[0] == 169 && b[1] == 254
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99)
                || b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100)
                || b[0] == 203 && b[1] == 0 && b[2] == 113);
        }

        // Global unicast only; exclude special assignments and IPv4 transition ranges within it.
        return ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId == 0
            && (b[0] & 0xe0) == 0x20
            && !(b[0] == 0x20 && (b[1] == 0x02 || b[1] == 0x01 &&
                (b[2] < 0x02 || b[2] == 0x0d && b[3] == 0xb8)))
            && !(b[0] == 0x3f && b[1] == 0xff && b[2] < 0x10);
    }

    private static bool Allowed(Uri uri) => uri.IsAbsoluteUri && uri.AbsoluteUri.Length <= MaxUrl
        && uri.Scheme is "http" or "https" && uri.Port is 80 or 443
        && uri.UserInfo.Length == 0 && !Regex.IsMatch(uri.OriginalString, @"^\s*https?://[^/?#\\]*@", RegexOptions.IgnoreCase)
        && (IPAddress.TryParse(uri.IdnHost, out var address) ? IsPublic(address)
            : uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.TrimEnd('.').Contains('.'));

    private sealed record Cached(LinkPreview? Value, long Timestamp)
    {
        public TimeSpan Ttl => TimeSpan.FromMinutes(Value is null ? 5 : 60);
    }

    public async Task<LinkPreview?> GetAsync(string? raw, CancellationToken ct)
    {
        if (raw is null || raw.Length > MaxUrl || !Uri.TryCreate(raw, UriKind.Absolute, out var url) || !Allowed(url))
            return null;

        url = new UriBuilder(url) { Fragment = "" }.Uri;
        var key = url.AbsoluteUri;
        if (_cache.TryGetValue<Cached>(key, out var hit) && hit is not null && time.GetElapsedTime(hit.Timestamp) < hit.Ttl)
            return hit.Value;

        // Do not queue arbitrary numbers of outbound requests under load.
        if (!_slots.Wait(0, ct)) return null;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            var match = (url.IdnHost.ToLowerInvariant().TrimEnd('.') is "x.com" or "www.x.com" or "twitter.com" or "www.twitter.com")
                ? Regex.Match(url.AbsolutePath, @"^/([a-zA-Z0-9_]{1,15})/status/([0-9]{1,20})/?$")
                : Match.Empty;

            using var htmlBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            if (match.Success) htmlBudget.CancelAfter(TimeSpan.FromSeconds(2));
            var preview = await TryReadAsync(url, ReadHtmlAsync, htmlBudget.Token);
            if (match.Success && (preview?.Description is null || preview.Title is null or "X" or "Twitter"))
            {
                var fx = new Uri($"https://api.fxtwitter.com/{match.Groups[1]}/status/{match.Groups[2]}");
                preview = await TryReadAsync(fx, (response, _, token) => ReadTweetAsync(response, url, token), budget.Token)
                    ?? preview;
            }

            ct.ThrowIfCancellationRequested();
            if (preview is not null) preview = preview with { Url = key };
            var entry = new Cached(preview, time.GetTimestamp());
            _cache.Set(key, entry, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = entry.Ttl });
            return preview;
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<LinkPreview?> TryReadAsync(Uri url,
        Func<HttpResponseMessage, Uri, CancellationToken, Task<LinkPreview?>> read, CancellationToken ct)
    {
        try
        {
            var current = url;
            for (var redirects = 0; ; redirects++)
            {
                ct.ThrowIfCancellationRequested();
                if (!Allowed(current)) return null;
                using var response = await http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects == 3 || response.Headers.Location is not { } location
                        || !Uri.TryCreate(current, location, out var target)) return null;
                    current = target;
                    continue;
                }
                return response.IsSuccessStatusCode ? await read(response, current, ct) : null;
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        var length = content.Headers.ContentLength;
        if (length > MaxBody) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        var bytes = new byte[MaxBody];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), ct);
            if (read == 0) break;
            count += read;
        }
        return count < MaxBody || length == MaxBody ? bytes[..count] : null;
    }

    private static async Task<LinkPreview?> ReadHtmlAsync(HttpResponseMessage response, Uri final, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not ("text/html" or "application/xhtml+xml")
            || await ReadBodyAsync(response.Content, ct) is not { } bytes)
            return null;

        using var input = new MemoryStream(bytes, writable: false);
        using var doc = await new HtmlParser().ParseDocumentAsync(input, ct);
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in doc.QuerySelectorAll("head meta[content]"))
        {
            if ((element.GetAttribute("property") ?? element.GetAttribute("name")) is { } key
                && element.GetAttribute("content") is { } value && !string.IsNullOrWhiteSpace(value))
                meta.TryAdd(key, value);
        }

        string? Get(string key) => meta.GetValueOrDefault(key);
        var title = Clean(Get("og:title") ?? Get("twitter:title") ?? doc.Title, 200);
        var description = Clean(Get("og:description") ?? Get("twitter:description") ?? Get("description"), 400);
        var siteName = Clean(Get("og:site_name"), 80);
        var image = SafeUrl(final, Get("og:image") ?? Get("twitter:image"), httpsOnly: true);
        var canonical = SafeUrl(final, doc.QuerySelector("head link[rel~='canonical']")?.GetAttribute("href") ?? Get("og:url"));
        return title is null && description is null && image is null && siteName is null
            ? null : new(final.AbsoluteUri, canonical, title, description, siteName, image);
    }

    private static async Task<LinkPreview?> ReadTweetAsync(HttpResponseMessage response, Uri url, CancellationToken ct)
    {
        if (await ReadBodyAsync(response.Content, ct) is not { } bytes) return null;
        using var doc = JsonDocument.Parse(bytes);
        if (!doc.RootElement.TryGetProperty("tweet", out var tweet)) return null;
        var title = tweet.TryGetProperty("author", out var author) ? Clean(Text(author, "name"), 200) : null;
        var description = Clean(Text(tweet, "text"), 400);
        var thumbnail = default(string);
        if (tweet.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object
            && media.TryGetProperty("all", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                thumbnail = SafeUrl(url, Text(item, "thumbnail_url") ?? Text(item, "url"), httpsOnly: true);
                if (thumbnail is not null) break;
            }
        }
        return title is null && description is null && thumbnail is null
            ? null : new(url.AbsoluteUri, null, title, description, "X", thumbnail);
    }

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? SafeUrl(Uri basis, string? raw, bool httpsOnly = false) =>
        !string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(basis, raw, out var uri) && Allowed(uri)
        && (!httpsOnly || uri.Scheme == "https") ? uri.AbsoluteUri : null;

    private static string? Clean(string? value, int max)
    {
        if (value is null) return null;
        var clean = Regex.Replace(value, @"[\s\p{Cc}]+", " ").Trim();
        if (clean.Length == 0) return null;
        if (clean.Length <= max) return clean;
        return clean[..(char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max)];
    }

    public void Dispose()
    {
        http.Dispose();
        _cache.Dispose();
        _slots.Dispose();
    }
}
