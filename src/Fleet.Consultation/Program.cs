using Fleet.Shared;
using Fleet.Consultation.Configuration;
using Fleet.Consultation.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddFilter("ModelContextProtocol", LogLevel.Warning);
builder.Services.AddLocalBus(builder.Configuration["Broker:Backend"], builder.Configuration["Broker:LocalPath"]);
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.Section));
builder.Services.Configure<TelegramOptions>(builder.Configuration.GetSection(TelegramOptions.Section));
builder.Services.AddSingleton<ConsultationRelay>();
builder.Services.AddHttpClient(TelegramNotifier.ClientName, http => http.Timeout = TimeSpan.FromSeconds(5))
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        ActivityHeadersPropagator = null, AllowAutoRedirect = false, UseCookies = false,
    });
builder.Services.AddSingleton<TelegramNotifier>();
builder.Services.AddHostedService<PeerConfigHostedService>();
builder.Services.AddSingleton(_ =>
{
    var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null })
    {
        BaseAddress = new Uri(builder.Configuration["ORCHESTRATOR_URL"] ?? "http://fleet-orchestrator:3600"),
        Timeout = TimeSpan.FromSeconds(5),
    };
    if (builder.Configuration["ORCHESTRATOR_CONFIG_TOKEN"] is { Length: > 0 } token)
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
    return client;
});
builder.Services.AddSingleton<ConsultationAccess>();
builder.Services.AddMcpServer().WithHttpTransport().WithToolsFromAssembly();

var app = builder.Build();
// The SDK also maps legacy SSE subpaths; consultation exposes only Streamable HTTP.
app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
        await context.RequestServices.GetRequiredService<ConsultationAccess>().InvokeAsync(context, next);
    else if (context.Request.Path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase))
        context.Response.StatusCode = StatusCodes.Status404NotFound;
    else
        await next(context);
});

await app.Services.GetRequiredService<ConsultationRelay>().InitializeAsync(CancellationToken.None);
app.MapMcp("/mcp");
app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "fleet-consultation" }));
app.Run();
