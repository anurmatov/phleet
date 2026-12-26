using System.Text.Json;
using System.Threading.Channels;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Contracts;
using Fleet.Protocol;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// <c>Activity:Enabled</c>: the orchestrator sets <c>Activity__Enabled=true</c> on every agent it
/// provisions. Off, which is the default, nothing is built or published: an orchestrator from before
/// the activity feed would read the events as heartbeats.
/// </summary>
public sealed class AgentActivityOptions
{
    public const string Section = "Activity";
    public bool Enabled { get; set; }
}

/// <summary>The one workflow run a bridge directive belongs to.</summary>
public sealed record WorkflowRunIdentity(string Namespace, string WorkflowId, string RunId);

/// <summary>
/// Turns this agent's turns into <see cref="AgentActivityEvent"/>s and queues them for
/// <see cref="OrchestratorHeartbeatService"/>, which publishes them on a channel of its own (#876).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TaskManager"/> tells it when a turn starts and hands it every conversation event; an
/// agent runs one turn at a time, so there is at most one open card. An event of any other turn, and
/// everything after the card's ending, is ignored.
/// </para>
/// <para>
/// Best effort: a full queue drops events and counts them, steps before starts and endings. Nothing
/// here may throw into a turn, and no title or text is ever logged.
/// </para>
/// </remarks>
public sealed class ActivityReporter
{
    public const int QueueCapacity = 256;

    /// <summary>Steps are refused past this depth, so a start or an ending still finds room.</summary>
    public const int StepCapacity = 200;

    internal const string ResumedNotice = "The agent's provider stopped; the turn was resumed.";

    private sealed class OpenCard(AgentActivityEvent card, string turnId)
    {
        /// <summary>What every event of the card repeats. Its <c>Seq</c> is the next one to give out.</summary>
        public AgentActivityEvent Card = card;

        /// <summary>The id the running turn's events carry. A resume changes it; the card id stays.</summary>
        public string TurnId = turnId;

        /// <summary>The reason in the answer's <c>[TASK_FAILED: …]</c> marker, null without one.</summary>
        public string? FailureReason;

        public bool IsChat => Card.Origin == AgentActivityOrigin.Chat;

        /// <summary>First-party chat and Telegram turns omit prompt, narration, notice and reply text (#904).</summary>
        public bool IsPrivateChat => Card.Origin is AgentActivityOrigin.Chat or AgentActivityOrigin.Telegram;
    }

    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly Lock _lock = new();
    private readonly string _agent;
    private readonly string? _attachmentDir;
    private readonly ILogger<ActivityReporter> _logger;
    private readonly TimeProvider _time;
    private OpenCard? _open;
    private long _dropped;

