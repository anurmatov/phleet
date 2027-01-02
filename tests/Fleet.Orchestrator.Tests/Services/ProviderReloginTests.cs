using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class ProviderReloginTests : IDisposable
{
    private const string Route = "/api/setup/providers/relogin";
    private const string Before = """{"claudeAiOauth":{"refreshToken":"sample-previous-refresh"}}""";
    private const string Replacement = """{"claudeAiOauth":{"refreshToken":"sample-replacement-refresh"}}""";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("provider-relogin-test-");
    private string Dest => Path.Combine(_dir.FullName, ProviderCredentialsInspector.ClaudeFileName);

    public void Dispose() => _dir.Delete(recursive: true);

    private ProviderRelogin Service(Engine engine, Func<string, string?, string, CancellationToken, Task>? publish = null,
        TimeSpan? timeout = null, IConfiguration? settings = null)
    {
        settings ??= new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ProviderRelogin:Enabled"] = "true" }).Build();
        var config = new ConfigurationBuilder().AddConfiguration(settings).AddInMemoryCollection(
            new Dictionary<string, string?> { ["Provisioning:BaseDir"] = _dir.FullName }).Build();
        var docker = new DockerService(NullLogger<DockerService>.Instance, new HttpClient(engine) { BaseAddress = new Uri("http://localhost") });
        var temporal = new TemporalClientRegistry(Options.Create(new TemporalOptions()), NullLogger<TemporalClientRegistry>.Instance);
        File.WriteAllText(Dest, Before);
        return new ProviderRelogin(docker, temporal, config, NullLogger<ProviderRelogin>.Instance)
        {
            PublishAsync = publish ?? ((_, _, _, _) => Task.CompletedTask),
            AttemptTimeout = timeout ?? TimeSpan.FromSeconds(10),
        };
    }

    [Fact]
    public async Task OwnerWithCsrfCanStartButAnotherSessionCannotReadOrSubmit()
    {
        if (!OperatingSystem.IsLinux()) return;
        var engine = new Engine(_dir.FullName);
        var login = Service(engine);
        await login.StartAsync(default);
        await using var host = await SignInHost.StartAsync(relogin: login);
        var browser = await host.SignInBrowserAsync();
        var other = await host.SignInBrowserAsync(name: "Other browser");
        var app = await host.EnrolledAppAsync();
        var body = new { provider = "claude" };

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Post, Route, body: body)).StatusCode);
        foreach (var bearer in new[] { SignInHost.ServiceToken, app.AccessToken })
            Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, Route, bearer: bearer, requestHeader: true, body: body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, Route, cookie: browser, body: body)).StatusCode);
        var started = await host.SendAsync(HttpMethod.Post, Route, cookie: browser, requestHeader: true, body: body);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.True(started.Headers.CacheControl!.NoStore);
        var id = (await SignInHost.JsonAsync(started)).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(HttpMethod.Get, $"{Route}/{id}", cookie: other)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Post, $"{Route}/{id}/code",
            cookie: other, requestHeader: true, body: new { code = "sample" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete, $"{Route}/{id}",
            cookie: browser, requestHeader: true)).StatusCode);
        await login.StopAsync(default);
        Assert.Equal(Before, File.ReadAllText(Dest));
        Assert.False(Directory.Exists(engine.Scratch));
    }

    [Theory]
    [InlineData(true, false, "broadcast")]
    [InlineData(true, true, "publicationFailed")]
    [InlineData(false, false, "failed")]
    public async Task OnePasteValidatesBeforeSavingAndReportsPublicationSeparately(bool valid, bool failPublish, string expected)
    {
        if (!OperatingSystem.IsLinux()) return;
        var engine = new Engine(_dir.FullName) { Output = valid ? Replacement : "{}" };
        var published = false;
        var login = Service(engine, (provider, profile, _, _) =>
        {
            Assert.Equal("claude", provider);
            Assert.Null(profile);
            published = true;
            return failPublish ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
        });
        await login.StartAsync(default);
        var id = login.Start("session", "claude")!.Id;
        await Stage(login, id, "paste");
        using var before = File.Open(Dest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.False(login.Submit("session", id, "sample\nsecond"));
        Assert.True(login.Submit("session", id, "sample-code"));
        Assert.False(login.Submit("session", id, "sample-code"));
        await Stage(login, id, expected);
        await login.StopAsync(default);

        using var reader = new StreamReader(before);
        Assert.Equal(valid ? Replacement : Before, await reader.ReadToEndAsync());
        Assert.Equal(valid, published);
        if (valid) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Dest));
        Assert.False(Directory.Exists(engine.Scratch));
        Assert.Equal("sample-code\n", engine.Terminal.Input);
    }

    [Fact]
    public async Task A_profile_login_writes_only_its_profile_file_privately_and_publishes_that_profile()
    {
        if (!OperatingSystem.IsLinux()) return;
        var engine = new Engine(_dir.FullName) { Output = Replacement };
        string? publishedProfile = "unset";
        var login = Service(engine, (_, profile, _, _) => { publishedProfile = profile; return Task.CompletedTask; });
        await login.StartAsync(default);

        Assert.Null(login.Start("session", "claude", "Default"));
        var id = login.Start("session", "claude", "work")!.Id;
        await Stage(login, id, "paste");
        Assert.True(login.Submit("session", id, "sample-code"));
        await Stage(login, id, "broadcast");
        await login.StopAsync(default);

        var profileFile = Path.Combine(_dir.FullName, "provider-profiles", "claude", "work.json");
        Assert.Equal(Replacement, File.ReadAllText(profileFile));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(profileFile));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(profileFile)!));
        Assert.Equal(Before, File.ReadAllText(Dest));
        Assert.Equal("work", publishedProfile);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(profileFile)!));
        Assert.True(File.Exists(Path.Combine(_dir.FullName, "temporal-bridge", "provider-claude.work.generation")));
    }

    [Fact]
    public async Task Deleting_a_profile_is_refused_while_a_running_agent_uses_it_and_needs_the_owner()
    {
        if (!OperatingSystem.IsLinux()) return;
        var login = Service(new Engine(_dir.FullName));
        await using var host = await SignInHost.StartAsync(relogin: login, configure: b =>
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Provisioning:BaseDir"] = _dir.FullName }));
        var browser = await host.SignInBrowserAsync();
        var profileFile = Path.Combine(_dir.FullName, "provider-profiles", "codex", "work.json");
        Directory.CreateDirectory(Path.GetDirectoryName(profileFile)!);
        File.WriteAllText(profileFile, "{}");
        const string route = "/api/setup/providers/codex/profiles/work";

        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Delete, route, cookie: browser)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Delete,
            "/api/setup/providers/codex/profiles/Default", cookie: browser, requestHeader: true)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Post, Route,
            cookie: browser, requestHeader: true, body: new { provider = "codex", profile = "global" })).StatusCode);

        var registry = host.Services.GetRequiredService<AgentRegistry>();
        registry.UpdateAgent(new Fleet.Contracts.AgentHeartbeat("agent1", "idle", DateTimeOffset.UtcNow,
            CredentialProfile: "work", CredentialProvider: "codex"));
        var inUse = await host.SendAsync(HttpMethod.Delete, route, cookie: browser, requestHeader: true);
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Equal("agent1", (await SignInHost.JsonAsync(inUse)).GetProperty("agents")[0].GetString());
        Assert.True(File.Exists(profileFile));

        registry.UpdateAgent(new Fleet.Contracts.AgentHeartbeat("agent1", "idle", DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete, route, cookie: browser, requestHeader: true)).StatusCode);
        Assert.False(File.Exists(profileFile));
    }

    [Fact]
    public async Task Deleting_a_profile_waits_for_its_refresh_lock_and_refuses_linked_directories()
    {
        if (!OperatingSystem.IsLinux()) return;
        var login = Service(new Engine(_dir.FullName));
        await using var host = await SignInHost.StartAsync(relogin: login, configure: b =>
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Provisioning:BaseDir"] = _dir.FullName }));
        var browser = await host.SignInBrowserAsync();
        var profileFile = Path.Combine(_dir.FullName, "provider-profiles", "codex", "work.json");
        Directory.CreateDirectory(Path.GetDirectoryName(profileFile)!);
        File.WriteAllText(profileFile, "{}");

        // A refresh of codex/work holds the credential's lock; the delete waits for it.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = ProviderCredentialOrder.RunAsync(Path.Combine(_dir.FullName, "temporal-bridge"), "codex", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return true;
        }, default, "work");
        await entered.Task;
        var delete = host.SendAsync(HttpMethod.Delete, "/api/setup/providers/codex/profiles/work", cookie: browser, requestHeader: true);
        await Task.Delay(300);
        Assert.False(delete.IsCompleted);
        Assert.True(File.Exists(profileFile));

        // An agent starts on codex/work while the delete waits: it is seen once the lock is free.
        var registry = host.Services.GetRequiredService<AgentRegistry>();
        registry.UpdateAgent(new Fleet.Contracts.AgentHeartbeat("agent1", "idle", DateTimeOffset.UtcNow,
            CredentialProfile: "work", CredentialProvider: "codex"));
        release.SetResult();
        await refresh;
        var inUse = await delete;
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Equal("agent1", (await SignInHost.JsonAsync(inUse)).GetProperty("agents")[0].GetString());
        Assert.True(File.Exists(profileFile));

        registry.UpdateAgent(new Fleet.Contracts.AgentHeartbeat("agent1", "idle", DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete,
            "/api/setup/providers/codex/profiles/work", cookie: browser, requestHeader: true)).StatusCode);
        Assert.False(File.Exists(profileFile));

        // A linked provider directory is never followed.
        var elsewhere = Directory.CreateDirectory(Path.Combine(_dir.FullName, "elsewhere"));
        File.WriteAllText(Path.Combine(elsewhere.FullName, "work.json"), "{}");
        Directory.CreateSymbolicLink(Path.Combine(_dir.FullName, "provider-profiles", "gemini"), elsewhere.FullName);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Delete,
            "/api/setup/providers/gemini/profiles/work", cookie: browser, requestHeader: true)).StatusCode);
        Assert.True(File.Exists(Path.Combine(elsewhere.FullName, "work.json")));
    }

    [Fact]
    public void A_profile_save_refuses_to_write_through_a_symlink()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateDirectory(Path.Combine(_dir.FullName, "provider-profiles", "claude"));
        var target = Path.Combine(_dir.FullName, "elsewhere.json");
        File.WriteAllText(target, "untouched");
        File.CreateSymbolicLink(Path.Combine(dir.FullName, "work.json"), target);

        Assert.Throws<InvalidOperationException>(() =>
            ProviderRelogin.SaveProfileCredential(_dir.FullName, "claude", "work", "{}"u8.ToArray(), () => 1));
        Assert.Equal("untouched", File.ReadAllText(target));
    }

    /// <summary>
    /// `phleet init` writes PROVIDERRELOGIN__ENABLED=true into a fresh install's .env, which Compose
    /// gives this service as its environment. An install without the line keeps browser sign-in off.
    /// </summary>
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    public async Task TheLineAFreshInstallWritesTurnsBrowserSignInOn(string? value, bool available)
    {
        if (!OperatingSystem.IsLinux()) return;
        // A prefix of its own, so no other test sees the variable. The host reads the name without one.
        const string prefix = "FRESH_INSTALL_TEST_";
        Environment.SetEnvironmentVariable(prefix + "PROVIDERRELOGIN__ENABLED", value);
        try
        {
            var login = Service(new Engine(_dir.FullName),
                settings: new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build());
            await login.StartAsync(default);
            Assert.Equal(available, login.Start("session", "claude") is not null);
            await login.StopAsync(default);
        }
        finally { Environment.SetEnvironmentVariable(prefix + "PROVIDERRELOGIN__ENABLED", null); }
    }

    [Fact]
    public async Task CancelOrTimeoutRemoveTheHelperAndDoNotWriteCredentials()
    {
        if (!OperatingSystem.IsLinux()) return;
        var engine = new Engine(_dir.FullName);
        var login = Service(engine, timeout: TimeSpan.FromSeconds(1));
        await login.StartAsync(default);
        var id = login.Start("session", "claude")!.Id;
        await Stage(login, id, "expired");
        await login.StopAsync(default);
        Assert.False(login.Submit("session", id, "late"));
        Assert.Equal(Before, File.ReadAllText(Dest));
        Assert.False(Directory.Exists(engine.Scratch));
        Assert.True(engine.Removes >= 2); // startup reaper and attempt cleanup
    }

    [Fact]
    public async Task ReplacementWaitsForRefreshAndGetsAHigherGeneration()
    {
        if (!OperatingSystem.IsLinux()) return;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = ProviderCredentialOrder.RunAsync(_dir.FullName, "claude", async next =>
        {
            var generation = next();
            entered.SetResult();
            await release.Task;
            return generation;
        }, default);
        await entered.Task;
        var replace = ProviderCredentialOrder.RunAsync(_dir.FullName, "claude", next => Task.FromResult(next()), default);
        Assert.False(replace.IsCompleted);
        release.SetResult();
        Assert.True(await replace > await refresh);
    }

    [Theory]
    [InlineData("claude", "https://claude.com/oauth/authorize\u001b]8;;\nPaste code here if prompted >", null)]
    [InlineData("gemini", "https://accounts.google.com/o/oauth2/auth\nPaste the authorization code (or full callback URL) and press Enter:", null)]
    [InlineData("codex", "https://auth.openai.com/codex/device\nEnter this one-time code (expires in 15 minutes)\n   ABCD-EFGH\n", "ABCD-EFGH")]
    public void PinnedPromptShapesYieldOnlyTheProviderChallenge(string provider, string prompt, string? expected)
    {
        Assert.Equal(expected, ProviderRelogin.ParsePrompt(provider, prompt)!.Value.Code);
        Assert.Null(ProviderRelogin.ParsePrompt(provider, prompt.Replace("https://", "https://example.invalid/")));
    }

    [Fact]
    public async Task DockerAttachUpgradeIsBidirectionalOverTheUnixSocket()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var path = Path.Combine(_dir.FullName, "engine.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Docker:SocketPath"] = path }).Build();
        using var docker = new DockerService(NullLogger<DockerService>.Instance, config);

        var connected = docker.AttachProviderLoginAsync("sample-helper", ct);
        using var socket = await listener.AcceptAsync(ct);
        await using var server = new NetworkStream(socket);
        var headers = new StringBuilder();
        var one = new byte[1];
        while (!headers.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            await server.ReadExactlyAsync(one, ct);
            headers.Append((char)one[0]);
        }
        Assert.Contains("Upgrade: tcp", headers.ToString(), StringComparison.OrdinalIgnoreCase);
        await server.WriteAsync("HTTP/1.1 101 UPGRADED\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\nprompt"u8.ToArray(), ct);

        using var response = await connected;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var data = new byte[6];
        await stream.ReadExactlyAsync(data, ct);
        Assert.Equal("prompt", Encoding.UTF8.GetString(data));
        await stream.WriteAsync("sample"u8.ToArray(), ct);
        await server.ReadExactlyAsync(data, ct);
        Assert.Equal("sample", Encoding.UTF8.GetString(data));
    }

    private static async Task Stage(ProviderRelogin login, string id, string stage)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (login.Status("session", id)?.Stage != stage && !timeout.IsCancellationRequested)
            await Task.Delay(10);
        Assert.Equal(stage, login.Status("session", id)?.Stage);
    }

    private sealed class Engine(string baseDir) : HttpMessageHandler
    {
        public string Scratch => Path.Combine(baseDir, ".provider-relogin");
        public string Output { get; init; } = Replacement;
        public Terminal Terminal { get; } = new();
        public int Removes { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete)
            {
                Removes++;
                return new(HttpStatusCode.NoContent);
            }
            if (path.StartsWith("/v1.41/images/", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { Id = $"sha256:{new string('a', 64)}" }, options: JsonSerializerOptions.Default) };
            if (path.EndsWith("/create", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.StartsWith("sha256:", body.GetProperty("image").GetString());
                Assert.Equal("claude", body.GetProperty("entrypoint")[0].GetString());
                var host = body.GetProperty("hostConfig");
                Assert.Equal("bridge", host.GetProperty("networkMode").GetString());
                Assert.Equal("none", host.GetProperty("logConfig").GetProperty("type").GetString());
                Assert.False(host.GetProperty("publishAllPorts").GetBoolean());
                Assert.Equal($"{Scratch}:/phleet-login", Assert.Single(host.GetProperty("binds").EnumerateArray()).GetString());
                return new(HttpStatusCode.Created);
            }
            if (path.EndsWith("/attach", StringComparison.Ordinal))
                return new(HttpStatusCode.SwitchingProtocols) { Content = new TerminalContent(Terminal) };
            if (path.EndsWith("/start", StringComparison.Ordinal))
                return new(HttpStatusCode.NoContent);
            if (path.EndsWith("/wait", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Path.Combine(Scratch, ".claude"));
                File.WriteAllText(Path.Combine(Scratch, ".claude", ".credentials.json"), Output);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { StatusCode = 0 }, options: JsonSerializerOptions.Default) };
            }
            throw new InvalidOperationException("Unexpected Docker request.");
        }
    }

    private sealed class TerminalContent(Stream terminal) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(terminal);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class Terminal : MemoryStream
    {
        private readonly TaskCompletionSource _submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _read;
        public string? Input { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_read)
            {
                _read = true;
                return Encoding.UTF8.GetBytes("https://claude.com/oauth/authorize\nPaste code here if prompted > ", buffer.Span);
            }
            await _submitted.Task.WaitAsync(ct);
            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Input = Encoding.UTF8.GetString(buffer.Span);
            _submitted.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
