using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// Single source of truth for building task prompts with context.
/// Replaces scattered context building in GroupBehavior (BuildGroupTask, BuildDmTask,
/// RunGroupCheckInAsync inline, OnRelayMessage inline).
///
/// <para>Recent chat history ("[Recent conversation]", "[Recent group conversation]") is put in
/// a prompt only for a provider that does not keep the conversation
/// (<see cref="IAgentExecutor.KeepsConversation"/> false), and for it only when its process is
/// not warm. A provider that keeps the conversation holds those messages in its session, in this
/// process and after a resume, so every prompt for it has the form a warm process gets. The
/// messages a check-in has not shown yet ("New messages since last check-in") are a different
/// thing, unread tracking, and go to every provider.</para>
/// </summary>
public sealed class PromptAssembler
{
    /// <summary>
    /// Prompt-internal marker for text produced by speech-to-text (issue #245).
    ///
    /// Emitted alongside the [telegram_message_id: N] and [channel: ...] metadata and,
    /// like them, never sent to Telegram. It exists because a transcript is otherwise
    /// indistinguishable from typed text, and an agent that cannot tell them apart will
    /// over-trust a name or a number that whisper rendered wrong.
    ///
    /// No confidence score: the transcription service does not return one, and inventing
    /// a number would be worse than saying nothing.
    /// </summary>
    public const string VoiceTranscriptionMarker =
        "[voice_transcription: whisper; may_contain_errors=true]";

    /// <summary>
    /// The line the first turn of a NEW provider session starts with, for a provider that keeps
    /// the conversation (<see cref="IAgentExecutor.KeepsConversation"/>). Such a provider gets no
    /// recent chat history in its prompts, so this is what tells the model that a request may refer
    /// to messages it cannot see, and where they are. A resumed session never gets it.
    ///
    /// The executor adds it, not this class: whether the session is new is only known once the
    /// provider process has started, which is after the prompt was built, and a resume that fails
    /// turns into a new session inside that same start. Fixed wording, no message content.
    /// </summary>
    public const string NewSessionLine =
        "[session: new; earlier messages are not in this session's context; "
        + "if a request refers to them, read them with the journal tools]";

    /// <summary><paramref name="task"/> with <see cref="NewSessionLine"/> above it.</summary>
    public static string WithNewSessionLine(string task) => $"{NewSessionLine}\n{task}";

    internal static string WithSkillsNotice(string task, string? notice) =>
        notice is null ? task : $"{notice}\n{task}";

    internal static string WithAvatarNotice(string task, string? notice) =>
        notice is null ? task : $"{notice}\n{task}";

    private readonly IAgentExecutor _executor;

    public PromptAssembler(IAgentExecutor executor)
    {
        _executor = executor;
    }

    /// <summary>The provider already has the conversation: no history block.</summary>
    private bool HasConversation => _executor.KeepsConversation || _executor.IsProcessWarm;

    /// <summary>
    /// Build a prompt for a direct message (DM) task.
    /// </summary>
    /// <param name="isVoiceTranscription">
    /// True when <paramref name="taskText"/> came from speech-to-text; adds
    /// <see cref="VoiceTranscriptionMarker"/> to the prompt metadata.
    /// </param>
    /// <param name="speaker">The sender as the fleet knows them; see <see cref="GroupChatBuffer.RenderHeader"/>.</param>
    public string ForDm(GroupChatBuffer buffer, string taskText,
        long? replyToTelegramMessageId = null, long telegramMessageId = 0,
        bool isVoiceTranscription = false, string? speaker = null) =>
        RenderDm(buffer, taskText, replyToTelegramMessageId, telegramMessageId, isVoiceTranscription, speaker,
            HasConversation);

    /// <summary>
    /// <see cref="ForDm"/> as a provider process that holds no conversation needs it: with the
    /// recent history above the message, whatever the process's state is right now. A message that
    /// may wait in the queue is given both, because the process can be restarted while it waits.
    /// For a provider that keeps the conversation a restart loses nothing, so this is
    /// <see cref="ForDm"/>.
    /// </summary>
    public string ForDmColdStart(GroupChatBuffer buffer, string taskText,
        long? replyToTelegramMessageId = null, long telegramMessageId = 0,
        bool isVoiceTranscription = false, string? speaker = null) =>
        RenderDm(buffer, taskText, replyToTelegramMessageId, telegramMessageId, isVoiceTranscription, speaker,
            processWarm: _executor.KeepsConversation);

    private static string RenderDm(GroupChatBuffer buffer, string taskText,
        long? replyToTelegramMessageId, long telegramMessageId, bool isVoiceTranscription, string? speaker, bool processWarm)
    {
        var channelAnchor = buffer.RenderHeader(speaker);
        var msgIdTag = telegramMessageId > 0 ? $"[telegram_message_id: {telegramMessageId}]" : "";
        var channelLine = channelAnchor is not null ? $"\n{channelAnchor}" : "";
        var voiceLine = isVoiceTranscription ? $"\n{VoiceTranscriptionMarker}" : "";
        var replyContext = replyToTelegramMessageId is > 0
            ? $"{(msgIdTag.Length > 0 ? " " : "")}[reply_to_message_id: {replyToTelegramMessageId}]"
            : "";

        if (processWarm)
        {
            var meta = string.Concat(msgIdTag, replyContext, channelLine, voiceLine);
            return meta.Length > 0 ? $"{meta}\n{taskText}" : taskText;
        }

        var context = buffer.FormatContext();
        var metaCold = string.Concat(msgIdTag, replyContext, channelLine, voiceLine);
        if (context.Length > 0)
        {
            var historySection = channelAnchor is not null ? $"{channelAnchor}\n{context}" : context;
            return $"[Recent conversation]\n{historySection}\n\n[New message]{metaCold}\n{taskText}";
        }

        return metaCold.Length > 0 ? $"[New message]{metaCold}\n{taskText}" : taskText;
    }

