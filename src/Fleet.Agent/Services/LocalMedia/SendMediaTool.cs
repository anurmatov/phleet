using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Fleet.Agent.Interfaces;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fleet.Agent.Services.LocalMedia;

internal sealed class SendMediaTool(AllowlistHolder allowlist, OutboxFile? outbox,
    AgentTransport.LocalMediaBot? bot, Action? fileOpened = null)
{
    internal const string Grant = "mcp__local-media__send_media";
    internal const string Name = "send_media";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private int _busy;

    internal static readonly Tool Definition = new()
    {
        Name = Name,
        Description = "Send one staged file to an allowlisted Telegram chat. Supply its chat_id on every call. Never retry if delivery is unknown.",
        InputSchema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","required":["file_name","chat_id","kind"],"additionalProperties":false,
             "properties":{"file_name":{"type":"string","maxLength":128},"chat_id":{"type":"string"},
             "kind":{"type":"string","enum":["photo","video","audio","document"]}}}
            """),
        Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, OpenWorldHint = true },
    };

    private static bool TryChat(string? input, out long chat)
    {
        chat = 0;
        if (string.IsNullOrEmpty(input)) return false;
        var digits = input.AsSpan(input[0] == '-' ? 1 : 0);
        foreach (var c in digits)
            if (!char.IsAsciiDigit(c)) return false;
        return long.TryParse(input, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out chat) &&
            chat != 0 && !ConversationRegistry.IsReservedKey(chat);
    }

    private bool Allowed(long chat) =>
        chat > 0 ? allowlist.IsUserAllowed(chat) : allowlist.IsGroupAllowed(chat);

    internal async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        var parameters = request.Params;
        var args = parameters?.Arguments;
        if (parameters?.Name != Name || args is not { Count: 3 } ||
            !args.TryGetValue("file_name", out var file) || file.ValueKind != JsonValueKind.String ||
            !args.TryGetValue("chat_id", out var chat) || chat.ValueKind != JsonValueKind.String ||
            !args.TryGetValue("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
            return Result("invalid_argument");
        return await SendAsync(file.GetString(), chat.GetString(), kind.GetString(), ct);
    }

    internal async Task<CallToolResult> SendAsync(string? name, string? destination, string? kind, CancellationToken ct)
    {
        if (!OutboxFile.IsBasename(name) || !TryChat(destination, out var chat) ||
            kind is not ("photo" or "video" or "audio" or "document"))
            return Result("invalid_argument");
        if (outbox is null || bot is null) return Result("unavailable");
        if (!Allowed(chat)) return Result("chat_denied");
        if (Interlocked.Exchange(ref _busy, 1) != 0) return Result("busy");

        try
        {
            var started = Stopwatch.GetTimestamp();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(Deadline);
            byte[] bytes;
            try
            {
                bytes = outbox.Read(name!, budget.Token, fileOpened);
            }
            catch (OperationCanceledException) { return Result("cancelled"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Result("file_refused"); }

            var contentType = MediaFormat.ContentType(kind, name!, bytes);
            if (contentType is null) return Result("file_refused");
            if (budget.IsCancellationRequested || Stopwatch.GetElapsedTime(started) >= Deadline)
                return Result("cancelled");
            if (!Allowed(chat)) return Result("chat_denied");
            var (outcome, id) = await bot.SendAsync(chat, kind, name!, bytes, contentType, budget.Token);
            return Result(outcome, id);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private static CallToolResult Result(string outcome, long? id = null) => new()
    {
        IsError = id is null,
        Content = [new TextContentBlock { Text = id is null
            ? JsonSerializer.Serialize(new { outcome })
            : JsonSerializer.Serialize(new { outcome, message_id = id }) }],
    };
}
