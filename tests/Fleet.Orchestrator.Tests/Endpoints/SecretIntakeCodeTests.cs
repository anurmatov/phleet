using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Orchestrator.Tools;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// #758: a signed-out owner confirms a secret intake with a six-digit code sent to their Telegram.
/// The production sign-in pipeline and intake routes, with Telegram replaced by a recorder. Synthetic.
/// </summary>
public sealed class SecretIntakeCodeTests : IAsyncLifetime
{
    private const string Origin = "https://dash.example.test";
    private const string Key = "FLEET_SECRET_INTAKE_EXAMPLE";
    private const string Value = "synthetic-intake-value-5d1a";
    private const string RequestCode = "/api/secret-intake/request-code";
    private const string Preview = "/api/secret-intake/preview";
    private const string Redeem = "/api/secret-intake/redeem";

    /// <summary>Telegram as the tests see it: what was sent, and what Telegram answers.</summary>
    internal sealed class RecordingSender : ISecretIntakeCodeSender
    {
        public ConcurrentQueue<string> Sent { get; } = new();
        public ConcurrentQueue<SecretIntakeTelegram> To { get; } = new();
        public Func<Task<bool>> Answer { get; set; } = () => Task.FromResult(true);

        public async Task<bool> SendAsync(SecretIntakeTelegram to, string text, CancellationToken ct)
        {
            To.Enqueue(to);
            Sent.Enqueue(text);
            return await Answer();
        }

        public string LastCode => Regex.Match(Sent.Last(), @"code: (\d{6})").Groups[1].Value;
    }

    private readonly string _baseDir = Path.Combine(Path.GetTempPath(), $"secret-intake-code-{Guid.NewGuid():N}");
    private readonly RecordingSender _telegram = new();
    private SignInHost _host = null!;

