using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fleet.Comms.Auth;
using Fleet.Comms.Configuration;
using Fleet.Comms.Contracts;
using Fleet.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Comms.Routes;

/// <summary>
/// Dictation and reply playback for first-party chat (#827): whole-utterance speech-to-text through
/// <c>fleet-whisper</c> and on-demand text-to-speech through <c>fleet-kokoro-tts</c>.
///
/// <para>Each route is mapped only when its service URL is configured, so an install without speech
/// answers both with a router 404, and <c>GET /v1/session</c> says which ones exist. Both use the
/// north credential and the conversation limiter, like every other north route.</para>
/// </summary>
public static partial class SpeechEndpoints
{
    public const string TranscribeRoute = "POST /v1/speech/transcribe";
    public const string SynthesizeRoute = "POST /v1/speech/synthesize";

    /// <summary>The largest recording accepted.</summary>
    public const long MaxAudioBytes = 8 * 1024 * 1024;

    /// <summary>The longest text accepted for playback, in characters.</summary>
    public const int MaxTextLength = 2000;

    // Multipart framing around the one file part; anything larger is refused before it is read.
    private const long FormOverheadBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapSpeechApi(this IEndpointRouteBuilder app, CommsOptions options)
    {
        if (options.SpeechToTextEnabled)
            app.MapPost("/v1/speech/transcribe", TranscribeAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        if (options.TextToSpeechEnabled)
            app.MapPost("/v1/speech/synthesize", SynthesizeAsync).RequireRateLimiting(ConversationRateLimits.PolicyName);
        return app;
    }

    private static async Task<IResult> TranscribeAsync(
        HttpContext http, ISignInCheck signIn, SpeechClient speech, IOptions<CommsOptions> options, CancellationToken ct)
    {
        if (await NorthEndpoints.AuthenticateAsync(http, signIn, ct) is null)
            return Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status401Unauthorized);

        const long maxBody = MaxAudioBytes + FormOverheadBytes;
        if (http.Request.ContentLength > maxBody)
            return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);
        if (!http.Request.HasFormContentType)
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        // The bound for a body sent without Content-Length: the server refuses past it with 413.
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = maxBody;

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(new FormOptions
            {
                MultipartBodyLengthLimit = maxBody,
                ValueCountLimit = 16,
                BufferBodyLengthLimit = maxBody,
            }, ct);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            // A malformed form is the client's mistake, never a 500.
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);
        }

        var audio = form.Files.GetFile("audio");
        if (audio is null || audio.Length == 0)
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);
        if (audio.Length > MaxAudioBytes)
            return Error(ProtocolErrorCode.PayloadTooLarge, StatusCodes.Status413PayloadTooLarge);

        var text = await speech.TranscribeAsync(options.Value.WhisperServiceUrl, audio, ct);
        return text is null
            ? Error(ProtocolErrorCode.ExecutorError, StatusCodes.Status502BadGateway)
            : Results.Json(new TranscribeResponse { Text = text }, FleetProtocolJson.Options);
    }

    private static async Task<IResult> SynthesizeAsync(
        HttpContext http, ISignInCheck signIn, SpeechClient speech, IOptions<CommsOptions> options, CancellationToken ct)
    {
        if (await NorthEndpoints.AuthenticateAsync(http, signIn, ct) is null)
            return Error(ProtocolErrorCode.Unauthorized, StatusCodes.Status401Unauthorized);

        var body = await NorthEndpoints.ReadBodyAsync<SynthesizeRequest>(http, ct);
        var text = body?.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength)
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        var speakable = Speakable(text);
        if (speakable.Length == 0)
            return Error(ProtocolErrorCode.UnsupportedKind, StatusCodes.Status400BadRequest);

        var config = options.Value;
        var model = string.IsNullOrWhiteSpace(config.KokoroModel) ? CommsOptions.DefaultKokoroModel : config.KokoroModel;
        var audio = await speech.SynthesizeAsync(config.KokoroServiceUrl, model, config.KokoroVoice, speakable, ct);
        if (audio is null)
            return Error(ProtocolErrorCode.ExecutorError, StatusCodes.Status502BadGateway);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Bytes(audio, "audio/mpeg");
    }

    /// <summary>
    /// Markdown as plain speakable text: code blocks dropped, inline code and link and image text
    /// kept, heading, quote and list markers and emphasis removed, whitespace collapsed.
    /// </summary>
    internal static string Speakable(string markdown)
    {
        var text = FencedCode().Replace(markdown, " ");
        text = Image().Replace(text, "$1");
        text = Link().Replace(text, "$1");
        text = InlineCode().Replace(text, "$1");
        text = LineMarker().Replace(text, "");
        text = Emphasis().Replace(text, "");
        return Whitespace().Replace(text, " ").Trim();
    }

    [GeneratedRegex(@"```[\s\S]*?(```|$)|~~~[\s\S]*?(~~~|$)")]
    private static partial Regex FencedCode();
    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Image();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex Link();
    [GeneratedRegex(@"`([^`]*)`")]
    private static partial Regex InlineCode();
    [GeneratedRegex(@"^[ \t]*(?:#{1,6}[ \t]+|>[ \t]?|[-*+][ \t]+|\d+[.)][ \t]+)", RegexOptions.Multiline)]
    private static partial Regex LineMarker();
    [GeneratedRegex(@"\*\*|__|~~|(?<!\w)[*_]|[*_](?!\w)")]
    private static partial Regex Emphasis();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static IResult Error(ProtocolErrorCode code, int status) =>
        Results.Json(ErrorResponse.For(code), FleetProtocolJson.Options, statusCode: status);
}

/// <summary>
/// The speech services' client (#827). Every failure, timeout included, is null to the caller:
/// the route answers 502 and no upstream address or body reaches the client.
/// </summary>
public sealed class SpeechClient(HttpClient http, ILogger<SpeechClient>? logger = null)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async Task<string?> TranscribeAsync(string serviceUrl, IFormFile audio, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var content = new MultipartFormDataContent();
            await using var stream = audio.OpenReadStream();
            using var part = new StreamContent(stream);
            part.Headers.ContentType = MediaTypeHeaderValue.TryParse(audio.ContentType, out var type)
                ? type : new MediaTypeHeaderValue("application/octet-stream");
            var name = Path.GetFileName(audio.FileName);
            content.Add(part, "audio", string.IsNullOrWhiteSpace(name) ? "speech.webm" : name);

            using var response = await http.PostAsync($"{serviceUrl.TrimEnd('/')}/transcribe", content, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Speech transcription failed: upstream status {Status}", (int)response.StatusCode);
                return null;
            }
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()!.Trim()
                : null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Speech transcription failed: {Type}", e.GetType().Name);
            return null;
        }
    }

    public async Task<byte[]?> SynthesizeAsync(string serviceUrl, string model, string voice, string text, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await http.PostAsJsonAsync($"{serviceUrl.TrimEnd('/')}/v1/audio/speech",
                new { model, input = text, voice, response_format = "mp3" }, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Speech synthesis failed: upstream status {Status}", (int)response.StatusCode);
                return null;
            }
            // A 200 that says it is not audio (an error page, a JSON body) is never sent on as audio/mpeg.
            if (response.Content.Headers.ContentType?.MediaType is { } type
                && !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                && !type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                logger?.LogWarning("Speech synthesis failed: upstream answered {Type}", type);
                return null;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            return bytes.Length == 0 ? null : bytes;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Speech synthesis failed: {Type}", e.GetType().Name);
            return null;
        }
    }
}
