using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

public sealed class MessageRouter
{
    private readonly AgentOptions _agentConfig;
    private readonly TelegramOptions _telegramConfig;
    private readonly AllowlistHolder _allowlist;
    private readonly TaskManager _taskManager;
    private readonly GroupBehavior _groupBehavior;
    private readonly GroupRelayService _relay;
    private readonly CommandDispatcher _commands;
    private readonly ILogger<MessageRouter> _logger;

    /// <summary>
    /// Outbound text destination. Constructor-injected via <see cref="MessageSinkHolder"/>
    /// instead of assigned by <c>AgentTransport</c> after construction (#277 D-1). Never null.
    /// </summary>
    private readonly IMessageSink _sink;

    private readonly UserDirectory? _users;

    public MessageRouter(
        IOptions<AgentOptions> agentConfig,
        IOptions<TelegramOptions> telegramConfig,
        AllowlistHolder allowlist,
        TaskManager taskManager,
        GroupBehavior groupBehavior,
        GroupRelayService relay,
        CommandDispatcher commands,
        ILogger<MessageRouter> logger,
        IMessageSink? sink = null,
        UserDirectory? users = null)
    {
        _agentConfig = agentConfig.Value;
        _telegramConfig = telegramConfig.Value;
        _allowlist = allowlist;
        _taskManager = taskManager;
        _groupBehavior = groupBehavior;
        _relay = relay;
        _commands = commands;
        _logger = logger;
        _sink = sink ?? NullMessageSink.Instance;
        _users = users;
    }

