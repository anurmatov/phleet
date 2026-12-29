using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fleet.Comms.Auth;
using Fleet.Conversations.Contracts;
using Fleet.Conversations.Journal;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fleet.Comms.Routes;

/// <summary>
/// Two read tools over an agent's own first-party chat: <c>search_chat_messages</c> and
/// <c>get_chat_message</c>. They sit on the journal's MCP server beside the Telegram read tools,
/// so an agent that is granted both can look in either place.
/// </summary>
/// <remarks>
/// <para>
/// <b>The reader is the read-token subject, never an argument</b>, and the store applies that
/// scope inside every query: an agent reads the conversations people hold with it, and no other
/// agent's. A message it may not read and one that does not exist leave this class as the same
/// bytes, and no argument check consults stored data.
/// </para>
/// <para>
/// The one way past that scope is the owner's <c>AllowCrossChatSearch</c> on the agent (#986), off
/// by default. The orchestrator is asked every time a call would leave the reader's own chat, and
/// anything but a yes keeps it inside.
/// </para>
/// <para>
/// Granted like every other journal tool: explicitly, per agent, by an enabled tool row. No
/// template carries them and nothing grants them automatically.
/// </para>
/// <para>
/// ⚠️ No text, query or token in any log line or metric label. The meter carries the tool name
/// (one of this class's two constants) and a fixed result code.
/// </para>
/// </remarks>
[McpServerToolType]
public sealed class ChatHistoryTools(
    IChatHistoryReadStore store, JournalRuntimeStats stats, IHttpContextAccessor http, ICrossChatCheck crossChat)
{
    public const string SearchTool = SignIn.SearchChatMessagesTool;
    public const string GetTool = SignIn.GetChatMessageTool;

    internal const string NotFoundBody = "{\"error\":\"not_found\"}";
    internal const string InvalidCursorBody = "{\"error\":\"invalid_cursor\"}";
    internal const string InvalidQueryBody = "{\"error\":\"invalid_query\"}";
    internal const string StoreUnavailableBody = "{\"error\":\"store_unavailable\",\"retryable\":true}";
    internal const string CrossChatUnavailableBody = "{\"error\":\"permission_check_unavailable\",\"retryable\":true}";

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static readonly Regex Instant = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,7})?)?(Z|[+-]\d{2}:\d{2})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [McpServerTool(Name = SearchTool, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Search the messages of your own direct chats and open rooms you belong to in the dashboard and phone app "
        + "(not Telegram: use search_messages for that). Newest first. Every filter is optional; with none, this is the "
        + "recent history. Returns {items, next_cursor}; pass next_cursor back with the SAME filters for the next page. "
        + "Items carry the start of each message (plus room_title, sender_kind, and sender_name for room messages); "
        + "use get_chat_message for the whole of one. Dictated voice messages are included, by their transcribed text. "
        + "Only messages the chat still keeps are found (30 days by default). "
        + "Other agents' chats are only searched when the owner allows it: see agent and all_conversations.")]
    public Task<CallToolResult> SearchChatMessagesAsync(
        [Description(
            "Words the message must contain, 2-256 characters and at most 16 different words. Every word must be there, in "
            + "any order; each is matched as written, also inside a longer word, without regard to case.")]
        string? query = null,
        [Description("Only messages written by: user (a person) or agent (an agent).")]
        string? from = null,
        [Description("Only messages written at or after this instant: ISO-8601 with an offset, e.g. 2026-01-02T03:04:05Z.")]
        string? since = null,
        [Description("Only messages written before this instant: ISO-8601 with an offset.")]
        string? until = null,
        [Description("Only messages of this chat or room: a conversation_id from an earlier result.")]
        string? conversation_id = null,
        [Description(
            "Only messages written by this person or agent: the whole name or id, without regard to case, up to 128 characters. "
            + "Works in rooms and direct chats. A person's name is known only from rooms you share, so use their user id "
            + "if a name finds nothing.")]
        string? sender = null,
        [Description("Page size, 1-50. Default 20.")]
        int limit = ChatHistoryLimits.SearchDefault,
        [Description("next_cursor from the previous page of this same search.")]
        string? cursor = null,
        [Description(
            "Search this agent's chats and rooms instead of your own. Needs the owner's cross-chat search permission; "
            + "without it the answer is cross_chat_not_allowed.")]
        string? agent = null,
        [Description(
            "Search every chat and room, whoever is in it. Needs the same permission. With agent, that agent's only.")]
        bool all_conversations = false,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(SearchTool, async self =>
        {
            agent = Blank(agent);
            query = Blank(query);
            from = Blank(from);
            since = Blank(since);
            until = Blank(until);
            conversation_id = Blank(conversation_id);
            sender = Blank(sender)?.Trim();
            cursor = Blank(cursor);

            if (query is not null && (query.Length > ChatHistoryLimits.QueryMaxChars || query.Trim().Length < ChatHistoryLimits.QueryMinChars))
                return Refuse("invalid_query", InvalidQueryBody);

            var terms = Terms(query);
            if (terms.Length > ChatHistoryLimits.QueryMaxTerms) return Refuse("invalid_query", InvalidQueryBody);

            if (from is not null and not ("user" or "agent")) return InvalidArgument("from");
            if (conversation_id is not null && !Ulid.IsValid(conversation_id)) return InvalidArgument("conversation_id");
            if (sender is { Length: < 1 or > ChatHistoryLimits.SenderMaxChars }) return InvalidArgument("sender");
            if (limit is < 1 or > ChatHistoryLimits.SearchMax) return InvalidArgument("limit");
            if (agent is not null && !JournalTokens.IsValidSubject(agent)) return InvalidArgument("agent");

            DateTimeOffset? sinceAt = null, untilAt = null;
            if (since is not null && (sinceAt = ParseInstant(since)) is null) return InvalidArgument("since");
            if (until is not null && (untilAt = ParseInstant(until)) is null) return InvalidArgument("until");

            // Whose chat to search: null is everyone's. The caller's own needs nobody's permission.
            var scope = agent ?? (all_conversations ? null : self);
            var beyondOwn = !string.Equals(scope, self, StringComparison.Ordinal);

            var filterHash = HashFilters(query, from, since, until, conversation_id, sender, beyondOwn ? scope ?? "*" : null);

            ChatHistoryPosition? before = null;
            if (cursor is not null && !TryDecodeCursor(cursor, filterHash, out before))
                return Refuse("invalid_cursor", InvalidCursorBody);

            if (beyondOwn && await crossChat.RefusalAsync(self, SearchTool, cancellationToken) is { } refusal)
                return CrossChatRefused(refusal);

            var page = await store.SearchAsync(scope, new ChatHistoryQuery
            {
                Terms = terms,
                ConversationId = conversation_id,
                Sender = sender,
                FromUser = from switch { "user" => true, "agent" => false, _ => null },
                Since = sinceAt,
                Until = untilAt,
                Limit = limit,
                Before = before,
            }, cancellationToken);

            return Ok(new
            {
                items = page.Items.Select(m => Summary(m, beyondOwn)),
                next_cursor = page.Next is { } next ? EncodeCursor(next, filterHash) : null,
            });
        }, cancellationToken);
    }

    [McpServerTool(Name = GetTool, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Get one message of your own dashboard and phone direct chats or open rooms you belong to in full, "
        + "by the message_id a search returned. Room messages include room_title, sender_kind, and sender_name. "
        + "A message outside your chats or rooms answers exactly like one that does not exist, unless the owner allows "
        + "you to search across chats.")]
    public Task<CallToolResult> GetChatMessageAsync(
        [Description("A message_id from search_chat_messages.")]
        string message_id,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(GetTool, async self =>
        {
            if (!Ulid.IsValid(message_id)) return InvalidArgument("message_id");

            var beyondOwn = false;
            var message = await store.GetAsync(self, message_id, cancellationToken);
            if (message is null)
            {
                // Asked whether or not the message exists elsewhere, so the answer says nothing about it.
                var refusal = await crossChat.RefusalAsync(self, GetTool, cancellationToken);
                if (refusal == ICrossChatCheck.Unavailable) return CrossChatRefused(refusal);
                if (refusal is null) message = await store.GetAsync(null, message_id, cancellationToken);
                if (message is null) return Refuse("not_found", NotFoundBody);
                beyondOwn = true;
            }

            return Ok(new ChatHistoryDetailDto(
                message.EventId,
                message.ConversationId,
                message.FromUser ? "user" : "agent",
                message.Kind,
                Time(message.At),
                message.Text,
                message.RoomTitle,
                message.SenderKind,
                message.SenderName,
                beyondOwn ? message.DirectAgent : null,
                beyondOwn ? message.DirectUserId : null));
        }, cancellationToken);
    }

    // ── one call ─────────────────────────────────────────────────────────────

    private readonly record struct Answer(string Result, CallToolResult Call);

    private async Task<CallToolResult> RunAsync(string tool, Func<string, Task<Answer>> body, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var result = "internal";

        try
        {
            // The caller, from the verified read token. JournalAuth has refused every request
            // without one, so a missing subject here is a composition fault, not a caller.
            var agent = http.HttpContext?.Items[JournalAuth.SubjectItem] as string
                ?? throw new InvalidOperationException("a chat history tool ran without an authenticated subject");

            var answer = await body(agent);
            result = answer.Result;
            return answer.Call;
        }
        catch (JournalStoreUnavailableException)
        {
            result = "store_unavailable";
            return Error(StoreUnavailableBody);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = "cancelled";
            throw;
        }
        finally
        {
            stats.RecordRead(tool, result, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    // ── output ───────────────────────────────────────────────────────────────

    /// <param name="beyondOwn">
    /// Says whose direct chat it is. Left out of a reader's own, where the agent is always itself.
    /// </param>
    private static ChatHistorySummaryDto Summary(ChatHistoryMessage m, bool beyondOwn)
    {
        var truncated = m.Text.Length > ChatHistoryLimits.PreviewChars;
        var preview = truncated
            ? m.Text[..Fleet.Shared.TextTruncation.SafeCutIndex(m.Text, ChatHistoryLimits.PreviewChars)]
            : m.Text;

        return new ChatHistorySummaryDto(
            m.EventId,
            m.ConversationId,
            m.FromUser ? "user" : "agent",
            m.Kind,
            Time(m.At),
            preview,
            truncated,
            m.RoomTitle,
            m.SenderKind,
            m.SenderName,
            beyondOwn ? m.DirectAgent : null,
            beyondOwn ? m.DirectUserId : null);
    }

    private sealed record ChatHistorySummaryDto(
        [property: JsonPropertyName("message_id")] string MessageId,
        [property: JsonPropertyName("conversation_id")] string ConversationId,
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("sent_at")] string SentAt,
        [property: JsonPropertyName("text_preview")] string TextPreview,
        [property: JsonPropertyName("text_truncated")] bool TextTruncated,
        [property: JsonPropertyName("room_title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RoomTitle = null,
        [property: JsonPropertyName("sender_kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SenderKind = null,
        [property: JsonPropertyName("sender_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SenderName = null,
        [property: JsonPropertyName("agent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agent = null,
        [property: JsonPropertyName("user_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserId = null);

    private sealed record ChatHistoryDetailDto(
        [property: JsonPropertyName("message_id")] string MessageId,
        [property: JsonPropertyName("conversation_id")] string ConversationId,
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("sent_at")] string SentAt,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("room_title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RoomTitle = null,
        [property: JsonPropertyName("sender_kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SenderKind = null,
        [property: JsonPropertyName("sender_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SenderName = null,
        [property: JsonPropertyName("agent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agent = null,
        [property: JsonPropertyName("user_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserId = null);

    private static string Time(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static Answer Ok(object payload) =>
        new("ok", new CallToolResult { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(payload, Json) }] });

    private static Answer Refuse(string result, string body) => new(result, Error(body));

    private static Answer CrossChatRefused(string refusal) =>
        refusal == ICrossChatCheck.Unavailable
            ? Refuse(refusal, CrossChatUnavailableBody)
            : Refuse(refusal, JsonSerializer.Serialize(new { error = refusal }, Json));

    private static Answer InvalidArgument(string field) =>
        Refuse("invalid_argument", JsonSerializer.Serialize(new { error = "invalid_argument", field }, Json));

    private static CallToolResult Error(string body) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = body }] };

    // ── arguments and the cursor ─────────────────────────────────────────────

    private static string? Blank(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>The different words of a query, split on whitespace and compared without regard to case.</summary>
    private static string[] Terms(string? query) =>
        query is null
            ? []
            : [.. query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static DateTimeOffset? ParseInstant(string value)
    {
        if (!Instant.IsMatch(value)) return null;

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
               && parsed.UtcDateTime.Year is >= 1000 and <= 9998
            ? parsed
            : null;
    }

    /// <summary>
    /// A short digest of the filters a cursor was issued for, so a cursor from one search cannot
    /// page another. It hides nothing: the cursor is a position, not a permission.
    /// </summary>
    internal static string HashFilters(
        string? query, string? from, string? since, string? until, string? conversationId, string? sender,
        string? scope = null)
    {
        var joined = string.Join('\u001f', query ?? "", from ?? "", since ?? "", until ?? "", conversationId ?? "", sender ?? "");
        if (scope is not null) joined += '\u001f' + scope;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(joined)))[..16];
    }

    internal static string EncodeCursor(ChatHistoryPosition position, string filterHash) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(
                $"{position.At.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{position.EventId}|{filterHash}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static bool TryDecodeCursor(string cursor, string filterHash, out ChatHistoryPosition? position)
    {
        position = null;
        if (cursor.Length > 200) return false;

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('|');

            if (parts.Length != 3
                || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                || !Ulid.IsValid(parts[1])
                || !string.Equals(parts[2], filterHash, StringComparison.Ordinal))
            {
                return false;
            }

            position = new ChatHistoryPosition(new DateTimeOffset(ticks, TimeSpan.Zero), parts[1]);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
