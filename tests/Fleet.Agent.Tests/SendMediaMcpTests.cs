using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Prepare;
using Fleet.Agent.Services;
using Fleet.Agent.Services.LocalMedia;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

public sealed class SendMediaMcpTests : IDisposable
{
    private const string BotToken = "123456789:abcdefghijklmnopqrstuvwxyzABCDE123456";
    private const string Chat = "-10005";
    private const string DirectChat = "7003";
    private readonly string _child = "send-media-test-" + Guid.NewGuid().ToString("N");
    private string Outbox => "/dev/shm/" + _child;
    private readonly FakeBot _bot = new();
    private readonly HttpClient _mcp = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    [Theory]
    [InlineData("photo", "image.png", "sendPhoto")]
    [InlineData("video", "clip.mp4", "sendVideo")]
    [InlineData("audio", "sound.mp3", "sendAudio")]
    [InlineData("document", "image.png", "sendDocument")]
    [InlineData("document", "sheet.pdf", "sendDocument")]
    public async Task Mcp_ValidatedFile_SendsOneUpload(string kind, string name, string method)
    {
        var (listener, _) = MakeListener();
        await using var owned = listener;
        await listener.StartAsync(default);
        var address = Assert.IsType<Uri>(listener.Address);
        var tools = await Rpc(address, "tools/list");
        Assert.Equal("send_media", Assert.Single(tools.GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());
        var bytes = Fixture(name);
        File.WriteAllBytes(Path.Combine(Outbox, name), bytes);
        var result = await Send(address, name, Chat, kind);
        Assert.Equal("sent", result.GetProperty("outcome").GetString());
        Assert.Equal(607, result.GetProperty("message_id").GetInt32());
        var upload = Assert.Single(_bot.Uploads);
        Assert.Equal($"/bot{BotToken}/{method}", upload.Path);
        Assert.Equal(Chat, upload.Chat);
        Assert.Equal(kind, upload.Field);
        Assert.Equal(bytes, upload.Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Chat)]
    [InlineData("invalid-former-pin")]
    public async Task Mcp_RequiredDestination_SelectsEitherAllowedChatEvenWithStalePin(string? formerPin)
    {
        var (listener, _) = MakeListener(formerPin: formerPin);
        await using var owned = listener;
        await listener.StartAsync(default);
        var address = Assert.IsType<Uri>(listener.Address);
        File.WriteAllBytes(Path.Combine(Outbox, "a.png"), Png);

        var group = await Send(address, "a.png", Chat, "photo");
        var direct = await Send(address, "a.png", DirectChat, "photo");

        Assert.Equal("sent", group.GetProperty("outcome").GetString());
        Assert.Equal(607, group.GetProperty("message_id").GetInt32());
        Assert.Equal("sent", direct.GetProperty("outcome").GetString());
        Assert.Equal(608, direct.GetProperty("message_id").GetInt32());
        Assert.Collection(_bot.Uploads,
            upload => Assert.Equal(($"/bot{BotToken}/sendPhoto", Chat), (upload.Path, upload.Chat)),
            upload => Assert.Equal(($"/bot{BotToken}/sendPhoto", DirectChat), (upload.Path, upload.Chat)));
    }

    [Fact]
    public async Task Mcp_MissingDestination_ReturnsInvalidArgumentWithoutUpload()
    {
        var (listener, _) = MakeListener();
        await using var owned = listener;
        await listener.StartAsync(default);
        var address = Assert.IsType<Uri>(listener.Address);
        File.WriteAllBytes(Path.Combine(Outbox, "a.png"), Png);
        var reply = await Rpc(address, "tools/call", new { name = "send_media", arguments = new { file_name = "a.png", kind = "photo" } });
        Assert.True(reply.GetProperty("isError").GetBoolean());
        using var outcome = JsonDocument.Parse(reply.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("invalid_argument", outcome.RootElement.GetProperty("outcome").GetString());
        Assert.Empty(_bot.Uploads);
    }

    [Fact]
    public async Task Mcp_DestinationRevokedAfterOpen_ReturnsChatDeniedWithoutUpload()
    {
        AllowlistHolder? live = null;
        var (listener, allowlist) = MakeListener(opened: () => live!.Apply(new([], [7003], [], [])));
        live = allowlist;
        await using var owned = listener;
        await listener.StartAsync(default);
        File.WriteAllBytes(Path.Combine(Outbox, "a.png"), Png);

        await Refused(Assert.IsType<Uri>(listener.Address), "a.png", DirectChat, "photo", "chat_denied");
        Assert.False(allowlist.IsUserAllowed(7003));
        Assert.Empty(_bot.Uploads);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Startup_MissingPrerequisite_LeavesEndpointOff(bool grant, bool bot)
    {
        var (listener, _) = MakeListener(grant, bot);
        await using var owned = listener;
        await listener.StartAsync(default);
        Assert.Null(listener.Address);
        Assert.False(Directory.Exists(Outbox));
        Assert.Empty(_bot.Uploads);
    }

    [Fact]
    public async Task Startup_UnattestedTmpfs_DoesNotCreateOutboxOrPublishServer()
    {
        var (listener, _) = MakeListener(privateShm: false, publish: _ => Assert.Fail("unattested tmpfs"));
        await using var owned = listener;
        await listener.StartAsync(default);
        Assert.Null(listener.Address);
        Assert.False(Directory.Exists(Outbox));
        Assert.Empty(_bot.Uploads);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("gemini")]
    public async Task Startup_OccupiedPort_ProviderConfigCannotConnectToForeignListener(string provider)
    {
        using var foreign = new TcpListener(IPAddress.Loopback, 8092);
        foreign.Start();
        var (paths, agent) = ProviderFixture(provider, stale: provider != "claude");
        using var config = new LocalMediaProviderConfig();
        var published = false;
        var (listener, _) = MakeListener(port: 8092, publish: address =>
        {
            published = true;
            config.Publish(agent, address, paths);
        });
        await using var owned = listener;
        await listener.StartAsync(default);

        Assert.Null(listener.Address);
        Assert.False(published);
        var content = provider == "claude" ? File.ReadAllText(paths.McpJson) : ReadProviderConfig(paths, provider);
        Assert.Null(config.ClaudePath);
        Assert.Contains("memory-example", content);
        Assert.DoesNotContain("local-media", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":8092", content);
        Assert.False(foreign.Pending());
        Assert.Empty(_bot.Uploads);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("gemini")]
    public async Task Startup_OwnedPort_PublishesOnlyTheOwnedProviderEndpoint(string provider)
    {
        var (paths, agent) = ProviderFixture(provider);
        using var config = new LocalMediaProviderConfig();
        var (listener, _) = MakeListener(publish: address => config.Publish(agent, address, paths));
        await using var owned = listener;
        await listener.StartAsync(default);

        var address = Assert.IsType<Uri>(listener.Address);
        var content = provider == "claude" ? File.ReadAllText(Assert.IsType<string>(config.ClaudePath))
            : ReadProviderConfig(paths, provider);
        Assert.Contains("memory-example", content);
        Assert.Contains(address.AbsoluteUri, content);
        Assert.Equal("send_media", Assert.Single((await Rpc(address, "tools/list")).GetProperty("tools").EnumerateArray())
            .GetProperty("name").GetString());
    }

    private (PreparePaths Paths, AgentOptions Agent) ProviderFixture(string provider, bool stale = false)
    {
        var root = Path.Combine(Path.GetTempPath(), _child);
        var paths = new PreparePaths(root, "/root");
        Directory.CreateDirectory(paths.AppDirectory);
        var work = Path.GetDirectoryName(paths.McpJson)!;
        Directory.CreateDirectory(work);
        File.WriteAllText(paths.McpJson, stale
            ? """{"mcpServers":{"LOCAL-MEDIA":{"type":"http","url":"http://127.0.0.1:8092/local-media/v1/mcp"},"memory-example":{"type":"http","url":"https://example.test/mcp"}}}"""
            : """{"mcpServers":{"memory-example":{"type":"http","url":"https://example.test/mcp"}}}""");
        var agent = new AgentOptions
        {
            Name = "agent1", Role = "test", Model = "test", WorkDir = work, Provider = provider,
            AllowedTools = [SendMediaTool.Grant, "mcp__memory-example__ping"],
        };
        File.WriteAllText(paths.Appsettings, JsonSerializer.Serialize(new { Agent = agent }));
        Assert.Equal(0, EntrypointPrepare.Run(["config", "--root", root], TextWriter.Null, TextWriter.Null,
            key => key == "HOME" ? "/root" : null));
        return (paths, agent);
    }

    private static string ReadProviderConfig(PreparePaths paths, string provider) =>
        File.ReadAllText(provider == "codex" ? paths.CodexConfig : paths.AntigravityMcpConfig);

    [Fact]
    public async Task Mcp_AllowlistRemovalAndUnauthorizedDestination_DoNotUpload()
    {
        var opens = 0;
        var (listener, allowlist) = MakeListener(opened: () => opens++);
        await using var owned = listener;
        await listener.StartAsync(default);
        var address = Assert.IsType<Uri>(listener.Address);
        File.WriteAllBytes(Path.Combine(Outbox, "a.png"), Png);
        await Refused(address, "a.png", "-10006", "photo", "chat_denied");
        allowlist.Apply(new([], [], [], [-10005]));
        await Refused(address, "a.png", Chat, "photo", "chat_denied");
        Assert.Equal(0, opens);
        Assert.Empty(_bot.Uploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_SymlinkOrWrongMode_DoesNotExposeTool(bool symlink)
    {
        var outside = Outbox + "-outside";
        Directory.CreateDirectory(outside);
        try
        {
            if (symlink) Directory.CreateSymbolicLink(Outbox, outside);
            else Directory.CreateDirectory(Outbox, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead);
            var (listener, allowlist) = MakeListener();
            await using var owned = listener;
            await listener.StartAsync(default);
            Assert.Null(listener.Address);
            if (symlink) Assert.Equal(outside, new DirectoryInfo(Outbox).LinkTarget);
            else Assert.True(File.GetUnixFileMode(Outbox).HasFlag(UnixFileMode.OtherRead));
            using var bot = AgentTransport.LocalMediaBot.Create(BotToken, _bot);
            var direct = new SendMediaTool(allowlist, null, bot);
            Assert.True((await direct.SendAsync("a.png", Chat, "photo", default)).IsError);
            Assert.Empty(_bot.Uploads);
        }
        finally
        {
            if (symlink) File.Delete(Outbox);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task Mcp_UnsafeFileAndInvalidArguments_DoNotUpload()
    {
        var (listener, _) = MakeListener();
        await using var owned = listener;
        await listener.StartAsync(default);
        var address = Assert.IsType<Uri>(listener.Address);
        var original = Path.Combine(Outbox, "original.png");
        File.WriteAllBytes(original, Png);
        File.CreateSymbolicLink(Path.Combine(Outbox, "linked.png"), original);
        Assert.Equal(0, Link(original, Path.Combine(Outbox, "hard.png")));
        Assert.Equal(0, Mkfifo(Path.Combine(Outbox, "fifo.png"), 0x180));
        File.WriteAllBytes(Path.Combine(Outbox, "wrong.png"), "plain text"u8.ToArray());
        File.WriteAllBytes(Path.Combine(Outbox, "large.png"), new byte[OutboxFile.Limit + 1]);

        foreach (var name in new[] { "/outside.png", "../outside.png", "https://example.test/a.png", "dir/a.png" })
            await Refused(address, name, Chat, "photo", "invalid_argument");
        foreach (var name in new[] { "linked.png", "hard.png", "fifo.png", "wrong.png", "large.png", "absent.png" })
            await Refused(address, name, Chat, "photo", "file_refused");
        await Refused(address, "original.png", Chat, "album", "invalid_argument");
        await Refused(address, "original.png", "0", "photo", "invalid_argument");
        await Refused(address, "original.png", "72057594037927936", "photo", "invalid_argument");
        await Refused(address, "original.png", "@example", "photo", "invalid_argument");
        var extra = await Rpc(address, "tools/call", new { name = "send_media",
            arguments = new { file_name = "original.png", chat_id = Chat, kind = "photo", caption = "not accepted" } });
        Assert.True(extra.GetProperty("isError").GetBoolean());
        Assert.Empty(_bot.Uploads);
    }

    [Fact]
    public async Task Mcp_ReplacedBasename_UploadsOriginalSnapshot()
    {
        var file = Path.Combine(Outbox, "a.png");
        var replacement = Png.ToArray();
        replacement[44] ^= 1;
        var (listener, _) = MakeListener(opened: () =>
        {
            File.Move(file, Path.Combine(Outbox, "old.png"));
            File.WriteAllBytes(file, replacement);
        });
        await using var owned = listener;
        await listener.StartAsync(default);
        File.WriteAllBytes(file, Png);
        var result = await Send(Assert.IsType<Uri>(listener.Address), "a.png", Chat, "photo");
        Assert.Equal("sent", result.GetProperty("outcome").GetString());
        Assert.Equal(Png, Assert.Single(_bot.Uploads).Body);
        Assert.Equal(replacement, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("reject", "telegram_rejected")]
    [InlineData("drop", "delivery_unknown")]
    [InlineData("wrong_chat", "delivery_unknown")]
    [InlineData("malformed", "delivery_unknown")]
    [InlineData("duplicate", "delivery_unknown")]
    [InlineData("wrong_media", "delivery_unknown")]
    [InlineData("zero_id", "delivery_unknown")]
    public async Task Mcp_RejectionOrAmbiguousResponse_NeverRetries(string mode, string outcome)
    {
        _bot.Mode = mode;
        var (listener, _) = MakeListener();
        await using var owned = listener;
        await listener.StartAsync(default);
        File.WriteAllBytes(Path.Combine(Outbox, "a.png"), Png);
        await Refused(Assert.IsType<Uri>(listener.Address), "a.png", Chat, "photo", outcome);
        Assert.Single(_bot.Uploads);
    }

    [Fact]
    public async Task Mcp_InFlightUpload_RefusesSecondCallWithoutQueueing()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _bot.BeforeReply = ct =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        var (listener, _) = MakeListener();
        await using var owned = listener;
        await listener.StartAsync(default);
        var address = Assert.IsType<Uri>(listener.Address);
        File.WriteAllBytes(Path.Combine(Outbox, "a.png"), Png);
        var first = Send(address, "a.png", Chat, "photo");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Refused(address, "a.png", Chat, "photo", "busy");
        }
        finally { release.TrySetResult(); }
        Assert.Equal("sent", (await first).GetProperty("outcome").GetString());
        Assert.Single(_bot.Uploads);
    }

    [Fact]
    public async Task Mcp_BrowserOriginAndNonliteralHost_AreRefused()
    {
        var (listener, _) = MakeListener();
        await using var owned = listener;
        await listener.StartAsync(default);
        var address = Assert.IsType<Uri>(listener.Address);
        using var wrongHost = new HttpRequestMessage(HttpMethod.Post, address);
        wrongHost.Headers.Host = "localhost:" + address.Port;
        using var refused = await _mcp.SendAsync(wrongHost);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var origin = new HttpRequestMessage(HttpMethod.Post, address);
        origin.Headers.Add("Origin", "http://example.test");
        using var denied = await _mcp.SendAsync(origin);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty(_bot.Uploads);
    }

    private (LocalMediaListener, AllowlistHolder) MakeListener(bool grant = true, bool bot = true, string? formerPin = null,
        Action? opened = null, bool privateShm = true, int port = 0, Action<Uri>? publish = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Telegram:BotToken"] = bot ? BotToken : "",
            ["Telegram:AllowedGroupIds:0"] = Chat,
            ["Telegram:AllowedUserIds:0"] = DirectChat,
        };
        if (formerPin is not null)
            settings["Telegram:MediaSendChatId"] = formerPin;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var telegram = configuration.GetSection("Telegram").Get<TelegramOptions>()!;
        var agent = new AgentOptions { Name = "agent1", Role = "test", WorkDir = "/tmp", AllowedTools = grant ? [SendMediaTool.Grant] : [] };
        var allowlist = new AllowlistHolder(Options.Create(telegram));
        return (new(agent, telegram, allowlist, NullLoggerFactory.Instance,
            () => AgentTransport.LocalMediaBot.Create(telegram.BotToken, _bot), _child, port, opened, privateShm, publish), allowlist);
    }

    private async Task Refused(Uri address, string file, string chat, string kind, string expected)
    {
        var result = await Send(address, file, chat, kind);
        Assert.Equal(expected, result.GetProperty("outcome").GetString());
        Assert.False(result.TryGetProperty("message_id", out _));
    }

    private async Task<JsonElement> Send(Uri address, string file, string chat, string kind)
    {
        var reply = await Rpc(address, "tools/call", new { name = "send_media", arguments = new { file_name = file, chat_id = chat, kind } });
        using var json = JsonDocument.Parse(reply.GetProperty("content")[0].GetProperty("text").GetString()!);
        return json.RootElement.Clone();
    }

    private async Task<JsonElement> Rpc(Uri url, string method, object? parameters = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), Encoding.UTF8, "application/json");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await _mcp.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        var payload = text.TrimStart().StartsWith('{') ? text : text.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))[5..];
        using var json = JsonDocument.Parse(payload);
        return json.RootElement.GetProperty("result").Clone();
    }

    private static byte[] Fixture(string name)
    {
        static byte[] Box(string name, byte[] body)
        {
            var data = new byte[8 + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(data, data.Length);
            Encoding.ASCII.GetBytes(name).CopyTo(data, 4);
            body.CopyTo(data, 8);
            return data;
        }
        if (name.EndsWith(".mp4"))
        {
            var track = new byte[25];
            "vide"u8.CopyTo(track.AsSpan(8));
            return [.. Box("ftyp", "isom\0\0\0\0"u8.ToArray()),
                .. Box("moov", Box("trak", Box("mdia", Box("hdlr", track)))), .. Box("mdat", [1])];
        }
        if (name.EndsWith(".mp3"))
        {
            var bytes = new byte[834];
            byte[] header = [0xff, 0xfb, 0x90, 0x00];
            header.CopyTo(bytes, 0);
            header.CopyTo(bytes, 417);
            return bytes;
        }
        return name.EndsWith(".pdf") ? "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF\n"u8.ToArray() : Png;
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string from, string to);
    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int Mkfifo(string path, uint mode);

    public void Dispose()
    {
        var providerRoot = Path.Combine(Path.GetTempPath(), _child);
        if (Directory.Exists(providerRoot)) Directory.Delete(providerRoot, true);
        _mcp.Dispose();
        _bot.Dispose();
        if (Directory.Exists(Outbox)) Directory.Delete(Outbox, true);
    }

    private sealed record Upload(string Path, string Chat, string Field, byte[] Body);
    private sealed class FakeBot : HttpMessageHandler
    {
        internal List<Upload> Uploads { get; } = [];
        internal string Mode { get; set; } = "";
        internal Func<CancellationToken, Task>? BeforeReply { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.telegram.org", request.RequestUri!.Host);
            Assert.Equal(HttpMethod.Post, request.Method);
            var parts = Assert.IsType<MultipartFormDataContent>(request.Content).ToArray();
            Assert.Equal(2, parts.Length);
            var chat = await parts[0].ReadAsStringAsync(ct);
            var kind = parts[1].Headers.ContentDisposition!.Name!.Trim('"');
            Uploads.Add(new(request.RequestUri.AbsolutePath, chat, kind, await parts[1].ReadAsByteArrayAsync(ct)));
            if (BeforeReply is not null) await BeforeReply(ct);
            if (Mode == "drop") throw new HttpRequestException("synthetic dropped response");
            if (Mode == "reject") return new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"ok":false,"error_code":400}""") };
            if (Mode == "duplicate") return new(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"ok":false,"error_code":400}""") };
            if (Mode == "malformed") return new(HttpStatusCode.OK) { Content = new StringContent("bad") };
            var media = Mode == "wrong_media" ? "document" : kind;
            var file = new { file_id = "synthetic" };
            var result = new Dictionary<string, object>
            {
                ["message_id"] = Mode == "zero_id" ? 0 : 606 + Uploads.Count,
                ["chat"] = new { id = Mode == "wrong_chat" ? -10006 : long.Parse(chat, System.Globalization.CultureInfo.InvariantCulture) },
                [media] = media == "photo" ? new[] { file } : file,
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result })) };
        }
    }
}
