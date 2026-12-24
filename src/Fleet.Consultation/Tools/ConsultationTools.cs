using System.ComponentModel;
using System.Security.Claims;
using Fleet.Consultation.Services;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fleet.Consultation.Tools;

[McpServerToolType]
public sealed class ConsultationTools(ConsultationAccess access, ConsultationRelay relay, TelegramNotifier notifier)
{
    [McpServerTool(Name = "consult_agent")]
    [Description("Ask an authorized fleet agent and wait for its reply. Use its registered agent name for target.")]
    public async Task<string> ConsultAsync(RequestContext<CallToolRequestParams> context, string question,
        string agent_name, string? project = null, string? target = null, int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var destination = await access.AuthorizeDispatchAsync(TokenId(context), target, cancellationToken);
        return await relay.ConsultAsync(destination.RelayKey, question, agent_name, project, timeout_seconds,
            cancellationToken, ct => notifier.MirrorAsync(destination.TelegramChatId, agent_name, project, question, ct));
    }

    [McpServerTool(Name = "report_to_agent")]
    [Description("Publish a status update to an authorized fleet agent without waiting for an agent reply.")]
    public async Task<string> ReportAsync(RequestContext<CallToolRequestParams> context, string message,
        string agent_name, string? project = null, string? target = null, CancellationToken cancellationToken = default)
    {
        var destination = await access.AuthorizeDispatchAsync(TokenId(context), target, cancellationToken);
        await relay.ReportAsync(destination.RelayKey, message, agent_name, project, cancellationToken);
        await notifier.MirrorAsync(destination.TelegramChatId, agent_name, project, message, cancellationToken);
        return "Accepted by the relay.";
    }

    private static Guid TokenId(RequestContext<CallToolRequestParams> context) =>
        Guid.TryParse(context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id)
            ? id : throw new McpException("Consultation authorization is unavailable.");
}
