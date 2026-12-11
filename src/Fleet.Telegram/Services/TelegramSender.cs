using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Fleet.Shared.Journal;
using Telegram.Bot;
using Telegram.Bot.Args;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Fleet.Telegram.Services;

/// <summary>
/// The one place in <c>fleet-telegram</c> that calls a Bot API send method (#394). A message the
/// agent's own bot got accepted is recorded into the tool call's <see cref="ToolSendCall"/>, which
/// hands one receipt to <see cref="ToolSendReceiptPublisher"/> when the call ends.
/// </summary>
/// <remarks>
/// <para>
/// <c>ToolSendReceiptTests</c> scans <c>src/Fleet.Telegram</c> and fails on a Bot API send
/// (<c>SendMessage</c>, <c>SendRichMessage</c>, <c>SendPhoto</c>, …) anywhere outside this file, so
/// a new send tool cannot skip its receipt by calling the client directly.
/// </para>
/// <para>
/// Recording only observes. Each method makes exactly the request the tools made before it
/// existed, and nothing recorded here can fail or delay a send.
/// </para>
/// <para>
/// The media route's upload (#648, <see cref="SendMediaAsync"/>) goes through here as well and is
/// never recorded: it is not a tool call.
/// </para>
/// </remarks>
public sealed class TelegramSender(ToolSendReceiptPublisher publisher, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// Opens the receipt for one tool call and takes its <c>requestedAt</c>, so call it before the
    /// first Bot API call. Disposing the result ends the call and publishes the receipt.
    /// </summary>
    /// <param name="isAgentBot">
    /// From <see cref="BotClientFactory.GetClient(string?, out bool)"/>. False means the notifier
    /// fallback, which records nothing: that bot is not in the agent's conversation.
    /// </param>
    public ToolSendCall BeginCall(string tool, string? agentName, ITelegramBotClient client, bool isAgentBot) =>
        new(publisher, tool, agentName, client,
            recording: isAgentBot && publisher.Enabled && !string.IsNullOrWhiteSpace(agentName),
            requestedAt: _time.GetUtcNow());

    /// <summary><c>sendMessage</c> from the call's own bot. The accepted message is recorded.</summary>
    /// <remarks>
    /// <c>parseMode ?? default</c> is <see cref="ParseMode.None"/>, the extension's own default, so
    /// the request is the one the tools built with and without a parse mode.
    /// </remarks>
    public async Task<Message> SendTextAsync(
        ToolSendCall call, long chatId, string text, ParseMode? parseMode,
        ReplyParameters? replyParameters, CancellationToken ct)
    {
        var sent = await call.Client.SendMessage(chatId, text, parseMode: parseMode ?? default,
            replyParameters: replyParameters, cancellationToken: ct);
        call.Record(chatId, sent, text,
            parseMode == ParseMode.Html ? ToolSendTextFormats.Html : ToolSendTextFormats.Plain);
        return sent;
    }

    /// <summary>
    /// <c>sendRichMessage</c> from the call's own bot. Recorded as <c>rich</c> with
    /// <paramref name="markdown"/>, the source the blocks were rendered from, as the agent's own
    /// journal does.
    /// </summary>
    public async Task<Message> SendRichAsync(
        ToolSendCall call, long chatId, InputRichMessage richMessage, string markdown,
        ReplyParameters? replyParameters, CancellationToken ct)
    {
        var sent = await call.Client.SendRichMessage(chatId, richMessage,
            replyParameters: replyParameters, cancellationToken: ct);
        call.Record(chatId, sent, markdown, ToolSendTextFormats.Rich);
        return sent;
    }

    /// <summary>
    /// <c>sendMessage</c> from the notifier fallback bot, after the agent's bot was refused.
    /// <b>Never recorded</b>: the message lands in a conversation the agent's bot is not in.
    /// </summary>
    public Task<Message> SendTextUnrecordedAsync(
        ITelegramBotClient fallbackClient, long chatId, string text, ParseMode? parseMode, CancellationToken ct) =>
        fallbackClient.SendMessage(chatId, text, parseMode: parseMode ?? default, cancellationToken: ct);

    /// <summary>
    /// One <c>sendPhoto</c>, <c>sendVideo</c>, <c>sendAudio</c> or <c>sendDocument</c> upload for the
    /// media route (#648), from <paramref name="client"/>, the agent's own bot. <b>Never recorded</b>:
    /// no <see cref="ToolSendCall"/>, no receipt. The route is not a tool call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The request carries <c>chat_id</c>, the file part and an optional <c>caption</c>; no parse
    /// mode and no reply parameters.
    /// </para>
    /// <para>
    /// Exactly one HTTP request. The SDK client retries a 429 whose <c>retry_after</c> is within its
    /// <c>RetryThreshold</c> (default 60 s, <c>RetryCount</c> 3), and the shared clients keep that
    /// policy for text sends. This upload turns it off for itself only: the first non-200 answer to
    /// this request ends the call (<see cref="ApiRequestException"/> for a Bot API refusal,
    /// <see cref="RequestException"/> for anything unusable), and a second attempt at this request
    /// is refused before it is sent. Both handlers act on this request object alone and throw
    /// synchronously, because the SDK awaits only the last handler of a multicast event.
    /// </para>
    /// </remarks>
    /// <exception cref="ApiRequestException">Telegram refused the upload with an <c>error_code</c> of 400–599.</exception>
    /// <exception cref="RequestException">No usable answer; the upload may or may not have been delivered.</exception>
    public async Task<Message> SendMediaAsync(
        ITelegramBotClient client, long chatId, string kind, string fileName, string contentType,
        ReadOnlyMemory<byte> file, string? caption, CancellationToken ct)
    {
        var request = new MediaUploadRequest(kind, chatId, fileName, contentType, file, caption);
        var attempts = 0;

        ValueTask OneAttempt(ITelegramBotClient _, ApiRequestEventArgs args, CancellationToken __)
        {
            if (ReferenceEquals(args.Request, request) && Interlocked.Increment(ref attempts) > 1)
                throw new RequestException("media upload is never retried");
            return ValueTask.CompletedTask;
        }

        ValueTask FirstAnswerEnds(ITelegramBotClient _, ApiResponseEventArgs args, CancellationToken __)
        {
            if (ReferenceEquals(args.ApiRequestEventArgs.Request, request) && args.ResponseMessage.StatusCode != HttpStatusCode.OK)
                throw MediaRefusal(args.ResponseMessage);
            return ValueTask.CompletedTask;
        }

        client.OnMakingApiRequest += OneAttempt;
        client.OnApiResponseReceived += FirstAnswerEnds;
        try
        {
            return await client.SendRequest(request, ct);
        }
        finally
        {
            client.OnMakingApiRequest -= OneAttempt;
            client.OnApiResponseReceived -= FirstAnswerEnds;
        }
    }

    private const int MaxRefusalBytes = 64 * 1024;

    /// <summary>
    /// A non-200 answer to a media upload, read synchronously from the body the SDK's HttpClient has
    /// already buffered. A refusal is <c>{"ok":false,"error_code":400–599,…}</c> with no <c>result</c>,
    /// under that HTTP status (or a 2xx): the same rule the agent's direct upload applied.
    /// </summary>
    private static RequestException MediaRefusal(HttpResponseMessage response)
    {
        try
        {
            using var stream = response.Content.ReadAsStream();
            var buffer = new byte[MaxRefusalBytes + 1];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = stream.Read(buffer, length, buffer.Length - length)) > 0)
                length += read;

            if (length <= MaxRefusalBytes)
            {
                using var json = JsonDocument.Parse(buffer.AsMemory(0, length),
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False &&
                    !root.TryGetProperty("result", out _) &&
                    root.TryGetProperty("error_code", out var code) && code.ValueKind == JsonValueKind.Number &&
                    code.TryGetInt32(out var error) && error is >= 400 and <= 599 &&
                    (response.IsSuccessStatusCode || (int)response.StatusCode == error))
                {
                    var description = root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                        ? d.GetString() : null;
                    return new ApiRequestException(description ?? "Bot API refused the upload", error);
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException or NotSupportedException)
        {
            // Unreadable: not a refusal Telegram stated.
        }

        return new RequestException("unusable Bot API answer to a media upload", response.StatusCode);
    }

    /// <summary>The upload itself: <c>chat_id</c>, the file part under the method's field, and an optional caption.</summary>
    private sealed class MediaUploadRequest(
        string kind, long chatId, string fileName, string contentType, ReadOnlyMemory<byte> file, string? caption)
        : FileRequestBase<Message>(MethodOf(kind))
    {
        public override HttpContent ToHttpContent()
        {
            var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId.ToString(CultureInfo.InvariantCulture)), "chat_id");
            if (caption is not null) form.Add(new StringContent(caption), "caption");
            var part = new ReadOnlyMemoryContent(file);
            part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(part, kind, fileName);
            return form;
        }

        private static string MethodOf(string kind) => kind switch
        {
            "photo" => "sendPhoto",
            "video" => "sendVideo",
            "audio" => "sendAudio",
            "document" => "sendDocument",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }
}

