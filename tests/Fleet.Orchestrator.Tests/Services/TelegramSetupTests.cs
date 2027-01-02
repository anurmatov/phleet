using System.Net;
using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class TelegramSetupTests : IDisposable
{
    private static readonly string CtoToken = "12345:" + new string('a', 35);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("telegram-setup-");
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private string EnvPath => Path.Combine(_dir.FullName, ".env");

    public void Dispose()
    {
        _services.Dispose();
        _dir.Delete(recursive: true);
    }

    private (SetupService Setup, ConfigService Config) Create()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:EnvFilePath"] = EnvPath,
            ["Provisioning:BaseDir"] = _dir.FullName,
        }).Build();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        var docker = new DockerService(NullLogger<DockerService>.Instance, new HttpClient());
        var provisioning = new ContainerProvisioningService(
            scopes, new DockerAgentRuntime(docker, NullLogger<DockerAgentRuntime>.Instance), config, new JournalTokenService(config), NullLogger<ContainerProvisioningService>.Instance);
        return (new SetupService(config, docker, provisioning, scopes, NullLogger<SetupService>.Instance,
                new EnvFileCredentialsReader(config, NullLogger<EnvFileCredentialsReader>.Instance), new UsageReadiness(config)),
            new ConfigService(config, Options.Create(new RabbitMqOptions { Host = "", Exchange = "" }),
                scopes, NullLogger<ConfigService>.Instance));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingTheCtoBotConnectsTelegramWithoutExposingItsToken(bool useExample)
    {
        if (useExample)
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Fleet.sln"))) root = root.Parent;
            Assert.NotNull(root);
            File.Copy(Path.Combine(root.FullName, ".env.example"), EnvPath);
        }
        var (setup, config) = Create();
        var req = new TelegramSetupRequest(CtoToken, "456");
        var handler = new TelegramHandler();
        using var http = new HttpClient(handler);

        Assert.True((await setup.ValidateTelegramAsync(req, http, CancellationToken.None)).Valid);
        Assert.Equal($"/bot{CtoToken}/getMe", Assert.Single(handler.Requests));
        await setup.SaveTelegramAsync(req, config, CancellationToken.None);

        var env = EnvFile.Read(EnvPath);
        Assert.Equal(CtoToken, env["TELEGRAM_CTO_BOT_TOKEN"]);
        Assert.DoesNotContain("TELEGRAM_NOTIFIER_BOT_TOKEN", env.Keys);
        Assert.DoesNotContain("FLEET_GROUP_CHAT_ID", env.Keys);
        Assert.True(setup.GetStatus().Telegram.Configured);
        var rich = setup.GetRichConnectionsStatus().Telegram;
        Assert.True(rich.Configured);
        Assert.Equal("•••aaaa", rich.MaskedCtoBotToken);
        Assert.Equal("456", rich.UserId);
        Assert.DoesNotContain(CtoToken, JsonSerializer.Serialize(rich));
    }

    /// <summary>An upgraded .env can still hold the retired keys: they are neither checked nor changed.</summary>
    [Fact]
    public async Task AnEditReusesTheSavedToken_AndIgnoresRetiredKeys()
    {
        await File.WriteAllTextAsync(EnvPath,
            $"TELEGRAM_CTO_BOT_TOKEN={CtoToken}\nTELEGRAM_NOTIFIER_BOT_TOKEN=malformed\nFLEET_GROUP_CHAT_ID=not-a-number\n");
        var (setup, config) = Create();
        Assert.True(setup.GetStatus().Telegram.Configured);
        var req = new TelegramSetupRequest(null, "456");

        var handler = new TelegramHandler();
        using var http = new HttpClient(handler);
        var result = await setup.ValidateTelegramAsync(req, http, CancellationToken.None);
        Assert.True(result.Valid);
        Assert.Equal($"/bot{CtoToken}/getMe", Assert.Single(handler.Requests));

        await setup.SaveTelegramAsync(req, config, CancellationToken.None);
        var env = EnvFile.Read(EnvPath);
        Assert.Equal(CtoToken, env["TELEGRAM_CTO_BOT_TOKEN"]);
        Assert.Equal("malformed", env["TELEGRAM_NOTIFIER_BOT_TOKEN"]);
        Assert.Equal("not-a-number", env["FLEET_GROUP_CHAT_ID"]);
        Assert.Equal("456", env["TELEGRAM_USER_ID"]);
    }

    private sealed class TelegramHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"result":{"id":1,"username":"fixture_bot","title":"Fixture"}}"""),
            });
        }
    }
}
