using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Fleet.Orchestrator.Auth;

namespace Fleet.Orchestrator.Endpoints;

public static class MacDisplayEndpoints
{
    private const string Client = "MacDisplay";
    private const string Sequence = "X-Frame-Sequence";
    internal const int MaxBytes = 4 * 1024 * 1024;

    // The only upstream is the private end of an operator-managed SSH tunnel.
    // No DNS, HTTP proxy, redirect or browser-selected destination.
    public static IHttpClientBuilder AddMacDisplay(this IServiceCollection services) =>
        services.AddHttpClient(Client).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(sp =>
        {
            var path = sp.GetRequiredService<IConfiguration>()["MacDisplay:SocketPath"]!;
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
                ActivityHeadersPropagator = null,
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                },
            };
        });

    public static void MapMacDisplayEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (!http.RequestServices.GetRequiredService<CallerAuthenticator>().IsRequired ||
                SetupEndpoints.BrowserOwnerSession(CallerIdentity.Of(http)) is null)
                return Results.StatusCode(403);
            if (http.Request.QueryString.HasValue) return Results.BadRequest();
            return await next(context);
        });

        group.MapGet("/api/mac-display", (IConfiguration config) => Results.Ok(new { enabled = Enabled(config) }));
        group.MapGet("/api/mac-display/frame", Frame);
    }

    private static bool Enabled(IConfiguration config) =>
        Path.IsPathFullyQualified(config["MacDisplay:SocketPath"] ?? "") &&
        Path.IsPathFullyQualified(config["MacDisplay:TokenFile"] ?? "");

    private static async Task<IResult> Frame(HttpContext http, IConfiguration config, IHttpClientFactory clients)
    {
        if (!Enabled(config)) return Results.NotFound();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var ct = timeout.Token;
        try
        {
            var token = (await File.ReadAllTextAsync(config["MacDisplay:TokenFile"]!, ct)).Trim();
            if (token.Length != 64 || !token.All(char.IsAsciiHexDigit)) return Results.StatusCode(503);
            using var client = clients.CreateClient(Client);
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/desktop/frame");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NoContent) return Results.NoContent();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "image/jpeg" ||
                !response.Headers.TryGetValues(Sequence, out var values) ||
                !ulong.TryParse(string.Join(",", values), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                return Results.StatusCode(502);

            await response.Content.LoadIntoBufferAsync(MaxBytes, ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes is not [0xff, 0xd8, .., 0xff, 0xd9]) return Results.StatusCode(502);
            http.Response.Headers[Sequence] = sequence.ToString(CultureInfo.InvariantCulture);
            return Results.Bytes(bytes, "image/jpeg");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                   or OperationCanceledException or ArgumentException)
        {
            return Results.StatusCode(502);
        }
    }
}
