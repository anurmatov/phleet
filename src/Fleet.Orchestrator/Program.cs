using System.Threading.RateLimiting;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;
using Fleet.Shared.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

var builder = WebApplication.CreateBuilder(args);

// The optional bearer token for Temporal (Temporal:BearerToken, empty by default). A token that
// cannot be sent as it is ends the process here, before the seeder or any hosted service connects:
// no connection is made without the header that was asked for. The explicit exit, as below: this
// must not depend on how a throw propagates.
if (TemporalConnect.DescribeStartupFault(builder.Configuration) is { } temporalTokenFault)
{
    Console.Error.WriteLine($"Fleet.Orchestrator startup aborted, exiting 1: {temporalTokenFault}");
    Environment.Exit(1);
}

// Configuration
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.Section));
builder.Services.Configure<TemporalOptions>(builder.Configuration.GetSection(TemporalOptions.Section));

// Database
var connectionString = builder.Configuration.GetConnectionString("OrchestratorDb");
if (!string.IsNullOrEmpty(connectionString))
{
    builder.Services.AddDbContext<OrchestratorDbContext>((sp, opts) =>
        opts.UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 0)),
            mysql => mysql.EnableRetryOnFailure(
                maxRetryCount: 5,
                maxRetryDelay: TimeSpan.FromSeconds(10),
                errorNumbersToAdd: null))
            // A saved binding or Env Ref change reaches the fleet-secrets state file at once.
            .AddInterceptors(sp.GetRequiredService<SecretStateSaveInterceptor>()));
}

// Secret placeholders: bound .env keys reach agents only as placeholders that fleet-secrets resolves.
// The core forwarder network settings are read once at startup.
builder.Services.AddSingleton(sp => SecretProxySettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<SecretProxyStateWriter>();
builder.Services.AddSingleton<SecretStateSaveInterceptor>();
builder.Services.AddHostedService<SecretProxyStateService>();
// Secret intake (#751): one-time links an agent mints and the signed-in owner redeems.
builder.Services.AddSingleton<SecretIntakeStore>();
builder.Services.AddSingleton<SecretIntakeService>();
// #758: the owner's Telegram confirmation code, sent straight to Telegram. The URL carries the bot
// token, so the client follows no redirect, logs nothing and traces nothing.
TelegramIntakeCodeSender.AddTo(builder.Services);

// Core services
builder.Services.AddHttpClient();
builder.Services.AddMacDisplay();
builder.Services.AddSingleton<TaskHistoryStore>();
builder.Services.AddSingleton<AgentRegistry>();
builder.Services.AddSingleton<WidgetCards>();
builder.Services.AddSingleton<IWidgetRefreshStarter, TemporalWidgetRefreshStarter>();
builder.Services.AddSingleton<DockerService>();
builder.Services.AddSingleton<IAgentImageInspector>(sp => sp.GetRequiredService<DockerService>());
builder.Services.AddSingleton<CredentialProfileGuard>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<ContainerInventory>();
builder.Services.AddSingleton<ContainerProvisioningService>();
builder.Services.AddSingleton<JournalTokenService>();
builder.Services.AddSingleton<Fleet.Orchestrator.Services.McpTools.IMcpToolLister>(
    _ => new Fleet.Orchestrator.Services.McpTools.McpToolLister());
builder.Services.AddSingleton<Fleet.Orchestrator.Services.McpTools.McpToolDiscovery>();
builder.Services.AddSingleton(_ => new TelegramMembershipClient());
builder.Services.AddSingleton<CommsJournalStatusProxy>();
builder.Services.AddSingleton<SetupService>();
GitHubConnections.AddTo(builder.Services);
builder.Services.AddSingleton<ProviderRelogin>();
builder.Services.AddSingleton<TelegramPairing>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProviderRelogin>());
builder.Services.AddSingleton<ICredentialsReader, EnvFileCredentialsReader>();
builder.Services.AddSingleton<ConfigService>();
builder.Services.AddSingleton<IConfigWriter>(sp => sp.GetRequiredService<ConfigService>());
builder.Services.AddSingleton<IAclChangeNotifier>(sp => sp.GetRequiredService<ConfigService>());
builder.Services.AddSingleton<MemoryProxyService>();
// Advisory instruction / project-context size limits (#346): parsed once from the raw config
// strings, never through the options binder, so a bad value is a Warning rather than a crash.
builder.Services.AddSingleton(sp => PromptSizePolicy.FromConfiguration(
    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<PromptSizePolicy>>()));
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<AgentConfigPublisherService>();

