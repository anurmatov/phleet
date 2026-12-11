using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Fleet.Shared;
using Fleet.Shared.Mcp;

namespace Fleet.Telegram.Media;

/// <summary>What the orchestrator said about one media destination.</summary>
public enum MediaDestinationVerdict
{
    /// <summary><c>{"allowed":true}</c>: the chat is in the agent's live allowlist.</summary>
    Allowed,

    /// <summary><c>{"allowed":false}</c>: it is not.</summary>
    Denied,

    /// <summary>No usable answer: timeout, refused connection, any non-200, a redirect or a malformed body.</summary>
    Failed,
}

/// <summary>Asks whether an agent may post media to a chat (#648).</summary>
/// <remarks>Replaceable through DI so a test can host the media route with a stub.</remarks>
public interface IMediaDestinationClient
{
    /// <summary>One uncached check. Never throws: anything but a clean answer is <see cref="MediaDestinationVerdict.Failed"/>.</summary>
    Task<MediaDestinationVerdict> CheckAsync(string agent, long chatId, CancellationToken ct);
}

/// <summary>
/// The orchestrator's live destination check, <c>POST /internal/telegram-media/destination</c>, called
/// with this service's own service token (#648, contract C2).
/// </summary>
/// <remarks>
/// <para>
/// Uncached and fail-closed: every call is one request, and only a 200 whose body is exactly
/// <c>{"allowed":true|false}</c> is an answer. The orchestrator reads its database on every call, so a
/// chat removed from the allowlist is refused from the next check on, without a restart.
/// </para>
/// <para>
/// The address is <c>AgentIdentity:OrchestratorUrl</c>, the same one the grant cache reads, and the
/// HTTP client follows no redirect and keeps no cookies. MUST NOT log the token, the address or a body.
/// </para>
/// </remarks>
public sealed class MediaDestinationClient : IMediaDestinationClient
{
    public const string HttpClientName = "fleet.telegram-media-destination";
    public const string RoutePath = "/internal/telegram-media/destination";

    /// <summary>The whole check, connect to last byte.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private const int MaxAnswerBytes = 4096;

    private readonly IHttpClientFactory _clients;
    private readonly AgentIdentitySettings _settings;
    private readonly ILogger<MediaDestinationClient> _logger;
    private readonly Uri _url;
    private readonly string _serviceName;

    public MediaDestinationClient(
        IHttpClientFactory clients, AgentIdentitySettings settings, IConfiguration configuration,
        ILogger<MediaDestinationClient> logger, IHostEnvironment? environment = null)
    {
        _clients = clients;
        _settings = settings;
        _logger = logger;
        // The subject the orchestrator expects: derived exactly as OrchestratorGrantCache derives it.
        _serviceName = (environment?.ApplicationName ?? "fleet-service").Replace('.', '-').ToLowerInvariant();
        _url = DestinationUrl(configuration);
    }

    /// <summary>The check's address. Throws on an unusable orchestrator origin, never echoing it.</summary>
    public static Uri DestinationUrl(IConfiguration configuration)
    {
        var orchestrator = configuration[$"{AgentIdentitySettings.Section}:OrchestratorUrl"];
        if (string.IsNullOrWhiteSpace(orchestrator)) orchestrator = OrchestratorGrantCache.DefaultOrchestratorUrl;
        return AgentIdentitySettings.BootstrapUrl(orchestrator, RoutePath);
    }

    public async Task<MediaDestinationVerdict> CheckAsync(string agent, long chatId, CancellationToken ct)
    {
        string reason;
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(Timeout);

            using var http = _clients.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = Body(agent, chatId) };
            request.Headers.Authorization = new AuthenticationHeaderValue(
                AgentIdentityTokens.Scheme, _settings.ServiceToken(_serviceName));

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bound.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                reason = "status_" + ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                var answer = Answer(await ReadBoundedAsync(response.Content, bound.Token));
                if (answer is { } allowed)
                    return allowed ? MediaDestinationVerdict.Allowed : MediaDestinationVerdict.Denied;
                reason = "malformed";
            }
        }
        catch (OperationCanceledException)
        {
            reason = ct.IsCancellationRequested ? "cancelled" : "timeout";
        }
        catch (Exception ex)
        {
            // By kind only: a message could carry the address.
            reason = ex is HttpRequestException ? "unreachable" : ex.GetType().Name;
        }

        _logger.LogWarning("telegram_media_destination_unverified: agent={Agent} reason={Reason}", agent, reason);
        return MediaDestinationVerdict.Failed;
    }

    /// <summary><c>{"agent":"&lt;name&gt;","chat_id":&lt;int64&gt;}</c>.</summary>
    private static ByteArrayContent Body(string agent, long chatId)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("agent", agent);
            json.WriteNumber("chat_id", chatId);
            json.WriteEndObject();
        }
        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    /// <summary>The body, or null when it is longer than any answer can be.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxAnswerBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) return buffer[..length];
            length += read;
        }
        return null;
    }

    /// <summary>The <c>allowed</c> boolean of a body that is exactly <c>{"allowed":true|false}</c>; null for anything else.</summary>
    private static bool? Answer(byte[]? body)
    {
        if (body is null) return null;
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            bool? allowed = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name != "allowed" || allowed is not null) return null;
                allowed = property.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
                if (allowed is null) return null;
            }
            return allowed;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
