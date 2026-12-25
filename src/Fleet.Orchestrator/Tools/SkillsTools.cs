using System.ComponentModel;
using System.Text.Json;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

[McpServerToolType]
public sealed class SkillsTools(IServiceScopeFactory scopes)
{
    [McpServerTool(Name = "list_skills"), Description("List skill triggers, current versions, and archive status.")]
    public Task<string> ListAsync() => Run(false, (_, db) => SkillOperations.List(db));

    [McpServerTool(Name = "get_skill"), Description("Read a skill and its version history by slug.")]
    public Task<string> GetAsync(string slug) => Run(false, (_, db) => SkillOperations.Get(db, slug));

    [McpServerTool(Name = "create_skill"), Description("Create a playbook with an immutable slug and one-line trigger.")]
    public Task<string> CreateAsync(string slug, string description, string content) =>
        Run(true, (_, db) => SkillOperations.Create(db, new(slug, description, content)));

    [McpServerTool(Name = "update_skill"), Description("Append a version and update all assigned agents' files.")]
    public Task<string> UpdateAsync(string slug, string description, string content) =>
        Run(true, (services, db) => SkillOperations.Update(services, db, slug, new(null, description, content)));

    [McpServerTool(Name = "rollback_skill"), Description("Restore a prior version as a new version.")]
    public Task<string> RollbackAsync(string slug, int version) =>
        Run(true, (services, db) => SkillOperations.Rollback(services, db, slug, new(version)));

    [McpServerTool(Name = "delete_skill"), Description("Archive a skill and remove it from every agent.")]
    public Task<string> ArchiveAsync(string slug) =>
        Run(true, (services, db) => SkillOperations.Archive(services, db, slug));

    [McpServerTool(Name = "manage_agent_skills"), Description("Assign or deassign a playbook for an agent. Action must be add or remove.")]
    public Task<string> AssignAsync(string agent, string slug, string action) => action is "add" or "remove"
        ? Run(true, (services, db) => SkillOperations.Assign(services, db, agent, slug, action == "add"))
        : Task.FromResult("""{"error":"action must be add or remove"}""");

    // The MCP server checks the stored grant before calling any tool in this class.
    private async Task<string> Run(bool write, Func<IServiceProvider, OrchestratorDbContext, Task<IResult>> action)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var result = await SkillOperations.Run(services, write, db => action(services, db));
        return result is IValueHttpResult { Value: not null } value
            ? JsonSerializer.Serialize(value.Value, JsonSerializerOptions.Web)
            : JsonSerializer.Serialize(new { error = "Skill request refused", status = (result as IStatusCodeHttpResult)?.StatusCode });
    }
}
