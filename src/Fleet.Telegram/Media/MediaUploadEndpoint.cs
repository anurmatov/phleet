using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace Fleet.Telegram.Media;

/// <summary>The <c>outcome</c> codes of <c>POST /v1/media</c> (#648, contract C1).</summary>
public static class MediaOutcome
{
    public const string Sent = "sent";
    public const string InvalidRequest = "invalid_request";
    public const string AgentCallerRequired = "agent_caller_required";
    public const string ChatDenied = "chat_denied";
    public const string BotUnavailable = "bot_unavailable";
    public const string InvalidMedia = "invalid_media";
    public const string TelegramRejected = "telegram_rejected";
    public const string DestinationUnverified = "destination_unverified";
    public const string DeliveryUnknown = "delivery_unknown";
}

/// <summary>
/// <c>POST /v1/media</c>: one file an agent marked in its answer, uploaded once with that agent's
/// own bot to a chat the orchestrator's live allowlist holds for it (#648).
/// </summary>
/// <remarks>
/// <para>Steps, in this order:</para>
/// <list type="number">
/// <item>The caller is a verified agent (the identity middleware's token). Nobody: 401. A service or
/// the operator: 403 <c>agent_caller_required</c>.</item>
/// <item>The first multipart section is <c>meta</c>, strict JSON. Anything else: 400 <c>invalid_request</c>.</item>
/// <item>The caller's own bot from <see cref="BotClientFactory"/>; never the notifier. None: 409 <c>bot_unavailable</c>.</item>
/// <item>The live destination check, before the file section is read.</item>
/// <item>The file section, at most <see cref="MaxFileBytes"/>, validated by <see cref="MediaFormat"/>. 422 <c>invalid_media</c>.</item>
/// <item>The same check again immediately before the upload, then exactly one Bot API request through
/// <see cref="TelegramSender.SendMediaAsync"/> with a <see cref="UploadTimeout"/> bound.</item>
/// </list>
/// <para>
/// The body is read as a stream (no form binding), and nothing in the request can choose the agent
/// or the bot. MUST NOT log anything but the agent's name, the kind, the byte count and the outcome:
/// never file bytes, the caption, the file name or a token. No retry anywhere.
/// </para>
/// </remarks>
public sealed class MediaUploadEndpoint
{
    public const string Route = "/v1/media";

    /// <summary>Largest file accepted: 8 MiB.</summary>
    public const int MaxFileBytes = 8 * 1024 * 1024;

    /// <summary>Largest <c>meta</c> section.</summary>
    public const int MaxMetaBytes = 4096;

    /// <summary>The route's body cap: the file plus room for <c>meta</c> and the multipart framing.</summary>
    public const long MaxBodyBytes = MaxFileBytes + 64 * 1024;

    /// <summary>The one Bot API request, connect to last byte.</summary>
    public static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(30);

    private const int MaxCaptionChars = 1024;

    /// <summary>|chat id| must stay below 2^52: this excludes the agent's reserved conversation band and overflow.</summary>
    private const long ChatIdBound = 1L << 52;

