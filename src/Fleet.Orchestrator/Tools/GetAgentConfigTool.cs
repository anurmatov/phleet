using System.ComponentModel;
using System.Text;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

[McpServerToolType]
public sealed class GetAgentConfigTool(IServiceScopeFactory scopeFactory)
{
    [McpServerTool(Name = "get_agent_config")]
    [Description("Get full DB configuration for an agent: model, memory, tools, projects, MCP endpoints, instruction assignments, and env refs.")]
    public async Task<string> GetAgentConfigAsync(
        [Description("Agent name (e.g. fleet-cto, fleet-dev)")] string agent_name)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();

        var agent = await db.Agents
            .Include(a => a.Tools.Where(t => t.IsEnabled).OrderBy(t => t.ToolName))
            .Include(a => a.Projects.OrderBy(p => p.ProjectName))
            .Include(a => a.McpEndpoints.OrderBy(e => e.McpName))
            .Include(a => a.Instructions.OrderBy(i => i.LoadOrder))
                .ThenInclude(ai => ai.Instruction)
            .Include(a => a.EnvRefs.OrderBy(e => e.EnvKeyName))
            .AsSplitQuery()
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Name == agent_name);

        if (agent is null)
            return $"Agent '{agent_name}' not found in DB.";

        var sb = new StringBuilder();
        sb.AppendLine($"## {agent.Name} ({agent.DisplayName})");
        sb.AppendLine($"- Role: {agent.Role}");
        // #386: the stored value verbatim, so a row PV1 would refuse is visible before a deploy.
        sb.AppendLine($"- Provider: {(agent.Provider == "" ? "(empty: claude)" : agent.Provider)}");
        sb.AppendLine($"- Credential profile: {agent.CredentialProfile ?? "(default)"}");
        sb.AppendLine($"- Model: {agent.Model}");
        sb.AppendLine($"- Memory limit: {agent.MemoryLimitMb}MB");
        sb.AppendLine($"- Container: {agent.ContainerName}");
        sb.AppendLine($"- Enabled: {agent.IsEnabled}");
        sb.AppendLine($"- Telegram send-only: {agent.TelegramSendOnly}");
        sb.AppendLine($"- Warmup timeout: {agent.WarmupTimeoutSeconds}s");
        // #382: a legacy codex local agent reaches its server through the Env Ref, not the URL.
        var localOn = LocalModel.IsEnabled(agent.Provider, agent.LocalBaseUrl);
        var legacyCodexLocal = !localOn
            && string.Equals(agent.Provider, "codex", StringComparison.Ordinal)
            && CodexLocalModelProviders.Split(agent.Model).Provider is not null
            && agent.EnvRefs.Any(e => e.EnvKeyName == "CODEX_OSS_BASE_URL");
        sb.AppendLine("- Local model: " + (localOn ? $"on — server {agent.LocalBaseUrl}"
            : legacyCodexLocal ? "on — server from CODEX_OSS_BASE_URL Env Ref (legacy)"
            : "off"));
        sb.AppendLine($"- Context window: {(agent.ContextWindow is int window ? $"{window} tokens" : "(none)")}"
            + (agent.ContextWindow is null || localOn ? ""
                : legacyCodexLocal ? " (ignored: legacy Env Ref; set the local server URL)"
                : " (ignored: local model off)"));
        sb.AppendLine($"- Auto memory: {agent.AutoMemoryEnabled}");
        sb.AppendLine($"- Journal enabled: {agent.JournalEnabled}");
        sb.AppendLine($"- Journal cross-chat attachments: {agent.JournalCrossChatEnabled}");
        sb.AppendLine($"- Mount Docker socket: {agent.MountDockerSock}");
        sb.AppendLine($"- Allow workflow write: {agent.AllowWorkflowWrite}");
        sb.AppendLine($"- Allow cross-chat search: {agent.AllowCrossChatSearch}");
        sb.AppendLine($"- Allow cross-chat delete: {agent.AllowCrossChatDelete}");
        sb.AppendLine();

        sb.AppendLine("### Projects");
        if (agent.Projects.Count == 0) sb.AppendLine("(none)");
        else foreach (var p in agent.Projects) sb.AppendLine($"- {p.ProjectName}");
        sb.AppendLine();

        sb.AppendLine("### MCP Endpoints");
        if (agent.McpEndpoints.Count == 0) sb.AppendLine("(none)");
        else foreach (var e in agent.McpEndpoints)
        {
            // #593: mapping names only; a value is never stored, so none can be shown.
            var headers = !McpHeaderMappings.TryRead(e, out var mappings, out var fault) ? $" — {fault}"
                : mappings.Count == 0 ? ""
                : " — headers: " + string.Join(", ", mappings.Select(m => $"{m.HeaderName} ← {m.EnvRefName}"));
            sb.AppendLine($"- {e.McpName}: {e.Url} ({e.TransportType}){headers}");
        }
        sb.AppendLine();

        sb.AppendLine("### Instructions");
        if (agent.Instructions.Count == 0) sb.AppendLine("(none)");
        else foreach (var i in agent.Instructions) sb.AppendLine($"- [{i.LoadOrder}] {i.Instruction.Name} (v{i.Instruction.CurrentVersion})");
        sb.AppendLine();

        sb.AppendLine("### Tools");
        if (agent.Tools.Count == 0) sb.AppendLine("(none)");
        else foreach (var t in agent.Tools) sb.AppendLine($"- {t.ToolName}");
        sb.AppendLine();

        sb.AppendLine(agent.GitHubGrantHash is null
            ? "GitHub project access requires provisioning with the current agent image."
            : "GitHub access follows active projects. Use list_projects to check repository links.");
        sb.AppendLine("### Env Refs");
        var visibleRefs = agent.EnvRefs.Where(r => !SecretGrantPlanner.GitHubCredential(r.EnvKeyName)).ToList();
        if (visibleRefs.Count == 0) sb.AppendLine("(none)");
        else foreach (var e in visibleRefs) sb.AppendLine($"- {e.EnvKeyName}");
        sb.AppendLine();

        // #460: stored verbatim; GET /api/agents/{name}/effective-harness shows the merged result.
        sb.AppendLine("### Harness extra");
        if (agent.HarnessExtra is null) sb.AppendLine("(none)");
        else sb.AppendLine("```").AppendLine(agent.HarnessExtra.TrimEnd('\n')).AppendLine("```");

        return sb.ToString();
    }
}
