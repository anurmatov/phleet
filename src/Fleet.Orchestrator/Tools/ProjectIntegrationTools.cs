using System.ComponentModel;
using System.Text.Json;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Services;
using Fleet.Shared.Mcp;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

[McpServerToolType]
public sealed class ProjectIntegrationTools(IServiceScopeFactory scopes, IHttpContextAccessor http,
    IntegrationRequests requests, GitHubConnections github)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The MCP grant is checked before invocation. Only the signed agent can own a handoff.
    private async Task<string> Run(Func<string, ProjectCatalog, Task<object>> operation, CancellationToken ct)
    {
        if (AgentCallerHttp.AgentNameOf(http) is not { } agent) return """{"error":"agent_required"}""";
        using var scope = scopes.CreateScope();
        try
        {
            var catalog = scope.ServiceProvider.GetRequiredService<ProjectCatalog>();
            return JsonSerializer.Serialize(await operation(agent, catalog), Json);
        }
        catch (CatalogError e) { return JsonSerializer.Serialize(new { error = e.Message }); }
        catch (Exception) when (!ct.IsCancellationRequested) { return """{"error":"operation_failed"}"""; }
    }

    [McpServerTool(Name = "list_projects"), Description("List projects, members, linked repositories, connection IDs and context versions. Active links authorize GitHub access for assigned agents.")]
    public Task<string> ListAsync(CancellationToken ct = default) => Run(async (_, catalog) => await catalog.ListAsync(ct), ct);

    [McpServerTool(Name = "manage_project"), Description("Create, describe, archive or restore a project. Use assign/unassign with an agent name, link/unlink with a registered repository alias. Assignments affect memory. Active shared projects authorize routed GitHub access. Reprovision for updated context. Use update_project_context for versioned instructions.")]
    public Task<string> ManageAsync(string action, string name, string? value = null, CancellationToken ct = default) =>
        Run(async (_, catalog) =>
        {
            await catalog.ChangeAsync(new(action, name, value), WriteCaller.Mcp, ct);
            return new { saved = true };
        }, ct);

    [McpServerTool(Name = "list_integrations"), Description("Verify GitHub Apps and installations and list accounts. Never ask the user for credentials in chat.")]
    public Task<string> ListIntegrationsAsync(CancellationToken ct = default) => Run(async (_, _) =>
        (await github.ListAsync(ct)).Select(c => new { c.AppId, c.Name, c.Error,
            installations = c.Installations.Select(i => new { i.Id, i.Account, i.Suspended, repositories = i.Repositories.Length }) }), ct);

    [McpServerTool(Name = "list_github_repositories"), Description("List repositories the given GitHub App can access. Use the installation ID and repository ID to import a verified selection.")]
    public Task<string> DiscoverAsync(long app_id, CancellationToken ct = default) =>
        Run(async (_, _) => await github.CheckAsync(app_id, ct), ct);

    [McpServerTool(Name = "import_github_repository"), Description("Register an accessible GitHub repository and optionally link a project. Preserves existing local aliases. Linking can grant GitHub access to project members.")]
    public Task<string> ImportAsync(long app_id, long installation_id, long repository_id, string? project = null,
        string? alias = null, CancellationToken ct = default) =>
        Run(async (_, catalog) => await github.ImportAsync(catalog, new(app_id, installation_id, repository_id, project, alias), ct), ct);

    [McpServerTool(Name = "request_integration"), Description("Give the owner a direct GitHub action link. Use connect, access or create (owner/repo), reconnect or disconnect (app_id). Include project for automatic linking on confirmation. Send the returned URL as-is. The link expires and never grants access on its own.")]
    public Task<string> RequestAsync(string action, string? project = null, string? repository = null,
        long? app_id = null, CancellationToken ct = default) =>
        Run(async (agent, catalog) =>
        {
            if (http.HttpContext?.RequestServices.GetService<CallerAuthenticator>()?.IsRequired != true)
                throw new CatalogError("Configure dashboard authentication first.");
            if (project is not null && !(await catalog.ListAsync(ct)).Projects.Any(p => p.Name == project && p.IsActive))
                throw new CatalogError("Choose an active project.");
            return requests.Request(agent, action, project, repository, app_id);
        }, ct);

    [McpServerTool(Name = "get_integration_request_status"), Description("Read the status of a GitHub setup request you issued. Continue the original task only after completion.")]
    public Task<string> StatusAsync(string request_id, CancellationToken ct = default) =>
        Run((agent, _) => Task.FromResult<object>(requests.Get(request_id, agent)), ct);
}
