using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Fleet.Orchestrator.Services;

public sealed partial class DockerService : IAgentImageInspector
{
    /// <summary>The image's labels (#817), or null when the engine does not have it.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetImageLabelsAsync(string image, CancellationToken ct)
    {
        using var inspect = await _http.GetAsync($"/{DockerApiVer}/images/{Uri.EscapeDataString(image)}/json", ct);
        if (inspect.StatusCode == HttpStatusCode.NotFound) return null;
        inspect.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await inspect.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("Config", out var cfg) && cfg.ValueKind == JsonValueKind.Object
            && cfg.TryGetProperty("Labels", out var found) && found.ValueKind == JsonValueKind.Object)
        {
            foreach (var label in found.EnumerateObject())
                if (label.Value.ValueKind == JsonValueKind.String) labels[label.Name] = label.Value.GetString()!;
        }
        return labels;
    }

    internal async Task CreateProviderLoginAsync(string name, string image, string home, string[] argv, CancellationToken ct)
    {
        using var inspect = await _http.GetAsync($"/{DockerApiVer}/images/{Uri.EscapeDataString(image)}/json", ct);
        inspect.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await inspect.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var imageId = doc.RootElement.GetProperty("Id").GetString();
        // The engine must return a content ID, never another mutable tag.
        if (imageId is not { Length: 71 } || !imageId.StartsWith("sha256:", StringComparison.Ordinal)
            || imageId.AsSpan(7).ContainsAnyExcept("0123456789abcdef"))
            throw new InvalidOperationException("Invalid agent image ID.");
        using var created = await _http.PostAsJsonAsync($"/{DockerApiVer}/containers/create?name={name}", new
        {
            Image = imageId,
            Entrypoint = argv[..1],
            Cmd = argv[1..],
            Env = new[] { "HOME=/phleet-login", "BROWSER=false", "TERM=dumb", "NO_COLOR=1" },
            WorkingDir = "/phleet-login",
            Tty = true,
            OpenStdin = true,
            AttachStdin = true,
            AttachStdout = true,
            AttachStderr = true,
            Healthcheck = new { Test = new[] { "NONE" } },
            HostConfig = new
            {
                Binds = new[] { $"{home}:/phleet-login" },
                NetworkMode = "bridge",
                PublishAllPorts = false,
                LogConfig = new { Type = "none" },
                SecurityOpt = new[] { "no-new-privileges" },
                CapDrop = new[] { "ALL" },
                PidsLimit = 128,
            },
        }, ct);
        created.EnsureSuccessStatusCode();
    }

    internal async Task<HttpResponseMessage> AttachProviderLoginAsync(string name, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/{DockerApiVer}/containers/{name}/attach?stream=1&stdin=1&stdout=1&stderr=1");
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.ParseAdd("tcp");
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.SwitchingProtocols) return response;
        response.Dispose();
        throw new InvalidOperationException("Docker did not open the private login terminal.");
    }

    internal async Task StartProviderLoginAsync(string name, CancellationToken ct)
    {
        using var response = await _http.PostAsync($"/{DockerApiVer}/containers/{name}/start", null, ct);
        response.EnsureSuccessStatusCode();
    }

    internal async Task<int> WaitProviderLoginAsync(string name, CancellationToken ct)
    {
        // The attached terminal is read until EOF. The default wait condition also works if
        // the command exited before the wait request reached the engine.
        using var response = await _http.PostAsync($"/{DockerApiVer}/containers/{name}/wait", null, ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return doc.RootElement.GetProperty("StatusCode").GetInt32();
    }

    internal async Task RemoveProviderLoginAsync(string name, CancellationToken ct)
    {
        using var response = await _http.DeleteAsync($"/{DockerApiVer}/containers/{name}?force=1&v=1", ct);
        if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
    }
}
