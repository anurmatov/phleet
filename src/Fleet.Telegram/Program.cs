using Fleet.Telegram.Services;
using Fleet.Shared.Mcp;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(sp => new BotClientFactory(sp.GetRequiredService<ILogger<BotClientFactory>>()));
builder.Services.AddSingleton<CeoConfigService>();
builder.Services.AddHostedService<PeerConfigHostedService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient(MinioFileFetcher.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<MinioFileFetcher>();

// Every Bot API send goes through TelegramSender; receipts reach the broker only when
// Journal:ToolSendReceipts is true (#394).
builder.Services.AddToolSendReceipts(builder.Configuration);

// Who is calling: an agent by its identity token, held to the tools it is granted (read from the
// orchestrator). Whose bot sends is decided by that, never by the URL. See docs/agent-identity.md.
builder.Services.AddAgentIdentityFromOrchestrator(builder.Configuration);

// Before each outbound attempt of a verified agent's attachment send (#665), the orchestrator is
// asked whether this agent holds the exact send_message grant and allowlist entry right now.
builder.Services.AddHttpClient(TelegramToolAccessClient.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<ITelegramToolAccess, TelegramToolAccessClient>();

builder.Services
    .AddMcpServer()
    .WithHttpTransport()
    .WithToolsFromAssembly()
    .AddAgentToolAuthorization("fleet-telegram");

var app = builder.Build();

// The MCP endpoint is at the root: everything but the health check.
app.UseAgentIdentity(context => !context.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase));

app.MapMcp();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "fleet-telegram" }));

app.Run();
