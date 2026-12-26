using System.ComponentModel;
using System.Text.Json;
using Fleet.Shared;
using Fleet.Telegram.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Fleet.Shared.Mcp;

namespace Fleet.Telegram.Tools;

[McpServerToolType]
public sealed class SendMessageTool(
    BotClientFactory factory,
    IHttpContextAccessor httpContextAccessor,
    TelegramSender sender,
    ILogger<SendMessageTool> logger,
    MinioFileFetcher? minio = null,
    ITelegramToolAccess? access = null)
{
    public const string ToolName = "send_message";
    public const string BotUnavailable = "bot_unavailable";
    public const string AccessDenied = "access_denied";
    public const string AccessUnverified = "access_unverified";
    private const int MaxCaptionLength = 1024;

    [McpServerTool(Name = ToolName)]
    [Description("Post a text message, photo, video, or document to a Telegram chat. Supports a permissive Markdown-like subset (**bold**, `inline code`, fenced code blocks, [label](url) links) — automatically escaped and rendered as Telegram HTML. To attach a photo, video, or file privately, upload it to internal MinIO (e.g. `mc cp /path/to/file fleet/telegram-media/{agent}/{file}`) and pass `file_url` (e.g. `telegram-media/{agent}/{file}`). Returns {\"ok\":true,\"message_id\":N} on success, with optional flags: \"fallback\":true (notifier bot used), \"reply_fallback\":true (reply target not found, sent standalone), \"format_fallback\":true (formatting rejected by API, resent as plain text), \"rich_fallback\":true (sendRichMessage failed, fell back to LegacyHtml or PlainText).")]
    public async Task<string> SendAsync(
        [Description("Telegram chat ID as integer or string (e.g. -1001234567890 or \"-1001234567890\" for a group, positive integer for a DM)")] string chat_id,
        [Description("Message text (or caption when file_url is given). Supports **bold**, `inline code`, fenced code blocks, and [label](url) links. List syntax (- item, 1. item) is not supported by Telegram and renders as literal text. Optional when file_url is provided.")] string? text = null,
        [Description("Parse mode override. Omit or empty for auto-detect (converts recognized Markdown subset to HTML). \"PLAIN\" disables all formatting. Legacy values HTML/MARKDOWN/MARKDOWNV2 are accepted but treated as auto-detect.")] string parse_mode = "",
        [Description("Optional message ID to reply to. When supplied, the message is sent as a threaded reply. If the target message is not found, the message is sent standalone with a reply_fallback flag in the response.")] int? reply_to_message_id = null,
        [Description("Optional file, image, or video in internal MinIO to send as a photo, video, or document. Accepts a MinIO key (e.g. \"telegram-media/agent/file.png\" or \"fleet/telegram-media/agent/file.png\"), an internal MinIO URL (\"http://fleet-minio:9000/telegram-media/...\"), or the configured MinIO public share URL. Arbitrary external URLs are rejected.")] string? file_url = null,
        [Description("Optional attachment type when file_url is given: \"photo\" (inline image, max 10 MiB), \"video\" (inline streaming player, max 50 MiB), \"document\" (any file, max 50 MiB), or \"auto\" (default — photo for .png/.jpg/.jpeg/.webp up to 10 MiB, video for .mp4/.mov/.m4v/.webm, document otherwise, including .gif).")] string? file_type = null,
        CancellationToken cancellationToken = default)
    {
        var agent_name = AgentCallerHttp.AgentNameOf(httpContextAccessor) ?? "";
        var verifiedAgent = agent_name.Length > 0;
        var formattingModeRaw = httpContextAccessor.HttpContext?.Request.Query["formatting_mode"].FirstOrDefault() ?? "1";
        byte.TryParse(formattingModeRaw, out var formattingModeByte);
        var formattingMode = (Fleet.Shared.FormattingMode)Math.Clamp((int)formattingModeByte, 0, 2);

        if (!long.TryParse(chat_id?.Trim(), out var chatIdLong))
            return JsonSerializer.Serialize(new { ok = false, error = $"Invalid chat_id '{chat_id}' — must be a numeric value" });
        if (chat_id != null && (chat_id.StartsWith('"') || chat_id.EndsWith('"')))
            logger.LogWarning("chat_id was passed as a quoted string '{ChatId}' — coerced to long {Parsed}", chat_id, chatIdLong);

        var hasFile = !string.IsNullOrWhiteSpace(file_url);
        var hasText = !string.IsNullOrWhiteSpace(text);

        // Empty/whitespace messages without an attachment are rejected by Telegram
        if (!hasFile && !hasText)
            return JsonSerializer.Serialize(new { ok = false, error = "empty message" });

        // Verified agent attachment sends (#665) require the agent's own single-attempt bot and
        // live authorization before every outbound attempt (including any text follow-up).
        var enforceAttachmentAuth = verifiedAgent && hasFile;
        ITelegramBotClient? client;
        bool isAgentBot;
        if (enforceAttachmentAuth)
        {
            client = factory.GetOwnSingleAttemptClient(agent_name);
            isAgentBot = client is not null;
            if (client is null)
                return JsonSerializer.Serialize(new { ok = false, error = BotUnavailable });
        }
        else
        {
            client = factory.GetClient(agent_name, out isAgentBot);
            if (client is null)
            {
                const string err = "No bot client available — notifier bot token not configured";
                logger.LogError(err);
                return JsonSerializer.Serialize(new { ok = false, error = err });
            }
        }

        // What the agent's own bot gets accepted is reported back to the agent as one receipt when
        // this call ends (#394). requestedAt is taken here, before the first Bot API call.
        using var call = sender.BeginCall(ToolName, agent_name, client, isAgentBot);
        var scope = new SendScope(call, enforceAttachmentAuth, access, agent_name, chatIdLong);

        bool forcePlain = parse_mode?.Trim().Equals("PLAIN", StringComparison.OrdinalIgnoreCase) == true;

        if (hasFile)
        {
            if (minio is null)
                return JsonSerializer.Serialize(new { ok = false, error = "MinIO file fetcher is not configured" });

            var fetched = await minio.FetchAsync(file_url!, file_type, cancellationToken);
            if (!fetched.Success)
                return JsonSerializer.Serialize(new { ok = false, error = fetched.Error });

            string? caption = null;
            ParseMode? captionParseMode = null;
            bool textSentAsCaption = false;

            if (hasText)
            {
                if (forcePlain)
                {
                    var plainHtml = TelegramFormatter.StripToPlain(text!);
                    if (plainHtml.Length <= MaxCaptionLength && TelegramFormatter.ValidateHtml(plainHtml))
                    {
                        caption = plainHtml;
                        captionParseMode = ParseMode.Html;
                        textSentAsCaption = true;
                    }
                }
                else
                {
                    var formatted = TelegramFormatter.FormatAndSplit(text!);
                    if (formatted.Count == 1 && formatted[0].Length <= MaxCaptionLength && TelegramFormatter.ValidateHtml(formatted[0]))
                    {
                        caption = formatted[0];
                        captionParseMode = ParseMode.Html;
                        textSentAsCaption = true;
                    }
                }
            }

            var fileResult = await TrySendFileAsync(
                scope, chatIdLong, fetched.Bytes!, fetched.FileName, fetched.Kind,
                caption, captionParseMode, agent_name, reply_to_message_id, cancellationToken);

            if (!fileResult.ok && fileResult.parseEntitiesError && caption is not null && captionParseMode is not null)
            {
                logger.LogWarning("parse-entities error on file caption for chat {ChatId} — falling back to plain caption", chatIdLong);
                var plainCaption = StripHtmlTags(caption);
                if (plainCaption.Length <= MaxCaptionLength)
                {
                    fileResult = await TrySendFileAsync(
                        scope, chatIdLong, fetched.Bytes!, fetched.FileName, fetched.Kind,
                        plainCaption, null, agent_name, reply_to_message_id, cancellationToken);
                    if (fileResult.ok)
                        return BuildSuccessResponse(fileResult.messageId, fileResult.fallback, fileResult.replyFallback, formatFallback: true);
                }
            }

            if (!fileResult.ok)
                return scope.Fail(fileResult.error);

            if (!hasText || textSentAsCaption)
                return BuildSuccessResponse(fileResult.messageId, fileResult.fallback, fileResult.replyFallback, formatFallback: false);

            // Text exceeded Telegram's 1024-char caption limit — attachment was sent first,
            // now deliver the full text as the follow-up message (reply slot already consumed).
            reply_to_message_id = null;
        }

        // ── Rich path: sendRichMessage with LegacyHtml → PlainText fallback ──
        if (formattingMode == Fleet.Shared.FormattingMode.Rich && !forcePlain)
        {
            return await SendRichWithFallbackAsync(
                scope, chatIdLong, text!, agent_name, reply_to_message_id, cancellationToken);
        }

        List<string> chunks;
        bool usingHtml;

        if (forcePlain)
        {
            // Explicit plain-text opt-out: HTML-escape so every character renders
            // literally (including & < >), but keep markdown markers as-is — they
            // are not HTML-special and will appear as literal * ` [ characters.
            // ParseMode.Html is required for the escaping to take effect correctly.
            var plain = TelegramFormatter.StripToPlain(text);
            chunks = SplitPlain(plain);
            usingHtml = true;
        }
        else
        {
            // Auto-detect: convert recognized Markdown subset to Telegram HTML.
            // The formatter always produces valid escaped HTML, so always use Html parse_mode —
            // even for plain prose with < > & characters (which would render as &lt; etc.
            // without parse_mode and confuse readers).
            chunks = TelegramFormatter.FormatAndSplit(text);
            usingHtml = true;
        }

        if (chunks.Count > 1)
            logger.LogWarning("Message to chat {ChatId} was split into {Count} chunks", chatIdLong, chunks.Count);

        ParseMode? pm = usingHtml ? ParseMode.Html : null;

        // Pre-flight: validate HTML structure before the API call to avoid unnecessary rejections.
        // This catches formatter bugs; in normal operation every chunk should pass.
        if (usingHtml && !chunks.All(TelegramFormatter.ValidateHtml))
        {
            logger.LogWarning("Pre-flight HTML validation failed for chat {ChatId} — falling back to plain text", chatIdLong);
            // StripHtmlTags already unescapes entities and strips tags — use directly as plain text.
            var fallbackText = string.Join("\n", chunks.Select(StripHtmlTags));
            chunks = SplitPlain(fallbackText);
            usingHtml = false;
            pm = null;
        }

        int lastMessageId = 0;
        bool usedFallback = false;
        bool usedReplyFallback = false;
        bool usedFormatFallback = false;
        bool replyConsumed = false;

        for (int idx = 0; idx < chunks.Count; idx++)
        {
            var chunk = chunks[idx];
            if (string.IsNullOrEmpty(chunk)) continue;

            var replyId = !replyConsumed ? reply_to_message_id : null;
            var result = await TrySendAsync(scope, chatIdLong, chunk, pm, agent_name, replyId, cancellationToken);

            if (!result.ok && result.parseEntitiesError && usingHtml)
            {
                // Formatting rejected — fall back to plain text for this and remaining chunks.
                // Preserve the reply thread on the first plain-text send (replyConsumed not yet set).
                logger.LogWarning("parse-entities error on chunk {Idx}/{Total} for chat {ChatId} — falling back to plain text for remaining chunks",
                    idx + 1, chunks.Count, chatIdLong);
                usedFormatFallback = true;
                pm = null;
                usingHtml = false;

                // Rebuild remaining chunks as plain text (including current failed chunk).
                // StripHtmlTags already unescapes entities — use the result directly.
                var remainingText = string.Join("\n", chunks[idx..].Select(StripHtmlTags));
                var plainChunks = SplitPlain(remainingText);

                foreach (var plainChunk in plainChunks)
                {
                    if (string.IsNullOrEmpty(plainChunk)) continue;
                    var pr = !replyConsumed ? reply_to_message_id : null;
                    var plainResult = await TrySendAsync(scope, chatIdLong, plainChunk, null, agent_name, pr, cancellationToken);
                    if (plainResult.ok) replyConsumed = true; // only mark consumed on success
                    if (!plainResult.ok)
                        return scope.Fail(plainResult.error);
                    lastMessageId = plainResult.messageId;
                    if (plainResult.fallback) usedFallback = true;
                    if (plainResult.replyFallback) usedReplyFallback = true;
                }
                // Done — remaining chunks handled above
                break;
            }

            if (!result.ok)
                return scope.Fail(result.error);

            // Only mark reply consumed after a successful send
            replyConsumed = true;
            lastMessageId = result.messageId;
            if (result.fallback) usedFallback = true;
            if (result.replyFallback) usedReplyFallback = true;
        }

        // Build response with whichever flags fired
        return BuildSuccessResponse(lastMessageId, usedFallback, usedReplyFallback, usedFormatFallback);
    }

    private static string BuildSuccessResponse(int messageId, bool fallback, bool replyFallback, bool formatFallback)
    {
        if (fallback && replyFallback && formatFallback)
            return JsonSerializer.Serialize(new { ok = true, message_id = messageId, fallback = true, reply_fallback = true, format_fallback = true });
        if (fallback && formatFallback)
            return JsonSerializer.Serialize(new { ok = true, message_id = messageId, fallback = true, format_fallback = true });
        if (replyFallback && formatFallback)
            return JsonSerializer.Serialize(new { ok = true, message_id = messageId, reply_fallback = true, format_fallback = true,
                warning = "reply target not found, sent as standalone" });
        if (fallback)
            return JsonSerializer.Serialize(new { ok = true, message_id = messageId, fallback = true });
        if (replyFallback)
            return JsonSerializer.Serialize(new { ok = true, message_id = messageId, reply_fallback = true,
                warning = "reply target not found, sent as standalone" });
        if (formatFallback)
            return JsonSerializer.Serialize(new { ok = true, message_id = messageId, format_fallback = true });

        return JsonSerializer.Serialize(new { ok = true, message_id = messageId });
    }

    private async Task<(bool ok, int messageId, string error, bool fallback, bool replyFallback, bool parseEntitiesError)> TrySendFileAsync(
        SendScope scope,
        long chatId,
        byte[] bytes,
        string fileName,
        TelegramAttachmentKind kind,
        string? caption,
        ParseMode? parseMode,
        string agentName,
        int? replyToMessageId,
        CancellationToken ct)
    {
        ReplyParameters? replyParams = replyToMessageId.HasValue
            ? new ReplyParameters { MessageId = replyToMessageId.Value }
            : null;

        Task<Message> SendOwn(ReplyParameters? rp)
        {
            var input = InputFile.FromStream(new MemoryStream(bytes, writable: false), fileName);
            return kind switch
            {
                TelegramAttachmentKind.Photo => sender.SendPhotoAsync(scope.Call, chatId, input, caption, parseMode, rp, ct),
                TelegramAttachmentKind.Video => sender.SendVideoAsync(scope.Call, chatId, input, caption, parseMode, rp, ct),
                _ => sender.SendDocumentAsync(scope.Call, chatId, input, caption, parseMode, rp, ct),
            };
        }

        if (await scope.RefusedAsync(ct) is { } refused)
            return (false, 0, refused, false, false, false);

        try
        {
            var msg = await SendOwn(replyParams);
            scope.Confirm(msg.Id);
            return (true, msg.Id, string.Empty, false, false, false);
        }
        catch (Exception ex) when (IsParseEntitiesError(ex) && scope.MayFallBackAfter(ex))
        {
            logger.LogWarning(ex, "Bot API parse-entities error on file caption for chat {ChatId}", chatId);
            return (false, 0, ex.Message, false, false, true);
        }
        catch (Exception ex) when (IsReplyNotFound(ex) && scope.MayFallBackAfter(ex))
        {
            logger.LogWarning("Reply target {ReplyId} not found in chat {ChatId} — sending attachment standalone",
                replyToMessageId, chatId);
            if (await scope.RefusedAsync(ct) is { } retryRefused)
                return (false, 0, retryRefused, false, true, false);
            try
            {
                var msg = await SendOwn(null);
                scope.Confirm(msg.Id);
                return (true, msg.Id, string.Empty, false, true, false);
            }
            catch (Exception fbEx)
            {
                logger.LogError(fbEx, "Standalone attachment fallback also failed for chat {ChatId}", chatId);
                return (false, 0, fbEx.Message, false, true, false);
            }
        }
        catch (Exception ex) when (Is403(ex))
        {
            if (!scope.EnforceAttachmentAuth)
            {
                var fallback = factory.GetFallbackClient();
                if (fallback is not null && fallback != scope.Call.Client)
                {
                    logger.LogWarning(
                        "Bot for agent '{AgentName}' got 403 sending file to chat {ChatId} — retrying with fallback bot",
                        agentName, chatId);
                    try
                    {
                        var input = InputFile.FromStream(new MemoryStream(bytes, writable: false), fileName);
                        var msg = await (kind switch
                        {
                            TelegramAttachmentKind.Photo => sender.SendPhotoUnrecordedAsync(fallback, chatId, input, caption, parseMode, ct),
                            TelegramAttachmentKind.Video => sender.SendVideoUnrecordedAsync(fallback, chatId, input, caption, parseMode, ct),
                            _ => sender.SendDocumentUnrecordedAsync(fallback, chatId, input, caption, parseMode, ct),
                        });
                        return (true, msg.Id, string.Empty, true, false, false);
                    }
                    catch (Exception fbEx)
                    {
                        logger.LogError(fbEx, "Fallback bot also failed sending file to chat {ChatId}", chatId);
                        return (false, 0, fbEx.Message, true, false, false);
                    }
                }
            }

            logger.LogError(ex, "Bot for agent '{AgentName}' got 403 sending file to chat {ChatId}", agentName, chatId);
            return (false, 0, ex.Message, false, false, false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send file to chat {ChatId}", chatId);
            return (false, 0, ex.Message, false, false, false);
        }
    }

    private async Task<string> SendRichWithFallbackAsync(
        SendScope scope, long chatId, string text,
        string agentName, int? replyToMessageId, CancellationToken ct)
    {
        int lastMessageId = 0;
        bool usedFallback = false;
        bool usedReplyFallback = false;
        bool richFallback = false;

        ReplyParameters? replyParams = replyToMessageId.HasValue
            ? new ReplyParameters { MessageId = replyToMessageId.Value }
            : null;

        // ── Try sendRichMessage ─────────────────────────────────────────────
        InputRichMessage? richMsg = null;
        try
        {
            var blocks = TelegramRichFormatter.ConvertToRichBlocks(text);
            richMsg = new InputRichMessage { Blocks = blocks };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "sendRichMessage failed for agent {Agent} chat {Chat} (failureType=rich_to_html) — falling back to LegacyHtml",
                agentName, chatId);
            richFallback = true;
        }

        if (richMsg is not null)
        {
            if (await scope.RefusedAsync(ct) is { } refused)
                return scope.Fail(refused);

            try
            {
                var m = await sender.SendRichAsync(scope.Call, chatId, richMsg, text, replyParams, ct);
                scope.Confirm(m.Id);
                return JsonSerializer.Serialize(new { ok = true, message_id = m.Id });
            }
            catch (Exception ex) when (scope.MayFallBackAfter(ex))
            {
                logger.LogWarning(ex,
                    "sendRichMessage failed for agent {Agent} chat {Chat} (failureType=rich_to_html) — falling back to LegacyHtml",
                    agentName, chatId);
                richFallback = true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "sendRichMessage outcome unknown for agent {Agent} chat {Chat} — not resent",
                    agentName, chatId);
                return scope.Fail(ex.Message);
            }
        }

        // ── LegacyHtml fallback ─────────────────────────────────────────────
        bool htmlFailed = false;
        try
        {
            var chunks = TelegramFormatter.FormatAndSplit(text);
            bool replyConsumed = false;
            foreach (var chunk in chunks)
            {
                if (string.IsNullOrEmpty(chunk)) continue;
                var rp = !replyConsumed ? replyToMessageId : null;
                var result = await TrySendAsync(scope, chatId, chunk, ParseMode.Html, agentName, rp, ct);
                if (!result.ok)
                    return scope.Fail(result.error);
                replyConsumed = true;
                lastMessageId = result.messageId;
                if (result.fallback) usedFallback = true;
                if (result.replyFallback) usedReplyFallback = true;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "LegacyHtml fallback failed for agent {Agent} chat {Chat} (failureType=html_to_plain) — falling back to PlainText",
                agentName, chatId);
            htmlFailed = true;
        }

        // ── PlainText last resort ────────────────────────────────────────────
        if (htmlFailed)
        {
            const int maxChunk = 4000;
            bool replyConsumed = false;
            for (int offset = 0; offset < text.Length; offset += maxChunk)
            {
                var slice = text.Substring(offset, Math.Min(maxChunk, text.Length - offset));
                var rp = !replyConsumed ? replyToMessageId : null;
                var result = await TrySendAsync(scope, chatId, slice, null, agentName, rp, ct);
                if (!result.ok)
                    return scope.Fail(result.error);
                replyConsumed = true;
                lastMessageId = result.messageId;
                if (result.fallback) usedFallback = true;
                if (result.replyFallback) usedReplyFallback = true;
            }
        }

        // Build response
        var resp = new System.Collections.Generic.Dictionary<string, object>
        {
            ["ok"] = true,
            ["message_id"] = lastMessageId,
            ["rich_fallback"] = richFallback,
        };
        if (usedFallback) resp["fallback"] = true;
        if (usedReplyFallback) resp["reply_fallback"] = true;
        return JsonSerializer.Serialize(resp);
    }

    private async Task<(bool ok, int messageId, string error, bool fallback, bool replyFallback, bool parseEntitiesError)> TrySendAsync(
        SendScope scope,
        long chatId,
        string text,
        ParseMode? parseMode,
        string agentName,
        int? replyToMessageId,
        CancellationToken ct)
    {
        ReplyParameters? replyParams = replyToMessageId.HasValue
            ? new ReplyParameters { MessageId = replyToMessageId.Value }
            : null;

        if (await scope.RefusedAsync(ct) is { } refused)
            return (false, 0, refused, false, false, false);

        try
        {
            var msg = await sender.SendTextAsync(scope.Call, chatId, text, parseMode, replyParams, ct);
            scope.Confirm(msg.Id);
            return (true, msg.Id, string.Empty, false, false, false);
        }
        catch (Exception ex) when (IsParseEntitiesError(ex) && scope.MayFallBackAfter(ex))
        {
            logger.LogWarning(ex, "Bot API parse-entities error for chat {ChatId}", chatId);
            return (false, 0, ex.Message, false, false, true);
        }
        catch (Exception ex) when (IsReplyNotFound(ex) && scope.MayFallBackAfter(ex))
        {
            logger.LogWarning("Reply target {ReplyId} not found in chat {ChatId} — sending as standalone",
                replyToMessageId, chatId);
            if (await scope.RefusedAsync(ct) is { } retryRefused)
                return (false, 0, retryRefused, false, true, false);
            try
            {
                var msg = await sender.SendTextAsync(scope.Call, chatId, text, parseMode, replyParameters: null, ct);
                scope.Confirm(msg.Id);
                return (true, msg.Id, string.Empty, false, true, false);
            }
            catch (Exception fbEx)
            {
                logger.LogError(fbEx, "Standalone fallback also failed for chat {ChatId}", chatId);
                return (false, 0, fbEx.Message, false, true, false);
            }
        }
        catch (Exception ex) when (Is403(ex))
        {
            if (!scope.EnforceAttachmentAuth)
            {
                var fallback = factory.GetFallbackClient();
                if (fallback is not null && fallback != scope.Call.Client)
                {
                    logger.LogWarning(
                        "Bot for agent '{AgentName}' got 403 on chat {ChatId} — retrying with fallback bot",
                        agentName, chatId);
                    try
                    {
                        // Not recorded: the notifier bot is not in the agent's conversation (#394).
                        var msg = await sender.SendTextUnrecordedAsync(fallback, chatId, text, parseMode, ct);
                        return (true, msg.Id, string.Empty, true, false, false);
                    }
                    catch (Exception fbEx)
                    {
                        logger.LogError(fbEx, "Fallback bot also failed for chat {ChatId}", chatId);
                        return (false, 0, fbEx.Message, true, false, false);
                    }
                }
            }

            logger.LogError(ex, "Bot for agent '{AgentName}' got 403 on chat {ChatId}", agentName, chatId);
            return (false, 0, ex.Message, false, false, false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send message to chat {ChatId}", chatId);
            return (false, 0, ex.Message, false, false, false);
        }
    }

    private sealed class SendScope(
        ToolSendCall call, bool enforceAttachmentAuth, ITelegramToolAccess? access, string agent, long chatId)
    {
        private readonly List<int> _confirmed = [];

        public ToolSendCall Call => call;
        public bool EnforceAttachmentAuth => enforceAttachmentAuth;

        public async Task<string?> RefusedAsync(CancellationToken ct)
        {
            if (!enforceAttachmentAuth) return null;
            if (access is null) return AccessUnverified;
            return await access.CheckAsync(agent, chatId, ct) switch
            {
                TelegramToolAccessVerdict.Allowed => null,
                TelegramToolAccessVerdict.Denied => AccessDenied,
                _ => AccessUnverified,
            };
        }

        public void Confirm(int messageId) => _confirmed.Add(messageId);

        public bool MayFallBackAfter(Exception ex) => !enforceAttachmentAuth || ex is ApiRequestException;

        public string Fail(string error) => enforceAttachmentAuth && _confirmed.Count > 0
            ? JsonSerializer.Serialize(new { ok = false, error, confirmed_message_ids = _confirmed })
            : JsonSerializer.Serialize(new { ok = false, error });
    }

    private static bool Is403(Exception ex) =>
        ex.Message.Contains("403") ||
        ex.Message.Contains("Forbidden") ||
        ex.Message.Contains("bot was blocked") ||
        ex.Message.Contains("not a member");

    private static bool IsReplyNotFound(Exception ex) =>
        ex.Message.Contains("message to be replied not found") ||
        ex.Message.Contains("reply message not found");

    private static bool IsParseEntitiesError(Exception ex) =>
        ex.Message.Contains("can't parse entities") ||
        ex.Message.Contains("Bad Request: can't parse") ||
        ex.Message.Contains("parse_mode");

    private static List<string> SplitPlain(string text) =>
        TelegramFormatter.SplitPlain(text);

    /// <summary>
    /// Strips HTML tags from a chunk of formatter output, preserving link URLs as
    /// "label (url)" so context is not lost when falling back to plain text.
    /// Also unescapes HTML entities (&amp; &lt; &gt; &quot;).
    /// </summary>
    private static string StripHtmlTags(string html)
    {
        var sb = new System.Text.StringBuilder(html.Length);
        string? pendingHref = null;
        int i = 0;
        while (i < html.Length)
        {
            if (html[i] != '<') { sb.Append(html[i++]); continue; }

            int end = html.IndexOf('>', i + 1);
            if (end < 0) { sb.Append(html[i++]); continue; } // unclosed tag — treat < as literal

            string inner = html.Substring(i + 1, end - i - 1).Trim();
            i = end + 1;

            if (inner.StartsWith("a ", StringComparison.OrdinalIgnoreCase))
            {
                // Extract href="..." manually to avoid a Regex dependency
                int hrefIdx = inner.IndexOf("href=\"", StringComparison.OrdinalIgnoreCase);
                if (hrefIdx >= 0)
                {
                    int hrefStart = hrefIdx + 6;
                    int hrefEnd = inner.IndexOf('"', hrefStart);
                    if (hrefEnd > hrefStart)
                        pendingHref = inner.Substring(hrefStart, hrefEnd - hrefStart);
                }
            }
            else if (inner.Equals("/a", StringComparison.OrdinalIgnoreCase))
            {
                if (pendingHref != null)
                {
                    sb.Append(" (").Append(pendingHref).Append(')');
                    pendingHref = null;
                }
            }
            // All other tags: skip
        }

        return sb.ToString()
            .Replace("&amp;", "&")
            .Replace("&lt;", "<")
            .Replace("&gt;", ">")
            .Replace("&quot;", "\"");
    }
}
