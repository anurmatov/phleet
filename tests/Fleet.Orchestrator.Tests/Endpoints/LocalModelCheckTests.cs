using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>#755: the local model server check, over the real route, with the server stubbed. Synthetic addresses.</summary>
public sealed class LocalModelCheckTests : IAsyncLifetime
{
    private const string Origin = "http://192.0.2.10:11434";

    /// <summary>The local model server: what it was asked, and how it answers.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public Func<string, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } =
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request.RequestUri!.ToString());
            return Answer(request.RequestUri!.AbsolutePath, ct);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private readonly Server _server = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new LocalModelCheck(new Factory(_server)) { Budget = TimeSpan.FromMilliseconds(300) });
        _app = builder.Build();
        _app.MapLocalModelCheckEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private void Serve(Dictionary<string, string> byPath) => _server.Answer = (path, _) =>
        Task.FromResult(byPath.TryGetValue(path, out var json) ? Json(json) : new HttpResponseMessage(HttpStatusCode.NotFound));

    private async Task<JsonElement> CheckAsync(string provider, string model, string url = Origin)
    {
        var response = await _client.PostAsJsonAsync("/api/local-models/check", new { provider, model, localBaseUrl = url });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task AnOllamaModelTheServerHas_IsOk_AtTheCanonicalOrigin()
    {
        Serve(new() { ["/api/tags"] = """{"models":[{"name":"qwen3.8:27b"},{"name":"llama3.9:latest"}]}""" });
        var answer = await CheckAsync("codex", "ollama/qwen3.8:27b", "HTTP://192.0.2.10:11434/");
        Assert.Equal(("ok", "/api/tags"), (answer.GetProperty("status").GetString(), answer.GetProperty("endpoint").GetString()));
        Assert.Equal([Origin + "/api/tags"], _server.Asked);

        // Ollama reads a tag without a version as ":latest".
        Assert.Equal("ok", (await CheckAsync("codex", "ollama/llama3.9")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AMissingTag_IsNamed_WithTheServersModels_ClosestFirst()
    {
        Serve(new() { ["/api/tags"] = """{"models":[{"name":"llama3.9:8b"},{"name":"qwen3.8:14b"},{"name":"mistral:7b"},{"name":"qwen3.8:8b"}]}""" });
        var answer = await CheckAsync("codex", "ollama/qwen3.8:27b");
        Assert.Equal("model_missing", answer.GetProperty("status").GetString());
        Assert.Contains("qwen3.8:27b", answer.GetProperty("message").GetString());
        Assert.Equal(["qwen3.8:14b", "qwen3.8:8b", "llama3.9:8b", "mistral:7b"],
            answer.GetProperty("models").EnumerateArray().Select(m => m.GetString()));
    }

    [Fact]
    public async Task ClaudeLocal_TriesTheOpenAiList_ThenOllamas()
    {
        Serve(new() { ["/api/tags"] = """{"models":[{"name":"qwen3.8:27b"}]}""" });
        var answer = await CheckAsync("claude", "qwen3.8:27b");
        Assert.Equal(("ok", "/api/tags"), (answer.GetProperty("status").GetString(), answer.GetProperty("endpoint").GetString()));
        Assert.Equal([Origin + "/v1/models", Origin + "/api/tags"], _server.Asked);
    }

    [Fact]
    public async Task LmStudio_IsAskedForItsOpenAiModelList()
    {
        Serve(new() { ["/v1/models"] = """{"object":"list","data":[{"id":"qwen/qwen3.8-27b"}]}""" });
        Assert.Equal("ok", (await CheckAsync("codex", "lmstudio/qwen/qwen3.8-27b", "http://192.0.2.11:1234")).GetProperty("status").GetString());
        Assert.Equal(["http://192.0.2.11:1234/v1/models"], _server.Asked);
    }

    [Fact]
    public async Task OnlyOllamasOwnList_ReadsATagWithoutAVersionAsLatest()
    {
        Serve(new() { ["/v1/models"] = """{"data":[{"id":"demo"},{"id":"other:latest"}]}""" });
        Assert.Equal("model_missing", (await CheckAsync("codex", "lmstudio/demo:latest")).GetProperty("status").GetString());
        Assert.Equal("model_missing", (await CheckAsync("codex", "lmstudio/other")).GetProperty("status").GetString());
        Assert.Equal("ok", (await CheckAsync("codex", "lmstudio/demo")).GetProperty("status").GetString());

        Serve(new() { ["/api/tags"] = """{"models":[{"name":"demo"}]}""" });
        Assert.Equal("ok", (await CheckAsync("codex", "ollama/demo:latest")).GetProperty("status").GetString());
    }

    /// <summary>A 200 whose body breaks off part way.</summary>
    private sealed class BrokenContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes("""{"models":[{"name":"qwe"""));
            throw new HttpIOException(HttpRequestError.ResponseEnded, "synthetic: the response ended early");
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task AnAnswerThatBreaksOff_IsACheckFailure_NotAnError()
    {
        _server.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new BrokenContent() });
        var answer = await CheckAsync("codex", "ollama/qwen3.8:27b");
        Assert.Equal("invalid_response", answer.GetProperty("status").GetString());
        Assert.Contains("broke off", answer.GetProperty("message").GetString());
    }

    [Fact]
    public async Task AnAuthRefusal_AnUnreachableHost_ASlowServer_AndANonList_AreEachSaidPlainly()
    {
        _server.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var auth = await CheckAsync("codex", "ollama/qwen3.8:27b");
        Assert.Equal("http_error", auth.GetProperty("status").GetString());
        Assert.Contains("HTTP 401", auth.GetProperty("message").GetString());
        Assert.Contains("credentials", auth.GetProperty("message").GetString());

        _server.Answer = (_, _) => throw new HttpRequestException(HttpRequestError.NameResolutionError);
        var dns = await CheckAsync("codex", "ollama/qwen3.8:27b", "http://inference.example.test:11434");
        Assert.Equal(("unreachable", "The server's host name could not be resolved."), (dns.GetProperty("status").GetString(), dns.GetProperty("message").GetString()));

        _server.Answer = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(HttpStatusCode.OK); };
        var clock = Stopwatch.StartNew();
        var slow = await CheckAsync("claude", "qwen3.8:27b");
        Assert.Equal("unreachable", slow.GetProperty("status").GetString());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the check took {clock.Elapsed}");

        _server.Answer = (_, _) => Task.FromResult(Json("<html>not a list</html>"));
        Assert.Equal("invalid_response", (await CheckAsync("codex", "ollama/qwen3.8:27b")).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("codex", "ollama/qwen3.8:27b", "http://localhost:11434")]
    [InlineData("codex", "ollama/qwen3.8:27b", "http://127.0.0.1:11434")]
    [InlineData("codex", "ollama/qwen3.8:27b", "http://192.0.2.10:11434/v1")]
    [InlineData("codex", "ollama/qwen3.8:27b", "http://user:pass@192.0.2.10:11434")]
    [InlineData("codex", "qwen3.8:27b", Origin)]
    [InlineData("claude", "sonnet", Origin)]
    [InlineData("gemini", "qwen3.8:27b", Origin)]
    [InlineData("codex", "ollama/qwen3.8:27b", "")]
    public async Task WhatASaveWouldRefuse_IsRefusedHere_AndNothingIsAsked(string provider, string model, string url)
    {
        var response = await _client.PostAsJsonAsync("/api/local-models/check", new { provider, model, localBaseUrl = url });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_server.Asked);
    }

    [Fact]
    public async Task TheRegisteredClient_FollowsNoRedirect()
    {
        // The registration Program.cs uses, against a real socket that redirects to a second one.
        using var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        using var redirector = new TcpListener(IPAddress.Loopback, 0);
        redirector.Start();
        var location = $"http://127.0.0.1:{((IPEndPoint)target.LocalEndpoint).Port}/api/tags";
        var serving = Task.Run(async () =>
        {
            using var connection = await redirector.AcceptTcpClientAsync();
            var stream = connection.GetStream();
            var buffer = new byte[4096];
            _ = await stream.ReadAsync(buffer);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });

        using var services = LocalModelCheck.AddTo(new ServiceCollection()).BuildServiceProvider();
        var result = await services.GetRequiredService<LocalModelCheck>()
            .CheckAsync($"http://127.0.0.1:{((IPEndPoint)redirector.LocalEndpoint).Port}", "lmstudio", "example-model", default);
        await serving;

        Assert.Equal("http_error", result.Status);
        Assert.Contains("HTTP 302", result.Message);
        Assert.False(target.Pending(), "the redirect target was asked");
    }
}