    /// <summary>
    /// Build a prompt for a group message task (mention, reply, or /new).
    /// For media groups, <paramref name="telegramMessageId"/> is the first photo's message ID.
    /// </summary>
    public string ForGroupMessage(GroupChatBuffer buffer, string sender, string taskText,
        long? replyToTelegramMessageId = null, long telegramMessageId = 0,
        bool isVoiceTranscription = false, string? speaker = null) =>
        RenderGroupMessage(buffer, sender, taskText, replyToTelegramMessageId, telegramMessageId,
            isVoiceTranscription, speaker, HasConversation);

    /// <summary><see cref="ForGroupMessage"/> for a cold provider process. See <see cref="ForDmColdStart"/>.</summary>
    public string ForGroupMessageColdStart(GroupChatBuffer buffer, string sender, string taskText,
        long? replyToTelegramMessageId = null, long telegramMessageId = 0,
        bool isVoiceTranscription = false, string? speaker = null) =>
        RenderGroupMessage(buffer, sender, taskText, replyToTelegramMessageId, telegramMessageId,
            isVoiceTranscription, speaker, processWarm: _executor.KeepsConversation);

    private static string RenderGroupMessage(GroupChatBuffer buffer, string sender, string taskText,
        long? replyToTelegramMessageId, long telegramMessageId, bool isVoiceTranscription, string? speaker, bool processWarm)
    {
        var channelAnchor = buffer.RenderHeader(speaker);
        var replyTag = replyToTelegramMessageId is > 0 ? $"[reply_to_message_id: {replyToTelegramMessageId}]" : "";
        var idTags = string.Join(" ", new[]
        {
            telegramMessageId > 0 ? $"[telegram_message_id: {telegramMessageId}]" : "", replyTag,
        }.Where(tag => tag.Length > 0));
        var msgIdLine = idTags.Length > 0 ? idTags + "\n" : "";
        var channelLine = channelAnchor is not null ? $"{channelAnchor}\n" : "";
        var voiceLine = isVoiceTranscription ? $"{VoiceTranscriptionMarker}\n" : "";
        var fromLine = $"[From: {sender}]";
        var header = $"{msgIdLine}{channelLine}{voiceLine}{fromLine}";

        if (processWarm)
            return $"[New message]\n{header} {taskText}";

        var context = buffer.FormatContext();

        var result = "";
        if (context.Length > 0)
        {
            // The history is everyone's, so its header names no one.
            var historySection = buffer.RenderHeader() is { } groupAnchor ? $"{groupAnchor}\n{context}" : context;
            result += $"[Recent group conversation]\n{historySection}\n\n";
        }

        result += $"[New message]\n{header} {taskText}";
        return result;
    }

    /// <summary>
    /// Build a prompt for a relay directive from another agent.
    /// </summary>
    public string ForRelayDirective(GroupChatBuffer buffer, string sender, string text)
    {
        return $"""
            [channel: relay]
            [Directive from {sender}]
            {text}
            """;
    }

    /// <summary>The directive's own text again, out of a prompt from <see cref="ForRelayDirective"/>.</summary>
    internal static string RelayRequestOf(string prompt)
    {
        var headerEnd = prompt.IndexOf('\n', prompt.IndexOf('\n') + 1);
        return prompt.StartsWith("[channel: relay]", StringComparison.Ordinal) && headerEnd > 0
            ? prompt[(headerEnd + 1)..]
            : prompt;
    }

    /// <summary>
    /// Build a prompt for a periodic check-in (debounce, proactive, supervision).
    /// When the buffer is sourced from a real group/DM, the channel anchor identifies it;
    /// falls back to <c>[channel: relay]</c> for headless/workflow buffers (ChatId == 0).
    /// </summary>
    public string ForCheckIn(GroupChatBuffer buffer, string label, string instruction) =>
        RenderCheckIn(buffer, label, instruction, HasConversation);

    /// <summary><see cref="ForCheckIn"/> for a cold provider process. See <see cref="ForDmColdStart"/>.</summary>
    public string ForCheckInColdStart(GroupChatBuffer buffer, string label, string instruction) =>
        RenderCheckIn(buffer, label, instruction, processWarm: _executor.KeepsConversation);

    private static string RenderCheckIn(GroupChatBuffer buffer, string label, string instruction, bool processWarm)
    {
        var channelAnchor = buffer.RenderHeader() ?? "[channel: relay]";
        var context = processWarm
            ? buffer.FormatNewMessages()
            : buffer.FormatContext();

        if (context.Length > 0)
        {
            var contextLabel = processWarm
                ? "New messages since last check-in"
                : "Recent group conversation";
            return $"""
                {channelAnchor}
                [{contextLabel}]
                {context}

                [{label}]
                {instruction}
                """;
        }

        return $"""
            {channelAnchor}
            [{label}]
            {instruction}
            """;
    }
}
