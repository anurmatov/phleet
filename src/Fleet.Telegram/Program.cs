using Fleet.Telegram.Media;
using Fleet.Telegram.Services;
using Fleet.Shared.Mcp;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<BotClientFactory>();
builder.Services.AddSingleton<CeoConfigService>();
builder.Services.AddHostedService<PeerConfigHostedService>();
builder.Services.AddHttpContextAccessor();

// Every Bot API send goes through TelegramSender; receipts reach the broker only when
// Journal:ToolSendReceipts is true (#394).
builder.Services.AddToolSendReceipts(builder.Configuration);

// Who is calling: an agent by its identity token, held to the tools it is granted (read from the
// orchestrator). Whose bot sends is decided by that, never by the URL. See docs/agent-identity.md.
builder.Services.AddAgentIdentityFromOrchestrator(builder.Configuration);

// Media an agent marks in its answer (#648): POST /v1/media, checked against the orchestrator's live
// allowlist and uploaded once with the agent's own bot. Not an MCP tool.
builder.Services.AddTelegramMedia(builder.Configuration);

builder.Services
    .AddMcpServer()
    .WithHttpTransport()
    .WithToolsFromAssembly()
    .AddAgentToolAuthorization("fleet-telegram");

var app = builder.Build();

// The MCP endpoint is at the root: everything but the health check.
app.UseAgentIdentity(context => !context.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase));

app.MapMcp();

// Caps its own body at 8 MiB + 64 KiB and reads it as a stream; the identity check above covers it.
app.MapTelegramMedia();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "fleet-telegram" }));

app.Run();
