using System.Net;
using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// #804: saved Telegram tokens do not mean fleet-telegram runs. The setup status says whether it
/// answers, so the wizard can ask for `phleet enable telegram` instead of showing only "Connected".
/// </summary>
public sealed class SetupTelegramServiceTests : IDisposable
{
    private const string Tokens =
        "TELEGRAM_CTO_BOT_TOKEN=100000001:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n" +
        "TELEGRAM_NOTIFIER_BOT_TOKEN=100000002:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB\n";

    private readonly string _dir = Directory.CreateTempSubdirectory("setup-telegram-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : this((request, _) => Task.FromResult(answer(request))) { }

        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return answer(request, ct);
        }
    }

    private SetupService Setup(string env, Stub stub, Stub? playwright = null)
    {
        var envPath = Path.Combine(_dir, ".env");
        File.WriteAllText(envPath, env);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:EnvFilePath"] = envPath,
            ["Provisioning:BaseDir"] = _dir,
        }).Build();
        return new SetupService(config, null!, null!, null!, NullLogger<SetupService>.Instance,
            Substitute.For<ICredentialsReader>(), new UsageReadiness(config))
        {
            TelegramProbeHandler = () => stub,
            PlaywrightProbeHandler = () => playwright ?? new Stub(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
        };
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task Saved_tokens_report_whether_fleet_telegram_answers(HttpStatusCode health, bool running)
    {
        var stub = new Stub(_ => new HttpResponseMessage(health));
        var status = await Setup(Tokens, stub).GetStatusAsync(CancellationToken.None);

        Assert.True(status.Telegram.Configured);
        Assert.Equal(running, status.Telegram.ServiceRunning);
        Assert.Equal(new Uri("http://fleet-telegram:3800/health"), Assert.Single(stub.Requests));
    }

    [Fact]
    public async Task An_unreachable_service_is_not_running()
    {
        var stub = new Stub(_ => throw new HttpRequestException("Name or service not known"));
        var status = await Setup(Tokens, stub).GetStatusAsync(CancellationToken.None);

        Assert.False(status.Telegram.ServiceRunning);
    }

    [Fact]
    public async Task Without_saved_tokens_telegram_is_not_probed()
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var status = await Setup("FLEET_PROFILES=\n", stub).GetStatusAsync(CancellationToken.None);

        Assert.False(status.Telegram.Configured);
        Assert.Null(status.Telegram.ServiceRunning);
        Assert.Empty(stub.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.BadRequest, true)] // Bundled Playwright MCP answers this on /health.
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task Playwright_is_probed_without_telegram_tokens(HttpStatusCode health, bool available)
    {
        var telegram = new Stub(_ => throw new InvalidOperationException("Telegram should not be probed"));
        var playwright = new Stub(_ => new HttpResponseMessage(health));

        var status = await Setup("", telegram, playwright).GetStatusAsync(CancellationToken.None);

        Assert.Equal(available, status.PlaywrightAvailable);
        Assert.Equal(new Uri("http://fleet-playwright:3200/health"), Assert.Single(playwright.Requests));
    }

    [Fact]
    public async Task Unreachable_playwright_is_not_available()
    {
        var playwright = new Stub(_ => throw new HttpRequestException("Name or service not known"));

        var status = await Setup("", new Stub(_ => new(HttpStatusCode.OK)), playwright)
            .GetStatusAsync(CancellationToken.None);

        Assert.False(status.PlaywrightAvailable);
    }

    [Fact]
    public async Task Both_probes_start_before_either_finishes()
    {
        var telegramStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playwrightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var telegram = new Stub(async (_, ct) =>
        {
            telegramStarted.SetResult();
            await playwrightStarted.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var playwright = new Stub(async (_, ct) =>
        {
            playwrightStarted.SetResult();
            await telegramStarted.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var status = await Setup(Tokens, telegram, playwright).GetStatusAsync(CancellationToken.None);

        Assert.True(status.Telegram.ServiceRunning);
        Assert.True(status.PlaywrightAvailable);
    }
}
