using System.Net;
using System.Text;
using System.Text.Json;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Fleet.Temporal.Tests;

public sealed class RefreshAuthTokenFileTests
{
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task ForcedRefreshKeepsOpenCredentialFileAndPrivateMode(string provider)
    {
        if (OperatingSystem.IsWindows()) return;

        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "credentials.json");
            var expiry = DateTimeOffset.UtcNow.AddDays(5);
            var claims = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { exp = expiry.ToUnixTimeSeconds() })));
            var initial = provider == "claude"
                ? JsonSerializer.Serialize(new { claudeAiOauth = new { accessToken = "old", refreshToken = "old-refresh", expiresAt = expiry.ToUnixTimeMilliseconds() } })
                : JsonSerializer.Serialize(new { tokens = new { access_token = $"header.{claims}.sig", refresh_token = "old-refresh" } });
            await File.WriteAllTextAsync(path, initial + new string(' ', 512));
            File.SetUnixFileMode(path, privateMode);

            // An existing reader represents Docker's bind-mounted view of this inode.
            await using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new RefreshResponse()));
            var activity = new RefreshAuthTokenActivity(factory, Options.Create(new AuthTokenRefreshOptions()),
                NullLogger<RefreshAuthTokenActivity>.Instance)
            {
                ClaudeCredentialsPath = path,
                CodexCredentialsPath = path,
            };

            var result = await activity.CheckAndRefreshAsync(provider, forceRefresh: true, CancellationToken.None);

            Assert.True(result.Refreshed);
            Assert.Equal("new-access", result.AccessToken);
            using var heldReader = new StreamReader(held);
            var contents = await heldReader.ReadToEndAsync();
            Assert.Equal(await File.ReadAllTextAsync(path), contents);
            Assert.Contains("new-access", contents);
            Assert.NotEqual(' ', contents[^1]);
            Assert.Equal(privateMode, File.GetUnixFileMode(path));
            Assert.Equal(privateMode, File.GetUnixFileMode(path + ".backup.json"));
            Assert.Equal(2, Directory.GetFiles(dir.FullName).Length);
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class RefreshResponse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"new-access","refresh_token":"new-refresh","expires_in":3600}"""),
            });
    }
}