/// <summary>
/// One tool call's accepted messages, in send order. Disposing it hands the receipt to the
/// publisher: once, only when at least one message was recorded, and without waiting on the broker.
/// </summary>
public sealed class ToolSendCall : IDisposable
{
    private readonly ToolSendReceiptPublisher _publisher;
    private readonly string _tool;
    private readonly string? _agent;
    private readonly List<ToolSendMessage> _messages = [];
    private ToolSendChat? _chat;
    private int _ended;

    internal ToolSendCall(
        ToolSendReceiptPublisher publisher, string tool, string? agent, ITelegramBotClient client,
        bool recording, DateTimeOffset requestedAt)
    {
        _publisher = publisher;
        _tool = tool;
        _agent = agent;
        Client = client;
        Recording = recording;
        RequestedAt = requestedAt;
    }

    /// <summary>The bot this call sends from.</summary>
    public ITelegramBotClient Client { get; }

    /// <summary>False for the notifier fallback or with receipts off: nothing is recorded.</summary>
    public bool Recording { get; }

    public DateTimeOffset RequestedAt { get; }

    internal void Record(long chatId, Message? sent, string? text, string textFormat)
    {
        if (!Recording || sent is null) return;

        try
        {
            _chat ??= new ToolSendChat(
                sent.Chat?.Id is { } id && id != 0 ? id : chatId,
                ChatTypeName(sent.Chat?.Type),
                sent.Chat?.Title);
            _messages.Add(new ToolSendMessage(sent.Id, sent.Date, sent.ReplyToMessage?.Id, text, textFormat));
        }
        catch (Exception)
        {
            // A receipt problem must not turn a delivered message into a failed send.
            _publisher.Dropped("record");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0 || _messages.Count == 0 || _chat is null) return;

        try
        {
            _publisher.Enqueue(new ToolSendReceipt
            {
                Agent = ToolSendReceipts.RoutingKey(_agent!),
                Tool = _tool,
                RequestedAt = RequestedAt.ToUniversalTime(),
                BotId = Client.BotId,
                Chat = _chat,
                Messages = _messages.ToArray(),
            });
        }
        catch (Exception)
        {
            _publisher.Dropped("record");
        }
    }

    /// <summary>The Bot API spelling, as the agent's own journal writes it.</summary>
    private static string? ChatTypeName(ChatType? type) => type switch
    {
        ChatType.Private => "private",
        ChatType.Group => "group",
        ChatType.Supergroup => "supergroup",
        ChatType.Channel => "channel",
        _ => null,
    };
}
