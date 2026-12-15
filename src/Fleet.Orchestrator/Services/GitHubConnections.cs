using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fleet.Orchestrator.Application;

namespace Fleet.Orchestrator.Services;

/// <summary>GitHub.com app credentials never appear in discovery results or agent tool responses.</summary>
public sealed class GitHubConnections(IConfiguration config, IHttpClientFactory factory)
{
    internal const string Client = "github-connections";
    private const string Prefix = "APP_";
    private readonly ConcurrentDictionary<long, long> _revisions = new();
    internal long Revision(long id) => _revisions.GetValueOrDefault(id);

    private readonly string _env = EnvFile.PathFrom(config);
    private string Keys => Path.Combine(Path.GetDirectoryName(_env)!, "github-apps.env");
    private static readonly Regex Slug = new(@"\A[a-zA-Z0-9_-]{1,100}\z");
    internal static bool FullName(string name) =>
        Regex.IsMatch(name, @"\A[a-zA-Z0-9-]{1,100}/[a-zA-Z0-9_.-]{1,100}\z") && !name.EndsWith("/.") && !name.EndsWith("/..");

    internal static void AddTo(IServiceCollection services)
    {
        services.AddSingleton<GitHubConnections>();
        services.AddSingleton<IntegrationRequests>();
        services.AddScoped<ProjectCatalog>();
        services.AddHttpClient(Client, http =>
        {
            http.BaseAddress = new Uri("https://api.github.com/");
            http.Timeout = TimeSpan.FromSeconds(20);
            http.MaxResponseContentBufferSize = 12 * 1024 * 1024;
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Phleet");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null,
        }).RemoveAllLoggers();
    }

    private sealed class Key(long id, string value, bool primary)
    {
        public long Id => id;
        public string Value => value;
        public bool Primary => primary;
    }

    private Dictionary<long, Key> Stored()
    {
        var env = EnvFile.ReadOrThrow(_env);
        var result = new Dictionary<long, Key>();
        foreach (var (name, value) in EnvFile.ReadOrThrow(Keys))
            if (name.StartsWith(Prefix, StringComparison.Ordinal) && long.TryParse(name[Prefix.Length..], out var id) && id > 0)
                result[id] = new(id, value, false);
        if (long.TryParse(env.GetValueOrDefault("GITHUB_APP_ID"), out var primary) && primary > 0 &&
            SetupService.IsConfigured(env, "GITHUB_APP_PEM"))
            result[primary] = new(primary, env["GITHUB_APP_PEM"], true);
        return result;
    }

    private Key Read(long id) => Stored().GetValueOrDefault(id) ?? throw new CatalogError("GitHub connection not found.", 404);

    private static string Jwt(Key key)
    {
        try
        {
            var pem = key.Value.StartsWith("-----BEGIN", StringComparison.Ordinal)
                ? key.Value : Encoding.UTF8.GetString(Convert.FromBase64String(key.Value));
            return SetupService.GenerateGitHubJwt(key.Id.ToString(), pem);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or CryptographicException)
        {
            throw new CatalogError("Check the GitHub App ID and RSA private key.");
        }
    }

