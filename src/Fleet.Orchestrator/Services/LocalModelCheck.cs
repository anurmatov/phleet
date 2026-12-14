using System.Text.Json;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// What a local model server said about a model tag (#755). <see cref="Status"/> is <c>ok</c>,
/// <c>model_missing</c>, <c>unreachable</c>, <c>http_error</c> or <c>invalid_response</c>.
/// <see cref="Models"/> lists what the server has (closest first, at most 20) when the tag is missing.
/// </summary>
public sealed record LocalModelCheckResult(string Status, string Message, string? Endpoint = null, IReadOnlyList<string>? Models = null);

/// <summary>
/// Asks a local inference server, before the first turn does, whether it answers and has the model:
/// <c>GET /api/tags</c> (Ollama) or <c>GET /v1/models</c> (OpenAI-compatible), within one short
/// budget. The client follows no redirect, keeps no cookie and logs nothing.
/// </summary>
public sealed class LocalModelCheck(IHttpClientFactory clients)
{
    public const string ClientName = "local-model-check";
    private const int MaxBodyBytes = 1 << 20;
    private const int MaxListed = 20;

    /// <summary>The whole check, every request included.</summary>
    internal TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(4);

    public static IServiceCollection AddTo(IServiceCollection services)
    {
        services.AddHttpClient(ClientName, c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
        return services.AddSingleton<LocalModelCheck>();
    }

    /// <param name="origin">The canonical server origin (L2 already passed).</param>
    /// <param name="server"><c>ollama</c>, <c>lmstudio</c>, or null when the harness does not say (Claude).</param>
    /// <param name="tag">The bare model tag the agent will ask for.</param>
    public async Task<LocalModelCheckResult> CheckAsync(string origin, string? server, string tag, CancellationToken ct)
    {
        string[] paths = server switch
        {
            "ollama" => ["/api/tags", "/v1/models"],
            "lmstudio" => ["/v1/models"],
            _ => ["/v1/models", "/api/tags"],
        };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        var client = clients.CreateClient(ClientName);

        LocalModelCheckResult? notFound = null;
        foreach (var path in paths)
        {
            try
            {
                using var response = await client.GetAsync(origin + path, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                // Another server's API: try the next one this server may speak.
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    notFound = new("http_error", $"The server answered 404 at {path}; it does not look like Ollama or an OpenAI-compatible server.", path);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    var why = code is 401 or 403 ? " It asks for credentials, which Fleet does not send to a local server." : "";
                    return new("http_error", $"The server answered HTTP {code} at {path}.{why}", path);
                }

                List<string>? models;
                try { models = await ReadModelsAsync(response, budget.Token); }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    // The headers came, the body broke off (HttpIOException, or wrapped by a buffering content).
                    return new("invalid_response", $"The server's answer at {path} broke off before it was complete.", path);
                }
                if (models is null)
                    return new("invalid_response", $"The server's answer at {path} is not a model list.", path);
                if (Has(models, tag, ollama: path == "/api/tags"))
                    return new("ok", $"The server has '{tag}'.", path);
                return new("model_missing", models.Count == 0
                        ? $"The server has no models; '{tag}' is not among them."
                        : $"The server does not have '{tag}'.",
                    path, Closest(models, tag));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new("unreachable", $"The server did not answer within {Budget.TotalSeconds:0} seconds.", path);
            }
            catch (HttpRequestException ex)
            {
                return new("unreachable", ex.HttpRequestError switch
                {
                    HttpRequestError.NameResolutionError => "The server's host name could not be resolved.",
                    HttpRequestError.SecureConnectionError => "A TLS connection to the server could not be made.",
                    _ => "The server could not be reached.",
                }, path);
            }
        }
        return notFound!;
    }

    // Ollama: {"models":[{"name":"…"}]}; OpenAI-compatible: {"data":[{"id":"…"}]}. Null for anything else.
    private static async Task<List<string>?> ReadModelsAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxBodyBytes)
            return null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxBodyBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > MaxBodyBytes)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, length));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (root.TryGetProperty("models", out var ollama) && ollama.ValueKind == JsonValueKind.Array)
                return Names(ollama, "name");
            if (root.TryGetProperty("data", out var openAi) && openAi.ValueKind == JsonValueKind.Array)
                return Names(openAi, "id");
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static List<string> Names(JsonElement array, string property) =>
        [.. array.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String)
            .Select(e => e.GetProperty(property).GetString()!)];

    // Exact, except that Ollama's own list reads a tag without a version as ":latest". An
    // OpenAI-compatible server (LM Studio) is asked for exactly the id it lists.
    private static bool Has(List<string> models, string tag, bool ollama) =>
        models.Contains(tag, StringComparer.Ordinal)
        || (ollama && !tag.Contains(':') && models.Contains(tag + ":latest", StringComparer.Ordinal))
        || (ollama && tag.EndsWith(":latest", StringComparison.Ordinal) && models.Contains(tag[..^":latest".Length], StringComparer.Ordinal));

    // The same family first (the part before ':' or the last '/'), then the rest; at most MaxListed.
    private static List<string> Closest(List<string> models, string tag)
    {
        static string Family(string name)
        {
            var bare = name[(name.LastIndexOf('/') + 1)..];
            var colon = bare.IndexOf(':');
            return colon < 0 ? bare : bare[..colon];
        }
        var family = Family(tag);
        return [.. models.Distinct(StringComparer.Ordinal)
            .OrderBy(m => Family(m).Equals(family, StringComparison.OrdinalIgnoreCase) ? 0
                : Family(m).Contains(family, StringComparison.OrdinalIgnoreCase) || family.Contains(Family(m), StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(m => m, StringComparer.Ordinal)
            .Take(MaxListed)];
    }
}
