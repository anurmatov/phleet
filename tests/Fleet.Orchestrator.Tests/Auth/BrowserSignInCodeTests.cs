using System.Net;
using Fleet.Orchestrator.Auth;

namespace Fleet.Orchestrator.Tests.Auth;

public sealed class BrowserSignInCodeTests
{
    [Fact]
    public async Task ServiceBearer_CanIssueCode_AndBrowserCanRedeemOnce()
    {
        await using var host = await SignInHost.StartAsync();

        var issued = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-codes",
            bearer: SignInHost.ServiceToken, edge: false);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        Assert.Equal("no-store", issued.Headers.CacheControl?.ToString());

        var payload = await SignInHost.JsonAsync(issued);
        var code = payload.GetProperty("code").GetString();
        Assert.False(string.IsNullOrWhiteSpace(code));
        Assert.Equal((int)BrowserSignInCodeStore.CodeTtl.TotalSeconds, payload.GetProperty("expiresInSeconds").GetInt32());

        // Redeem once -> sets HttpOnly session cookie and signs browser in.
        var redeem = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code, deviceName = "Chrome on macOS" });
        Assert.Equal(HttpStatusCode.OK, redeem.StatusCode);
        var cookie = SignInHost.SessionCookieOf(redeem);
        Assert.False(string.IsNullOrWhiteSpace(cookie));

        var session = await host.SendAsync(HttpMethod.Get, "/api/auth/session", cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        Assert.True((await SignInHost.JsonAsync(session)).GetProperty("signedIn").GetBoolean());

        // Replay of the same code fails with 401.
        var replay = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code, deviceName = "Chrome on macOS" });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Fact]
    public async Task ExpiredCode_IsRefused()
    {
        await using var host = await SignInHost.StartAsync();

        var issued = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-codes",
            bearer: SignInHost.ServiceToken, edge: false);
        var code = (await SignInHost.JsonAsync(issued)).GetProperty("code").GetString()!;

        host.Time.Advance(BrowserSignInCodeStore.CodeTtl + TimeSpan.FromSeconds(1));

        var redeem = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code, deviceName = "Chrome on macOS" });
        Assert.Equal(HttpStatusCode.Unauthorized, redeem.StatusCode);
    }

    [Fact]
    public async Task Issuance_RequiresManagingCaller_AndCodesAreDomainSeparatedFromAppEnrollments()
    {
        await using var host = await SignInHost.StartAsync();

        // Unauthenticated caller -> 401.
        var anon = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-codes");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

        // Enrolled app caller -> 403.
        var (browserCookie, _, _, appToken) = await host.EnrolledAppAsync();
        var fromApp = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-codes", bearer: appToken);
        Assert.Equal(HttpStatusCode.Forbidden, fromApp.StatusCode);

        // App enrollment code cannot redeem a browser session.
        var appEnrollCode = await host.IssueEnrollmentCodeAsync(browserCookie);
        var crossToBrowser = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { code = appEnrollCode, deviceName = "Chrome on macOS" });
        Assert.Equal(HttpStatusCode.Unauthorized, crossToBrowser.StatusCode);

        // Browser code cannot register an app device.
        var issued = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-codes",
            bearer: SignInHost.ServiceToken, edge: false);
        var browserCode = (await SignInHost.JsonAsync(issued)).GetProperty("code").GetString()!;
        var crossToApp = await host.RegisterAsync(browserCode, "Rogue phone");
        Assert.Equal(HttpStatusCode.Unauthorized, crossToApp.StatusCode);

        // Dual credentials (both token and code) are refused.
        var dual = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session",
            body: new { token = SignInHost.ServiceToken, code = browserCode, deviceName = "Chrome on macOS" });
        Assert.Equal(HttpStatusCode.Unauthorized, dual.StatusCode);
    }
}
