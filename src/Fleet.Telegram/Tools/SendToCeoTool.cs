using System.ComponentModel;
using System.Text.Json;
using Fleet.Telegram.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Fleet.Telegram.Tools;

[McpServerToolType]
public sealed class SendToCeoTool(
    BotClientFactory factory,
    IHttpContextAccessor httpContextAccessor,
    CeoConfigService ceoConfig,
    TelegramSender sender,
    ILogger<SendToCeoTool> logger,
    MinioFileFetcher? minio = null)
{
    public const string ToolName = "send_to_ceo";

    private readonly SendMessageTool _sendMessage = new(factory, httpContextAccessor, sender, logger, minio);

    [McpServerTool(Name = ToolName)]
    [Description("Send a direct message to the CEO. The CEO's chat ID and sending bot are resolved server-side — neither appears in agent context or logs. Supports a permissive Markdown-like subset (**bold**, `inline code`, fenced code blocks, [label](url) links) — automatically escaped and rendered as Telegram HTML. Returns {\"ok\":true,\"message_id\":N} on success, with optional flags: \"fallback\":true (notifier bot used), \"format_fallback\":true (formatting rejected by API, resent as plain text), \"rich_fallback\":true (sendRichMessage failed, fell back to LegacyHtml or PlainText).")]
    public Task<string> SendAsync(
        [Description("Message text. Supports **bold**, `inline code`, fenced code blocks, and [label](url) links.")] string text,
        [Description("Parse mode override. Omit or empty for auto-detect (converts recognized Markdown subset to HTML). \"PLAIN\" disables all formatting. Legacy values HTML/MARKDOWN/MARKDOWNV2 are accepted but treated as auto-detect.")] string parse_mode = "",
        CancellationToken ct = default)
    {
        var chatId = ceoConfig.ChatId;
        if (chatId == 0)
            return Task.FromResult(JsonSerializer.Serialize(new { ok = false, error = "CEO chat ID not configured" }));

        return _sendMessage.SendCoreAsync(ToolName, chatId, text, parse_mode, reply_to_message_id: null, file_url: null, file_type: null, ct);
    }
}
