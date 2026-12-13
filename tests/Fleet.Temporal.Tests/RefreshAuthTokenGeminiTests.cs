using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Temporalio.Exceptions;

namespace Fleet.Temporal.Tests;

public sealed class RefreshAuthTokenGeminiTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"refresh-gemini-{Guid.NewGuid():N}");

    public RefreshAuthTokenGeminiTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private RefreshAuthTokenActivity CreateActivity(
        string credsPath,
        Func<string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>> runner)
    {
        var activity = new RefreshAuthTokenActivity(
            Substitute.For<IHttpClientFactory>(),
            Options.Create(new AuthTokenRefreshOptions()),
            NullLogger<RefreshAuthTokenActivity>.Instance)
        {
            GeminiCredentialsPath = credsPath,
            GeminiFallbackCredentialsPath = Path.Combine(_dir, "missing-fallback.json"),
            AgyRefreshRunner = runner,
        };
        return activity;
    }

    [Fact]
    public async Task ValidTokenAboveThresholdSkipsRefresh()
    {
        var credsPath = Path.Combine(_dir, "antigravity-oauth-token");
        var validUntil = DateTimeOffset.UtcNow.AddMinutes(45).ToString("O");
        await File.WriteAllTextAsync(credsPath, JsonSerializer.Serialize(new
        {
            token = new { access_token = "still-valid", token_type = "Bearer", refresh_token = "rt-1", expiry = validUntil, expires_in = 3599 },
            auth_method = "consumer",
            id_token_email = "user@example.com",
        }));

        var called = false;
        var activity = CreateActivity(credsPath, (_, _) => { called = true; return Task.FromResult((0, "{}", "")); });

        var result = await activity.CheckAndRefreshAsync("gemini", forceRefresh: false, CancellationToken.None);

        Assert.False(result.Refreshed);
        Assert.Equal("gemini", result.Provider);
        Assert.False(called);
    }

    [Fact]
    public async Task ExpiredOrForcedTokenRefreshesViaAgyAndUpdatesHostFile()
    {
        var credsPath = Path.Combine(_dir, "antigravity-oauth-token");
        await File.WriteAllTextAsync(credsPath, JsonSerializer.Serialize(new
        {
            token = new { access_token = "expired-at", token_type = "Bearer", refresh_token = "rt-1", expiry = "2026-12-06T18:06:23Z", expires_in = 3599 },
            auth_method = "consumer",
            id_token_email = "user@example.com",
        }));

        await using var held = File.Open(credsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var freshExpiry = DateTimeOffset.UtcNow.AddHours(1);
        string? observedWorkingExpiry = null;

        var activity = CreateActivity(credsPath, async (workHome, ct) =>
        {
            var workToken = Path.Combine(workHome, ".gemini", "antigravity-cli", "antigravity-oauth-token");
            var input = JsonNode.Parse(await File.ReadAllTextAsync(workToken, ct))!.AsObject();
            observedWorkingExpiry = input["token"]!["expiry"]!.GetValue<string>();

            // Simulate agy updating the working token file atomically.
            input["token"]!["access_token"] = "fresh-access-token";
            input["token"]!["expiry"] = freshExpiry.ToString("O");
            await File.WriteAllTextAsync(workToken, input.ToJsonString(), ct);
            return (0, """{"status":"SUCCESS"}""", "");
        });

        var result = await activity.CheckAndRefreshAsync("gemini", forceRefresh: false, CancellationToken.None);

        Assert.Equal("1970-01-01T00:00:00Z", observedWorkingExpiry);
        Assert.True(result.Refreshed);
        Assert.Equal("gemini", result.Provider);
        Assert.Equal("fresh-access-token", result.AccessToken);
        Assert.Equal("rt-1", result.RefreshToken);
        Assert.Equal("user@example.com", result.AccountId);
        Assert.NotNull(result.ExpiresAt);
        Assert.True(result.ExpiresAt!.Value > DateTimeOffset.UtcNow.AddMinutes(50).ToUnixTimeMilliseconds());

        // Host file was overwritten in place
        using var reader = new StreamReader(held);
        var saved = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(credsPath));
        Assert.Equal("fresh-access-token", saved["token"]!["access_token"]!.GetValue<string>());
    }

    [Fact]
    public async Task RevokedRefreshTokenThrowsNonRetryableApplicationFailure()
    {
        var credsPath = Path.Combine(_dir, "antigravity-oauth-token");
        await File.WriteAllTextAsync(credsPath, JsonSerializer.Serialize(new
        {
            token = new { access_token = "old", token_type = "Bearer", refresh_token = "rt-revoked", expiry = "2026-12-06T00:00:00Z" },
            auth_method = "consumer",
        }));

        var activity = CreateActivity(credsPath, (_, _) => Task.FromResult((1, "", "oauth2: invalid_grant: Token has been revoked")));

        var ex = await Assert.ThrowsAsync<ApplicationFailureException>(() =>
            activity.CheckAndRefreshAsync("gemini", forceRefresh: true, CancellationToken.None));

        Assert.True(ex.NonRetryable);
        Assert.Contains("agy login --no-browser", ex.Message);
    }
}
