using System.ComponentModel;
using System.Text.Json;
using Fleet.Comms.Auth;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fleet.Comms.Routes;

/// <summary>
/// The tools an agent messages people first with, <c>send_to_owner</c> and <c>send_to_user</c>
/// (#868) and <c>send_to_room</c> (#877), as a stateless MCP endpoint on the SOUTH listener.
/// </summary>
/// <remarks>
/// <para>
/// <b>The sender is the token's subject, never an argument.</b> The south middleware accepts the
/// <see cref="SignIn.SendTokenPurpose"/> token on <see cref="Path"/> and nowhere else.
/// </para>
/// <para>
/// The orchestrator is asked on every call whether the tool is granted and whether the person may
/// be reached. Without its answer nothing is written.
/// </para>
/// <para>⚠️ No text and no token in any log line.</para>
/// </remarks>
[McpServerToolType]
public sealed class SendTools(
    IConversationStore store, ISendTargetCheck targets, IHttpContextAccessor http, ILogger<SendTools> logger,
    ILoggerFactory loggers, IChatReplyNotifier? replies = null)
{
    public const string Path = "/mcp";

    /// <summary>The thread both apps open for a person and an agent.</summary>
    private const string MainThread = "main";

    /// <summary>Registers the MCP server on the south listener's container.</summary>
    public static void AddServices(IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services
            .AddMcpServer(options => options.ServerInfo = new Implementation { Name = SignIn.SendServer, Version = "1" })
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<SendTools>();
    }

    [McpServerTool(Name = SignIn.SendToOwnerTool, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Send the owner a message in your chat with them in the dashboard and the phone app, without waiting to be asked. "
        + "They get a notification. Do not use it to answer a message you are replying to now: your reply is already sent. "
        + "Returns {conversation_id, message_id}, or an error: not_granted, chat_unavailable, user_not_reachable, "
        + "invalid_text or unavailable.")]
    public Task<CallToolResult> SendToOwnerAsync(
        [Description("The message, in Markdown, up to 65536 characters. Longer text is refused, not cut.")]
        string text,
        CancellationToken cancellationToken = default) =>
        SendAsync(SignIn.SendToOwnerTool, userId: null, text, cancellationToken);

    [McpServerTool(Name = SignIn.SendToUserTool, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Send one person a message in your chat with them in the dashboard and the phone app, without waiting to be asked. "
        + "They get a notification. Do not use it to answer a message you are replying to now: your reply is already sent. "
        + "Returns {conversation_id, message_id}, or an error: not_granted, chat_unavailable, user_not_reachable "
        + "(no such person, or they may not chat with you), invalid_text or unavailable.")]
    public Task<CallToolResult> SendToUserAsync(
        [Description("The person's id, exactly as shown after user= in a message they sent you. Not a display name.")]
        string user_id,
        [Description("The message, in Markdown, up to 65536 characters. Longer text is refused, not cut.")]
        string text,
        CancellationToken cancellationToken = default) =>
        // Never null here: a send with no user is what send_to_owner asks for.
        SendAsync(SignIn.SendToUserTool, user_id ?? "", text, cancellationToken);

    private async Task<CallToolResult> SendAsync(string tool, string? userId, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProtocolLimits.MaxFinalTextChars)
            return Refuse("invalid_text");

        var agent = (string)http.HttpContext!.Items[SouthEndpoints.AgentItem]!;

        var target = await targets.CheckAsync(agent, tool, userId, ct);
        if (target.PrincipalId is not { } principalId)
            return Refuse(target.Refusal ?? "unavailable");

        AppendAgentMessageResult sent;
        try
        {
            sent = await store.AppendAgentMessageAsync(new AppendAgentMessageRequest(
                new OpenConversationRequest
                {
                    ChannelId = ConversationEndpoints.ClientChannelId,
                    ExternalRef = MainThread,
                    PrincipalId = principalId,
                    AgentName = agent,
                }, text), ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Type only: a driver message can carry a host name or a value.
            logger.LogWarning("agent message could not be stored: {Error}", e.GetType().Name);
            return Refuse("unavailable");
        }

        // Even with a stream open: nobody is waiting for this message, so an open page somewhere is
        // no sign that it was seen.
        replies?.Replied(agent, sent.ConversationId, sent.Seq, principalId);

        return Sent(sent);
    }

    [McpServerTool(Name = SignIn.SendToRoomTool, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Send a message to a room you are in, in the dashboard and the phone app, without waiting to be asked. Everyone in "
        + "the room can read it, and they get a notification. It never starts another agent, even one it names. Do not use "
        + "it to answer a message you are replying to now: your reply is already sent. Returns {conversation_id, "
        + "message_id}, or an error: not_granted, chat_unavailable, room_not_reachable (no such room, it is closed, or you "
        + "are not in it), invalid_text or unavailable.")]
    public async Task<CallToolResult> SendToRoomAsync(
        [Description("The room's id, exactly as shown after room= in a message from that room. Not its title.")]
        string room_id,
        [Description("The message, in Markdown, up to 65536 characters. Longer text is refused, not cut.")]
        string text,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProtocolLimits.MaxFinalTextChars)
            return Refuse("invalid_text");

        var agent = (string)http.HttpContext!.Items[SouthEndpoints.AgentItem]!;

        // The orchestrator says whether the tool is granted. Whether the agent is in the room is the
        // store's to say, in the transaction that writes the message.
        var target = await targets.CheckAsync(agent, SignIn.SendToRoomTool, userId: null, cancellationToken);
        if (target.PrincipalId is null) return Refuse(target.Refusal ?? "unavailable");

        AppendAgentMessageResult? sent;
        try
        {
            sent = await store.AppendRoomAgentMessageAsync(room_id ?? "", agent, text, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("agent message could not be stored: {Error}", e.GetType().Name);
            return Refuse("unavailable");
        }

        if (sent is null) return Refuse("room_not_reachable");

        await RoomNotices.NotifyAsync(
            replies, store, loggers, sent.ConversationId, sent.Seq, EventActor.ForAgent(agent), proactive: true, cancellationToken);
        return Sent(sent);
    }

    private static CallToolResult Sent(AppendAgentMessageResult sent) =>
        Result(new { conversation_id = sent.ConversationId, message_id = sent.EventId });

    private static CallToolResult Refuse(string code) => Result(new { error = code }, isError: true);

    private static CallToolResult Result(object body, bool isError = false) => new()
    {
        IsError = isError,
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(body) }],
    };
}