    public ActivityReporter(
        IOptions<AgentActivityOptions> activity, IOptions<AgentOptions> agent, IOptions<TelegramOptions> telegram,
        ILogger<ActivityReporter> logger, TimeProvider? time = null)
    {
        Enabled = activity.Value.Enabled;
        // Exactly the heartbeat's AgentName, so an event and a heartbeat name the same agent.
        _agent = agent.Value.ShortName.ToLowerInvariant();
        _attachmentDir = telegram.Value.AttachmentDir;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public bool Enabled { get; }

    /// <summary>What <see cref="OrchestratorHeartbeatService"/> publishes, already serialized.</summary>
    public ChannelReader<byte[]> Rows => _queue.Reader;

    /// <summary>Events dropped so far: oversized, queue full, or failed to publish.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Opens a card for a turn that has just been registered, or for a merged continuation.</summary>
    public void Start(ConversationIdentity identity, TaskSource source, string task, string displayText,
        string? relaySender, WorkflowRunIdentity? run = null) => Guarded(() =>
    {
        if (identity.TurnId is not { Length: > 0 } turnId) return;

        var origin = OriginOf(identity, source, relaySender);
        var relayed = origin is AgentActivityOrigin.Workflow or AgentActivityOrigin.Relay;
        var request = relayed ? PromptAssembler.RelayRequestOf(task) : null;
        var isPrivateChat = origin is AgentActivityOrigin.Chat or AgentActivityOrigin.Telegram;
        _open = new OpenCard(new AgentActivityEvent(_agent, turnId, 0, AgentActivityKind.Started, default,
            Origin: origin,
            Sender: origin switch
            {
                AgentActivityOrigin.Relay => relaySender,
                // In a room the principal is the room, and its author is who asked.
                AgentActivityOrigin.Chat => (identity.Author?.PrincipalId ?? identity.PrincipalId) is { Length: > 0 } user ? user : null,
                AgentActivityOrigin.Telegram => TelegramSenderOf(task),
                _ => null,
            },
            Title: isPrivateChat ? null : TitleOf(request ?? displayText),
            Namespace: run?.Namespace, WorkflowId: run?.WorkflowId, RunId: run?.RunId), turnId);
        Emit(AgentActivityKind.Started, request);
    });

    /// <summary>
    /// The running turn goes on under <paramref name="turnId"/> after its provider process exited: the
    /// same card, with a notice.
    /// </summary>
    public void Resume(string? turnId) => Guarded(() =>
    {
        if (_open is null || turnId is null) return;
        _open.TurnId = turnId;
        Emit(AgentActivityKind.Notice, ResumedNotice);
    });

    /// <summary>
    /// The open card's own answer, before any sanitizing: the only place where its
    /// <c>[TASK_FAILED: …]</c> marker can still be read. Not the relay's text, which joins the
    /// answers of every merged turn.
    /// </summary>
    public void ObserveAnswer(string answer) => Guarded(() =>
    {
        if (_open is not null && RelayCompletionPublisher.TryReadTaskFailed(answer, out var reason, out _))
            _open.FailureReason = reason;
    });

    /// <summary>Ends the open card for a turn that has nothing to say and publishes no ending itself.</summary>
    public void EndIdle() => Guarded(() => End(ActivityStatus.Idle, null));

    /// <summary>
    /// One tool-start progress event, carrying the raw tool arguments only inside the agent process
    /// so non-chat activity cards can show a bounded, secret-scrubbed preview (#893). Chat turns
    /// and private send/reaction tools emit only the tool name.
    /// </summary>
    public void ObserveToolProgress(ConversationIdentity? identity, TurnProgressPayload payload, string? toolArgs) => Guarded(() =>
    {
        if (_open is null || identity?.TurnId != _open.TurnId || payload.ToolName is not { Length: > 0 } tool) return;

        if (_open.IsChat)
        {
            Emit(AgentActivityKind.Tool, tool);
            return;
        }

        var (preview, truncated) = ActivityToolPreview.Format(tool, toolArgs, _attachmentDir);
        Emit(AgentActivityKind.Tool, preview, truncated);
    });

    /// <summary>One conversation event, as the turn publishes it.</summary>
    public void Observe(string kind, ConversationIdentity? identity, object? payload) => Guarded(() =>
    {
        if (_open is null || identity?.TurnId != _open.TurnId) return;

        switch (payload)
        {
            case TurnProgressPayload { ToolName: { Length: > 0 } tool }:
                Emit(AgentActivityKind.Tool, tool);
                break;
            // Private chat (first-party chat and Telegram) narration, notices and answers stay out of Activity.
            case TurnMessagePayload message when !_open.IsPrivateChat:
                Emit(AgentActivityKind.Message, message.Text, message.Truncated);
                break;
            case TurnNoticePayload notice when !_open.IsPrivateChat:
                Emit(AgentActivityKind.Notice, notice.Text, notice.Truncated);
                break;
            case TurnFinalPayload final:
                End(final.Completion switch
                {
                    _ when _open.FailureReason is not null => ActivityStatus.Failed,
                    TurnCompletion.Completed => ActivityStatus.Done,
                    TurnCompletion.Idle => ActivityStatus.Idle,
                    _ => ActivityStatus.Failed,
                }, final.Text, final.Truncated);
                break;
            case TurnErrorPayload error:
                End(ActivityStatus.Failed, error.Message);
                break;
            case TurnCanceledPayload:
                End(ActivityStatus.Canceled, null);
                break;
            case TurnOutcomeUnknownPayload:
                End(ActivityStatus.Unknown, null);
                break;
        }
    });

    private static string OriginOf(ConversationIdentity identity, TaskSource source, string? relaySender) =>
        identity.ChannelId == ConversationSouthAdapter.ClientChannel ? AgentActivityOrigin.Chat
        : source switch
        {
            TaskSource.Relay when relaySender == RelaySender.TemporalBridge => AgentActivityOrigin.Workflow,
            TaskSource.Relay => AgentActivityOrigin.Relay,
            TaskSource.Bridge => AgentActivityOrigin.Consultation,
            TaskSource.CheckIn or TaskSource.DebouncedGroupBatch => AgentActivityOrigin.CheckIn,
            _ => AgentActivityOrigin.Telegram,
        };

    /// <summary>The first line that says something: the bridge's own tag line does not.</summary>
    private string? TitleOf(string text)
    {
        var line = ProtocolSanitizer.Sanitize(text, _attachmentDir)
            .Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0 && !l.StartsWith("[fleet-wf:", StringComparison.Ordinal));
        if (line is null) return null;
        return line.Length <= AgentActivityEvent.MaxTitleChars
            ? line
            : line[..TextTruncation.SafeCutIndex(line, AgentActivityEvent.MaxTitleChars)];
    }

    private void End(string status, string? text, bool? truncated = null)
    {
        if (_open is not { } open) return;
        if (open.FailureReason is { } reason) text = $"Task failed: {reason}\n{text}";
        Emit(AgentActivityKind.Ended, open.IsPrivateChat ? null : text, truncated, status);
        _open = null;
    }

