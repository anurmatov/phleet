namespace Fleet.Shared;

/// <summary>
/// The names and the one rule that sign-in shares between the orchestrator, which owns it, and the
/// chat service, which asks the orchestrator who a caller is (docs/sign-in.md).
/// </summary>
/// <remarks>
/// Here, and nowhere else, so the two services cannot drift: a header the dashboard's proxy sets, a
/// cookie a browser carries and a rule both services apply are each one constant or one function.
/// </remarks>
public static class SignIn
{
    /// <summary>A running agent can consume the quoted target of a chat reply.</summary>
    public const string ChatReplyCapability = "chat.reply-quote.v1";

    /// <summary>The cookie a signed-in browser carries. HttpOnly, SameSite=Strict.</summary>
    public const string SessionCookie = "fleet_session";

    /// <summary>
    /// Set to <c>1</c> by the dashboard's proxy on every request it forwards to the orchestrator,
    /// replacing whatever the client sent. It can only add a requirement: a request that carries it
    /// is asked for sign-in on reads too.
    /// </summary>
    public const string EdgeHeader = "X-Fleet-Edge";

    /// <summary>
    /// What a browser's write must carry besides its cookie. A page on another site cannot add a
    /// custom header to a request without this origin's permission, and the session cookie is
    /// SameSite=Strict, so the two together close cross-site request forgery.
    /// </summary>
    public const string RequestHeader = "X-Fleet-Request";

    /// <summary>Where the chat service asks the orchestrator who a caller is.</summary>
    public const string CheckPath = "/internal/auth/check";

    /// <summary>The purpose and subject of the token the chat service presents on <see cref="CheckPath"/>.</summary>
    public const string CheckTokenPurpose = "auth-check";
    public const string CheckTokenSubject = "fleet-comms";

    /// <summary>
    /// Where the chat service tells the orchestrator that an agent replied while no client was
    /// attached, so the phone gets a notification (#530 step 9). Identifiers only, never text.
    /// </summary>
    public const string ChatReplyPushPath = "/internal/push/chat-reply";

    /// <summary>The purpose of the token the chat service presents on <see cref="ChatReplyPushPath"/>.
    /// Its subject is <see cref="CheckTokenSubject"/>.</summary>
    public const string ChatReplyPushTokenPurpose = "chat-push";

    /// <summary>
    /// The purpose of the token an agent presents to the chat service's agent-facing listener. Its
    /// subject is the agent's name, and it acts only on that agent's conversations.
    /// </summary>
    public const string AgentTokenPurpose = "south";

    /// <summary>
    /// The purpose of the token in an agent's <see cref="SendServer"/> MCP entry (#868). Its subject
    /// is the agent's name. The chat service accepts it on its MCP endpoint and nowhere else, so an
    /// MCP config never holds the <see cref="AgentTokenPurpose"/> token, which can commit turns.
    /// </summary>
    public const string SendTokenPurpose = "send";

    /// <summary>The MCP server an agent messages people first through, and its tools (#868, #877).</summary>
    public const string SendServer = "fleet-comms";
    public const string SendToOwnerTool = "send_to_owner";
    public const string SendToUserTool = "send_to_user";
    public const string SendToRoomTool = "send_to_room";

    /// <summary>
    /// Puts an emoji on a message or takes it off (#878). Granted like the tools above, by name.
    /// </summary>
    public const string SetReactionTool = "set_reaction";

    /// <summary>
    /// Deletes a message for good, in anyone's conversation (#986). Being granted is not enough: the
    /// agent's <c>AllowCrossChatDelete</c> must be on too.
    /// </summary>
    public const string DeleteChatMessageTool = "delete_chat_message";

    /// <summary>The MCP server an agent reads chat history through, and its first-party chat tools.</summary>
    public const string HistoryServer = "fleet-comms-journal";
    public const string SearchChatMessagesTool = "search_chat_messages";
    public const string GetChatMessageTool = "get_chat_message";

    /// <summary>
    /// Where the chat service asks whether people and agents may be put in a room (#877). It
    /// presents its <see cref="CheckTokenPurpose"/> token.
    /// </summary>
    public const string RoomParticipantsPath = "/internal/chat/room-participants";

    /// <summary>
    /// Where the chat service asks whom an agent's message may go to, before it writes it. It
    /// presents its <see cref="CheckTokenPurpose"/> token.
    /// </summary>
    public const string SendTargetPath = "/internal/chat/send-target";

    /// <summary>
    /// Where the chat service asks whether an agent may use a tool on conversations that are not its
    /// own (#986), every time before it does. It presents its <see cref="CheckTokenPurpose"/> token.
    /// </summary>
    public const string CrossChatPath = "/internal/chat/cross-chat";

    /// <summary>
    /// What <see cref="CrossChatPath"/> refuses with, beside <see cref="SendNotGranted"/>: the owner
    /// has not turned the agent's permission on.
    /// </summary>
    public const string CrossChatNotAllowed = "cross_chat_not_allowed";

    /// <summary>The refusals <see cref="SendTargetPath"/> answers, returned to the agent as they are.</summary>
    public const string SendNotGranted = "not_granted";
    public const string SendChatUnavailable = "chat_unavailable";
    public const string SendUserNotReachable = "user_not_reachable";

    /// <summary>Whether a request changes something.</summary>
    public static bool IsWrite(string? method) =>
        !(string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
          || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)
          || string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase)
          || string.IsNullOrEmpty(method));

    /// <summary>
    /// A cookie-authenticated request that changes something and lacks <see cref="RequestHeader"/>.
    /// A bearer is put on a request on purpose and is never ambient, so only a browser is asked.
    /// </summary>
    public static bool IsBrowserWriteWithoutHeader(string? method, bool isBrowser, bool hasRequestHeader) =>
        isBrowser && !hasRequestHeader && IsWrite(method);
}