    private async Task<JsonDocument> SendAsync(string path, string? bearer, CancellationToken ct, bool post = false)
    {
        using var http = factory.CreateClient(Client);
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (post && bearer is not null)
            request.Content = JsonContent.Create(new { permissions = new { metadata = "read" } });
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new CatalogError(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "GitHub rejected this credential. Reconnect the app.",
                HttpStatusCode.Forbidden => "GitHub denied access. Check permissions or try again later.",
                _ => "GitHub could not complete the request. Check the installation and retry.",
            }, 502);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }

    internal async Task<GitHubConnection> ConvertAsync(string code, CancellationToken ct)
    {
        if (!Regex.IsMatch(code ?? "", @"\A[a-zA-Z0-9_-]{1,256}\z")) throw new CatalogError("Invalid registration code.");
        using var doc = await SendAsync($"app-manifests/{code}/conversions", null, ct, post: true);
        var app = doc.RootElement;
        return await ConnectAsync(new(app.GetProperty("id").GetInt64().ToString(),
            app.GetProperty("pem").GetString()!), ct);
    }

    internal async Task<GitHubConnection> ConnectAsync(GitHubManualInput input, CancellationToken ct)
    {
        if (!long.TryParse(input.AppId, out var id) || id < 1 || string.IsNullOrWhiteSpace(input.PrivateKeyPem)
            || input.PrivateKeyPem.Length > 16384)
            throw new CatalogError("Enter an App ID and a private key.");
        if (input.ReplaceAppId is long expected && id != expected)
            throw new CatalogError("Reconnect with the same App ID. Add a different app separately.");
        var key = new Key(id, Convert.ToBase64String(Encoding.UTF8.GetBytes(input.PrivateKeyPem.Trim())), false);
        var app = await InspectAsync(key, ct);
        using var held = await EnvFile.LockAsync(ct);
        var previous = Stored().GetValueOrDefault(id);
        if (previous is not null && input.ReplaceAppId is null) throw new CatalogError("Already connected. Choose Reconnect to rotate its key.", 409);
        if (previous is null && input.ReplaceAppId is not null) throw new CatalogError("Connection was removed.", 409);
        if (previous?.Primary == true)
            await EnvFile.EditWhileLockedAsync(_env, lines => EnvFile.Upsert(lines, new() { ["GITHUB_APP_PEM"] = key.Value }), ct, ownerOnly: true);
        else
            await EnvFile.EditWhileLockedAsync(Keys, lines => EnvFile.Upsert(lines, new() { [Prefix + id] = key.Value }), ct, ownerOnly: true);
        _revisions.AddOrUpdate(id, 1, (_, old) => old + 1);
        return app with { Primary = previous?.Primary == true };
    }

    // The first run can opt into the existing agent authentication path. Additional connections
    // remain private to the orchestrator. Never silently replace a deployment's default.
    internal async Task ActivateAsync(long id, CancellationToken ct)
    {
        var key = Read(id);
        var connection = await InspectAsync(key, ct);
        if (!connection.Installations.Any(i => i.Repositories.Length > 0))
            throw new CatalogError("Install the app and grant repository access first.", 409);
        using var held = await EnvFile.LockAsync(ct);
        if (Read(id).Value != key.Value || Stored().Values.Any(k => k.Primary))
            throw new CatalogError("The default connection changed. Refresh and try again.", 409);
        await EnvFile.EditWhileLockedAsync(_env, lines => EnvFile.Upsert(lines, new()
        {
            ["GITHUB_APP_ID"] = id.ToString(), ["GITHUB_APP_PEM"] = key.Value,
            ["GITHUB_APP_EXPLICIT_REFS"] = "true",
            ["GITHUB_LAST_VALIDATED_UTC"] = DateTime.UtcNow.ToString("O"),
        }), ct, ownerOnly: true);
        await EnvFile.EditWhileLockedAsync(Keys, lines => EnvFile.Remove(lines, Prefix + id), ct, ownerOnly: true);
    }

    internal async Task DisconnectAsync(long id, CancellationToken ct)
    {
        using var held = await EnvFile.LockAsync(ct);
        var key = Read(id);
        await EnvFile.EditWhileLockedAsync(Keys, lines => EnvFile.Remove(lines, Prefix + id), ct, ownerOnly: true);
        if (key.Primary)
        {
            string[] fields = ["GITHUB_APP_ID", "GITHUB_APP_PEM", "GITHUB_LAST_VALIDATED_UTC", "GITHUB_APP_EXPLICIT_REFS"];
            await EnvFile.EditWhileLockedAsync(_env, lines => fields.Aggregate(lines, EnvFile.Remove), ct, ownerOnly: true);
        }
    }

    internal async Task<List<GitHubConnection>> ListAsync(CancellationToken ct)
    {
        var result = new List<GitHubConnection>();
        foreach (var key in Stored().Values.OrderByDescending(k => k.Primary))
        {
            try { result.Add(await InspectAsync(key, ct)); }
            catch (Exception e) when (!ct.IsCancellationRequested && e is CatalogError or HttpRequestException or
                OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                result.Add(new(key.Id, $"App {key.Id}", "", key.Primary, [], "Verification failed. Retry or reconnect."));
            }
        }
        return result;
    }

    internal async Task<GitHubConnection> CheckAsync(long id, CancellationToken ct)
    {
        var key = Read(id);
        var app = await InspectAsync(key, ct);
        if (Read(id).Value != key.Value) throw new CatalogError("Connection changed. Sync and try again.", 409);
        return app;
    }

    private async Task<GitHubConnection> InspectAsync(Key key, CancellationToken ct)
    {
        using var app = await SendAsync("app", Jwt(key), ct);
        var root = app.RootElement;
        var slug = root.GetProperty("slug").GetString() ?? "";
        if (root.GetProperty("id").GetInt64() != key.Id || !Slug.IsMatch(slug))
            throw new CatalogError("GitHub returned a different app.", 502);
        var installations = new List<GitHubInstallation>();
        for (int page = 1; ; page++)
        {
            using var list = await SendAsync($"app/installations?per_page=100&page={page}", Jwt(key), ct);
            foreach (var item in list.RootElement.EnumerateArray())
            {
                var id = item.GetProperty("id").GetInt64();
                var account = item.GetProperty("account");
                var login = account.GetProperty("login").GetString() ?? "";
                if (id <= 0 || !Slug.IsMatch(login)) throw new CatalogError("Invalid GitHub installation.", 502);
                var suspended = item.TryGetProperty("suspended_at", out var when) && when.ValueKind != JsonValueKind.Null;
                var repos = suspended ? [] : await RepositoriesAsync(key, id, ct);
                installations.Add(new(id, login, account.GetProperty("type").GetString()!, suspended, repos));
            }
            if (list.RootElement.GetArrayLength() < 100) break;
        }
        return new(key.Id, root.GetProperty("name").GetString() ?? slug, slug, key.Primary, installations.ToArray());
    }

    private async Task<GitHubRepo[]> RepositoriesAsync(Key key, long installation, CancellationToken ct)
    {
        using var credentials = await SendAsync($"app/installations/{installation}/access_tokens", Jwt(key), ct, post: true);
        var token = credentials.RootElement.GetProperty("token").GetString();
        if (string.IsNullOrWhiteSpace(token)) throw new CatalogError("No installation credential returned.", 502);
        var result = new List<GitHubRepo>();
        for (int page = 1; ; page++)
        {
            using var list = await SendAsync($"installation/repositories?per_page=100&page={page}", token, ct);
            var repos = list.RootElement.GetProperty("repositories");
            foreach (var repo in repos.EnumerateArray())
            {
                var full = repo.GetProperty("full_name").GetString() ?? "";
                if (!FullName(full)) throw new CatalogError("Invalid GitHub repository.", 502);
                result.Add(new(repo.GetProperty("id").GetInt64(), full, repo.GetProperty("default_branch").GetString() ?? "",
                    repo.GetProperty("private").GetBoolean(), repo.GetProperty("archived").GetBoolean()));
            }
            if (repos.GetArrayLength() < 100) break;
        }
        return result.ToArray();
    }

    internal async Task<ProjectRepo> ImportAsync(ProjectCatalog catalog, GitHubImport selection, CancellationToken ct)
    {
        var app = await CheckAsync(selection.AppId, ct);
        var repo = app.Installations.SingleOrDefault(i => i.Id == selection.InstallationId)?.Repositories
            .SingleOrDefault(r => r.Id == selection.RepositoryId)
            ?? throw new CatalogError("GitHub no longer lists this repository. Sync and try again.", 409);
        return await catalog.ImportAsync(selection, repo, ct);
    }
}