    private static readonly Regex ChatIdPattern =
        new(@"\A-?[0-9]{1,16}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FileNamePattern =
        new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions ReplyJson = new();

    private readonly BotClientFactory _bots;
    private readonly TelegramSender _sender;
    private readonly IMediaDestinationClient _destinations;
    private readonly ILogger<MediaUploadEndpoint> _logger;

    public MediaUploadEndpoint(
        BotClientFactory bots, TelegramSender sender, IMediaDestinationClient destinations,
        ILogger<MediaUploadEndpoint> logger)
    {
        _bots = bots;
        _sender = sender;
        _destinations = destinations;
        _logger = logger;
    }

    /// <summary>Whether <paramref name="chatId"/> is a destination a media request may name (contract C1).</summary>
    public static bool IsValidChatId(long chatId) => chatId != 0 && chatId > -ChatIdBound && chatId < ChatIdBound;

    public async Task HandleAsync(HttpContext context)
    {
        var attempt = new Attempt();
        var reply = await DecideAsync(context, attempt);

        // Only these four, ever: see the remarks.
        if (reply.Code == MediaOutcome.Sent)
            _logger.LogInformation("telegram_media: agent={Agent} kind={Kind} bytes={Bytes} outcome={Outcome}",
                attempt.Agent, attempt.Kind, attempt.Bytes, reply.Code);
        else
            _logger.LogWarning("telegram_media: agent={Agent} kind={Kind} bytes={Bytes} outcome={Outcome}",
                attempt.Agent, attempt.Kind, attempt.Bytes, reply.Code);

        if (context.RequestAborted.IsCancellationRequested) return;
        var body = JsonSerializer.SerializeToUtf8Bytes(reply.Body, reply.Body.GetType(), ReplyJson);
        context.Response.StatusCode = reply.Status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = body.Length;
        if (reply.Status == StatusCodes.Status401Unauthorized)
            context.Response.Headers.WWWAuthenticate = AgentIdentityTokens.Scheme;
        await context.Response.Body.WriteAsync(body, CancellationToken.None);
    }

    private async Task<Reply> DecideAsync(HttpContext context, Attempt attempt)
    {
        var ct = context.RequestAborted;

        // The route's own cap, set before anything reads the body.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBodyBytes;

        // 1. A verified agent. The middleware refuses a missing or invalid token before this; a
        //    request it did not resolve is still refused here.
        var caller = AgentCallerHttp.Of(context);
        if (caller.Kind == AgentCallerKind.None)
            return new Reply(StatusCodes.Status401Unauthorized, AgentIdentityApp.RequiredCode,
                new { error = AgentIdentityApp.RequiredCode });
        if (caller.Kind != AgentCallerKind.Agent || caller.AgentName.Length == 0)
            return Outcome(StatusCodes.Status403Forbidden, MediaOutcome.AgentCallerRequired);
        var agent = caller.AgentName;
        attempt.Agent = agent;

        if (context.Request.ContentLength > MaxBodyBytes)
            return Outcome(StatusCodes.Status413PayloadTooLarge, MediaOutcome.InvalidMedia);

        try
        {
            // 2. meta, the first section.
            if (BoundaryOf(context.Request.ContentType) is not { } boundary)
                return Outcome(StatusCodes.Status400BadRequest, MediaOutcome.InvalidRequest);
            var reader = new MultipartReader(boundary, context.Request.Body);
            if (await reader.ReadNextSectionAsync(ct) is not { } metaSection
                || await ReadMetaAsync(metaSection, ct) is not { } meta)
                return Outcome(StatusCodes.Status400BadRequest, MediaOutcome.InvalidRequest);
            attempt.Kind = meta.Kind;

            // 3. The caller's own bot, never the notifier.
            if (OwnBot(agent) is not { } bot)
                return Outcome(StatusCodes.Status409Conflict, MediaOutcome.BotUnavailable);

            // 4. The live destination check, before the file section is read.
            if (Refusal(await _destinations.CheckAsync(agent, meta.ChatId, ct)) is { } refused)
                return refused;

            // 5. The file, capped, then nothing after it.
            if (await reader.ReadNextSectionAsync(ct) is not { } fileSection || !IsFileSection(fileSection, meta.FileName))
                return Outcome(StatusCodes.Status400BadRequest, MediaOutcome.InvalidRequest);
            var (buffer, length) = await ReadUpToAsync(fileSection.Body, MaxFileBytes, ct);
            attempt.Bytes = length;
            if (length > MaxFileBytes)
                return Outcome(StatusCodes.Status422UnprocessableEntity, MediaOutcome.InvalidMedia);
            if (await reader.ReadNextSectionAsync(ct) is not null)
                return Outcome(StatusCodes.Status400BadRequest, MediaOutcome.InvalidRequest);

            var file = buffer.AsMemory(0, length);
            if (length == 0 || MediaFormat.ContentType(meta.Kind, meta.FileName, file.Span) is not { } contentType)
                return Outcome(StatusCodes.Status422UnprocessableEntity, MediaOutcome.InvalidMedia);

            // 6. The same check again, immediately before the one upload.
            if (Refusal(await _destinations.CheckAsync(agent, meta.ChatId, ct)) is { } removed)
                return removed;

            return await UploadAsync(bot, meta, contentType, file, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The caller went away before the upload: nothing was sent and there is no one to answer.
            return Outcome(StatusCodes.Status400BadRequest, "request_aborted");
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Outcome(StatusCodes.Status413PayloadTooLarge, MediaOutcome.InvalidMedia);
        }
        catch (Exception e) when (e is BadHttpRequestException or InvalidDataException or IOException)
        {
            // A malformed multipart body.
            return Outcome(StatusCodes.Status400BadRequest, MediaOutcome.InvalidRequest);
        }
    }

    /// <summary>
    /// The agent's own bot, or null. <see cref="BotClientFactory.HasClient"/> first keeps a missing bot
    /// from logging a notifier fallback this route never takes; <c>isAgentBot</c> is still the authority.
    /// </summary>
    private ITelegramBotClient? OwnBot(string agent)
    {
        try
        {
            return _bots.HasClient(agent) && _bots.GetClient(agent, out var isAgentBot) is { } bot && isAgentBot
                ? bot : null;
        }
        catch (Exception)
        {
            // A configured token the SDK cannot use.
            return null;
        }
    }

    private async Task<Reply> UploadAsync(
        ITelegramBotClient bot, MediaMeta meta, string contentType, ReadOnlyMemory<byte> file, CancellationToken ct)
    {
        Message sent;
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(UploadTimeout);
            sent = await _sender.SendMediaAsync(
                bot, meta.ChatId, meta.Kind, meta.FileName, contentType, file, meta.Caption, bound.Token);
        }
        catch (ApiRequestException e) when (e.ErrorCode is >= 400 and <= 599)
        {
            return Outcome(StatusCodes.Status502BadGateway, MediaOutcome.TelegramRejected);
        }
        catch (Exception)
        {
            // Timeout, a dropped connection or an unusable answer: the upload may have been delivered.
            return Outcome(StatusCodes.Status504GatewayTimeout, MediaOutcome.DeliveryUnknown);
        }

        return Delivered(sent, meta) ?? Outcome(StatusCodes.Status504GatewayTimeout, MediaOutcome.DeliveryUnknown);
    }

    /// <summary>
    /// <c>sent</c> only for the expected chat, a positive message id and the kind's media object with a
    /// non-empty <c>file_id</c> (every size of a photo); null for anything else.
    /// </summary>
    private static Reply? Delivered(Message? sent, MediaMeta meta)
    {
        if (sent is null || sent.Id <= 0 || sent.Chat is null || sent.Chat.Id != meta.ChatId) return null;

        FileBase? media = meta.Kind switch
        {
            "photo" => sent.Photo is { Length: > 0 } sizes && sizes.All(s => !string.IsNullOrEmpty(s?.FileId))
                ? sizes[^1] : null,
            "video" => sent.Video,
            "audio" => sent.Audio,
            "document" => sent.Document,
            _ => null,
        };
        if (media is null || string.IsNullOrEmpty(media.FileId)) return null;

        var date = sent.Date.Kind == DateTimeKind.Local ? sent.Date.ToUniversalTime() : DateTime.SpecifyKind(sent.Date, DateTimeKind.Utc);
        return new Reply(StatusCodes.Status200OK, MediaOutcome.Sent, new
        {
            outcome = MediaOutcome.Sent,
            message_id = (long)sent.Id,
            date = new DateTimeOffset(date).ToUnixTimeSeconds(),
            file_id = media.FileId,
            file_unique_id = media.FileUniqueId ?? "",
        });
    }

    private static Reply? Refusal(MediaDestinationVerdict verdict) => verdict switch
    {
        MediaDestinationVerdict.Allowed => null,
        MediaDestinationVerdict.Denied => Outcome(StatusCodes.Status403Forbidden, MediaOutcome.ChatDenied),
        _ => Outcome(StatusCodes.Status503ServiceUnavailable, MediaOutcome.DestinationUnverified),
    };

    /// <summary>The boundary of a <c>multipart/form-data</c> request, or null.</summary>
    private static string? BoundaryOf(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return null;
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary);
        return boundary.Length is > 0 and <= 70 ? boundary.Value : null;
    }