// Sign-in (docs/sign-in.md): users, their devices, and the credentials each device holds. Durable
// when a database is configured; in memory otherwise, where a restart signs everyone out.
builder.Services.AddFleetSignIn(durable: !string.IsNullOrEmpty(connectionString));

// HeartbeatConsumerService registered as singleton so tools can inject IRabbitMqStatus
builder.Services.AddSingleton<HeartbeatConsumerService>();
builder.Services.AddSingleton<IRabbitMqStatus>(sp => sp.GetRequiredService<HeartbeatConsumerService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<HeartbeatConsumerService>());

builder.Services.AddHostedService<AgentStateMonitorService>();

// Rate limiting — fixed-window 10 req/min per bearer token (or IP if unauthenticated)
builder.Services.AddRateLimiter(rl =>
{
    rl.AddPolicy("reveal-rate-limit", ctx =>
    {
        var authHeader = ctx.Request.Headers.Authorization.FirstOrDefault() ?? "";
        var partitionKey = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader["Bearer ".Length..].Trim()
            : ctx.Connection.RemoteIpAddress?.ToString() ?? "anon";
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    });
    rl.AddSignInPolicy();
    rl.RejectionStatusCode = 429;
});

// DB-backed agent config preloader (disabled if DB is not configured)
if (!string.IsNullOrEmpty(connectionString))
{
    builder.Services.AddHostedService<AgentConfigService>();
    // The owner's activity feed (#876) is kept in the database: without one there is none.
    builder.Services.AddSingleton<ActivityFeedService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ActivityFeedService>());
}

// Temporal workflow poller (disabled if Temporal:Address is empty)
builder.Services.AddSingleton<WorkflowStore>();
builder.Services.AddSingleton<TemporalClientRegistry>();
builder.Services.AddSingleton<WorkflowWaiterIndex>();
builder.Services.AddSingleton<IWorkflowSignalClient>(sp => sp.GetRequiredService<TemporalClientRegistry>());
builder.Services.AddHostedService<TemporalPollerService>();

builder.Services.TryAddSingleton(TimeProvider.System);

// Push notifications to the first-party iOS app (off by default).
builder.Services.AddPushNotifications(builder.Configuration);

// Usage feed (off by default): the relay forwards agents' usage rows to the receiver, the reader
// proxies the dashboard's bounded read. Neither client follows a redirect, and neither has the
// factory's loggers, so no request line is logged.
builder.Services.AddSingleton<UsageReadiness>();
builder.Services.AddHttpClient(UsageReadiness.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddSingleton<UsageRelay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UsageRelay>());
builder.Services.AddSingleton<UsageReader>();

// #755: the local model server check behind POST /api/local-models/check.
LocalModelCheck.AddTo(builder.Services);

// The writers REST routes and MCP tools both call (Application/): one implementation per write.
builder.Services.AddAgentWrites();

// MCP server (HTTP transport — same port as REST, path /mcp)
// Who is calling the MCP endpoint, and what that agent is granted: an agent's identity token, and
// its stored tools checked here instead of only by the CLI inside its own container.
builder.Services.AddAgentIdentity(builder.Configuration);
builder.Services.AddSingleton<DbAgentGrantSource>();
builder.Services.AddSingleton<Fleet.Shared.Mcp.IAgentGrantSource>(sp => sp.GetRequiredService<DbAgentGrantSource>());

builder.Services
    .AddMcpServer()
    .WithHttpTransport()
    .WithToolsFromAssembly()
    .AddAgentToolAuthorization(OrchestratorMcp.ServerName);

var app = builder.Build();

// When the Temporal token says when it expires, say it once: it takes every Temporal call down when it does.
TemporalConnect.LogTokenExpiry(app.Logger, app.Configuration, TimeProvider.System.GetUtcNow());

// Resolve the size policy now so an invalid value warns at startup, then log the active limits.
var promptSizePolicy = app.Services.GetRequiredService<PromptSizePolicy>();
promptSizePolicy.LogStartup();

