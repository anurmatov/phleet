using System.Text.Json;
using Fleet.Orchestrator.Data;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// <c>POST /internal/telegram-tool-access</c>: whether one agent may send to one chat through the
/// shared fleet-telegram <c>send_message</c> tool, now. fleet-telegram asks immediately before each
/// Bot API send it makes for a verified agent (#660).
/// </summary>
/// <remarks>
/// <para>
/// Service-only. <see cref="IsTelegramToolAccess"/> puts this path behind <c>UseServiceIdentity</c>
/// (no or a forged token 401, an agent's own token 403), and the handler serves only the
/// <see cref="CallerSubject"/> service; any other service is 403. The path is exempt from the
/// operator bearer (<see cref="Services.OrchestratorAuth.RequiresBearerToken"/>) because its caller
/// holds a service token instead.
/// </para>
/// <para>
/// Allowed only for the agent's own enabled <see cref="SendMessageGrant"/> row, compared exactly (a
/// wildcard grant does not count), and its own Telegram user row (positive chat) or group row
/// (negative chat). Uncached and read-only: each call reads the stored rows, so a revocation is refused
/// on the next call. A lookup that cannot complete is 503, never an answer. Logs agent and outcome only.
/// </para>
/// </remarks>
public static class TelegramToolAccessEndpoints
{
    public const string Path = "/internal/telegram-tool-access";

    /// <summary>The service subject fleet-telegram signs with (its application name, as <c>OrchestratorGrantCache</c> derives it).</summary>
    public const string CallerSubject = "fleet-telegram";

    /// <summary>The one grant that permits a send. Exact and ordinal: <c>mcp__fleet-telegram__*</c> is not it.</summary>
    public const string SendMessageGrant = "mcp__fleet-telegram__send_message";

    internal const int MaxBodyBytes = 1024;

    /// <summary>Exclusive bound on the magnitude of a chat id: Telegram ids fit in 52 bits.</summary>
    internal const long ChatIdBound = 1L << 52;

    /// <summary>The exact path, with routing's trailing-slash alias: what <c>UseServiceIdentity</c> protects.</summary>
    public static bool IsTelegramToolAccess(HttpContext context) =>
        string.Equals(context.Request.Path.Value?.TrimEnd('/'), Path, StringComparison.OrdinalIgnoreCase);

    public static IEndpointRouteBuilder MapTelegramToolAccess(this IEndpointRouteBuilder app)
    {
        var logger = app.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Fleet.Orchestrator.TelegramToolAccess");

        app.MapPost(Path, async (HttpContext context, IServiceScopeFactory scopes) =>
        {
            var ct = context.RequestAborted;

            // UseServiceIdentity has already refused everything but a service. Which service is decided here.
            var caller = AgentCallerHttp.Of(context);
            if (caller.Kind != AgentCallerKind.Service || !string.Equals(caller.Name, CallerSubject, StringComparison.Ordinal))
                return Results.Json(new { error = "service_not_permitted" }, statusCode: StatusCodes.Status403Forbidden);

            if (await ReadBodyAsync(context.Request, ct) is not { } body || !TryParse(body, out var agent, out var chatId))
                return Results.BadRequest(new { error = "invalid_request" });

            bool? allowed;
            try
            {
                allowed = await IsAllowedAsync(scopes, agent, chatId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // The database could not answer. Not the same as "denied", and never "allowed".
                allowed = null;
            }

            if (allowed is not { } verdict)
            {
                logger.LogWarning("Telegram tool access: agent={Agent} outcome=database_unavailable", agent);
                return Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            logger.LogInformation("Telegram tool access: agent={Agent} outcome={Outcome}", agent, verdict ? "allowed" : "denied");
            return Results.Json(new { allowed = verdict });
        });

        return app;
    }

    /// <summary>At most <see cref="MaxBodyBytes"/> bytes of body, or null for a larger one.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes) return null;
        var buffer = new byte[MaxBodyBytes + 1];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(count), ct);
            if (read == 0) break;
            count += read;
        }
        return count > MaxBodyBytes ? null : buffer[..count];
    }

    /// <summary>
    /// Exactly <c>{"agent":"&lt;name&gt;","chat_id":&lt;int64&gt;}</c>: both keys once, no other key, a
    /// JSON number for the chat (not a string), nonzero and below 2^52 in magnitude.
    /// </summary>
    internal static bool TryParse(byte[] body, out string agent, out long chatId)
    {
        agent = "";
        chatId = 0;
        string? name = null;
        long? chat = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "agent" when name is null && property.Value.ValueKind == JsonValueKind.String:
                        name = property.Value.GetString();
                        break;
                    case "chat_id" when chat is null && property.Value.ValueKind == JsonValueKind.Number
                                        && property.Value.TryGetInt64(out var value):
                        chat = value;
                        break;
                    default:
                        return false;
                }
            }
        }
        catch (JsonException) { return false; }

        if (name is null || !IsAgentName(name) || chat is not { } id || id == 0 || id <= -ChatIdBound || id >= ChatIdBound)
            return false;
        agent = name;
        chatId = id;
        return true;
    }

    /// <summary><c>^[A-Za-z0-9_-]{1,128}$</c>, with nothing after the last character.</summary>
    private static bool IsAgentName(string name) =>
        name.Length is >= 1 and <= 128
        && name.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');

    /// <summary>The verdict from the stored rows, read now. Null when there is no database to read.</summary>
    private static async Task<bool?> IsAllowedAsync(IServiceScopeFactory scopes, string agent, long chatId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
            return null;

        // The database narrows with its own collation; the ordinal comparisons below decide.
        var agents = db.Agents.AsNoTracking().Where(a => a.Name == agent);
        var rows = chatId > 0
            ? await agents.Select(a => new
                {
                    a.Name,
                    Grants = a.Tools.Where(t => t.IsEnabled && t.ToolName == SendMessageGrant).Select(t => t.ToolName).ToList(),
                    Listed = a.TelegramUsers.Any(u => u.UserId == chatId),
                }).ToListAsync(ct)
            : await agents.Select(a => new
                {
                    a.Name,
                    Grants = a.Tools.Where(t => t.IsEnabled && t.ToolName == SendMessageGrant).Select(t => t.ToolName).ToList(),
                    Listed = a.TelegramGroups.Any(g => g.GroupId == chatId),
                }).ToListAsync(ct);

        return rows.Any(row => string.Equals(row.Name, agent, StringComparison.Ordinal)
            && row.Listed
            && row.Grants.Any(grant => string.Equals(grant, SendMessageGrant, StringComparison.Ordinal)));
    }
}
