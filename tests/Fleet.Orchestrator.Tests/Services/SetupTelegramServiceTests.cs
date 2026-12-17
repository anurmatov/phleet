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

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(answer(request));
        }
    }

    private SetupService Setup(string env, Stub stub)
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
    public async Task Without_saved_tokens_nothing_is_probed()
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var status = await Setup("FLEET_PROFILES=\n", stub).GetStatusAsync(CancellationToken.None);

        Assert.False(status.Telegram.Configured);
        Assert.Null(status.Telegram.ServiceRunning);
        Assert.Empty(stub.Requests);
    }
}
