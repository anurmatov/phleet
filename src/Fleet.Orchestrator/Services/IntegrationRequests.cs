using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <summary>Short-lived handoffs. A link locates a proposed change, never authorizes it.</summary>
public sealed class IntegrationRequests(IConfiguration configuration, TimeProvider time, GitHubConnections connections)
{
    private sealed record Registration(string Session, string Origin, DateTimeOffset Expires);
    private sealed record Pending(string Agent, IntegrationAction Action, long Revision);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Registration> _registrations = new();
    private readonly Dictionary<string, Pending> _actions = new();
    private const int Limit = 64;
    private static string Id() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    private string Origin(string? requested = null)
    {
        var configured = configuration["GitHub:DashboardOrigin"] ?? SecretIntakeRules.PublicOrigin(configuration);
        var origin = (configured ?? requested ?? "http://localhost:3700").TrimEnd('/');
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.GetLeftPart(UriPartial.Authority) != origin ||
            !(uri.IsLoopback && uri.Scheme is "http" or "https" || configured is not null && uri.Scheme == "https") ||
            requested is not null && requested != origin)
            throw new CatalogError("Set GitHub__DashboardOrigin to the HTTPS dashboard origin or use the manual connection.");
        return origin;
    }

    internal object Start(GitHubManifestStart request, string session)
    {
        var origin = Origin(request.Origin);
        var org = request.Organization?.Trim();
        if (!string.IsNullOrEmpty(org) && !Regex.IsMatch(org, @"\A[A-Za-z0-9-]{1,39}\z"))
            throw new CatalogError("Enter the organization login.");
        var state = Id();
        lock (_gate)
        {
            var now = time.GetUtcNow();
            foreach (var k in _registrations.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray()) _registrations.Remove(k);
            if (_registrations.Count >= Limit) throw new CatalogError("Too many registrations in progress.", 429);
            _registrations[state] = new(session, origin, now.AddMinutes(30));
        }
        var prefix = string.IsNullOrEmpty(org) ? "" : $"/organizations/{org}";
        return new
        {
            state,
            url = $"https://github.com{prefix}/settings/apps/new?state={state}",
            manifest = new
            {
                name = $"Phleet-{Guid.NewGuid().ToString("N")[..10]}",
                url = "https://phleet.org", @public = false,
                redirect_url = origin + "/github-return.html",
                hook_attributes = new { active = false },
                default_permissions = new { contents = "write", issues = "write", pull_requests = "write",
                    checks = "read", statuses = "read", actions = "read" },
            },
        };
    }

    internal void Consume(string state, string session, string origin)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(state) || !_registrations.TryGetValue(state, out var entry) ||
                entry.Session != session || entry.Origin != origin || entry.Expires <= time.GetUtcNow())
                throw new CatalogError("Invalid or expired registration. Start again.", 403);
            _registrations.Remove(state);
        }
    }

    internal IntegrationAction Request(string agent, string action, string? project, string? repository, long? appId)
    {
        if (action is not ("connect" or "access" or "create" or "reconnect" or "disconnect") ||
            (action is "access" or "create" && repository is null) ||
            (action is "reconnect" or "disconnect" && appId is null) ||
            (action == "disconnect" && (repository is not null || project is not null)) ||
            repository is not null && !GitHubConnections.FullName(repository) ||
            project is not null && !Regex.IsMatch(project, @"\A[A-Za-z0-9_-]{1,100}\z") || appId is <= 0)
            throw new CatalogError("Invalid GitHub request. Use a project name and owner/repository.");
        var id = Id();
        var now = time.GetUtcNow();
        var result = new IntegrationAction(id, agent, action, project, repository, appId, "pending",
            now.AddMinutes(30), $"{Origin()}/#integrations/{id}");
        lock (_gate)
        {
            foreach (var k in _actions.Where(x => x.Value.Action.ExpiresAt <= now).Select(x => x.Key).ToArray()) _actions.Remove(k);
            if (_actions.Count >= Limit) throw new CatalogError("Too many outstanding requests.", 429);
            _actions[id] = new(agent, result, appId is long app ? connections.Revision(app) : 0);
        }
        return result;
    }

    internal IntegrationAction Get(string id, string? agent = null)
    {
        lock (_gate)
        {
            if (!_actions.TryGetValue(id, out var entry) || entry.Action.ExpiresAt <= time.GetUtcNow()
                || (agent is not null && agent != entry.Agent))
                throw new CatalogError("Request not found or expired.", 404);
            return entry.Action;
        }
    }

    internal async Task<IntegrationAction> FinishAsync(string id, IntegrationDecision decision,
        ProjectCatalog catalog, IServiceProvider services, CancellationToken ct)
    {
        Pending entry;
        lock (_gate)
        {
            var action = Get(id);
            if (action.Status != "pending") throw new CatalogError("Already handled.", 409);
            entry = _actions[id];
            _actions[id] = entry with { Action = action with { Status = "checking" } };
        }
        var request = entry.Action;
        try
        {
            if (!decision.Cancel)
            {
                var appId = request.AppId ?? decision.AppId ?? throw new CatalogError("Choose a GitHub App.");
                if (request.Action == "disconnect")
                    await connections.DisconnectAsync(appId, ct);
                else
                {
                    if (request.Action == "reconnect" && connections.Revision(appId) == entry.Revision)
                        throw new CatalogError("Reconnect this app before confirming the request.", 409);
                    var app = await connections.CheckAsync(appId, ct);
                    if (request.Repository is { } full)
                    {
                        var match = app.Installations.SelectMany(i => i.Repositories.Select(r => (Installation: i.Id, Repo: r)))
                            .SingleOrDefault(x => x.Repo.FullName.Equals(full, StringComparison.OrdinalIgnoreCase));
                        if (match.Repo is null) throw new CatalogError("This app still needs access to the requested repository.", 409);
                        await catalog.ImportAsync(new(app.AppId, match.Installation, match.Repo.Id, request.Project), match.Repo, ct);
                    }
                    else if (!app.Installations.Any(i => i.Repositories.Length > 0))
                        throw new CatalogError("Install the app on a repository first.", 409);
                }
                request = request with { AppId = appId };
            }
        }
        catch
        {
            lock (_gate) _actions[id] = entry;
            throw;
        }
        var done = request with { Status = decision.Cancel ? "cancelled" : "completed" };
        lock (_gate) _actions[id] = entry with { Action = done };
        // The status tool remains available if the agent is offline.
        var db = services.GetService<OrchestratorDbContext>();
        if (db is not null)
        {
            var target = await db.Agents.Where(a => a.Name == entry.Agent && a.IsEnabled).Select(a => a.ShortName).SingleOrDefaultAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (!string.IsNullOrWhiteSpace(target))
                await services.GetRequiredService<AgentConfigPublisherService>().PublishDirectiveToAgentAsync(target,
                    $"GitHub integration request {id} was {done.Status}. Check get_integration_request_status before continuing the original task. Do not retry a cancelled action.",
                    ct: timeout.Token);
        }
        return done;
    }
}
