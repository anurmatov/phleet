using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Fleet.Conversations.Journal;
using Fleet.Shared;

namespace Fleet.Comms.Auth;

/// <summary>
/// Whom an agent's message may go to. Exactly one of the two is set, or neither when the question
/// could not be answered, which is never a pass.
/// </summary>
/// <param name="Refusal">One of the <c>SignIn.Send…</c> refusals.</param>
public sealed record SendTarget(string? PrincipalId, string? Refusal)
{
    public static readonly SendTarget Unavailable = new(null, null);
}

/// <summary>
/// Asks whether an agent may send a person a message now (#868). The orchestrator owns the grants
/// and the users, so every send asks it and no answer is remembered.
/// </summary>
public interface ISendTargetCheck
{
    /// <param name="userId">Null for <see cref="SignIn.SendToOwnerTool"/>, which names nobody.</param>
    Task<SendTarget> CheckAsync(string agent, string tool, string? userId, CancellationToken ct);
}

/// <summary><see cref="ISendTargetCheck"/> over the orchestrator's <see cref="SignIn.SendTargetPath"/>.</summary>
public sealed class OrchestratorSendTargetCheck : ISendTargetCheck, IDisposable
{
    /// <summary>The largest answer read. The real one is under a hundred bytes.</summary>
    private const int MaxResponseBytes = 4096;

    private readonly HttpClient _http;
    private readonly Uri? _uri;
    private readonly string _token;
    private readonly ILogger _logger;

    /// <param name="http">Owned by this instance.</param>
    public OrchestratorSendTargetCheck(
        HttpClient http, string orchestratorUrl, byte[] key, ILogger<OrchestratorSendTargetCheck> logger)
    {
        _http = http;
        _http.Timeout = OrchestratorSignInCheck.RequestTimeout;
        _http.MaxResponseContentBufferSize = MaxResponseBytes;
        _logger = logger;
        _token = JournalTokens.Mint(key, SignIn.CheckTokenPurpose, SignIn.CheckTokenSubject);
        if (Uri.TryCreate(orchestratorUrl, UriKind.Absolute, out var origin) && origin.Scheme is "http" or "https")
            _uri = new Uri(origin, SignIn.SendTargetPath);
    }

    public void Dispose() => _http.Dispose();

    public async Task<SendTarget> CheckAsync(string agent, string tool, string? userId, CancellationToken ct)
    {
        if (_uri is null) return SendTarget.Unavailable;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Content = JsonContent.Create(new { agent, tool, userId });

            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                _logger.LogWarning("send target check answered {Status}", (int)response.StatusCode);
                return SendTarget.Unavailable;
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var principalId = StringOf(json.RootElement, "principalId");
            var refusal = StringOf(json.RootElement, "refusal");

            if (refusal is SignIn.SendNotGranted or SignIn.SendChatUnavailable or SignIn.SendUserNotReachable)
                return new SendTarget(null, refusal);

            return refusal is null && principalId is not null
                ? new SendTarget(principalId, null)
                : SendTarget.Unavailable;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException
                                      or JsonException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;

            // Type only: a transport message can carry a host name.
            _logger.LogWarning("send target check failed: {Error}", e.GetType().Name);
            return SendTarget.Unavailable;
        }
    }

    private static string? StringOf(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text
            ? text
            : null;
}
