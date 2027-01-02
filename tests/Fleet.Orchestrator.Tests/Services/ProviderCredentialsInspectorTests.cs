using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class ProviderCredentialsInspectorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"fleet-creds-{Guid.NewGuid():N}");

    public ProviderCredentialsInspectorTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static string FakeJwt(long expUnixSeconds)
    {
        static string B64Url(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64Url("{\"alg\":\"RS256\"}")}.{B64Url($"{{\"exp\":{expUnixSeconds}}}")}.sig";
    }

    [Fact]
    public void Inspect_WhenFilesMissing_ReturnsAllDisconnected()
    {
        var status = ProviderCredentialsInspector.Inspect(_tempDir);

        Assert.False(status.Claude.Connected);
        Assert.False(status.Codex.Connected);
        Assert.False(status.Gemini.Connected);
    }

    [Fact]
    public void Inspect_ReadsValidCredentials_WithoutExposingSecrets()
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var claudeExp = new DateTimeOffset(now.AddHours(4));
        var codexExp = new DateTimeOffset(now.AddDays(5));
        var geminiExp = new DateTimeOffset(now.AddMinutes(45));

        const string claudeSecret = "sk-ant-ort01-super-secret-refresh-token";
        const string codexSecret = "rt_codex_super_secret_refresh_token";
        const string geminiSecret = "1//gemini_super_secret_refresh_token";

        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.ClaudeFileName), JsonSerializer.Serialize(new
        {
            claudeAiOauth = new
            {
                accessToken = "sk-ant-oat01-access",
                refreshToken = claudeSecret,
                expiresAt = claudeExp.ToUnixTimeMilliseconds(),
            },
        }));

        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.CodexFileName), JsonSerializer.Serialize(new
        {
            tokens = new
            {
                access_token = FakeJwt(codexExp.ToUnixTimeSeconds()),
                refresh_token = codexSecret,
            },
        }));

        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.GeminiFileName), JsonSerializer.Serialize(new
        {
            token = new
            {
                access_token = "ya29.access",
                refresh_token = geminiSecret,
                expiry = geminiExp.ToString("O"),
            },
        }));

        var status = ProviderCredentialsInspector.Inspect(_tempDir, now);

        Assert.True(status.Claude.Connected);
        Assert.False(status.Claude.Expired);
        Assert.Equal(claudeExp.UtcDateTime, status.Claude.ExpiresAt);

        Assert.True(status.Codex.Connected);
        Assert.False(status.Codex.Expired);
        Assert.Equal(codexExp.UtcDateTime, status.Codex.ExpiresAt);

        Assert.True(status.Gemini.Connected);
        Assert.False(status.Gemini.Expired);
        Assert.Equal(geminiExp.UtcDateTime, status.Gemini.ExpiresAt);

        var serialized = JsonSerializer.Serialize(status);
        Assert.DoesNotContain(claudeSecret, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(codexSecret, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(geminiSecret, serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void Inspect_AccessTokenOnlyPastExpiry_MarksExpired()
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var past = new DateTimeOffset(now.AddHours(-2));

        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.ClaudeFileName), JsonSerializer.Serialize(new
        {
            claudeAiOauth = new
            {
                accessToken = "sk-ant-oat01-expired",
                expiresAt = past.ToUnixTimeMilliseconds(),
            },
        }));

        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.CodexFileName), JsonSerializer.Serialize(new
        {
            tokens = new
            {
                access_token = FakeJwt(past.ToUnixTimeSeconds()),
            },
        }));

        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.GeminiFileName), JsonSerializer.Serialize(new
        {
            token = new
            {
                access_token = "ya29.expired",
                expiry = past.ToString("O"),
            },
        }));

        var status = ProviderCredentialsInspector.Inspect(_tempDir, now);

        Assert.True(status.Claude.Connected);
        Assert.True(status.Claude.Expired);
        Assert.True(status.Codex.Connected);
        Assert.True(status.Codex.Expired);
        Assert.True(status.Gemini.Connected);
        Assert.True(status.Gemini.Expired);
    }

    [Fact]
    public void Inspect_ClaudeUnixExpiryOutOfRange_ReturnsUnknownExpiry()
    {
        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.ClaudeFileName), JsonSerializer.Serialize(new
        {
            claudeAiOauth = new { refreshToken = "synthetic-refresh", expiresAt = long.MaxValue },
        }));

        var status = ProviderCredentialsInspector.Inspect(_tempDir);
        Assert.True(status.Claude.Connected);
        Assert.False(status.Claude.Expired);
        Assert.Null(status.Claude.ExpiresAt);
    }

    [Fact]
    public void Inspect_MalformedFiles_ReturnDisconnectedWithoutThrowing()
    {
        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.ClaudeFileName), "{not-json");
        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.CodexFileName), "null");
        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.GeminiFileName), "{\"token\":{}}");

        var status = ProviderCredentialsInspector.Inspect(_tempDir);

        Assert.False(status.Claude.Connected);
        Assert.False(status.Codex.Connected);
        Assert.False(status.Gemini.Connected);
    }

    [Fact]
    public async Task ChatOnlyDeployment_ReportsSetupStatus_AndAllowsFirstCoCtoWithoutTelegram()
    {
        File.WriteAllText(Path.Combine(_tempDir, ProviderCredentialsInspector.ClaudeFileName), JsonSerializer.Serialize(new
        {
            claudeAiOauth = new
            {
                refreshToken = "rt-valid",
                expiresAt = DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds(),
            },
        }));

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:EnvFilePath"] = Path.Combine(_tempDir, "missing.env"),
            ["Provisioning:BaseDir"] = _tempDir,
            ["Journal:TokenKey"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()).TrimEnd('='),
        });
        IConfiguration config = builder.Configuration;
        builder.Services.AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(connection));
        builder.Services.AddSingleton(new DockerService(NullLogger<DockerService>.Instance, new HttpClient { BaseAddress = new Uri("http://localhost") }));
        builder.Services.AddSingleton<IAgentRuntime, DockerAgentRuntime>();
        builder.Services.AddSingleton(new JournalTokenService(config));
        builder.Services.AddSingleton<ContainerProvisioningService>();
        builder.Services.AddSingleton(new AgentRegistry(null!, NullLogger<AgentRegistry>.Instance));
        builder.Services.AddSingleton(sp => new SetupService(
            config, null!, null!, sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SetupService>.Instance, Substitute.For<ICredentialsReader>(), new UsageReadiness(config)));
        builder.Services.AddSingleton(sp => new ConfigService(
            config, Options.Create(new RabbitMqOptions()), sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConfigService>.Instance));
        builder.Services.AddSingleton(new TemporalClientRegistry(
            Options.Create(new TemporalOptions()), NullLogger<TemporalClientRegistry>.Instance));
        builder.Services.AddAgentWrites();

        await using var app = builder.Build();
        app.MapSetupEndpoints();
        app.MapAgentCreateEndpoints();

        await using (var scope = app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.EnsureCreatedAsync();

        await app.StartAsync();
        using var client = app.GetTestClient();

        var statusResp = await client.GetAsync("/api/setup/status");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
        var status = await statusResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(status.GetProperty("telegram").GetProperty("configured").GetBoolean());
        Assert.True(status.GetProperty("chatAvailable").GetBoolean());
        Assert.False(status.GetProperty("usageEnabled").GetBoolean());
        Assert.True(status.GetProperty("providers").GetProperty("claude").GetProperty("connected").GetBoolean());
        Assert.False(status.GetProperty("providers").GetProperty("codex").GetProperty("connected").GetBoolean());

        // Non-co-cto first agent is still refused.
        var devResp = await client.PostAsJsonAsync("/api/agents", new
        {
            name = "dev1",
            role = "developer",
            model = "sonnet",
            provider = "claude",
            provision = false,
        });
        Assert.Equal(HttpStatusCode.Conflict, devResp.StatusCode);
        Assert.Equal("cto_required_first", (await devResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        // First co-cto agent succeeds without Telegram and gets no bot token ref.
        var ctoResp = await client.PostAsJsonAsync("/api/agents", new
        {
            name = "cto",
            role = "co-cto",
            model = "sonnet",
            provider = "claude",
            provision = false,
        });
        Assert.Equal(HttpStatusCode.Created, ctoResp.StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var stored = await db.Agents.Include(a => a.EnvRefs).SingleAsync(a => a.Name == "cto");
            Assert.DoesNotContain(stored.EnvRefs, r => JournalGrants.IsBotRef(r.EnvKeyName));
        }
    }
}
