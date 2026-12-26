using System.Net.Http.Headers;
using Fleet.Comms.Routes;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Fleet.Protocol;
using Fleet.Shared;

namespace Fleet.Comms;

/// <summary>
/// Tells the orchestrator that an agent replied in a conversation no client is attached to, so the
/// phone gets a notification (#530 step 9).
/// </summary>
public interface IChatReplyNotifier
{
    /// <summary>Fire and forget: never throws, never delays the agent's commit.</summary>
    void Replied(string agent, string conversationId, ulong seq, string? principalId = null);

    /// <summary>
    /// The same, for a message in a room (#877), from a person or an agent. Fire and forget.
    /// </summary>
    /// <param name="recipients">Who may be told, by principal id. Never whoever wrote it.</param>
    void RoomMessage(string roomId, ulong seq, string title, string actorName, IReadOnlyList<string> recipients);
}

/// <summary>Whom a message in a room is announced to (#877).</summary>
public static class RoomNotices
{
    /// <summary>
    /// Everyone in the room who has not muted it, except whoever wrote the message and, unless the
    /// message is <paramref name="proactive"/>, whoever has the room open now. Never throws: the
    /// message is stored, and a notification is not worth its answer.
    /// </summary>
    public static async Task NotifyAsync(
        IChatReplyNotifier? replies, IConversationStore store, ILoggerFactory loggers,
        string roomId, ulong seq, EventActor actor, bool proactive, CancellationToken ct)
    {
        if (replies is null) return;

        try
        {
            if (await store.FindRoomAudienceAsync(roomId, ct) is not { } audience) return;

            var recipients = audience.Unmuted
                .Where(p => actor.Kind != EventActor.User || !string.Equals(p, actor.Id, StringComparison.Ordinal))
                .Where(p => proactive || !StreamEndpoint.HasLiveStreamForPrincipal(roomId, p))
                .ToList();
            if (recipients.Count > 0) replies.RoomMessage(roomId, seq, audience.Title, actor.Name, recipients);
        }
        catch (Exception e)
        {
            // Type only: a driver message can carry a host name or a value.
            loggers.CreateLogger(typeof(RoomNotices)).LogWarning("room notification skipped: {Error}", e.GetType().Name);
        }
    }
}

/// <summary>
/// <see cref="IChatReplyNotifier"/> over the orchestrator's <c>POST /internal/push/chat-reply</c>.
/// </summary>
/// <remarks>
/// Identifiers only — which agent, which conversation, which position; for a room its title and who
/// wrote — and never what was said, under a
/// <c>cj1.chat-push.fleet-comms</c> token. A notification that cannot be delivered is lost, which
/// is the right failure: the reply itself is already durable and the app shows it when opened.
/// </remarks>
public sealed class OrchestratorChatReplyNotifier : IChatReplyNotifier, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly Uri? _uri;
    private readonly string _token;
    private readonly ILogger _logger;

    public OrchestratorChatReplyNotifier(HttpClient http, string orchestratorUrl, byte[] key, ILogger<OrchestratorChatReplyNotifier> logger)
    {
        _http = http;
        _logger = logger;
        _token = JournalTokens.Mint(key, SignIn.ChatReplyPushTokenPurpose, SignIn.CheckTokenSubject);
        if (Uri.TryCreate(orchestratorUrl, UriKind.Absolute, out var origin) && origin.Scheme is "http" or "https")
            _uri = new Uri(origin, SignIn.ChatReplyPushPath);
    }

    public void Dispose() => _http.Dispose();

    public void Replied(string agent, string conversationId, ulong seq, string? principalId = null)
    {
        if (_uri is null) return;
        _ = SendAsync(agent, conversationId, seq, principalId);
    }

    public void RoomMessage(string roomId, ulong seq, string title, string actorName, IReadOnlyList<string> recipients)
    {
        if (_uri is null) return;
        _ = SendRoomAsync(roomId, seq, title, actorName, recipients);
    }

    /// <summary>Awaitable for tests; production calls <see cref="Replied"/>.</summary>
    internal Task SendAsync(string agent, string conversationId, ulong seq, string? principalId = null) =>
        PostAsync(new { agent, conversationId, seq, principalId });

    /// <summary>Awaitable for tests; production calls <see cref="RoomMessage"/>.</summary>
    internal Task SendRoomAsync(
        string roomId, ulong seq, string roomTitle, string actorName, IReadOnlyList<string> recipientPrincipalIds) =>
        PostAsync(new { conversationId = roomId, seq, roomId, roomTitle, actorName, recipientPrincipalIds });

    private async Task PostAsync(object body)
    {
        try
        {
            using var deadline = new CancellationTokenSource(Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, _uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Content = JsonContent.Create(body);

            using var response = await _http.SendAsync(request, deadline.Token);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("chat reply push was refused: {Status}", (int)response.StatusCode);
        }
        catch (Exception e)
        {
            // Type only: a transport message can carry a host name.
            _logger.LogWarning("chat reply push failed: {Error}", e.GetType().Name);
        }
    }
}