    /// <summary>
    /// The <c>meta</c> section: <c>form-data; name="meta"</c> without a file name, <c>application/json</c>,
    /// at most <see cref="MaxMetaBytes"/>. Null when it is anything else.
    /// </summary>
    private static async Task<MediaMeta?> ReadMetaAsync(MultipartSection section, CancellationToken ct)
    {
        if (!IsFormData(section, "meta", out var disposition)
            || disposition.FileName.HasValue || disposition.FileNameStar.HasValue
            || !MediaTypeHeaderValue.TryParse(section.ContentType, out var type)
            || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || (type.Charset.HasValue && !type.Charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)))
            return null;

        var (buffer, length) = await ReadUpToAsync(section.Body, MaxMetaBytes, ct);
        return length > MaxMetaBytes ? null : ParseMeta(buffer.AsMemory(0, length));
    }

    /// <summary>
    /// A JSON object with only <c>chat_id</c>, <c>kind</c>, <c>file_name</c> and an optional
    /// <c>caption</c>, every one a string. Null for anything else.
    /// </summary>
    private static MediaMeta? ParseMeta(ReadOnlyMemory<byte> utf8)
    {
        try
        {
            using var json = JsonDocument.Parse(utf8, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? chat = null, kind = null, fileName = null, caption = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String) return null;
                var value = property.Value.GetString();
                switch (property.Name)
                {
                    case "chat_id": chat = value; break;
                    case "kind": kind = value; break;
                    case "file_name": fileName = value; break;
                    case "caption": caption = value; break;
                    default: return null;
                }
            }

            if (chat is null || !ChatIdPattern.IsMatch(chat)
                || !long.TryParse(chat, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId)
                || !IsValidChatId(chatId))
                return null;
            if (kind is not ("photo" or "video" or "audio" or "document")) return null;
            if (fileName is null || !FileNamePattern.IsMatch(fileName)) return null;
            if (caption is { Length: 0 or > MaxCaptionChars }) return null;

            return new MediaMeta(chatId, kind, fileName, caption);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The file section: <c>form-data; name="file"</c> whose file name (either spelling, whichever are
    /// present) is the one in <c>meta</c>, and <c>application/octet-stream</c>.
    /// </summary>
    private static bool IsFileSection(MultipartSection section, string fileName)
    {
        if (!IsFormData(section, "file", out var disposition)) return false;
        var plain = HeaderUtilities.RemoveQuotes(disposition.FileName);
        var star = disposition.FileNameStar;
        if (!plain.HasValue && !star.HasValue) return false;
        if (plain.HasValue && !plain.Equals(fileName, StringComparison.Ordinal)) return false;
        if (star.HasValue && !star.Equals(fileName, StringComparison.Ordinal)) return false;
        return MediaTypeHeaderValue.TryParse(section.ContentType, out var type)
            && type.MediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFormData(MultipartSection section, string name, out ContentDispositionHeaderValue disposition)
    {
        if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var parsed) || parsed is null)
        {
            disposition = null!;
            return false;
        }
        disposition = parsed;
        return parsed.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
            && HeaderUtilities.RemoveQuotes(parsed.Name).Equals(name, StringComparison.Ordinal);
    }

    /// <summary>Reads at most <paramref name="limit"/> + 1 bytes: a length over the limit means "too long".</summary>
    private static async Task<(byte[] Buffer, int Length)> ReadUpToAsync(Stream stream, int limit, CancellationToken ct)
    {
        var buffer = new byte[Math.Min(limit + 1, 64 * 1024)];
        var length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                if (length > limit) break;
                Array.Resize(ref buffer, (int)Math.Min(2L * buffer.Length, limit + 1L));
            }
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) break;
            length += read;
        }
        return (buffer, length);
    }

    private static Reply Outcome(int status, string outcome) => new(status, outcome, new { outcome });

    private sealed record Reply(int Status, string Code, object Body);

    private sealed record MediaMeta(long ChatId, string Kind, string FileName, string? Caption);

    /// <summary>What the outcome log line may carry, and nothing else.</summary>
    private sealed class Attempt
    {
        public string Agent { get; set; } = "-";
        public string Kind { get; set; } = "-";
        public long Bytes { get; set; }
    }
}