    /// <summary>
    /// Extracts a short, non-sensitive display label (linked user display name, @handle, DM name,
    /// or group sender/title) from the fleet-stamped prompt header lines above a Telegram message.
    /// Never reads message body text and falls back to null when unavailable.
    /// </summary>
    internal static string? TelegramSenderOf(string task)
    {
        if (string.IsNullOrEmpty(task)) return null;

        string? groupTitle = null;
        var inGroupHeader = false;
        var inHistory = false;
        var lineCount = 0;

        foreach (var raw in task.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] != '[') break;
            if (++lineCount > 8) break;

            if (!inGroupHeader)
            {
                if (line == "[Recent group conversation]")
                {
                    inHistory = true;
                    continue;
                }

                if (line.StartsWith("[channel: dm ", StringComparison.Ordinal))
                {
                    if (ExtractQuotedField(line, "name=\"") is { Length: > 0 } dmName)
                        return CleanSenderLabel(dmName);
                    if (ExtractTokenField(line, "user=") is { Length: > 0 } dmUser)
                        return CleanSenderLabel(dmUser);
                    // Stop at the stamped DM header: never inspect any line of the message body.
                    return null;
                }

                if (line.StartsWith("[channel: group ", StringComparison.Ordinal))
                {
                    inGroupHeader = true;
                    if (ExtractQuotedField(line, "name=\"") is { Length: > 0 } displayName)
                        return CleanSenderLabel(displayName);
                    if (ExtractTokenField(line, "user=") is { Length: > 0 } user)
                        return CleanSenderLabel(user);
                    if (ExtractQuotedField(line, "title=\"") is { Length: > 0 } title)
                        groupTitle = title;
                    if (inHistory) break;
                    continue;
                }

                continue;
            }

            if (line == PromptAssembler.VoiceTranscriptionMarker) continue;

            if (line.StartsWith("[From: ", StringComparison.Ordinal))
            {
                var close = line.IndexOf(']', 7);
                if (close > 7 && CleanSenderLabel(line[7..close]) is { } from)
                    return from;
            }
            break;
        }

        return groupTitle is { Length: > 0 } ? CleanSenderLabel(groupTitle) : null;
    }

    private static string? ExtractQuotedField(string line, string marker)
    {
        var start = line.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0 || (start > 0 && line[start - 1] != ' ')) return null;
        start += marker.Length;
        var sb = new System.Text.StringBuilder();
        for (var i = start; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length)
            {
                sb.Append(line[++i]);
                continue;
            }
            if (line[i] == '"') return sb.ToString();
            sb.Append(line[i]);
        }
        return null;
    }

    private static string? ExtractTokenField(string line, string marker)
    {
        var start = line.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0 || (start > 0 && line[start - 1] != ' ')) return null;
        start += marker.Length;
        var end = start;
        while (end < line.Length && line[end] is not (' ' or ']')) end++;
        return end > start ? line[start..end] : null;
    }

    private static string? CleanSenderLabel(string raw)
    {
        var cleaned = ActivityToolPreview.ScrubSecrets(raw)
            .ReplaceLineEndings(" ")
            .Replace('\t', ' ')
            .Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length <= 64 ? cleaned : cleaned[..TextTruncation.SafeCutIndex(cleaned, 64)];
    }

    private void Emit(string kind, string? text, bool? truncated = null, string? status = null)
    {
        var open = _open!;
        var (bounded, cut) = ProtocolSanitizer.SanitizeAndBound(text, AgentActivityEvent.MaxTextChars, _attachmentDir);
        var row = open.Card with
        {
            Kind = kind, At = _time.GetUtcNow(), Status = status,
            Text = bounded.Length == 0 ? null : bounded,
            Truncated = cut || truncated == true ? true : null,
        };
        // Given out before queueing: a dropped event leaves a gap and never shifts the ones after it.
        open.Card = open.Card with { Seq = open.Card.Seq + 1 };

        var body = JsonSerializer.SerializeToUtf8Bytes(row);
        var isStep = kind is not (AgentActivityKind.Started or AgentActivityKind.Ended);
        if (body.Length > AgentActivityEvent.MaxBytes)
            RecordDrop("row_too_large");
        else if ((isStep && _queue.Reader.Count >= StepCapacity) || !_queue.Writer.TryWrite(body))
            RecordDrop("queue_full");
    }

    /// <summary>Counts one dropped event. Logs its reason, never what it said.</summary>
    internal void RecordDrop(string reason)
    {
        var dropped = Interlocked.Increment(ref _dropped);
        // The first, then every hundredth: a broker that is down drops one per step.
        if (dropped % 100 == 1)
            _logger.LogWarning("Activity event dropped ({Reason}); {Dropped} dropped since start", reason, dropped);
    }

    private void Guarded(Action action)
    {
        if (!Enabled) return;
        try
        {
            lock (_lock) action();
        }
        catch (Exception ex)
        {
            RecordDrop(ex.GetType().Name);
        }
    }
}
