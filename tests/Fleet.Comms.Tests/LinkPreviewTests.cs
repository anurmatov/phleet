using System.Net;
using System.Text;
using Fleet.Comms.Routes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Fleet.Comms.Tests;

public sealed class LinkPreviewTests
{
    [Fact]
    public async Task RouteRequiresNorthSignInAndReturnsJson()
    {
        using var handler = new Stub(_ => Html("<title>Example</title>"));
        await using var host = await NorthTestHost.StartAsync(conversations: new FakeConversationStore(),
            services: services => services.AddSingleton(new LinkPreviewClient(new HttpClient(handler), TimeProvider.System)));
        const string path = "/v1/link-preview?url=https%3A%2F%2Fexample.test%2F";
        using var refused = await host.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Empty(handler.Requests);
        var (_, _, bearer) = await host.EnrolledDeviceAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new("Bearer", bearer);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"title\":\"Example\"", await response.Content.ReadAsStringAsync());
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("file:///example")]
    [InlineData("https://user:password@example.test")]
    [InlineData("https://@example.test")]
    [InlineData("http://example.test:8080")]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://10.0.0.1")]
    [InlineData("http://100.64.0.1")]
    [InlineData("http://169.254.0.1")]
    [InlineData("http://224.0.0.1")]
    [InlineData("http://[::1]")]
    [InlineData("http://[fe80::1]")]
    [InlineData("http://[fc00::1]")]
    [InlineData("http://[::ffff:127.0.0.1]")]
    public async Task UnsafeInputNeverReachesHttp(string url)
    {
        using var handler = new Stub(_ => throw new Exception("Unexpected request"));
        using var client = new LinkPreviewClient(new HttpClient(handler), TimeProvider.System);
        Assert.Null(await client.GetAsync(url, default));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("fc00::1")]
    [InlineData("::ffff:169.254.0.1")]
    public async Task ConnectCallbackRejectsMixedDnsAnswers(string unsafeIp)
    {
        using var handler = LinkPreviewClient.CreateHandler((_, _) =>
            Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse(unsafeIp) }));
        Assert.False(handler.AllowAutoRedirect);
        using var client = new HttpClient(handler);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://example.test", budget.Token));
        Assert.Contains("destination is not public", error.Message);
    }

    [Fact]
    public async Task RedirectIsRecheckedBeforeFetching()
    {
        using var handler = new Stub(_ => Redirect("http://[::ffff:127.0.0.1]/"));
        using var client = new LinkPreviewClient(new HttpClient(handler), TimeProvider.System);
        Assert.Null(await client.GetAsync("https://example.test", default));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task MoreThanThreeRedirectsAreNotFollowed()
    {
        using var handler = new Stub(_ => Redirect("/next"));
        using var client = new LinkPreviewClient(new HttpClient(handler), TimeProvider.System);
        Assert.Null(await client.GetAsync("https://example.test", default));
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task OpenGraphWinsAndPositiveCacheUsesNormalizedUrl()
    {
        using var handler = new Stub(_ => Html("""
            <title>Fallback</title>
            <meta content='An &amp; example' property='og:title'>
            <meta name="twitter:title" content="Also a fallback">
            <meta property="og:description" content="First   line">
            <meta property="og:site_name" content="Example">
            <meta property="og:image" content="http://example.test/unsafe.png">
            <link rel="canonical" href="/article">
            """));
        var time = new TestTimeProvider();
        using var client = new LinkPreviewClient(new HttpClient(handler), time);
        var preview = await client.GetAsync("https://EXAMPLE.test:443/#one", default);
        Assert.Equal(new LinkPreview("https://example.test/", "https://example.test/article",
            "An & example", "First line", "Example", null), preview);
        time.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(preview, await client.GetAsync("https://example.test/#two", default));
        Assert.Single(handler.Requests);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(preview, await client.GetAsync("https://example.test/", default));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task PublicRedirectAllowsTwitterCardsAndRelativeHttpsImages()
    {
        using var handler = new Stub(url => url.AbsolutePath == "/" ? Redirect("/post") : Html("""
            <title>HTML title</title>
            <meta name="description" content="HTML description">
            <meta name="twitter:title" content="Twitter title">
            <meta name="twitter:image" content="/cover.jpg">
            """));
        using var client = new LinkPreviewClient(new HttpClient(handler), TimeProvider.System);
        var preview = await client.GetAsync("https://example.test/", default);
        Assert.Equal(new LinkPreview("https://example.test/", null, "Twitter title",
            "HTML description", null, "https://example.test/cover.jpg"), preview);
        Assert.Equal(new[] { "/", "/post" }, handler.Requests.Select(url => url.AbsolutePath));
    }

    [Theory]
    [InlineData("x.com")]
    [InlineData("twitter.com")]
    public async Task TweetUsesFxTwitterFallback(string host)
    {
        using var handler = new Stub(url => url.Host == host ? Html("<title>X</title>") :
            new(HttpStatusCode.OK) { Content = new StringContent("""
                {"tweet":{"author":{"name":"Example Author"},"text":"Post",
                "media":{"all":[{"type":"video","thumbnail_url":"https://example.test/cover.jpg"}]}}}
                """) });
        using var client = new LinkPreviewClient(new HttpClient(handler), TimeProvider.System);
        var preview = await client.GetAsync($"https://{host}/example/status/123?s=1", default);
        Assert.Equal("Example Author", preview?.Title);
        Assert.Equal("Post", preview?.Description);
        Assert.Equal("https://example.test/cover.jpg", preview?.ImageUrl);
        Assert.Equal("https://api.fxtwitter.com/example/status/123", handler.Requests[1].AbsoluteUri);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedBodyIsRejectedAndNegativelyCached(bool chunked)
    {
        var time = new TestTimeProvider();
        var bytes = Encoding.UTF8.GetBytes("<title>Example</title>".PadRight(512 * 1024 + 1));
        using var handler = new Stub(_ =>
        {
            var content = new StreamContent(chunked ? new NonSeekableStream(bytes) : new MemoryStream(bytes));
            content.Headers.ContentType = new("text/html");
            return new(HttpStatusCode.OK) { Content = content };
        });
        using var client = new LinkPreviewClient(new HttpClient(handler), time);
        Assert.Null(await client.GetAsync("https://example.test", default));
        time.Advance(TimeSpan.FromMinutes(4));
        Assert.Null(await client.GetAsync("https://example.test", default));
        Assert.Single(handler.Requests);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await client.GetAsync("https://example.test", default));
        Assert.Equal(2, handler.Requests.Count);
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private static HttpResponseMessage Html(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage Redirect(string target) =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } };

    private sealed class Stub(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            Requests.Add(url);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(respond(url));
        }
    }
}
