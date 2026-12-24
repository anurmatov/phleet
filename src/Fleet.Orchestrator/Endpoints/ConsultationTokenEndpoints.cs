using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Endpoints;

internal static class ConsultationTokenEndpoints
{
    public static void MapConsultationTokenEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/consultation/tokens", async (HttpContext http, IServiceProvider services, CancellationToken ct) =>
        {
            if (!IsOwner(http)) return Results.Unauthorized();
            if (services.GetService<OrchestratorDbContext>() is not { } db) return Unavailable();
            http.Response.Headers.CacheControl = "no-store";
            var tokens = await db.ConsultationTokens.AsNoTracking().OrderByDescending(t => t.CreatedAt).ToListAsync(ct);
            var agents = await db.Agents.AsNoTracking().OrderBy(a => a.Name)
                .Select(a => new { a.Id, a.Name, a.IsEnabled }).ToListAsync(ct);
            return Results.Ok(new { tokens = tokens.Select(Metadata), agents });
        });

        app.MapPost("/api/consultation/tokens", async (HttpContext http, IServiceProvider services, CreateToken input, CancellationToken ct) =>
        {
            if (!IsOwner(http, write: true)) return Results.Unauthorized();
            if (services.GetService<OrchestratorDbContext>() is not { } db) return Unavailable();
            var label = input.Label?.Trim();
            var ids = input.AgentIds?.Distinct().ToArray() ?? [];
            if (label is not { Length: > 0 and <= 120 } || ids.Length == 0)
                return Results.BadRequest(new { error = "A label and at least one agent are required." });
            if (await db.Agents.CountAsync(a => a.IsEnabled && Enumerable.Contains(ids, a.Id), ct) != ids.Length)
                return Results.BadRequest(new { error = "Select registered, enabled agents." });
            long? chatId = null;
            if (input.MirrorTelegram)
            {
                if (!long.TryParse(input.TelegramChatId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) || parsed == 0)
                    return Results.BadRequest(new { error = "Enter an explicit Telegram chat ID for mirroring." });
                chatId = parsed;
            }

            var bearer = "fc_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var token = new ConsultationTokenEntity
            {
                Id = Guid.NewGuid(), Label = label, Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(bearer))),
                AgentIdsJson = JsonSerializer.Serialize(ids), MirrorTelegram = input.MirrorTelegram,
                TelegramChatId = chatId, CreatedAt = DateTime.UtcNow,
            };
            db.ConsultationTokens.Add(token);
            await db.SaveChangesAsync(ct);
            await NotifyAsync(services, ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { token = bearer, metadata = Metadata(token) }, statusCode: 201);
        });

        app.MapDelete("/api/consultation/tokens/{id:guid}", async (HttpContext http, IServiceProvider services, Guid id, CancellationToken ct) =>
        {
            if (!IsOwner(http, write: true)) return Results.Unauthorized();
            if (services.GetService<OrchestratorDbContext>() is not { } db) return Unavailable();
            var token = await db.ConsultationTokens.FindAsync([id], ct);
            if (token is null) return Results.NotFound();
            if (token.RevokedAt is null)
            {
                token.RevokedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            await NotifyAsync(services, ct);
            return Results.NoContent();
        });

        app.MapGet("/api/config/consultation/tokens", async (HttpContext http, IServiceProvider services, CancellationToken ct) =>
        {
            if (!IsPeer(http, services)) return Results.Unauthorized();
            if (services.GetService<OrchestratorDbContext>() is not { } db) return Unavailable();
            http.Response.Headers.CacheControl = "no-store";
            var tokens = await db.ConsultationTokens.AsNoTracking().Where(t => t.RevokedAt == null).ToListAsync(ct);
            return Results.Ok(tokens.Select(t => new ConsultationTokenHash(t.Id, t.Hash, AgentIds(t))));
        });

        app.MapPost("/api/config/consultation/tokens/{id:guid}/validate", async (
            HttpContext http, IServiceProvider services, Guid id, ConsultationValidation input, CancellationToken ct) =>
        {
            if (!IsPeer(http, services)) return Results.Unauthorized();
            if (services.GetService<OrchestratorDbContext>() is not { } db) return Unavailable();
            var active = db.ConsultationTokens.Where(t => t.Id == id && t.RevokedAt == null);
            var token = await active.AsNoTracking().SingleOrDefaultAsync(ct);
            if (token is null) return Results.Unauthorized();
            if (!input.Dispatch) return Results.NoContent();

            // Include disabled and out-of-scope registrations in the collision check.
            var fleet = await db.Agents.AsNoTracking().Select(a => new RelayAgent(a.Id, a.Name, a.ShortName, a.IsEnabled) { ContainerName = a.ContainerName }).ToListAsync(ct);
            var target = ResolveTarget(fleet, AgentIds(token), input.Target);
            if (target is null) return Results.StatusCode(403);

            var registry = services.GetRequiredService<AgentRegistry>();
            // Runtime heartbeats identify agents by short name, not the token target name.
            var heartbeatName = string.IsNullOrEmpty(target.ShortName) ? target.Name : target.ShortName.ToLowerInvariant();
            var docker = services.GetRequiredService<DockerService>();
            // Docker can stop accepting work before the previous heartbeat goes stale.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            if (registry.Get(heartbeatName)?.EffectiveStatus is not ("idle" or "busy") ||
                string.IsNullOrWhiteSpace(target.ContainerName) ||
                await docker.GetContainerStatusAsync(target.ContainerName, deadline.Token) != "running" ||
                registry.Get(heartbeatName)?.EffectiveStatus is not ("idle" or "busy"))
                return Results.Conflict();

            var now = DateTime.UtcNow;
            if (await active.ExecuteUpdateAsync(u => u.SetProperty(t => t.LastUsedAt, now), ct) != 1)
                return Results.Unauthorized();
            return Results.Ok(new ConsultationDestination(target.ShortName.ToLowerInvariant(), token.MirrorTelegram ? token.TelegramChatId : null));
        });
    }

    internal static RelayAgent? ResolveTarget(IReadOnlyList<RelayAgent> fleet, int[] scope, string? target)
    {
        var candidates = fleet.Where(a => scope.Contains(a.Id) &&
            (target is null ? scope.Length == 1 : string.Equals(a.Name, target, StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToArray();
        if (candidates is not [{ Enabled: true } selected] || string.IsNullOrWhiteSpace(selected.ShortName))
            return null;
        var key = selected.ShortName.ToLowerInvariant();
        return fleet.Count(a => a.ShortName.ToLowerInvariant() == key) == 1 ? selected : null;
    }

    private static bool IsOwner(HttpContext http, bool write = false) =>
        CallerIdentity.Of(http) is { Kind: CallerKind.Browser, PrincipalId: UserRecord.OwnerId } &&
        (!write || http.Request.Headers.ContainsKey(OrchestratorAuth.RequestHeader));

    private static bool IsPeer(HttpContext http, IServiceProvider services) =>
        CallerIdentity.Of(http).Kind is not (CallerKind.Browser or CallerKind.App) &&
        services.GetRequiredService<IConfiguration>()["Orchestrator:ConfigToken"] is { Length: > 0 } secret &&
        CallerAuthenticator.TokenEquals(CallerAuthenticator.BearerOf(http.Request.Headers.Authorization.FirstOrDefault()), secret);

    private static IResult Unavailable() => Results.StatusCode(503);

    private static Task NotifyAsync(IServiceProvider services, CancellationToken ct) =>
        services.GetRequiredService<ConfigService>().NotifyConsultationTokensAsync(ct);

    private static int[] AgentIds(ConsultationTokenEntity token) =>
        JsonSerializer.Deserialize<int[]>(token.AgentIdsJson) ?? [];

    private static object Metadata(ConsultationTokenEntity token) => new
    {
        token.Id, token.Label, agentIds = AgentIds(token), token.MirrorTelegram,
        telegramChatId = token.TelegramChatId?.ToString(CultureInfo.InvariantCulture),
        createdAt = Utc(token.CreatedAt), lastUsedAt = Utc(token.LastUsedAt), revokedAt = Utc(token.RevokedAt),
    };

    private static DateTime? Utc(DateTime? value) =>
        value is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;

    internal sealed record RelayAgent(int Id, string Name, string ShortName, bool Enabled)
    {
        public string? ContainerName { get; init; }
    }
    private sealed record CreateToken(string? Label, int[]? AgentIds, bool MirrorTelegram, string? TelegramChatId);
}
