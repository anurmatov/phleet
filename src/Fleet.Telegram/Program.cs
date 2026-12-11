using Fleet.Telegram;

var builder = WebApplication.CreateBuilder(args);

// The bots, the receipts, caller identity and grants, the live send_message access check (#660) and
// the MCP tools: see TelegramMcpApp, which the tests that host this server call as well.
builder.AddFleetTelegram();

var app = builder.Build();

// Identity, then the MCP POST body limits (#660), then the MCP endpoint at the root and /health.
app.UseFleetTelegram();

app.Run();
