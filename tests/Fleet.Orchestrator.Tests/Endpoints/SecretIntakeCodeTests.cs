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
        public Func<Task<bool>> Answer { get; set; } = () => Task.FromResult(true);

        public async Task<bool> SendAsync(SecretIntakeTelegram to, string text, CancellationToken ct)
        {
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

    /// <param name="telegram">The orchestrator-only settings; null leaves confirmation off.</param>
    private async Task StartAsync(Dictionary<string, string?>? telegram)
    {
        _host = await SignInHost.StartAsync(durable: true, configure: builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = _baseDir,
                ["Provisioning:EnvFilePath"] = EnvPath,
                ["SecretProxy:Enabled"] = "true",
                [SecretIntakeRules.PublicOriginKey] = Origin,
            });
            if (telegram is not null) builder.Configuration.AddInMemoryCollection(telegram);
            builder.Services.AddSingleton(sp => SecretProxySettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
            builder.Services.AddSingleton<SecretProxyStateWriter>();
            builder.Services.AddSingleton<SecretStateSaveInterceptor>();
            builder.Services.AddSingleton<SecretIntakeStore>();
            builder.Services.AddSingleton<SecretIntakeService>();
            builder.Services.AddSingleton<ISecretIntakeCodeSender>(_telegram);
        }, map: app => app.MapSecretIntakeEndpoints());
    }

    private static Dictionary<string, string?> On() => new()
    {
        [SecretIntakeTelegram.EnabledKey] = "true",
        [SecretIntakeTelegram.BotTokenKey] = "123456:synthetic-bot-token",
        [SecretIntakeTelegram.UserIdKey] = "424242",
    };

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

    [Theory]
    [InlineData("SecretIntake__TelegramConfirmEnabled=true")]
    [InlineData("SecretIntake__TelegramBotToken=999:attacker-token")]
    [InlineData("secretintake__telegramuserid=999")]
    [InlineData("DOTNET_SecretIntake__TelegramUserId=999")]
    public async Task ASettingInTheSharedEnvFile_MakesCodesUnavailable_NeverRedirected(string sharedLine)
    {
        File.AppendAllText(EnvPath, sharedLine + "\n");
        await StartAsync(On());
        var token = await MintAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(RequestCode, new { token })).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(Preview, new { token, code = "123456" })).StatusCode);
        Assert.Empty(_telegram.Sent);
    }

    [Fact]
    public void SharedSettingsAlone_CannotEnableConfirmation()
    {
        File.WriteAllText(EnvPath, "SecretIntake__TelegramConfirmEnabled=true\nSecretIntake__TelegramBotToken=1:t\nSecretIntake__TelegramUserId=5\n");
        // Even when the host reads the same values from its environment, as compose's env_file does.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:EnvFilePath"] = EnvPath,
            [SecretIntakeRules.PublicOriginKey] = Origin,
            [SecretIntakeTelegram.EnabledKey] = "true",
            [SecretIntakeTelegram.BotTokenKey] = "1:t",
            [SecretIntakeTelegram.UserIdKey] = "5",
        }).Build();
        Assert.Null(SecretIntakeTelegram.Read(config, authRequired: true).Settings);

        File.WriteAllText(EnvPath, "EXISTING_KEY=synthetic\n");
        Assert.NotNull(SecretIntakeTelegram.Read(config, authRequired: true).Settings);
        Assert.Null(SecretIntakeTelegram.Read(config, authRequired: false).Settings);
    }
}