// The Provisioning section. With a database configured this service provisions agents, so a
// section it cannot provision from ends the process here with exit code 1, as the preflights
// below do, and not at the first provision.
var provisioningOptions = ProvisioningOptions.From(app.Configuration);
if (!string.IsNullOrEmpty(connectionString) && provisioningOptions.DescribeFault() is { } provisioningFault)
{
    Console.Error.WriteLine($"Fleet.Orchestrator startup aborted, exiting 1: {provisioningFault}");
    Environment.Exit(1);
}

// Auto-migrate and seed DB on startup
if (!string.IsNullOrEmpty(connectionString))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var rolesDir      = provisioningOptions.RolesDir;
    var projectsDir   = provisioningOptions.ProjectsDir;
    var seedFilePath  = provisioningOptions.SeedFilePath;
    var temporalAddr  = app.Configuration["Temporal:Address"] ?? "";
    var temporalReg   = string.IsNullOrWhiteSpace(temporalAddr)
        ? null
        : app.Services.GetRequiredService<TemporalClientRegistry>();
    // Every SeedAsync failure — a blocked #346 context-removal preflight, a migration or a seeding
    // error — ends the process with exit code 1 before app.Run(), so no listener, hosted service or
    // reprovisioning ever exists. An unhandled exception after Build() does not exit reliably (it has
    // wedged on arm64 and dumped core on x86), hence the explicit exit, as in Fleet.Agent/Program.cs.
    // Console.Error, not the logger: this path must not resolve anything from DI.
    try
    {
        await DbSeeder.SeedAsync(db, rolesDir, seedFilePath, startupLogger, temporalReg, projectsDir,
            projectContextLimitBytes: promptSizePolicy.ProjectContextLimitBytes);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Fleet.Orchestrator startup aborted, exiting 1: {ex.Message}");
        Environment.Exit(1);
    }
}

// Sign-in needs its one user before the first request. The owner's Telegram id, when they have none,
// is the deployment's primary human, so a chat message and a Telegram message from the same person
// are known to be the same person. A failure here exits like any other startup failure above.
try
{
    var authService = app.Services.GetRequiredService<AuthService>();
    await authService.EnsureOwnerAsync(
        app.Services.GetRequiredService<ContainerProvisioningService>().PrimaryHumanUserIdOrNull());

    if (!app.Services.GetRequiredService<CallerAuthenticator>().IsRequired
        && await authService.HasActiveNonOwnerUsersAsync())
    {
        Console.Error.WriteLine("Fleet.Orchestrator startup aborted, exiting 1: Orchestrator:AuthToken is required when active member users exist.");
        Environment.Exit(1);
    }

    await UserDirectoryFiles.SyncAllAsync(app.Services.GetRequiredService<IServiceScopeFactory>());
    await AgentAvatarFiles.SyncAllAsync(app.Services.GetRequiredService<IServiceScopeFactory>());
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Fleet.Orchestrator startup aborted, exiting 1: sign-in store: {ex.Message}");
    Environment.Exit(1);
}

// WebSocket support
app.UseWebSockets();

// A committed change that could not be published to fleet-secrets is a 503, never a 200.
app.UseSecretStateFaults();

// Rate limiting middleware
app.UseRateLimiter();

// Who is calling, and whether this request may proceed (docs/sign-in.md): the caller is resolved
// from its credential, OrchestratorAuth.Decide gates the request, and /api/config keeps its own
// token. With no Orchestrator:AuthToken nothing is gated, as before sign-in existed.
app.UseFleetAccess();

// Who is calling the MCP endpoint: an agent by its identity token, or the operator.
app.UseMcpAgentIdentity();
// Authorization bootstrap is service-only and never depends on the maps it protects.
app.UseServiceIdentity(AgentIdentityEndpoints.IsAuthorizationBootstrap);
// The live send_message check (#665) is service-only too, before its handler reads the body or the database.
app.UseServiceIdentity(TelegramToolAccessEndpoints.IsTelegramToolAccess);

// MCP endpoint — explicitly mapped to /mcp so the auth middleware exemption matches
app.MapMcp("/mcp");

// Health check
app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "fleet-orchestrator" }));

// REST: /api/config — read, write and reload the deployment's .env values.
app.MapConfigEndpoints();

// REST: the agent registry — list, one agent, task history.
app.MapAgentListEndpoints();