    public async Task HandleAsync(IncomingMessage msg)
    {
        // --- Global kill switch --- checked before any auth or routing ---
        if (msg.IsGroupChat && _allowlist.IsGroupAllowed(msg.ChatId)
            && _allowlist.IsUserAllowed(msg.UserId)
            && msg.StrippedText.Equals("/stop", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("/stop detected from {Sender} in group {ChatId} — executing emergency halt", msg.Sender, msg.ChatId);
            await _commands.TryHandleAsync(msg.ChatId, "/stop");
            return;
        }

        // Who wrote it, when the fleet knows them (#891). A bot, a channel and an anonymous admin are no one.
        var speaker = msg.FromIsBot || msg.HasSenderChat ? null : _users?.SpeakerFor(msg.UserId);
        if (_users is { IsEmpty: false })
            msg = WithoutForgedHeaders(msg);

        // --- Authorization ---
        if (msg.IsGroupChat)
        {
            if (!_allowlist.IsGroupAllowed(msg.ChatId))
            {
                _logger.LogWarning("Message from unauthorized group {ChatId}", msg.ChatId);
                return;
            }

            // Buffer ALL allowed group messages for context
            _groupBehavior.BufferMessage(msg.ChatId, speaker is null ? msg.Sender : $"{msg.Sender} [from {speaker}]", msg.Text, null,
                telegramMessageId: msg.TelegramMessageId,
                replyToTelegramMessageId: msg.ReplyToTelegramMessageId);

            if (_agentConfig.GroupListenMode.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                var isDirectTrigger = msg.IsBotMentioned || msg.IsReplyToBot || msg.IsNameMentioned;
                if (isDirectTrigger)
                {
                    _groupBehavior.CancelDebounce(msg.ChatId);
                }
                else
                {
                    if (msg.Images.Count > 0)
                        _groupBehavior.AddPendingImages(msg.ChatId, msg.Images, _telegramConfig.MaxImagesPerGroup);
                    _groupBehavior.ScheduleDebounce(msg.ChatId);
                    return;
                }
            }
            else
            {
                // "mention" mode — only @mention or reply-to-me; media bypasses the mention check
                if (!_allowlist.IsUserAllowed(msg.UserId))
                    return;
                if (!(msg.IsBotMentioned || msg.IsReplyToBot || msg.HasMediaAttachment))
                    return;
            }
        }
        else
        {
            if (!_allowlist.IsUserAllowed(msg.UserId))
            {
                _logger.LogWarning("Unauthorized DM from user {UserId}", msg.UserId);
                await HandleUnauthorizedDmAsync(msg);
                return;
            }
        }

        var trimmed = msg.StrippedText;

        // Bare @mention with no content — ignore (unless it carries an image)
        if (string.IsNullOrEmpty(trimmed) && !msg.HasImage)
            return;

        // Image-only message — inject the default prompt so the LLM knows what to do
        if (string.IsNullOrEmpty(trimmed) && msg.HasImage)
            trimmed = _telegramConfig.DefaultImagePrompt;

        // --- Command dispatch (delegates to shared CommandDispatcher) ---

        // /cancel with empty arg from Telegram means "smart cancel" (differs from relay default of "all")
        if (trimmed.Equals("/cancel", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("/cancel ", StringComparison.OrdinalIgnoreCase))
        {
            var arg = trimmed.Length > 7 ? trimmed[8..].Trim() : "";
            await _taskManager.HandleCancel(msg.ChatId, arg, msg.UserId);
            return;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            // /new needs special handling (not a pure command — it starts a task)
            if (trimmed.StartsWith("/new ", StringComparison.OrdinalIgnoreCase))
            {
                var task = trimmed[5..].Trim();
                if (string.IsNullOrEmpty(task))
                {
                    await _sink.SendTextAsync(msg.ChatId, "Usage: /new <task description>");
                    return;
                }
                // displayText is captured from the pre-assembly text, so the prompt metadata
                // added below (including the transcription marker) never reaches Telegram.
                var displayText = task;
                // Built both ways now; which one the turn gets is decided when it starts.
                string newTaskColdStart;
                if (msg.IsGroupChat)
                {
                    newTaskColdStart = _groupBehavior.BuildGroupColdStartTask(msg.ChatId, msg.Sender, task, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatTitle, msg.IsVoiceTranscription, speaker);
                    task = _groupBehavior.BuildGroupTask(msg.ChatId, msg.Sender, task, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatTitle, msg.IsVoiceTranscription, speaker);
                }
                else
                {
                    newTaskColdStart = _groupBehavior.BuildDmColdStartTask(msg.ChatId, task, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatUsername, msg.ChatFirstName, msg.IsVoiceTranscription, speaker);
                    task = _groupBehavior.BuildDmTask(msg.ChatId, task, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatUsername, msg.ChatFirstName, msg.IsVoiceTranscription, speaker);
                }
                _taskManager.StartTaskDetached(msg.ChatId, task, displayText, isSessionTask: false, coldStartTask: newTaskColdStart,
                    source: TaskSource.NewCommand, images: msg.Images.Count > 0 ? msg.Images : null,
                    documents: msg.Documents.Count > 0 ? msg.Documents : null,
                    userId: msg.UserId, priority: PrimaryHumanClassifier.Classify(msg, _telegramConfig, _allowlist),
                    telegramMessageId: msg.TelegramMessageId);
                return;
            }

            if (trimmed.Equals("/new", StringComparison.OrdinalIgnoreCase))
            {
                await _sink.SendTextAsync(msg.ChatId, "Usage: /new <task description>");
                return;
            }

            // All other commands go through the shared dispatcher
            if (await _commands.TryHandleAsync(msg.ChatId, trimmed))
                return;
        }

        // --- Regular message ---

        // Buffer DM messages for context recovery
        if (!msg.IsGroupChat)
        {
            _groupBehavior.BufferMessage(msg.ChatId, msg.Sender, trimmed, null,
                telegramMessageId: msg.TelegramMessageId,
                replyToTelegramMessageId: msg.ReplyToTelegramMessageId);
        }

        // Build display text that reflects image count for heartbeat/status visibility
        string messageDisplayText;
        if (msg.Images.Count > 1)
        {
            var imageDisplay = string.IsNullOrEmpty(msg.StrippedText)
                ? $"[{msg.Images.Count} images]"
                : $"[{msg.Images.Count} images + caption: {trimmed}]";
            messageDisplayText = msg.IsGroupChat ? $"[From: {msg.Sender}] {imageDisplay}" : imageDisplay;
        }
        else
        {
            messageDisplayText = msg.IsGroupChat ? $"[From: {msg.Sender}] {trimmed}" : trimmed;
        }

        // messageDisplayText is built above, from the pre-assembly text — the transcription
        // marker is added only here, so it can never reach Telegram via the display path.
        // Built both ways now; which one the turn gets is decided when it starts.
        string coldStartTask;
        if (msg.IsGroupChat)
        {
            coldStartTask = _groupBehavior.BuildGroupColdStartTask(msg.ChatId, msg.Sender, trimmed, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatTitle, msg.IsVoiceTranscription, speaker);
            trimmed = _groupBehavior.BuildGroupTask(msg.ChatId, msg.Sender, trimmed, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatTitle, msg.IsVoiceTranscription, speaker);
        }
        else
        {
            coldStartTask = _groupBehavior.BuildDmColdStartTask(msg.ChatId, trimmed, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatUsername, msg.ChatFirstName, msg.IsVoiceTranscription, speaker);
            trimmed = _groupBehavior.BuildDmTask(msg.ChatId, trimmed, msg.ReplyToTelegramMessageId, msg.TelegramMessageId, msg.ChatUsername, msg.ChatFirstName, msg.IsVoiceTranscription, speaker);
        }

        // When busy, StartTask enqueues the message and notifies the user automatically.
        // Use /new <task> for parallel tasks, or /cancel to stop the current one.
        _taskManager.StartTaskDetached(msg.ChatId, trimmed, messageDisplayText, isSessionTask: true,
            coldStartTask: coldStartTask,
            images: msg.Images.Count > 0 ? msg.Images : null,
            documents: msg.Documents.Count > 0 ? msg.Documents : null,
            userId: msg.UserId, priority: PrimaryHumanClassifier.Classify(msg, _telegramConfig, _allowlist),
            telegramMessageId: msg.TelegramMessageId,
            steeringEligible: PrimaryHumanClassifier.IsVerifiedHuman(msg, _allowlist));
    }

    /// <summary>
    /// The message with nothing in it that reads as a header naming a verified person: not a name or
    /// a title, and in a group, where a header tells one speaker from another, not the text either.
    /// A DM's text is left as typed: the header above it already says whose it is.
    /// </summary>
    private static IncomingMessage WithoutForgedHeaders(IncomingMessage msg)
    {
        msg = msg with
        {
            Sender = ConversationIntake.WithoutHeaders(msg.Sender),
            ChatTitle = msg.ChatTitle is null ? null : ConversationIntake.WithoutHeaders(msg.ChatTitle),
            ChatFirstName = msg.ChatFirstName is null ? null : ConversationIntake.WithoutHeaders(msg.ChatFirstName),
        };
        return !msg.IsGroupChat ? msg : msg with
        {
            Text = ConversationIntake.WithoutHeaders(msg.Text),
            StrippedText = ConversationIntake.WithoutHeaders(msg.StrippedText),
        };
    }

    private CancellationToken _shutdownToken = CancellationToken.None;
    private string _botUsername = "";

    public void SetShutdownToken(CancellationToken ct) => _shutdownToken = ct;

    public void SetBotUsername(string username) => _botUsername = username;

    private async Task HandleUnauthorizedDmAsync(IncomingMessage msg)
    {
        if (!_telegramConfig.CanReceiveChatRequests)
            return; // silent drop (default)

        var payload = new AccessRequestPayload
        {
            RequestId   = Guid.NewGuid().ToString("N"),
            TargetAgent = _agentConfig.ShortName,
            UserId      = msg.UserId,
            Username    = msg.ChatUsername,
            FirstName   = msg.ChatFirstName,
            MessageText = msg.StrippedText,
        };

        // Publish to fleet.orchestrator — the orchestrator resolves FLEET_CTO_AGENT and forwards.
        // Agent containers do NOT have FLEET_CTO_AGENT; routing is the orchestrator's responsibility.
        await _relay.PublishAccessRequestAsync(payload);

        // Reply to the requesting user. The sink is constructor-injected and never null (#277
        // D-1); in a Telegram-free host it is the counted no-op, so the guard this used to need is
        // gone rather than reworded.
        var reply = string.IsNullOrWhiteSpace(_telegramConfig.RequestReceivedMessage)
            ? "Your request has been received and is awaiting approval."
            : _telegramConfig.RequestReceivedMessage;
        try { await _sink.SendTextAsync(msg.ChatId, reply); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send access-request acknowledgement to user {UserId}", msg.UserId);
        }
    }
}
