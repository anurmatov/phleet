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
    /// <param name="userId">
    /// Named by <see cref="SignIn.SendToUserTool"/>, and by <see cref="SignIn.SetReactionTool"/> in a
    /// direct conversation. Null for the rest, and in a room.
    /// </param>
    Task<SendTarget> CheckAsync(string agent, string tool, string? userId, CancellationToken ct);
}

/// <summary><see cref="ISendTargetCheck"/> over the orchestrator's <see cref="SignIn.SendTargetPath"/>.</summary>
/// <param name="http">Owned by this instance.</param>
public sealed class OrchestratorSendTargetCheck(
    HttpClient http, string orchestratorUrl, byte[] key, ILogger<OrchestratorSendTargetCheck> logger)
    : ISendTargetCheck, IDisposable
{
    private readonly OrchestratorQuestion _question =
        new(http, orchestratorUrl, SignIn.SendTargetPath, key, "send target check", logger);

    public void Dispose() => _question.Dispose();

    public async Task<SendTarget> CheckAsync(string agent, string tool, string? userId, CancellationToken ct)
    {
        using var json = await _question.AskAsync(new { agent, tool, userId }, ct);
        if (json is null) return SendTarget.Unavailable;

        var principalId = StringOf(json.RootElement, "principalId");
        var refusal = StringOf(json.RootElement, "refusal");

        if (refusal is SignIn.SendNotGranted or SignIn.SendChatUnavailable or SignIn.SendUserNotReachable)
            return new SendTarget(null, refusal);

        return refusal is null && principalId is not null
            ? new SendTarget(principalId, null)
            : SendTarget.Unavailable;
    }

    private static string? StringOf(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text
            ? text
            : null;
}

/// <summary>
/// One internal question to the orchestrator, under the chat service's own token. Anything but an
/// answer that is a JSON object is null, which is never a pass.
/// </summary>
internal sealed class OrchestratorQuestion : IDisposable
{
    /// <summary>The largest answer read. The real ones are under a kilobyte.</summary>
    private const int MaxResponseBytes = 4096;

    private readonly HttpClient _http;
    private readonly Uri? _uri;
    private readonly string _token;
    private readonly string _name;
    private readonly ILogger _logger;

    /// <param name="http">Owned by this instance.</param>
    /// <param name="name">What the log calls it.</param>
    public OrchestratorQuestion(HttpClient http, string orchestratorUrl, string path, byte[] key, string name, ILogger logger)
    {
        _http = http;
        _http.Timeout = OrchestratorSignInCheck.RequestTimeout;
        _http.MaxResponseContentBufferSize = MaxResponseBytes;
        _name = name;
        _logger = logger;
        _token = JournalTokens.Mint(key, SignIn.CheckTokenPurpose, SignIn.CheckTokenSubject);
        if (Uri.TryCreate(orchestratorUrl, UriKind.Absolute, out var origin) && origin.Scheme is "http" or "https")
            _uri = new Uri(origin, path);
    }

    public void Dispose() => _http.Dispose();

    public async Task<JsonDocument?> AskAsync(object body, CancellationToken ct)
    {
        if (_uri is null) return null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Content = JsonContent.Create(body);

            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                _logger.LogWarning("{Question} answered {Status}", _name, (int)response.StatusCode);
                return null;
            }

            var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (json.RootElement.ValueKind == JsonValueKind.Object) return json;
            json.Dispose();
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException
                                      or JsonException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;

            // Type only: a transport message can carry a host name.
            _logger.LogWarning("{Question} failed: {Error}", _name, e.GetType().Name);
            return null;
        }
    }
}