// REST: agent config read/write lives in Endpoints/AgentConfigEndpoints.cs so the
// production handlers can be exercised over real HTTP by the endpoint tests (#357).
app.MapAgentConfigEndpoints();
// REST: GET /api/agents/{name}/effective-harness — the computed harness plan and drift (#460).
app.MapAgentHarnessEndpoints();
// GET /internal/agent-mcp-grants — what each agent may call on the fleet's own MCP servers.
app.MapAgentIdentityEndpoints();
// REST: POST /api/agents/{name}/mcp-tools — the tools each saved MCP endpoint offers, asked now.
app.MapAgentMcpToolsEndpoints();
app.MapLocalModelCheckEndpoints();
app.MapJournalCrossChatAuthorization();
// POST /internal/telegram-tool-access — fleet-telegram's uncached send_message grant and allowlist check.
app.MapTelegramToolAccess();
// POST /internal/chat/send-target — whom an agent may message first, asked by the chat service (#868).
app.MapChatSendEndpoints();
app.MapCommsJournalEndpoints();

// REST: the /api/output-styles surface (#317) — list, read, create, update and delete.
// Mapped from Endpoints/OutputStyleEndpoints.cs so the endpoint tests exercise the same
// handlers a live orchestrator serves rather than a copy of them.
app.MapOutputStyleEndpoints();

// REST: /api/push — device registration for push notifications to the iOS app.
app.MapPushEndpoints();
app.MapUsageEndpoints();
app.MapActivityEndpoints();
app.MapWidgetEndpoints();

// Secret bindings: which .env keys agents hold only as placeholders, and the hosts each may reach.
app.MapSecretBindingEndpoints();
app.MapSecretIntakeEndpoints();

// REST: the /api/instructions surface — list, detail, new version, rollback, create and
// toggle-active. Mapped from Endpoints/InstructionEndpoints.cs for the same reason (#346).
app.MapInstructionEndpoints();
app.MapSkillEndpoints();

// REST: GET /api/prompt-size-policy — the active instruction and project-context soft limits (#346).
app.MapPromptSizePolicyEndpoints();

// REST: GET /api/operator-token — whether the presented bearer is the operator token. The one
// read that checks it, so a client can verify a stored token without making a write.
app.MapOperatorTokenEndpoints();

// Sign-in: browsers, enrolled apps, devices, and the chat service's identity check.
app.MapAuthEndpoints();

// The pictures of people and agents (#878).
app.MapAvatarEndpoints();

// REST: the /api/project-contexts surface — list, detail, create, new version, rollback and
// toggle-active. Mapped from Endpoints/ so the endpoint tests exercise the same handlers a live
// orchestrator serves rather than a copy of them.
app.MapProjectContextEndpoints();

// REST: workflow signals

// REST: Temporal workflows — list, cancel, terminate, restart, history, types and start.
app.MapWorkflowEndpoints();

// REST: cancel all tasks, one background task or one task on an agent.
app.MapAgentTaskCancelEndpoints();


// REST: create a new agent — Endpoints/AgentCreateEndpoints.cs
app.MapAgentCreateEndpoints();

// REST: restart, stop, start, restart-with-version, reprovision and delete — Endpoints/AgentLifecycleEndpoints.cs
app.MapAgentLifecycleEndpoints();

// REST: exact-run signal/gate identity checks share the tested production handler.
app.MapWorkflowSignalEndpoints();

// WebSockets: agent state updates and per-agent container logs.
app.MapLiveSocketEndpoints();
app.MapContainerEndpoints();
app.MapMacDisplayEndpoints();

// Workflow definitions: list, detail, create, update, toggle-active — Endpoints/WorkflowDefinitionEndpoints.cs
app.MapWorkflowDefinitionEndpoints();

// REST: Temporal schedules — list, describe, create, pause, unpause, trigger and delete.
app.MapScheduleEndpoints();

// REST: the repository list.
app.MapRepositoryEndpoints();
app.MapProjectIntegrationEndpoints();

// REST setup status and provider configuration.
app.MapSetupEndpoints();

// REST: connection status, service restarts and credential files with their mounts.
app.MapCredentialEndpoints();
app.MapConsultationTokenEndpoints();

// REST: agent templates.
app.MapAgentTemplateEndpoints();

// Telegram allowlist and memory project access of one agent — Endpoints/AgentAccessEndpoints.cs
app.MapAgentAccessEndpoints();

// The Memory page, proxied from fleet-memory, and the project-access map fleet-memory reads.
app.MapMemoryEndpoints();

app.Run();
return 0;
