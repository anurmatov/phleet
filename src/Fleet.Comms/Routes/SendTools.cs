using System.ComponentModel;
using System.Text.Json;
using Fleet.Comms.Auth;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fleet.Comms.Routes;

/// <summary>
/// The tools an agent messages people first with, <c>send_to_owner</c> and <c>send_to_user</c>
/// (#868) and <c>send_to_room</c> (#877), the one it reacts to a message with, <c>set_reaction</c>
/// (#878), and the one it deletes a message with, <c>delete_chat_message</c> (#986), as a stateless
/// MCP endpoint on the SOUTH listener.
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
    ILoggerFactory loggers, ICrossChatCheck crossChat, IChatReplyNotifier? replies = null, AttachmentStore? files = null)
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

    [McpServerTool(Name = SignIn.SetReactionTool, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Put one emoji on a message in a chat or a room you are in, or take yours off again. When the emoji says all there "
        + "is to say, answer with the single word IDLE after it: no message is shown and nobody gets a notification. "
        + "Returns {conversation_id, event_id}, or an error: not_granted, chat_unavailable, user_not_reachable, not_found "
        + "(no such message, or not in a conversation of yours), conversation_closed, invalid_emoji, reaction_limit or "
        + "unavailable.")]
    public async Task<CallToolResult> SetReactionAsync(
        [Description("Where the message is, exactly as shown after conversation= or room= in the message's header.")]
        string conversation_id,
        [Description("The message, exactly as shown after event_id= in its header.")]
        string event_id,
        [Description("Exactly one emoji, the character itself: 👍")]
        string emoji,
        [Description("True to take your reaction off instead of putting it on.")]
        bool remove = false,
        CancellationToken cancellationToken = default)
    {
        var agent = (string)http.HttpContext!.Items[SouthEndpoints.AgentItem]!;

        SetReactionResult result;
        try
        {
            // Whose chat this is says whom the orchestrator must still let the agent reach. A room,
            // and anything that is not this agent's, names nobody: whether the agent is in it is the
            // store's to say, in the transaction that writes the reaction.
            var person = await store.FindDirectPrincipalAsync(conversation_id ?? "", agent, cancellationToken);
            var target = await targets.CheckAsync(agent, SignIn.SetReactionTool, person, cancellationToken);
            if (target.PrincipalId is null) return Refuse(target.Refusal ?? "unavailable");

            if (!AttachmentStore.IsSafeId(event_id)) return Refuse("not_found");

            result = await store.SetReactionAsync(new SetReactionRequest
            {
                ConversationId = conversation_id ?? "",
                EventId = event_id,
                Emoji = emoji,
                Action = remove ? ReactionAction.Remove : ReactionAction.Add,
                Actor = EventActor.ForAgent(agent),
            }, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("agent reaction could not be stored: {Error}", e.GetType().Name);
            return Refuse("unavailable");
        }

        // Never announced: a reaction is not a message.
        return result.Outcome switch
        {
            ReactionOutcome.Done => Result(new { conversation_id, event_id }),
            ReactionOutcome.ConversationClosed => Refuse("conversation_closed"),
            ReactionOutcome.InvalidEmoji => Refuse("invalid_emoji"),
            ReactionOutcome.LimitReached => Refuse("reaction_limit"),
            _ => Refuse("not_found"),
        };
    }

    [McpServerTool(Name = SignIn.DeleteChatMessageTool, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Delete one message for good from any chat or room in the dashboard and the phone app, whoever wrote it, with its "
        + "reactions and files. It cannot be undone. An agent that already read the message still has it in its own session. "
        + "Only works while the owner allows this agent to delete across chats. Returns {conversation_id, event_id}, or an "
        + "error: not_granted, cross_chat_not_allowed, not_found (no such message, or already deleted) or unavailable.")]
    public async Task<CallToolResult> DeleteChatMessageAsync(
        [Description("The message: a message_id from search_chat_messages, or the event_id in a message's header.")]
        string event_id,
        [Description("The chat or room it is in, to delete it only if it is there. Optional.")]
        string? conversation_id = null,
        CancellationToken cancellationToken = default)
    {
        var agent = (string)http.HttpContext!.Items[SouthEndpoints.AgentItem]!;

        if (await crossChat.RefusalAsync(agent, SignIn.DeleteChatMessageTool, cancellationToken) is { } refusal)
            return Refuse(refusal);
        if (!AttachmentStore.IsSafeId(event_id)) return Refuse("not_found");

        DeleteMessageResult result;
        try
        {
            result = await store.DeleteMessageAsync(new DeleteMessageRequest
            {
                ConversationId = string.IsNullOrEmpty(conversation_id) ? null : conversation_id,
                EventId = event_id,
                Actor = EventActor.ForAgent(agent),
            }, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("agent message deletion failed: {Error}", e.GetType().Name);
            return Refuse("unavailable");
        }

        MessageDeletionEndpoint.DeleteFiles(files, result);
        if (result.Outcome != DeleteMessageOutcome.Deleted) return Refuse("not_found");

        logger.LogInformation("agent {Agent} deleted message {EventId}", agent, event_id);
        return Result(new { conversation_id = result.ConversationId, event_id });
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
