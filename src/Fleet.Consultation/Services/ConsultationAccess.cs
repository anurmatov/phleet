using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Fleet.Consultation.Services;

public sealed class ConsultationAccess(HttpClient http)
{
    private readonly SemaphoreSlim _loading = new(1);
    private readonly ConcurrentDictionary<CancellationTokenSource, Guid> _streams = new();
    private (ConsultationTokenHash[] Tokens, long Loaded)? _cache;
    private static readonly TimeSpan CacheAge = TimeSpan.FromSeconds(30);

    public async Task<Guid?> AuthenticateAsync(string bearer, CancellationToken ct)
    {
        if (bearer.Length != 67 || !bearer.StartsWith("fc_", StringComparison.Ordinal)) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(bearer));
        var tokens = await LoadAsync(refresh: false, ct);
        Guid? id = null;
        foreach (var token in tokens)
            if (CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(token.Hash)))
                id = token.Id;

        return id is { } match && await IsActiveAsync(match, ct) ? match : null;
    }

    private async Task<ConsultationTokenHash[]> LoadAsync(bool refresh, CancellationToken ct)
    {
        await _loading.WaitAsync(ct);
        try
        {
            if (!refresh && _cache is { } existing && TimeProvider.System.GetElapsedTime(existing.Loaded) < CacheAge)
                return existing.Tokens;
            _cache = null;
            var started = TimeProvider.System.GetTimestamp();
            var tokens = await http.GetFromJsonAsync<ConsultationTokenHash[]>(ConsultationToken.PeerPath, ct) ?? [];
            _cache = (tokens, started);
            return tokens;
        }
        finally
        {
            _loading.Release();
        }
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        var tokens = await LoadAsync(refresh: true, ct);
        var active = tokens.Select(t => t.Id).ToHashSet();
        foreach (var (stream, id) in _streams)
            if (!active.Contains(id))
                await CancelAsync(stream);
    }

    private async Task<bool> IsActiveAsync(Guid id, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(ValidationPath(id), new ConsultationValidation(), ct);
        return response.StatusCode == System.Net.HttpStatusCode.NoContent;
    }

    public async Task<ConsultationDestination> AuthorizeDispatchAsync(Guid id, string? target, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsJsonAsync(ValidationPath(id), new ConsultationValidation(target, Dispatch: true), ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                throw new ModelContextProtocol.McpException("The target is not authorized or has no unique relay key.");
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                throw new ModelContextProtocol.McpException("The target agent is not available.");
            if (response.IsSuccessStatusCode &&
                await response.Content.ReadFromJsonAsync<ConsultationDestination>(ct) is { } destination)
                return destination;
        }
        catch (Exception e) when (Unavailable(e, ct)) { }
        throw new ModelContextProtocol.McpException("Consultation authorization is unavailable or has been revoked.");
    }

    private static string ValidationPath(Guid id) => $"{ConsultationToken.PeerPath}/{id:D}/validate";

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var header = context.Request.Headers.Authorization.ToString();
        Guid? id = null;
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            try { id = await AuthenticateAsync(header[7..], context.RequestAborted); }
            catch (Exception e) when (Unavailable(e, context.RequestAborted)) { }
        }
        if (id is not { } tokenId)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var subject = tokenId.ToString("D", CultureInfo.InvariantCulture);
        // The MCP stateful HTTP transport binds its session to the authenticated subject.
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, subject), new Claim("sub", subject)], "Consultation"));
        context.Response.Headers.CacheControl = "no-store";

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        _streams.TryAdd(lifetime, tokenId);
        var original = context.RequestAborted;
        context.RequestAborted = lifetime.Token;
        var recheck = RecheckAsync(context, tokenId, lifetime.Token);
        try { await next(context); }
        finally
        {
            _streams.TryRemove(lifetime, out _);
            await lifetime.CancelAsync();
            await recheck;
            context.RequestAborted = original;
        }
    }

    private async Task RecheckAsync(HttpContext context, Guid id, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
                if (!await IsActiveAsync(id, ct))
                {
                    context.Abort();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (Unavailable(e, ct)) { context.Abort(); }
    }

    private static async Task CancelAsync(CancellationTokenSource stream)
    {
        try { await stream.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }

    private static bool Unavailable(Exception e, CancellationToken ct) =>
        !ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or FormatException;
}
