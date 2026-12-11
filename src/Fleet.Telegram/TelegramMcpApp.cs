using Fleet.Shared.Mcp;
using Fleet.Telegram.Services;
using Fleet.Telegram.Tools;

namespace Fleet.Telegram;

/// <summary>
/// fleet-telegram's services and request pipeline. <c>Program</c> is these two calls; a test hosts the
/// same server by calling them too (and then replacing what it fakes: the Bot API through
/// <see cref="BotClientFactory"/>, the orchestrator through <c>AgentIdentity:OrchestratorUrl</c>).
/// </summary>
public static class TelegramMcpApp
{
    /// <summary>The name agents' grants know this server by.</summary>
    public const string ServerName = "fleet-telegram";

    public static WebApplicationBuilder AddFleetTelegram(this WebApplicationBuilder builder)
    {
        var services = builder.Services;

        services.AddSingleton(sp => new BotClientFactory(sp.GetRequiredService<ILogger<BotClientFactory>>()));
        services.AddSingleton<CeoConfigService>();
        services.AddHostedService<PeerConfigHostedService>();
        services.AddHttpContextAccessor();

        // Every Bot API send goes through TelegramSender; receipts reach the broker only when
        // Journal:ToolSendReceipts is true (#394).
        services.AddToolSendReceipts(builder.Configuration);

        // Who is calling: an agent by its identity token, held to the tools it is granted (read from the
        // orchestrator). Whose bot sends is decided by that, never by the URL. See docs/agent-identity.md.
        services.AddAgentIdentityFromOrchestrator(builder.Configuration);

        // Before each of a verified agent's send_message attempts, the orchestrator is asked whether this
        // agent may send to this chat right now (#660): the configured address only, no redirects, no cookies.
        services.AddHttpClient(TelegramToolAccessClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<ITelegramToolAccess, TelegramToolAccessClient>();

        services
            .AddMcpServer()
            .WithHttpTransport()
            .WithToolsFromAssembly(typeof(SendMessageTool).Assembly)
            .AddAgentToolAuthorization(ServerName);

        return builder;
    }

    public static WebApplication UseFleetTelegram(this WebApplication app)
    {
        // The MCP endpoint is at the root: everything but the health check.
        app.UseAgentIdentity(context => !IsHealth(context));

        // Then the body limits (#660), so only a verified caller can hold a large-request slot.
        app.UseMcpRequestLimits(context => HttpMethods.IsPost(context.Request.Method) && !IsHealth(context));

        app.MapMcp();

        app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = ServerName }));

        return app;
    }

    private static bool IsHealth(HttpContext context) =>
        context.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase);
}
