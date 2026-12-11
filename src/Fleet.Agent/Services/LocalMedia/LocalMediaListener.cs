using System.Net;
using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Prepare;
using Fleet.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace Fleet.Agent.Services.LocalMedia;

internal sealed class LocalMediaListener : IHostedService, IAsyncDisposable
{
    internal const string Path = "/local-media/v1/mcp";
    private const int Port = 8092;
    private readonly AgentOptions _agent;
    private readonly TelegramOptions _telegram;
    private readonly AllowlistHolder _allowlist;
    private readonly ILoggerFactory _logs;
    private readonly Func<AgentTransport.LocalMediaBot?> _botFactory;
    private readonly string _child;
    private readonly int _port;
    private readonly Action? _fileOpened;
    private readonly bool _privateShm;
    private readonly Action<Uri>? _publish;
    private WebApplication? _app;
    private OutboxFile? _outbox;
    private AgentTransport.LocalMediaBot? _bot;
    internal Uri? Address { get; private set; }

    public LocalMediaListener(IOptions<AgentOptions> agent, IOptions<TelegramOptions> telegram,
        AllowlistHolder allowlist, ILoggerFactory logs, LocalMediaProviderConfig providers)
        : this(agent.Value, telegram.Value, allowlist, logs,
            () => AgentTransport.LocalMediaBot.Create(telegram.Value.BotToken), OutboxFile.DirectoryName, Port,
            privateShm: Environment.GetEnvironmentVariable(LocalMediaProvisioning.PrivateShmVariable) == "1",
            publish: uri => providers.Publish(agent.Value, uri, new PreparePaths(null, Environment.GetEnvironmentVariable("HOME") ?? ""))) { }

    // Tests use a unique child of the same verified tmpfs and an ephemeral loopback port.
    internal LocalMediaListener(AgentOptions agent, TelegramOptions telegram, AllowlistHolder allowlist,
        ILoggerFactory logs, Func<AgentTransport.LocalMediaBot?> botFactory, string child, int port, Action? fileOpened = null,
        bool privateShm = false, Action<Uri>? publish = null)
    {
        _agent = agent;
        _telegram = telegram;
        _allowlist = allowlist;
        _logs = logs;
        _botFactory = botFactory;
        _child = child;
        _port = port;
        _fileOpened = fileOpened;
        _privateShm = privateShm;
        _publish = publish;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (!_privateShm || !_agent.AllowedTools.Contains(SendMediaTool.Grant, StringComparer.OrdinalIgnoreCase) ||
            !SendMediaTool.TryChat(_telegram.MediaSendChatId, out var pin) ||
            string.IsNullOrWhiteSpace(_telegram.BotToken))
            return;
        try
        {
            _bot = _botFactory();
            if (_bot is null) return;
            _outbox = OutboxFile.Open(_child);
            var tool = new SendMediaTool(pin, _allowlist, _outbox, _bot, _fileOpened);

            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            // Do not enable HTTP request or tool diagnostics: arguments can contain file names.
            builder.Logging.ClearProviders();
            builder.Services.AddRouting();
            builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = 16 * 1024;
                options.Listen(IPAddress.Loopback, _port);
            });
            builder.Services.AddMcpServer(options => options.ServerInfo = new Implementation { Name = "local-media", Version = "1" })
                .WithHttpTransport(options => options.Stateless = true)
                .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [SendMediaTool.Definition] }))
                .WithCallToolHandler(tool.InvokeAsync);

            _app = builder.Build();
            _app.Use(async (context, next) =>
            {
                var host = $"127.0.0.1:{context.Connection.LocalPort}";
                if (context.Request.Path.Value != Path || context.Request.Host.Value != host ||
                    context.Request.Headers.ContainsKey("Origin"))
                {
                    context.Response.StatusCode = 403;
                    return;
                }
                await next(context);
            });
            _app.MapMcp(Path);
            await _app.StartAsync(ct);
            var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            var ownedAddress = new Uri(new Uri(addresses!.Addresses.Single()), Path);
            _publish?.Invoke(ownedAddress);
            Address = ownedAddress;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            try { await DisposeAsync(); }
            catch (Exception) { /* A failed child listener must not take down the agent. */ }
            _logs.CreateLogger<LocalMediaListener>().LogWarning("Local media tool did not start.");
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Address = null;
        if (_app is not null) await _app.StopAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        Address = null;
        try
        {
            if (_app is not null) await _app.DisposeAsync();
        }
        finally
        {
            _app = null;
            _outbox?.Dispose();
            _outbox = null;
            _bot?.Dispose();
            _bot = null;
        }
    }
}