    private string EnvPath => Path.Combine(_baseDir, ".env");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_baseDir);
        File.WriteAllText(EnvPath, "EXISTING_KEY=synthetic\n");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        try { Directory.Delete(_baseDir, recursive: true); } catch (IOException) { }
    }

    private string SettingsPath => Path.Combine(_baseDir, SecretIntakeTelegram.Directory, SecretIntakeTelegram.FileName);

    /// <summary>Writes the orchestrator-only settings file, owner-only.</summary>
    private void WriteSettings(string content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(SettingsPath, mode);
    }

    /// <param name="telegram">The orchestrator-only settings file; null leaves confirmation off.</param>
    /// <param name="environment">Configuration as Compose imports it from the shared .env.</param>
    private async Task StartAsync(string? telegram, Dictionary<string, string?>? environment = null)
    {
        if (telegram is not null) WriteSettings(telegram);
        _host = await SignInHost.StartAsync(durable: true, configure: builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = _baseDir,
                ["Provisioning:EnvFilePath"] = EnvPath,
                ["SecretProxy:Enabled"] = "true",
                [SecretIntakeRules.PublicOriginKey] = Origin,
            });
            if (environment is not null) builder.Configuration.AddInMemoryCollection(environment);
            builder.Services.AddSingleton(sp => SecretProxySettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
            builder.Services.AddSingleton<SecretProxyStateWriter>();
            builder.Services.AddSingleton<SecretStateSaveInterceptor>();
            builder.Services.AddSingleton<SecretIntakeStore>();
            builder.Services.AddSingleton<SecretIntakeService>();
            builder.Services.AddSingleton<ISecretIntakeCodeSender>(_telegram);
        }, map: app => app.MapSecretIntakeEndpoints());
    }

    private static string On(string token = "123456:synthetic-bot-token", long user = 424242) =>
        $"ENABLED=true\nBOT_TOKEN={token}\nUSER_ID={user}\n";

    private async Task<string> MintAsync()
    {
        var context = new DefaultHttpContext();
        AgentCallerHttp.Set(context, new AgentCaller("agent1", AgentCallerKind.Agent));
        var tools = new SecretIntakeTools(_host.Services.GetRequiredService<SecretIntakeService>(),
            _host.Services.GetRequiredService<SecretIntakeStore>(), new HttpContextAccessor { HttpContext = context });
        var url = JsonDocument.Parse(await tools.CreateAsync(Key + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), "static", ["api.example.test"]))
            .RootElement.GetProperty("url").GetString()!;
        return url[(url.IndexOf("#intake=", StringComparison.Ordinal) + 8)..];
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body, string? origin = Origin, bool header = true,
        string? bearer = null, string? cookie = null)
    {
        var request = SignInHost.Request(HttpMethod.Post, path, bearer, cookie, requestHeader: header, body: body);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return _host.Client().SendAsync(request);
    }

    private static string Wrong(string code) => ((int.Parse(code) + 1) % 1_000_000).ToString("D6");

    // ── off by default ───────────────────────────────────────────────────────

    [Fact]
    public async Task OptInOff_TheOwnerFlowIsUnchanged_AndNoCodeIsSentOrAccepted()
    {
        await StartAsync(telegram: null);
        var token = await MintAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(RequestCode, new { token })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Preview, new { token, code = "123456" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Redeem, new { token, value = Value, code = "123456" })).StatusCode);
        Assert.Empty(_telegram.Sent);

        var owner = await _host.SignInBrowserAsync();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(Preview, new { token }, cookie: owner)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, new { token, value = Value }, cookie: owner)).StatusCode);
    }

    // ── the code path ────────────────────────────────────────────────────────

    [Fact]
    public async Task SignedOut_TheDmThenPreviewThenOneSave_AndNoSessionComesOfIt()
    {
        await StartAsync(On());
        var token = await MintAsync();

        var sent = await PostAsync(RequestCode, new { token });
        Assert.Equal(HttpStatusCode.NoContent, sent.StatusCode);
        var dm = Assert.Single(_telegram.Sent);
        Assert.Matches(@"^Secret intake code: \d{6}\n", dm);
        Assert.Contains("Key: " + Key, dm);
        Assert.Contains("Sent only to: api.example.test", dm);
        Assert.Contains("Header: Authorization", dm);
        Assert.Contains("never in chat", dm);
        Assert.DoesNotContain("http", dm, StringComparison.OrdinalIgnoreCase);
        var code = _telegram.LastCode;

        var responses = new List<HttpResponseMessage> { sent };
        for (var i = 0; i < 2; i++) // a preview never claims
        {
            var preview = await PostAsync(Preview, new { token, code });
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.StartsWith(Key, (await SignInHost.JsonAsync(preview)).GetProperty("envKeyName").GetString());
            responses.Add(preview);
        }
        var saves = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => PostAsync(Redeem, new { token, value = $"{Value}-{i}", code })));
        Assert.Single(saves, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(saves.Where(r => r.StatusCode != HttpStatusCode.Created),
            r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Conflict }));
        responses.AddRange(saves);

        // No cookie or session was handed out, and nothing else opened up.
        Assert.All(responses, r => Assert.False(r.Headers.Contains("Set-Cookie")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("/api/agents/example/restart", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.SendAsync(HttpMethod.Get, "/api/agents")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(Preview, new { token, code })).StatusCode);
    }

    [Fact]
    public async Task AnotherOrigin_GetOrHead_ABearer_OrAnotherLink_GetsNothing()
    {
        await StartAsync(On());
        var token = await MintAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(RequestCode, new { token })).StatusCode);
        var code = _telegram.LastCode;
        var app = await _host.EnrolledAppAsync();

        foreach (var (path, body) in new (string, object)[]
        {
            (RequestCode, new { token }), (Preview, new { token, code }), (Redeem, new { token, value = Value, code }),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, origin: "https://evil.example.test")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, origin: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, header: false)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, bearer: SignInHost.ServiceToken)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, bearer: app.AccessToken)).StatusCode);
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
                Assert.False((await _host.SendAsync(method, path)).IsSuccessStatusCode, $"{method} {path}");
        }
        var other = await MintAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(Preview, new { token = other[..^1] + (other[^1] == 'A' ? "B" : "A"), code })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Preview, new { token = other, code })).StatusCode);
        Assert.Single(_telegram.Sent);

        // The link is still whole for its own code.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, new { token, value = Value, code })).StatusCode);
    }

    // ── guesses ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task FiveWrongCodes_AcrossPreviewAndRedeem_LockTheCode_ButNotTheOwner()
    {
        await StartAsync(On());
        var token = await MintAsync();
        await PostAsync(RequestCode, new { token });
        var code = _telegram.LastCode;

        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(i % 2 == 0 ? Preview : Redeem, new { token, value = Value, code = Wrong(code) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(Preview, new { token, code })).StatusCode); // four do not lock
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Redeem, new { token, value = Value, code = Wrong(code) })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Preview, new { token, code })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Redeem, new { token, value = Value, code })).StatusCode);
        Assert.False(File.ReadAllText(EnvPath).Contains(Key, StringComparison.Ordinal));

        var owner = await _host.SignInBrowserAsync();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, new { token, value = Value }, cookie: owner)).StatusCode);
    }

    [Fact]
    public async Task ConcurrentWrongGuesses_LockTheCode()
    {
        await StartAsync(On());
        var token = await MintAsync();
        await PostAsync(RequestCode, new { token });
        var code = _telegram.LastCode;

        var guesses = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            PostAsync(i % 2 == 0 ? Preview : Redeem, new { token, value = Value, code = Wrong(code) })));
        Assert.All(guesses, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Preview, new { token, code })).StatusCode);
    }

    // ── sends ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ParallelSends_GetOnePerLink_AndFivePerTenMinutes()
    {
        await StartAsync(On());
        var tokens = new List<string>();
        for (var i = 0; i < 8; i++) tokens.Add(await MintAsync());

        var answers = await Task.WhenAll(tokens.SelectMany(t => new[] { t, t }).Select(t => PostAsync(RequestCode, new { token = t })));
        Assert.Equal(SecretIntakeStore.MaxSendsPerWindow, answers.Count(a => a.StatusCode == HttpStatusCode.NoContent));
        Assert.All(answers.Where(a => a.StatusCode != HttpStatusCode.NoContent), a => Assert.Equal(HttpStatusCode.TooManyRequests, a.StatusCode));
        Assert.Equal(SecretIntakeStore.MaxSendsPerWindow, _telegram.Sent.Count);

        _host.Time.Advance(SecretIntakeStore.SendWindow);
        var fresh = await MintAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(RequestCode, new { token = fresh })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(RequestCode, new { token = fresh })).StatusCode); // no resend
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("timeout")]
    public async Task ASendThatFails_LeavesNoUsableCode_AndNoSecondSend(string failure)
    {
        await StartAsync(On());
        var token = await MintAsync();
        _telegram.Answer = failure == "refused" ? () => Task.FromResult(false) : () => throw new TaskCanceledException();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(RequestCode, new { token })).StatusCode);
        var code = _telegram.LastCode;
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Preview, new { token, code })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Redeem, new { token, value = Value, code })).StatusCode);
        _telegram.Answer = () => Task.FromResult(true);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(RequestCode, new { token })).StatusCode);
    }

    [Fact]
    public async Task ACode_ExpiresAfterThreeMinutes()
    {
        await StartAsync(On());
        var token = await MintAsync();
        await PostAsync(RequestCode, new { token });
        var code = _telegram.LastCode;
        _host.Time.Advance(SecretIntakeStore.CodeLifetime);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Preview, new { token, code })).StatusCode);
    }

    // ── where the settings come from ─────────────────────────────────────────

    [Fact]
    public async Task SettingsFromTheEnvironment_CannotEnableOrRedirect_BeforeOrAfterTheSharedEnvFileChanges()
    {
        // As Compose imports the shared .env: the keys are in the environment, and in the file.
        var environment = new Dictionary<string, string?>
        {
            ["SecretIntake:TelegramConfirmEnabled"] = "true",
            ["SecretIntake:TelegramBotToken"] = "999:attacker-token",
            ["SecretIntake:TelegramUserId"] = "999",
        };
        File.AppendAllText(EnvPath, "SecretIntake__TelegramConfirmEnabled=true\nSecretIntake__TelegramBotToken=999:attacker-token\nSecretIntake__TelegramUserId=999\n");
        await StartAsync(telegram: null, environment);
        var token = await MintAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(RequestCode, new { token })).StatusCode);

        // The shared keys are removed after startup; the environment still holds them. Still off.
        File.WriteAllText(EnvPath, "EXISTING_KEY=synthetic\n");
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(RequestCode, new { token })).StatusCode);
        Assert.Empty(_telegram.Sent);

        // Only the orchestrator-only file switches it on, and only its bot and owner are used.
        WriteSettings(On(token: "123456:synthetic-bot-token", user: 424242));
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(RequestCode, new { token })).StatusCode);
        var to = Assert.Single(_telegram.To);
        Assert.Equal(("123456:synthetic-bot-token", 424242L), (to.BotToken, to.UserId));
    }

    [Fact]
    public async Task ASettingsFileOthersCanRead_OrALink_IsNotUsed()
    {
        if (OperatingSystem.IsWindows()) return;
        await StartAsync(On());
        var token = await MintAsync();

        File.SetUnixFileMode(SettingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(RequestCode, new { token })).StatusCode);

        var target = Path.Combine(_baseDir, "elsewhere.env");
        File.WriteAllText(target, On());
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Delete(SettingsPath);
        File.CreateSymbolicLink(SettingsPath, target);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(RequestCode, new { token })).StatusCode);
        Assert.Empty(_telegram.Sent);
    }

    // ── no trace of the bot token ────────────────────────────────────────────

    [Fact]
    public async Task TheTelegramClient_StartsNoHttpActivity_SoTheTokenReachesNoTrace()
    {
        const string Token = "777000:synthetic-trace-token";
        var captured = new ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("System.Net", StringComparison.Ordinal),
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                captured.Enqueue(activity.DisplayName);
                foreach (var tag in activity.TagObjects) captured.Enqueue($"{tag.Key}={tag.Value}");
            },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        // Nothing listens on this port: the request fails, after any activity would have started.
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/bot{Token}/sendMessage";
        probe.Stop();

        // A plain handler does trace the URL: the listener sees it.
        using (var plain = new HttpClient(new SocketsHttpHandler()))
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => plain.GetAsync(url));
        Assert.Contains(captured, c => c.Contains(Token, StringComparison.Ordinal));

        captured.Clear();
        using var services = TelegramIntakeCodeSender.AddTo(new ServiceCollection()).BuildServiceProvider();
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(TelegramIntakeCodeSender.ClientName);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetAsync(url));
        Assert.DoesNotContain(captured, c => c.Contains(Token, StringComparison.Ordinal));
    }
}
