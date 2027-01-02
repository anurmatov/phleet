using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Fleet.Orchestrator.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Services.Runtime;

/// <summary>
/// A Docker Engine API that remembers: what was created can be inspected, stopped, listed and removed.
/// It answers the calls <see cref="DockerService"/> makes for an agent, with the engine's status codes.
/// </summary>
internal sealed class FakeDockerEngine : HttpMessageHandler
{
    private sealed class Container(string id, string name, JsonElement body)
    {
        public string Id => id;
        public string Name => name;
        public JsonElement Body => body;
        public string Status { get; set; } = "created";
        public DateTimeOffset StartedAt { get; set; }
        public List<string> Networks { get; } = [];
        public List<byte[]> Log { get; } = [];
        public List<PipeWriter> Followers { get; } = [];
    }

    private readonly List<Container> _containers = [];
    private readonly HashSet<string> _networks = [];

    /// <summary>Every call as <c>METHOD /path</c>, without the version.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>What the newest container was created with.</summary>
    public JsonElement Created => _containers[^1].Body;

    /// <summary>A call whose text ends with this is answered 500.</summary>
    public string? FailsOn { get; set; }

    public DockerAgentRuntime Runtime()
    {
        var docker = new DockerService(
            NullLogger<DockerService>.Instance, new HttpClient(this) { BaseAddress = new Uri("http://localhost") });
        return new DockerAgentRuntime(docker, NullLogger<DockerAgentRuntime>.Instance);
    }

    private Container? Find(string key) => _containers.FirstOrDefault(c => c.Name == key || c.Id == key);

    public async Task SayAsync(string name, string line)
    {
        var text = Encoding.UTF8.GetBytes($"{DateTimeOffset.UtcNow:O} {line}\n");
        var frame = new byte[8 + text.Length];
        frame[0] = 1;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), text.Length);
        text.CopyTo(frame, 8);
        var container = Find(name)!;
        container.Log.Add(frame);
        foreach (var follower in container.Followers) await follower.WriteAsync(frame);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath["/v1.41".Length..];
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var call = $"{request.Method} {path}";
        Calls.Add(call);
        if (FailsOn is { } failing && call.EndsWith(failing, StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };

        var body = request.Content is null
            ? default : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (request.Method.Method, parts)
        {
            case ("POST", ["containers", "create"]):
                if (Find(query["name"]!) is not null) return Answer(HttpStatusCode.Conflict);
                var created = new Container(
                    Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), query["name"]!, body);
                created.Networks.Add(body.GetProperty("HostConfig").GetProperty("NetworkMode").GetString()!);
                _containers.Add(created);
                return Answer(HttpStatusCode.Created, new { created.Id });
            case ("GET", ["containers", "json"]):
                return Answer(HttpStatusCode.OK,
                    _containers.Where(c => c.Status == "running").Select(c => new { Names = new[] { "/" + c.Name } }));
            case ("GET", ["networks", var network]):
                return Answer(_networks.Contains(network) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            case ("POST", ["networks", "create"]):
                _networks.Add(body.GetProperty("Name").GetString()!);
                return Answer(HttpStatusCode.Created);
            case ("POST", ["networks", var network, "connect"]):
                if (!_networks.Contains(network)) return Answer(HttpStatusCode.NotFound);
                Find(body.GetProperty("Container").GetString()!)!.Networks.Add(network);
                return Answer(HttpStatusCode.OK);
        }

        if (parts is not ["containers", var key, ..] || Find(key) is not { } container) return Answer(HttpStatusCode.NotFound);
        switch (request.Method.Method, parts[2..])
        {
            case ("GET", ["json"]):
                return Answer(HttpStatusCode.OK, Inspect(container));
            case ("GET", ["logs"]):
                return await LogsAsync(
                    container, int.Parse(query["tail"]!, CultureInfo.InvariantCulture), query["follow"] == "true");
            case ("POST", ["start"]):
                if (container.Status == "running") return Answer(HttpStatusCode.NotModified);
                (container.Status, container.StartedAt) = ("running", DateTimeOffset.UtcNow);
                return Answer(HttpStatusCode.NoContent);
            case ("POST", ["stop"]):
                if (container.Status != "running") return Answer(HttpStatusCode.NotModified);
                container.Status = "exited";
                return Answer(HttpStatusCode.NoContent);
            case ("POST", ["restart"]):
                (container.Status, container.StartedAt) = ("running", DateTimeOffset.UtcNow);
                return Answer(HttpStatusCode.NoContent);
            case ("DELETE", []):
                _containers.Remove(container);
                return Answer(HttpStatusCode.NoContent);
            default:
                return Answer(HttpStatusCode.NotFound);
        }
    }

    private static object Inspect(Container container)
    {
        var host = container.Body.GetProperty("HostConfig");
        return new
        {
            container.Id,
            Name = "/" + container.Name,
            State = new { container.Status, Running = container.Status == "running", container.StartedAt },
            Config = new { Image = container.Body.GetProperty("Image"), Env = container.Body.GetProperty("Env") },
            HostConfig = host,
            Mounts = host.GetProperty("Binds").EnumerateArray().Select(b => b.GetString()!.Split(':')).Select(b => new
            {
                Type = "bind", Source = b[0], Destination = b[1], Mode = b.Length == 3 ? b[2] : "", RW = b.Length != 3,
            }),
            NetworkSettings = new { Networks = container.Networks.ToDictionary(n => n, _ => new { }) },
        };
    }

    private static async Task<HttpResponseMessage> LogsAsync(Container container, int tail, bool follow)
    {
        var pipe = new Pipe();
        foreach (var frame in container.Log.TakeLast(tail)) await pipe.Writer.WriteAsync(frame);
        if (follow) container.Followers.Add(pipe.Writer);
        else await pipe.Writer.CompleteAsync();
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) };
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, object? body = null) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json") };
}
