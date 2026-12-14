using System.ComponentModel;
using System.Text.Json;
using Fleet.Orchestrator.Services;
using Fleet.Shared.Mcp;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

/// <summary>
/// Secret intake for chat-first operators (#751): an agent proposes a new bound secret and gets a
/// link; the owner opens it in the dashboard, checks the destinations and pastes the value there.
/// No argument carries a value or free text, and nothing here can create a binding by itself.
/// </summary>
[McpServerToolType]
public sealed class SecretIntakeTools(SecretIntakeService intake, SecretIntakeStore store, IHttpContextAccessor http)
{
    [McpServerTool(Name = "create_secret_intake")]
    [Description("""
        Proposes a new bound secret and returns a one-time link for the operator. The operator opens it in the
        dashboard, checks every destination and pastes the value there; it never passes through chat or this tool.
        Nothing is attached to any agent. Send the link to the operator and say what the secret is for.
        Returns JSON { requestId, url, expiresAt } (the link works once, for 10 minutes), or { error }.
        """)]
    public async Task<string> CreateAsync(
        [Description("New uppercase .env key starting with FLEET_SECRET_INTAKE_ (no existing key in any letter case)")] string env_key_name,
        [Description("'static' (sent in one HTTPS request header) or 'ssh_key' (an unencrypted private key, signing only)")] string kind,
        [Description("static: exact lowercase host names; ssh_key: user@host destinations. At most 8")] string[] hosts,
        [Description("static only: the request header that carries the value (default Authorization)")] string? header_name = null,
        [Description("ssh_key only: one 'host keytype key' line per destination host, as ssh-keyscan prints it")] string[]? known_hosts = null,
        [Description("Whether agents may later attach this key themselves with manage_agent_env_refs (default false)")] bool agent_attachable = false,
        CancellationToken ct = default)
    {
        if (AgentCallerHttp.AgentNameOf(http) is not { } issuer)
            return Error("secret_intake_agent_required: only an agent, calling as itself, can propose a secret intake");

        var (proposal, fault) = SecretIntakeRules.Normalize(env_key_name, kind, hosts, header_name, known_hosts, agent_attachable);
        if (proposal is null)
            return Error(fault!);

        var minted = await intake.MintAsync(issuer, proposal, ct);
        return minted.Fault is { } refused
            ? Error(refused)
            : JsonSerializer.Serialize(new { requestId = minted.RequestId, url = minted.Url, expiresAt = minted.ExpiresAt });
    }

    [McpServerTool(Name = "get_secret_intake_status")]
    [Description("""
        The status of a secret intake this agent created: pending, completed, failed or expired.
        Returns JSON { status }, or { error } for an id that is unknown or not this agent's.
        """)]
    public string Status([Description("The requestId create_secret_intake returned")] string request_id)
    {
        if (AgentCallerHttp.AgentNameOf(http) is not { } issuer)
            return Error("secret_intake_agent_required: only the agent that created an intake can read its status");
        return store.StatusOf(issuer, request_id) is { } status
            ? JsonSerializer.Serialize(new { status })
            : Error("secret_intake_not_found");
    }

    private static string Error(string error) => JsonSerializer.Serialize(new { error });
}
