using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Fleet.Comms.Auth;
using Fleet.Conversations.Journal;
using Fleet.Shared;

namespace Fleet.Comms;

/// <summary>Which picture each person and agent has. Whoever is not in it has none, as far as is known.</summary>
public sealed record AvatarVersions(IReadOnlyDictionary<string, string>? Users, IReadOnlyDictionary<string, string>? Agents)
{
    public static readonly AvatarVersions None = new(null, null);

    public string? Of(string kind, string id) => (kind == Avatars.User ? Users : Agents)?.GetValueOrDefault(id);
}

/// <param name="Bytes">Null when there is no such picture.</param>
public sealed record AvatarPicture(byte[]? Bytes, string ContentType = "", string Sha256 = "");

/// <summary>
/// Reads the pictures the orchestrator stores (#878), under this service's own token. That token
/// reads anyone's, so <b>the caller has already decided who is asking and for whom</b>.
/// </summary>
/// <param name="http">Owned by this instance.</param>
public sealed class AvatarClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public AvatarClient(HttpClient http, string orchestratorUrl, byte[] key, ILogger<AvatarClient> logger)
    {
        _http = http;
        _logger = logger;
        _http.Timeout = OrchestratorSignInCheck.RequestTimeout;
        _http.MaxResponseContentBufferSize = Avatars.MaxBytes;
        _http.BaseAddress = new Uri(orchestratorUrl);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", JournalTokens.Mint(key, SignIn.CheckTokenPurpose, SignIn.CheckTokenSubject));
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Every version. <see cref="AvatarVersions.None"/> when it could not be read, or the orchestrator
    /// has no pictures yet: a list of rooms must not fail for the want of one.
    /// </summary>
    public async Task<AvatarVersions> VersionsAsync(CancellationToken ct) =>
        await ReadAsync(Avatars.InternalPath, async response => response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<AvatarVersions>(ct)
            : null, ct) ?? AvatarVersions.None;

    /// <summary>One picture. Null when the orchestrator could not be asked.</summary>
    public Task<AvatarPicture?> ReadAsync(string kind, string id, CancellationToken ct) =>
        ReadAsync($"{Avatars.InternalPath}/{kind}/{Uri.EscapeDataString(id)}", async response =>
        {
            if (response.StatusCode == HttpStatusCode.NotFound) return new AvatarPicture(null);

            // Nothing but a picture is passed on, whatever answered.
            var contentType = response.Content.Headers.ContentType?.MediaType;
            return response.StatusCode == HttpStatusCode.OK && Avatars.IsServed(contentType)
                && response.Headers.ETag is { IsWeak: false, Tag: { Length: 66 } tag }
                ? new AvatarPicture(await response.Content.ReadAsByteArrayAsync(ct), contentType!, tag.Trim('"'))
                : null;
        }, ct);

    private async Task<T?> ReadAsync<T>(string path, Func<HttpResponseMessage, Task<T?>> read, CancellationToken ct)
        where T : class
    {
        try
        {
            using var response = await _http.GetAsync(path, ct);
            var answer = await read(response);
            if (answer is null) _logger.LogWarning("reading avatars answered {Status}", (int)response.StatusCode);
            return answer;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;

            // Type only: a transport message can carry a host name.
            _logger.LogWarning("reading avatars failed: {Error}", e.GetType().Name);
            return null;
        }
    }
}
