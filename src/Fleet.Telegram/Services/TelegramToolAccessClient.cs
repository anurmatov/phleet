using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.Extensions.Logging;

namespace Fleet.Telegram.Services;

/// <summary>What the orchestrator said about one agent sending to one chat right now.</summary>
public enum TelegramToolAccessVerdict
{
    /// <summary>The agent holds the exact enabled <c>send_message</c> grant and the chat is on its own live allowlist.</summary>
    Allowed,

    /// <summary>The orchestrator answered, and the answer is no.</summary>
    Denied,

    /// <summary>No usable answer: nothing may be sent on it.</summary>
    Failed,
}

/// <summary>The live per-send authorization of a verified agent's <c>send_message</c> call (#660).</summary>
public interface ITelegramToolAccess
{
    /// <summary>Asks immediately before one Bot API send. Never throws; anything but a clear answer is <see cref="TelegramToolAccessVerdict.Failed"/>.</summary>
    Task<TelegramToolAccessVerdict> CheckAsync(string agent, long chatId, CancellationToken ct);
}

/// <summary>
/// <c>POST /internal/telegram-tool-access</c> on the orchestrator, uncached, once per Bot API send attempt.
/// </summary>
/// <remarks>
/// <para>
/// Sent as the <c>fleet-telegram</c> service (a signed <c>fa1</c> service token), with body exactly
/// <c>{"agent":"…","chat_id":N}</c>, to the configured <c>AgentIdentity:OrchestratorUrl</c> only: no
/// redirects, no cookies, a <see cref="Timeout"/> bound and no retry. Only a 200 whose body is an object
/// with the single boolean <c>allowed</c> is an answer.
/// </para>
/// <para>MUST NOT log the token, the request or the response body.</para>
/// </remarks>
public sealed class TelegramToolAccessClient : ITelegramToolAccess
{
    public const string HttpClientName = "fleet.telegram-tool-access";
    public const string PathAndQuery = "/internal/telegram-tool-access";

    /// <summary>The service subject the orchestrator accepts on that route (what <c>Fleet.Telegram</c> derives to).</summary>
    public const string ServiceSubject = "fleet-telegram";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const int MaxResponseBytes = 1024;

    private readonly IHttpClientFactory _clients;
    private readonly AgentIdentitySettings _settings;
    private readonly ILogger<TelegramToolAccessClient> _logger;
    private readonly Uri _url;

    public TelegramToolAccessClient(
        IHttpClientFactory clients, AgentIdentitySettings settings, IConfiguration configuration,
        ILogger<TelegramToolAccessClient> logger)
    {
        _clients = clients;
        _settings = settings;
        _logger = logger;
        var orchestrator = configuration[$"{AgentIdentitySettings.Section}:OrchestratorUrl"];
        if (string.IsNullOrWhiteSpace(orchestrator)) orchestrator = OrchestratorGrantCache.DefaultOrchestratorUrl;
        _url = AgentIdentitySettings.BootstrapUrl(orchestrator, PathAndQuery);
    }

    public async Task<TelegramToolAccessVerdict> CheckAsync(string agent, long chatId, CancellationToken ct)
    {
        if (!AgentIdentityTokens.IsValidSubject(agent)) return Failed("(invalid)", "invalid_agent");

        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(Timeout);

            var body = JsonSerializer.Serialize(new { agent, chat_id = chatId });
            using var request = new HttpRequestMessage(HttpMethod.Post, _url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue(
                AgentIdentityTokens.Scheme, _settings.ServiceToken(ServiceSubject));

            using var http = _clients.CreateClient(HttpClientName);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bound.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                return Failed(agent, "status_" + (int)response.StatusCode);
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                return Failed(agent, "response_too_large");

            var bytes = await ReadBoundedAsync(response.Content, bound.Token);
            if (bytes is null) return Failed(agent, "response_too_large");

            var verdict = Read(bytes);
            if (verdict is null) return Failed(agent, "unusable_response");
            if (verdict == TelegramToolAccessVerdict.Denied)
                _logger.LogInformation("telegram_tool_access: agent={Agent} outcome=denied", agent);
            return verdict.Value;
        }
        catch (Exception ex)
        {
            // Transport loss, the deadline, a cancelled call or anything else: no answer is a refusal.
            return Failed(agent, ex.GetType().Name);
        }
    }

    /// <summary>An object with exactly one property, <c>allowed</c>, that is a boolean. Anything else is null.</summary>
    internal static TelegramToolAccessVerdict? Read(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            TelegramToolAccessVerdict? verdict = null;
            foreach (var property in root.EnumerateObject())
            {
                if (verdict is not null || property.Name != "allowed") return null;
                verdict = property.Value.ValueKind switch
                {
                    JsonValueKind.True => TelegramToolAccessVerdict.Allowed,
                    JsonValueKind.False => TelegramToolAccessVerdict.Denied,
                    _ => null,
                };
                if (verdict is null) return null;
            }
            return verdict;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes + 1];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += read;
            if (total > MaxResponseBytes) return null;
        }
        return buffer[..total];
    }

    private TelegramToolAccessVerdict Failed(string agent, string reason)
    {
        // The agent and a fixed reason only: never the chat, the token or a body.
        _logger.LogWarning("telegram_tool_access: agent={Agent} outcome=failed reason={Reason}", agent, reason);
        return TelegramToolAccessVerdict.Failed;
    }
}
