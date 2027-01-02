using System.Net;
using System.Net.Http.Headers;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Tests.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

public sealed class MacDisplayEndpointTests : IDisposable
{
    private const string Frame = "/api/mac-display/frame";
    private readonly string _file = Path.GetTempFileName();
    private static readonly string Token = new('b', 64);
    private readonly Mac _mac = new();

    public void Dispose() => File.Delete(_file);

    private sealed class Mac : HttpMessageHandler
    {
        public int Calls;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Sequence = "19";
        public string Mime = "image/jpeg";
        public byte[] Bytes = [0xff, 0xd8, 1, 0xff, 0xd9];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("http://localhost/desktop/frame", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer " + Token, request.Headers.Authorization?.ToString());
            Assert.Equal("Authorization", Assert.Single(request.Headers).Key);
            Assert.True(ct.CanBeCanceled);
            if (Status == HttpStatusCode.RequestTimeout) throw new TaskCanceledException();
            var response = new HttpResponseMessage(Status) { Content = new ByteArrayContent(Bytes) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(Mime);
            response.Headers.Add("X-Frame-Sequence", Sequence);
            response.Headers.Add("Set-Cookie", Token);
            response.Headers.Location = new Uri("https://example.invalid/");
            return Task.FromResult(response);
        }
    }

    private Task<SignInHost> Start(bool configured = true, bool auth = true) =>
        SignInHost.StartAsync(serviceToken: auth ? SignInHost.ServiceToken : null, configure: builder =>
        {
            if (configured)
            {
                File.WriteAllText(_file, Token + "\n");
                builder.Configuration["MacDisplay:SocketPath"] = _file + ".sock";
                builder.Configuration["MacDisplay:TokenFile"] = _file;
            }
            builder.Services.AddMacDisplay().ConfigurePrimaryHttpMessageHandler(() => _mac);
        }, map: app => app.MapMacDisplayEndpoints());

    [Fact]
    public async Task OnlyAuthenticatedBrowserOwnerCanReachMac()
    {
        await using var host = await Start();
        var (cookie, _, _, app) = await host.EnrolledAppAsync();
        var member = await host.Auth.CreateMemberAsync("Member", []);
        Assert.NotNull(member);
        var invite = await host.SendAsync(HttpMethod.Post, $"/api/auth/users/{member.UserId}/browser-codes",
            cookie: cookie, requestHeader: true);
        var code = (await SignInHost.JsonAsync(invite)).GetProperty("code").GetString();
        var login = await host.SendAsync(HttpMethod.Post, "/api/auth/browser-session", body: new { code, deviceName = "Browser" });
        var memberCookie = Assert.IsType<string>(SignInHost.SessionCookieOf(login));
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, Frame, cookie: memberCookie)).StatusCode);
        foreach (var bearer in new[] { app, SignInHost.ServiceToken })
            Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, Frame, bearer)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Get, Frame + "?url=other", cookie: cookie)).StatusCode);
        await using var open = await Start(auth: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await open.SendAsync(HttpMethod.Get, Frame,
            cookie: await open.SignInBrowserAsync(null))).StatusCode);
        Assert.Equal(0, _mac.Calls);
    }

    [Fact]
    public async Task OffByDefault()
    {
        await using var host = await Start(configured: false);
        var response = await host.SendAsync(HttpMethod.Get, Frame, cookie: await host.SignInBrowserAsync());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, _mac.Calls);
    }

    [Fact]
    public async Task ForwardsOnlyBoundedJpegAndNumericSequenceWithoutCaching()
    {
        await using var host = await Start();
        var cookie = await host.SignInBrowserAsync();
        var status = await host.SendAsync(HttpMethod.Get, "/api/mac-display", cookie: cookie);
        Assert.Equal("{\"enabled\":true}", await status.Content.ReadAsStringAsync());
        async Task Check(HttpStatusCode expected)
        {
            var response = await host.SendAsync(HttpMethod.Get, Frame, cookie: cookie, requestHeader: true);
            Assert.Equal(expected, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.DoesNotContain(Token, response.Headers.ToString());
            Assert.Null(response.Headers.Location);
            if (expected == HttpStatusCode.OK)
            {
                Assert.Equal("19", Assert.Single(response.Headers.GetValues("X-Frame-Sequence")));
                Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal(_mac.Bytes, await response.Content.ReadAsByteArrayAsync());
            }
            else Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
        await Check(HttpStatusCode.OK);
        _mac.Status = HttpStatusCode.NoContent;
        await Check(HttpStatusCode.NoContent);
        _mac.Status = HttpStatusCode.Redirect;
        await Check(HttpStatusCode.BadGateway);
        _mac.Status = HttpStatusCode.OK;
        _mac.Mime = "text/html";
        await Check(HttpStatusCode.BadGateway);
        _mac.Mime = "image/jpeg";
        _mac.Sequence = "invalid";
        await Check(HttpStatusCode.BadGateway);
        _mac.Sequence = "20";
        _mac.Bytes = [1, 2];
        await Check(HttpStatusCode.BadGateway);
        _mac.Bytes = new byte[MacDisplayEndpoints.MaxBytes + 1];
        await Check(HttpStatusCode.BadGateway);
        _mac.Status = HttpStatusCode.RequestTimeout;
        await Check(HttpStatusCode.BadGateway);
        Assert.Equal(8, _mac.Calls);
    }
}