/// <summary>Wiring for the media route, shared by <c>Program.cs</c> and tests that host the real route.</summary>
public static class TelegramMediaRegistration
{
    /// <summary>
    /// Registers the route's handler and the orchestrator destination check. The host also needs
    /// <see cref="AgentIdentitySettings"/> (<c>AddAgentIdentity</c> or <c>AddAgentIdentityFromOrchestrator</c>),
    /// a <see cref="BotClientFactory"/> and a <see cref="TelegramSender"/> (<c>AddToolSendReceipts</c>), and
    /// <c>UseAgentIdentity</c> over the route. A <see cref="IMediaDestinationClient"/> registered before this
    /// call is kept; one registered after it replaces the orchestrator check.
    /// </summary>
    /// <exception cref="InvalidOperationException"><c>AgentIdentity:OrchestratorUrl</c> is not a usable origin.</exception>
    public static IServiceCollection AddTelegramMedia(this IServiceCollection services, IConfiguration configuration)
    {
        // Read now, so an unusable orchestrator origin stops the service before it serves anything.
        _ = MediaDestinationClient.DestinationUrl(configuration);

        // The answer decides where an agent's media may go: from the configured address only.
        services.AddHttpClient(MediaDestinationClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RedactLoggedHeaders(_ => true);
        services.TryAddSingleton<IMediaDestinationClient, MediaDestinationClient>();
        services.TryAddSingleton<MediaUploadEndpoint>();
        return services;
    }

    /// <summary>Maps <c>POST /v1/media</c> as a plain request delegate: no parameter or form binding.</summary>
    public static IEndpointRouteBuilder MapTelegramMedia(this IEndpointRouteBuilder endpoints)
    {
        // Resolved now, so missing wiring fails at startup rather than on the first upload.
        var endpoint = endpoints.ServiceProvider.GetRequiredService<MediaUploadEndpoint>();
        endpoints.MapPost(MediaUploadEndpoint.Route, (RequestDelegate)endpoint.HandleAsync);
        return endpoints;
    }
}
