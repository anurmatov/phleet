using System.Text.Json;
using Fleet.Orchestrator.Data;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// <c>POST /internal/telegram-media/destination</c> (#648): whether an agent may send media to one
/// chat, asked by fleet-telegram before it reads a file part and again before it uploads.
/// </summary>
/// <remarks>
/// <para>
/// Live and uncached: every call reads exactly the named agent's Telegram user rows (positive chat
/// id) or group rows (negative chat id), so a removed row refuses the next upload without a restart.
/// An unknown agent is an answer (<c>allowed:false</c>); a database that cannot answer is 503, never
/// an answer. Nothing is written.
/// </para>
/// <para>
/// <see cref="AgentIdentityApp.UseServiceIdentity"/> admits only a verified service token on this
/// one path (<see cref="IsDestinationCheck"/>), and the handler serves only the
/// <see cref="CallerService"/> subject. The agent name is the one fleet-telegram verified from the
/// agent's own bearer; this route trusts the service for it, never an agent.
/// </para>
/// <para>MUST NOT log the body beyond the agent name and the outcome: no chat id.</para>
/// </remarks>
public static class TelegramMediaDestinationEndpoints
{
    public const string Path = "/internal/telegram-media/destination";

    /// <summary>The one service subject served: fleet-telegram's application name, as its grant cache derives it.</summary>
    public const string CallerService = "fleet-telegram";

    /// <summary>The largest accepted body, in bytes.</summary>
    internal const int MaxBodyBytes = 1024;

    /// <summary>A valid chat id is nonzero and its magnitude below 2^52 (no reserved conversation key, no overflow).</summary>
    internal const long ChatIdBound = 1L << 52;

    /// <summary>Only this route, including routing's trailing-slash alias.</summary>
    public static bool IsDestinationCheck(HttpContext context) =>
        string.Equals(context.Request.Path.Value?.TrimEnd('/'), Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>The chat-id rule shared by the whole media path (#648 C1).</summary>
    internal static bool IsValidChatId(long chatId) => chatId != 0 && chatId > -ChatIdBound && chatId < ChatIdBound;

    public static IEndpointRouteBuilder MapTelegramMediaDestination(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, async (HttpContext context, IServiceScopeFactory scopes, ILoggerFactory loggers) =>
        {
            var logger = loggers.CreateLogger(typeof(TelegramMediaDestinationEndpoints).FullName!);
            var ct = context.RequestAborted;

            // The middleware admitted a verified service; only fleet-telegram is served.
            var caller = AgentCallerHttp.Of(context);
            if (caller.Kind != AgentCallerKind.Service || !string.Equals(caller.Name, CallerService, StringComparison.Ordinal))
            {
                logger.LogWarning("Telegram media destination check refused: service_not_permitted");
                return Results.Json(new { error = "service_not_permitted" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var body = await ReadBodyAsync(context.Request, ct);
            if (body is null || !TryParse(body, out var agent, out var chatId))
            {
                logger.LogInformation("Telegram media destination check: outcome=invalid_request");
                return Results.Json(new { error = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
            }

            bool allowed;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (scope.ServiceProvider.GetService<OrchestratorDbContext>() is not { } db)
                {
                    logger.LogWarning("Telegram media destination check: agent={Agent} outcome=database_unavailable", agent);
                    return Unavailable();
                }
                allowed = await IsAllowedAsync(db, agent, chatId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // The database could not answer: not "denied", and never "allowed".
                logger.LogWarning("Telegram media destination check: agent={Agent} outcome=database_unavailable", agent);
                return Unavailable();
            }

            logger.LogInformation("Telegram media destination check: agent={Agent} outcome={Outcome}", agent, allowed ? "allowed" : "denied");
            return Results.Json(new { allowed });
        });
        return app;
    }

    private static IResult Unavailable() =>
        Results.Json(new { error = "database_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// The agent's own rows only: users for a positive id, groups for a negative one. The name is
    /// matched exactly in code as well, so a case-insensitive collation cannot widen it.
    /// </summary>
    private static async Task<bool> IsAllowedAsync(OrchestratorDbContext db, string agent, long chatId, CancellationToken ct)
    {
        var owners = chatId > 0
            ? await db.AgentTelegramUsers.AsNoTracking()
                .Where(u => u.UserId == chatId && u.Agent.Name == agent)
                .Select(u => u.Agent.Name).ToListAsync(ct)
            : await db.AgentTelegramGroups.AsNoTracking()
                .Where(g => g.GroupId == chatId && g.Agent.Name == agent)
                .Select(g => g.Agent.Name).ToListAsync(ct);
        return owners.Any(name => string.Equals(name, agent, StringComparison.Ordinal));
    }

    /// <summary>At most <see cref="MaxBodyBytes"/>; null for a larger body.</summary>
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
    /// Exactly <c>{"agent":"&lt;subject&gt;","chat_id":&lt;int64&gt;}</c>: an object with those two
    /// members once each, a string name by the identity subject rule and an integer JSON number
    /// within the chat-id rule. Anything else, extra members included, is invalid.
    /// </summary>
    internal static bool TryParse(ReadOnlyMemory<byte> body, out string agent, out long chatId)
    {
        agent = "";
        chatId = 0;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;

            string? name = null;
            long? chat = null;
            var members = 0;
            foreach (var member in document.RootElement.EnumerateObject())
            {
                members++;
                if (member.NameEquals("agent") && name is null && member.Value.ValueKind == JsonValueKind.String)
                    name = member.Value.GetString();
                else if (member.NameEquals("chat_id") && chat is null && member.Value.ValueKind == JsonValueKind.Number
                         && member.Value.TryGetInt64(out var id))
                    chat = id;
                else
                    return false;
            }

            if (members != 2 || name is null || chat is not { } parsed
                || !AgentIdentityTokens.IsValidSubject(name) || !IsValidChatId(parsed))
                return false;
            agent = name;
            chatId = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }
}
