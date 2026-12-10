using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Fleet.Agent.Services.Credentials;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Fleet.Agent.Tests;

public sealed class ProviderTokenUpdaterGeminiTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gemini-token-updater-{Guid.NewGuid():N}");

    public ProviderTokenUpdaterGeminiTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task GeminiTokenBroadcastUpdatesAntigravityOAuthTokenAndRestartsExecutor()
    {
        var tokenPath = Path.Combine(_dir, "antigravity-oauth-token");
        await File.WriteAllTextAsync(tokenPath, """
            {
              "token": {
                "access_token": "old-access",
                "token_type": "Bearer",
                "refresh_token": "old-refresh",
                "expiry": "2026-12-06T18:06:23Z",
                "expires_in": 3599
              },
              "auth_method": "consumer",
              "id_token_email": "owner@example.com"
            }
            """);

        var executor = Substitute.For<IAgentExecutor>();
        executor.TryStopProcessAsync().Returns(true);

        var config = new AgentOptions { Name = "g1", Role = "dev", WorkDir = _dir, Provider = "gemini" };
        var updater = new ProviderTokenUpdater(config, executor, NullLogger.Instance)
        {
            GeminiTokenPath = tokenPath,
        };

        var newExpiry = DateTimeOffset.UtcNow.AddHours(1);
        var payload = JsonSerializer.Serialize(new
        {
            provider = "gemini",
            accessToken = "fresh-access-token",
            refreshToken = "fresh-refresh-token",
            expiresAt = newExpiry.ToUnixTimeMilliseconds(),
            accountId = "owner@example.com",
        });

        await updater.ApplyAsync(payload);

        var updated = JsonNode.Parse(await File.ReadAllTextAsync(tokenPath))!.AsObject();
        Assert.Equal("consumer", updated["auth_method"]!.GetValue<string>());
        Assert.Equal("owner@example.com", updated["id_token_email"]!.GetValue<string>());
        var token = updated["token"]!.AsObject();
        Assert.Equal("fresh-access-token", token["access_token"]!.GetValue<string>());
        Assert.Equal("fresh-refresh-token", token["refresh_token"]!.GetValue<string>());
        Assert.Equal("Bearer", token["token_type"]!.GetValue<string>());
        Assert.True(DateTimeOffset.Parse(token["expiry"]!.GetValue<string>()) > DateTimeOffset.UtcNow.AddMinutes(50));

        await executor.Received(1).TryStopProcessAsync();
        executor.DidNotReceive().RequestRestart();
    }

    [Fact]
    public async Task GeminiTokenBroadcastRequestsDeferredRestartWhenExecutorIsBusy()
    {
        var tokenPath = Path.Combine(_dir, "antigravity-oauth-token");
        var executor = Substitute.For<IAgentExecutor>();
        executor.TryStopProcessAsync().Returns(false);

        var config = new AgentOptions { Name = "g1", Role = "dev", WorkDir = _dir, Provider = "gemini" };
        var updater = new ProviderTokenUpdater(config, executor, NullLogger.Instance)
        {
            GeminiTokenPath = tokenPath,
        };

        var payload = JsonSerializer.Serialize(new
        {
            provider = "gemini",
            accessToken = "busy-access",
            refreshToken = "busy-refresh",
            expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
        });

        await updater.ApplyAsync(payload);

        Assert.True(File.Exists(tokenPath));
        await executor.Received(1).TryStopProcessAsync();
        executor.Received(1).RequestRestart();
    }
}
