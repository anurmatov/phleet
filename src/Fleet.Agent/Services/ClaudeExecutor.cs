using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Prepare;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// Manages a persistent `claude -p` process with streaming I/O.
/// Messages are sent via stdin NDJSON; responses stream from stdout.
/// The process stays alive between tasks, avoiding session replay overhead.
/// The session outlives it: its id is kept in the session file (<see cref="ProviderSessionFile"/>),
/// and a later process, in this container or the next, resumes it while the instructions are the
/// same.
/// </summary>
public sealed class ClaudeExecutor : IAgentExecutor
{
    private readonly AgentOptions _config;
    private readonly ILogger<ClaudeExecutor> _logger;
    private readonly AgentHarness _harness;
    // #460 failure at start: set by a stdout reader when its own process's stdout ends on its own
    // before that process's system/init, read once by the next EnsureProcess. Never set by a kill
    // Fleet asked for: the kill cancels the reader first, and clears the flag when it stops a live
    // process. Whether init was seen is the reader's own local, one per process generation.
    private volatile bool _exitedBeforeInit;

    private Process? _process;
    private TextWriter? _stdin;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _stdinWriteLock = new(1, 1);
    private string? _lastSessionId;

    // #726: the latest rate_limit_event's snapshot. Claude Code sends one during turns; it is read
    // as it arrives, never fetched.
    private volatile ProviderQuota? _quota;

    // The session, all under the send lock. _session is the one this executor goes back to: set
    // when a process reports its session, dropped by /reset, /stop and a failed resume. A process
    // start resumes it, or the one the session file names, only for the same instructions.
    private readonly ProviderSessionFile _sessionFile;
    private HeldSession? _session;
    // SHA-256 of the instructions the current process was started with.
    private string _instructionsHash = "";
    // The id the current process was started with (--resume) until that process has reported its
    // session, which is what shows the resume worked. Null for a new session and afterwards.
    private string? _unconfirmedResumeId;
    private bool _resumeIsFromFile;
    // The current process has reported its session.
    private bool _sessionReported;
    // Why the last resume failed: the reason of the new session that follows it, then cleared.
    private string? _resumeFailure;
    // A new session has started and no turn has carried PromptAssembler.NewSessionLine yet.
    private bool _newSessionLinePending;
    private string? _sessionOrigin;

    private int _messageCount;
    private DateTimeOffset _lastActivity = DateTimeOffset.MinValue;
    private volatile bool _restartRequested;
    // The final-answer gate and its partner flag (#429). Both start closed: no turn is open until
    // the turn-start helper opens them immediately before the task write. They change together
    // through OpenTurnFlags/CloseTurnFlags; only the set rule and the reopen rule in
    // ParseAssistantEvent move the gate alone.
    private volatile bool _turnCommittedToFinalAnswer = true;
    // True once the turn's own result was handled, or whenever no turn is open. While it is
    // true a top-level tool call can never reopen the gate (#236, #370).
    private volatile bool _currentTurnResultSeen = true;
    private int _gateReopenCount;
    // Teardown detection for injections (#429 §5/§5b). The marker is a counter so an overlapping
    // kill (DisposeAsync is not under the send lock) cannot clear another kill's marker; only the
    // kill's own finally decrements it. The generation advances once per kill.
    private int _teardownsInProgress;
    private int _teardownGeneration;
    // Text extracted from a stale assistant event during DrainStaleTurnEvents so it
    // can be delivered out-of-band at the start of the next turn without going through
    // ParseAssistantEvent (which would set _turnCommittedToFinalAnswer prematurely).
    private string? _preservedDrainedAnswerText;
    // The same preserved text split at each stale result and tagged by provenance (#406).
    // Additive: _preservedDrainedAnswerText and the recovered_answer Summary are unchanged.
    private List<RecoveredSegment>? _preservedDrainedSegments;
    // Top-level assistant text is buffered until the matching terminal result event. The
    // result event is the only owner of AgentProgress.FinalResult, so TaskManager sees one
    // completion per logical turn even though Claude emits both assistant and result events.
    private string? _currentTurnAssistantText;
    // The latest top-level assistant text of the running turn that nothing has followed yet. A
    // tool call after it proves it was narration, and the tool-call event then carries it out as
    // AgentProgress.Narration; a result after it proves it was the answer, and it is dropped here
    // because the result owns the answer (#286).
    private string? _pendingNarration;
    private ExecutionStats? _previousCumulativeStats;

    // Usage feed: the result event's modelUsage/total_cost_usd are cumulative per process, so a new
    // process is a new generation and its first row is a reset (UsageReporter).
    private readonly UsageReporter? _usage;
    private long _processGeneration;

    // Continuous background stdout reader — feeds all NDJSON events into this channel.
    // Separating stdout reads from the turn read-loop prevents stale events (e.g. a
    // background subagent's task_notification + result that arrives after the main turn
    // completes) from corrupting the next turn's response stream.
    // This field is the CURRENT process generation's channel. Each generation's reader is handed
    // its own stdout and its own channel writer when it starts and never reads this field, so a
    // reader that outlives its process cannot write to, or complete, a later generation's channel.
    private Channel<ClaudeStreamEvent>? _eventChannel;
    private CancellationTokenSource? _readerCts;

    // Background subagent task tracking (task_started / task_progress / task_notification)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, BackgroundTaskInfo> _backgroundTasks = new();

    public string? LastSessionId => _lastSessionId;
    public DateTimeOffset LastActivity => _lastActivity;

    /// <summary>The session holds the conversation, in this process and across a resume.</summary>
    public bool KeepsConversation => true;

    public string? SessionOrigin => _sessionOrigin;

    /// <inheritdoc />
    public ProviderQuota? Quota => _quota;

    /// <summary>A session and the hash of the instructions it was started with.</summary>
    private sealed record HeldSession(string Id, string InstructionsHash);

    /// <summary>
    /// Returns a snapshot of currently active background (subagent) tasks.
    /// Entries are added on task_started and removed on task_notification (completed/failed/stopped).
    /// </summary>
    public IReadOnlyCollection<BackgroundTaskInfo> GetActiveBackgroundTasks() =>
        _backgroundTasks.Values.OrderBy(t => t.StartedAt).ToList();

    /// <summary>
    /// Request cancellation of a specific background subagent task by sending a TaskStop
    /// command to the Claude process via stdin.
    /// Returns false if the task ID is not in the active set.
    /// Uses a non-blocking try-acquire on the narrow stdin write lock so the cancel
    /// endpoint never waits behind a concurrent injection write. If the lock is held,
    /// the task_stop message falls back to the pre-existing direct write path.
    /// </summary>
    public async Task<bool> CancelBackgroundTaskAsync(string taskId, CancellationToken ct = default)
    {
        if (!_backgroundTasks.ContainsKey(taskId))
            return false;

        if (_process is null || _process.HasExited)
            return false;

        var message = System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "task_stop",
            task_id = taskId,
        });

        _logger.LogInformation("Sending task_stop for background task {TaskId}", taskId);

        if (await _stdinWriteLock.WaitAsync(TimeSpan.Zero))
        {
            try { await WriteStdinLineUnlockedAsync(message, ct); }
            finally { ReleaseStdinWriteLock(); }
        }
        else
        {
            // A cancel must never wait behind an ordinary user-message injection.
            // Preserve the pre-existing non-blocking bypass for this rare fixed-shape signal.
            await WriteStdinLineUnlockedAsync(message, ct);
        }

        return true;
    }

    /// <summary>
    /// True when the process is alive and has already processed at least one message,
    /// meaning Claude has the conversation context in memory and callers can skip
    /// re-sending group buffers and other redundant context.
    /// </summary>
    public bool IsProcessWarm => _process is not null && !_process.HasExited && _messageCount > 0;

    /// <summary>
    /// Returns true when <paramref name="doc"/> should be sent as a native
    /// <c>type: document</c> content block. Only PDFs are supported by the Anthropic API;
    /// any other MIME type (or null) must be handled as hint-only via Read/Bash.
    /// </summary>
    internal static bool ShouldEmitDocumentBlock(MessageDocument doc) =>
        doc.MimeType == "application/pdf" && doc.FilePath is not null;

    private readonly PromptBuilder _promptBuilder;

    // #660: where a copy of the workspace .mcp.json without the retired local-media server is
    // written when the workspace file still names it. Replaced at each start, removed on dispose.
    private readonly string _mcpConfigCopy = Path.Combine(Path.GetTempPath(), $"fleet-claude-mcp-{Guid.NewGuid():N}.json");

    public ClaudeExecutor(
        IOptions<AgentOptions> config, ILogger<ClaudeExecutor> logger, PromptBuilder promptBuilder,
        AgentHarness? harness = null, UsageReporter? usage = null)
    {
        _config = config.Value;
        _logger = logger;
        _promptBuilder = promptBuilder;
        _usage = usage;
        _harness = harness ?? new AgentHarness(_config, Environment.GetEnvironmentVariable, logger);
        _sessionFile = new ProviderSessionFile(
            _config.WorkDir, AgentProviders.Claude,
            ClaudeLocalModel.IsEnabled(_config.Provider, _config.AnthropicBaseUrl) ? "local" : ProviderSessionFile.Cloud,
            logger);
    }

    /// <summary>
    /// Starts the claude process, new or with --resume, and writes nothing to it (#851): a message
    /// would be a turn in the session, and would take the new-session line from the first real
    /// one. That first turn confirms a resume, as it does after any start.
    /// </summary>
    public async Task WarmupAsync(CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            EnsureProcess();
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Send a message to the persistent Claude process, streaming progress events.
    /// The process is started automatically if not running, or restarted with --resume if crashed.
    /// A resume that fails becomes a new session inside this same call (see <see cref="EnsureProcess"/>).
    /// </summary>
    public async IAsyncEnumerable<AgentProgress> ExecuteAsync(
        string task,
        IReadOnlyList<MessageImage>? images = null,
        IReadOnlyList<MessageDocument>? documents = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        _lastActivity = DateTimeOffset.UtcNow;
        await _sendLock.WaitAsync(ct);

        try
        {
            string? message = null;
            var messageHasNewSessionLine = false;

            var attempt = 0;
            UsageTurn? usageTurn = null;

            while (attempt < 2)
            {
                attempt++;
                EnsureProcess();

                // Built after the start, and again when a failed resume has turned this start into
                // a new session: only then is it known whether the first-turn line belongs here.
                if (message is null || _newSessionLinePending && !messageHasNewSessionLine)
                {
                    messageHasNewSessionLine = _newSessionLinePending;
                    message = await BuildUserMessageJsonAsync(
                        messageHasNewSessionLine ? PromptAssembler.WithNewSessionLine(task) : task, images, documents, ct);
                }

                // Discard any events buffered between the previous turn and now
                // (e.g. background subagent task_notification + stale result events).
                // System events were already processed inline by the background reader.
                DrainStaleTurnEvents();

                // If the drain extracted a stale assistant answer (the previous turn's
                // response that arrived after its read loop already exited), deliver it
                // out-of-band before sending the new message so the answer is not lost.
                if (_preservedDrainedAnswerText is string preserved)
                {
                    _preservedDrainedAnswerText = null;
                    var segments = _preservedDrainedSegments;
                    _preservedDrainedSegments = null;
                    _logger.LogInformation(
                        "Delivering {Length}-char preserved stale answer text out-of-band before new turn",
                        preserved.Length);
                    yield return new AgentProgress
                    {
                        IsSignificant = true,
                        Summary = preserved,
                        EventType = "recovered_answer",
                        RecoveredSegments = segments,
                    };
                }

                // Send message to stdin
                try
                {
                    var messageBytes = Encoding.UTF8.GetByteCount(message);
                    _logger.LogInformation("Sending message to claude ({Bytes} bytes, message #{Count})",
                        messageBytes, _messageCount + 1);
                    if (messageBytes > 10_000)
                        _logger.LogWarning("Large input detected ({Size} bytes, message #{Num})",
                            messageBytes, _messageCount + 1);
                    OpenTurnFlags();
                    _currentTurnAssistantText = null;
                    _pendingNarration = null;
                    usageTurn = _usage?.BeginTurn();
                    await WriteStdinLineAsync(message, ct);
                    // The session now holds the line, whatever becomes of this turn.
                    if (messageHasNewSessionLine)
                        _newSessionLinePending = false;
                }
                catch (IOException) when (attempt < 2 || ResumeIsUnconfirmed)
                {
                    if (await AbandonFailedResumeAsync("claude closed its input before reporting the session"))
                    {
                        attempt--;
                        continue;
                    }

                    _logger.LogWarning("Write to stdin failed (attempt {Attempt}), restarting process", attempt);
                    await KillProcessAsync();
                    continue;
                }

                // Read response events until "result" — events come from the background
                // reader via the channel rather than directly from stdout.
                var needsRetry = false;

                await foreach (var read in ReadTurnEventsAsync(
                    _eventChannel!.Reader, endQuietlyOnCancel: true, killOnCancel: true, ct))
                {
                    if (read.ProcessExited)
                    {
                        // A process started with --resume that ends before reporting its session
                        // did not load it. The session is given up and the same message goes to a
                        // new one; that start does not count as this turn's one restart.
                        if (await AbandonFailedResumeAsync("claude exited before reporting the session"))
                        {
                            attempt--;
                            needsRetry = true;
                            break;
                        }

                        // Process died mid-response
                        if (attempt < 2)
                        {
                            _logger.LogWarning("Process died mid-response (attempt {Attempt}), restarting with --resume", attempt);
                            await KillProcessAsync();
                            needsRetry = true;
                            break;
                        }

                        _logger.LogError("Process died after retry, giving up");
                        yield return new AgentProgress
                        {
                            IsSignificant = true,
                            Summary = "Claude process died unexpectedly",
                            EventType = "error",
                            IsProcessExit = true,
                        };
                        yield break;
                    }

                    var evt = read.Event!;
                    var isCurrentTurnResult = read.IsCurrentTurnResult;
                    var progress = read.Progress!;

                    if (evt.Type == "system" && evt.Subtype == "init")
                        OnSessionReported(evt.SessionId);

                    if (isCurrentTurnResult && ResumeIsUnconfirmed)
                    {
                        // An error in place of the init is how the CLI refuses a session it cannot
                        // load; it is not this turn's answer and is not passed on.
                        if (progress.IsErrorResult
                            && await AbandonFailedResumeAsync("claude answered with an error before reporting the session"))
                        {
                            attempt--;
                            needsRetry = true;
                            break;
                        }
                    }

                    // A turn that reached its own result ran in a session, init seen or not.
                    if (isCurrentTurnResult && !progress.IsErrorResult)
                        OnSessionReported(evt.SessionId ?? _lastSessionId);

                    // Detect max-turns exhaustion: NumTurns == MaxTurns means
                    // Claude used all allocated turns and may have stopped mid-task
                    if (isCurrentTurnResult && !progress.IsErrorResult && evt.NumTurns >= _config.MaxTurns)
                    {
                        progress = new AgentProgress
                        {
                            IsSignificant = progress.IsSignificant,
                            Summary = progress.Summary,
                            EventType = progress.EventType,
                            ToolName = progress.ToolName,
                            FinalResult = progress.FinalResult,
                            SessionId = progress.SessionId,
                            Stats = progress.Stats,
                            IsErrorResult = true,
                            IsProcessExit = progress.IsProcessExit,
                            StructuredOutput = progress.StructuredOutput,
                        };
                    }

                    if (isCurrentTurnResult && progress.IsErrorResult)
                    {
                        _logger.LogError("Claude result reported error: {Result}", progress.FinalResult ?? "(no message)");
                    }

                    yield return progress;

                    // "result" event means this response is complete — process stays alive
                    if (isCurrentTurnResult)
                    {
                        CompleteUsage(usageTurn, evt);
                        if (_restartRequested)
                        {
                            _restartRequested = false;
                            _logger.LogInformation("Performing deferred restart after task completion");
                            await KillProcessAsync();
                            _messageCount = 0;
                            _previousCumulativeStats = null;
                        }

                        _messageCount++;
                        if (BuildStatsProgress(evt) is { } stats)
                            yield return stats;
                        yield break;
                    }
                }

                if (!needsRetry) break;
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// How long, after a turn with an injection, to wait for Claude CLI to start another turn
    /// before concluding the injection was absorbed (#369). The next turn's <c>system/init</c>
    /// follows the previous <c>result</c> almost at once, so a short bound is enough; a later
    /// start is still recovered by <see cref="DrainStaleTurnEvents"/> on the next send.
    /// </summary>
    internal TimeSpan InjectedTurnStartWait { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Claude CLI folds a stdin message into the running turn only at its next step. A message
    /// that arrives while the model is already producing its final answer has no next step, so
    /// the CLI runs it as a new turn — <c>system/init</c>, then its own <c>result</c> — after
    /// <see cref="ExecuteAsync"/> has already returned on the first <c>result</c> (#369).
    /// This reads up to <paramref name="injectedMessages"/> such turns and yields each one's
    /// answer as soon as its <c>result</c> arrives.
    /// </summary>
    /// <remarks>
    /// Only a <c>system/init</c> starts a turn here: any other non-system event is left in the
    /// channel for <see cref="DrainStaleTurnEvents"/>, and the wait for an init is bounded by
    /// <see cref="InjectedTurnStartWait"/>. A started turn is read until its result or until the
    /// process exits (the channel completes), like a normal turn. Cancellation kills the process,
    /// as in <see cref="ExecuteAsync"/>, so a half-read turn cannot answer the next message.
    /// </remarks>
    public async IAsyncEnumerable<AgentProgress> ReadInjectedTurnAnswersAsync(
        int injectedMessages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (injectedMessages <= 0 || _eventChannel is null)
            yield break;

        await _sendLock.WaitAsync(ct);
        try
        {
            var reader = _eventChannel.Reader;
            var remaining = injectedMessages;
            while (remaining > 0)
            {
                if (!await WaitForTurnStartAsync(reader, ct))
                    yield break;

                _logger.LogInformation("Injected message started its own Claude turn; reading its answer");
                _currentTurnAssistantText = null;
                _pendingNarration = null;
                var usageTurn = _usage?.BeginTurn();

                await foreach (var read in ReadTurnEventsAsync(
                    reader, endQuietlyOnCancel: false, killOnCancel: true, ct))
                {
                    if (read.ProcessExited)
                        yield break;

                    var evt = read.Event!;
                    var progress = read.Progress!;
                    if (evt.Type != "result")
                        continue;
                    if (!read.IsCurrentTurnResult)
                        break; // e.g. a background task-notification turn: not an answer; wait for the next start

                    remaining--;
                    CompleteUsage(usageTurn, evt);
                    yield return new AgentProgress
                    {
                        IsSignificant = true,
                        Summary = progress.Summary,
                        EventType = "result",
                        FinalResult = progress.FinalResult,
                        SessionId = progress.SessionId,
                        IsErrorResult = progress.IsErrorResult,
                        Stats = ParseStats(evt),
                        McpImages = progress.McpImages,
                    };
                    break;
                }
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// One step of a turn read: the event, whether it is the current turn's own result, and its
    /// parsed progress. The default value means the channel completed.
    /// </summary>
    private readonly record struct TurnEvent(ClaudeStreamEvent? Event, bool IsCurrentTurnResult, AgentProgress? Progress)
    {
        /// <summary>The channel completed: the background reader exited, so the process is gone.</summary>
        public bool ProcessExited => Event is null;
    }

    /// <summary>
    /// The one read loop behind a task turn (<see cref="ExecuteAsync"/>), an injected turn
    /// (<see cref="ReadInjectedTurnAnswersAsync"/>) and a raw command (<see cref="SendCommandAsync"/>).
    /// Reads the next event from the channel, classifies and parses it, and hands it to the caller,
    /// which decides what to yield and when the turn is over (it stops by leaving its loop).
    /// </summary>
    /// <remarks>
    /// <para>System events were already processed for side effects (background task tracking) by the
    /// background reader; calling ParseProgress again is safe because all mutations are idempotent
    /// (ConcurrentDictionary set/remove). It is called here for every event, in the order
    /// classify-then-parse, to get the AgentProgress value and to move the final-answer gate.
    /// An assistant event that calls several tools is handed on as one step per call.</para>
    /// <para>A completed channel yields one <see cref="TurnEvent.ProcessExited"/> step and ends.</para>
    /// <para><paramref name="endQuietlyOnCancel"/>: a token already cancelled between two events ends
    /// the loop without reading and without throwing. Off, the read itself observes the token.</para>
    /// <para><paramref name="killOnCancel"/>: a read that is cancelled kills the process before the
    /// cancellation propagates, so it does not continue mid-response and a half-read turn cannot
    /// answer the next message.</para>
    /// </remarks>
    private async IAsyncEnumerable<TurnEvent> ReadTurnEventsAsync(
        ChannelReader<ClaudeStreamEvent> reader, bool endQuietlyOnCancel, bool killOnCancel,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var images = new TurnMcpImages(_logger);
        var reactions = new TurnReactions();
        var pendingMcpCalls = new HashSet<string>(StringComparer.Ordinal);
        while (!endQuietlyOnCancel || !ct.IsCancellationRequested)
        {
            ClaudeStreamEvent? evt;
            try
            {
                evt = await reader.ReadAsync(ct);
            }
            catch (OperationCanceledException)
            {
                if (killOnCancel)
                    await KillProcessAsync();
                throw;
            }
            catch (ChannelClosedException)
            {
                evt = null;
            }

            if (evt is null)
            {
                yield return default;
                yield break;
            }

            // One step per progress value: an assistant event with several tool_use blocks is
            // several tool calls, and each is handed on in order. Every other event is one step.
            if (evt.ParentToolUseId is null && IsCurrentOrigin(evt) && evt.Message?.Content is { } blocks)
            {
                foreach (var block in blocks)
                {
                    if (evt.Type == "assistant" && block.Type == "tool_use"
                        && block.Name?.StartsWith("mcp__", StringComparison.Ordinal) == true && block.Id is { } id)
                    {
                        pendingMcpCalls.Add(id);
                        if (block.Name == TurnReactions.Tool) reactions.Started(id);
                    }
                    else if (evt.Type == "user" && block.Type == "tool_result"
                        && block.ToolUseId is { } resultId && pendingMcpCalls.Remove(resultId)
                        && block.Content is { } content)
                    {
                        images.CaptureClaude(content);
                        reactions.Finished(resultId, JsonSerializer.SerializeToNode(content));
                    }
                }
            }

            var isCurrentTurnResult = IsCurrentTurnResult(evt);
            foreach (var progress in ParseAllProgress(evt))
            {
                if (isCurrentTurnResult && !progress.IsErrorResult)
                    progress.McpImages = images.Images;
                progress.Reacted = reactions.Reacted;
                yield return new TurnEvent(evt, isCurrentTurnResult, progress);
            }
        }
    }

    /// <summary>
    /// The usage row of a turn that reached its own result, errors included. A turn whose process died
    /// first has no result and gets no row.
    /// </summary>
    private void CompleteUsage(UsageTurn? turn, ClaudeStreamEvent result)
    {
        if (turn is null)
            return;
        try
        {
            _usage!.Complete(turn, ProviderUsageSnapshot.ForClaude(
                result.ExtensionData, result.NumTurns, result.SessionId ?? _lastSessionId, _config.Model, _processGeneration));
        }
        catch (Exception ex)
        {
            _usage!.RecordDrop(ex.GetType().Name);
        }
    }

    /// <summary>The per-turn stats of a result event as a progress value, or null when it carries none.</summary>
    private AgentProgress? BuildStatsProgress(ClaudeStreamEvent resultEvent) =>
        ParseStats(resultEvent) is { } stats
            ? new AgentProgress
            {
                IsSignificant = false,
                Summary = "Execution stats",
                EventType = "stats",
                Stats = stats,
            }
            : null;

    /// <summary>
    /// Waits, bounded by <see cref="InjectedTurnStartWait"/>, for the next turn's
    /// <c>system/init</c> and consumes it. Other system events are consumed (the background
    /// reader already processed them). Returns false on timeout, on a closed channel, or when
    /// the next event is anything else, which stays in the channel for the stale drain.
    /// </summary>
    private async Task<bool> WaitForTurnStartAsync(ChannelReader<ClaudeStreamEvent> reader, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(InjectedTurnStartWait);
        while (true)
        {
            try
            {
                if (!await reader.WaitToReadAsync(wait.Token))
                    return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }

            if (!reader.TryPeek(out var next))
                continue;
            if (next.Type != "system")
                return false;
            reader.TryRead(out _);
            if (next.Subtype == "init")
                return true;
        }
    }

    private const string FinalAnswerRefusal = "Claude has already begun emitting its final answer for this turn.";
    private const string ProcessNotRunningRefusal = "Claude process is not running.";

    /// <summary>
    /// Writes a message into the running turn, or refuses with a reason (#429 §5). Every field is
    /// read once per check phase and only the captured locals are used afterwards, the gate is
    /// re-read under the stdin lock before writing, and a kill that overtakes the write is detected
    /// by the teardown marker and generation, never by the gate or an assumed dead pipe.
    /// </summary>
    public async Task<MidTurnInjectionResult> TryInjectMessageAsync(
        string task,
        IReadOnlyList<MessageImage>? images = null,
        IReadOnlyList<MessageDocument>? documents = null,
        CancellationToken ct = default)
    {
        if (_turnCommittedToFinalAnswer)
            return RefuseInjection("gate_closed", FinalAnswerRefusal);

        if (!IsLive(_process, _stdin))
            return RefuseInjection("process_not_running", ProcessNotRunningRefusal);

        await InjectionCheckpointAsync("early_checks_passed");
        var message = await BuildUserMessageJsonAsync(task, images, documents, ct);

        var acquired = false;
        try
        {
            try
            {
                acquired = await _stdinWriteLock.WaitAsync(TimeSpan.FromSeconds(2), ct);
            }
            catch (ObjectDisposedException)
            {
                return RefuseInjection("process_not_running", ProcessNotRunningRefusal);
            }

            if (!acquired)
                return MidTurnInjectionResult.Failed("Timed out waiting to write to Claude stdin.");

            // Final text parsed while this call waited closes the turn: nothing may be written.
            if (_turnCommittedToFinalAnswer)
                return RefuseInjection("gate_closed_under_lock", FinalAnswerRefusal);

            // Checked before the generation is captured, so a kill that has already started
            // cannot hand this write its new generation.
            if (Volatile.Read(ref _teardownsInProgress) > 0)
                return RefuseInjection("teardown_in_progress", "Claude process is being stopped.");

            await InjectionCheckpointAsync("under_lock_gate_passed");

            var generation = Volatile.Read(ref _teardownGeneration);
            var process = _process;
            var stdin = _stdin;
            await InjectionCheckpointAsync("captured");

            if (!IsLive(process, stdin))
                return RefuseInjection("process_not_running", ProcessNotRunningRefusal);

            await InjectionCheckpointAsync("validated");

            try
            {
                await stdin!.WriteLineAsync(message.AsMemory(), ct);
                await stdin.FlushAsync();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return MidTurnInjectionResult.Failed(ex.Message);
            }

            // The gate is deliberately not re-read here: bytes written to a live process are
            // answered by the CLI, and a Failed would queue a second copy (#429 S18).
            if (Volatile.Read(ref _teardownsInProgress) > 0 ||
                Volatile.Read(ref _teardownGeneration) != generation)
            {
                _logger.LogInformation("Mid-turn injection failed: {Reason}", "teardown_during_write");
                return MidTurnInjectionResult.Failed("Claude process was stopped during the write.");
            }

            _lastActivity = DateTimeOffset.UtcNow;
            return MidTurnInjectionResult.Injected;
        }
        finally
        {
            if (acquired)
                ReleaseStdinWriteLock();
        }
    }

    private MidTurnInjectionResult RefuseInjection(string reason, string error)
    {
        _logger.LogInformation("Mid-turn injection refused: {Reason}", reason);
        return MidTurnInjectionResult.NoActiveTurn(error);
    }

    /// <summary>
    /// Validates captured locals only. A disposed or never-started <see cref="Process"/> throws
    /// from <see cref="Process.HasExited"/>; that means "not running", never an escaping exception.
    /// </summary>
    private static bool IsLive(Process? process, TextWriter? stdin)
    {
        if (process is null || stdin is null)
            return false;

        try
        {
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or NullReferenceException)
        {
            return false;
        }
    }

    private Task InjectionCheckpointAsync(string name) =>
        InjectionCheckpointForTests is { } checkpoint ? checkpoint(name) : Task.CompletedTask;

    /// <summary>
    /// The only release path for <see cref="_stdinWriteLock"/>. After a kill's lock bound expires,
    /// <see cref="DisposeAsync"/> can dispose the lock while an injection still holds it; the
    /// release must not then throw out of a <c>finally</c> and replace the caller's result.
    /// </summary>
    private void ReleaseStdinWriteLock()
    {
        try { _stdinWriteLock.Release(); }
        catch (ObjectDisposedException) { }
    }

    // The only opening site is the turn start, immediately before the task write (#429 §2).
    private void OpenTurnFlags()
    {
        _turnCommittedToFinalAnswer = false;
        _currentTurnResultSeen = false;
        _gateReopenCount = 0;
    }

    private void CloseTurnFlags()
    {
        _currentTurnResultSeen = true;
        _turnCommittedToFinalAnswer = true;
    }

    /// <summary>
    /// Stop the persistent process and forget the session (/reset and /stop): the session file is
    /// removed, so the next call to ExecuteAsync starts a new session, in this container or the next.
    /// </summary>
    public async Task StopProcessAsync()
    {
        await _sendLock.WaitAsync();
        try
        {
            await StopAsync();
            ForgetSession();
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Stops the process for a credential change. The session is kept, so the next process
    /// resumes it and the conversation goes on under the new credentials.
    /// </summary>
    public async Task<bool> TryStopProcessAsync()
    {
        if (!await _sendLock.WaitAsync(TimeSpan.Zero))
            return false;
        try
        {
            await StopAsync();
            return true;
        }
        finally { _sendLock.Release(); }
    }

    /// <summary>Kills the process. The session, in memory and in its file, is left alone. Send lock held.</summary>
    private async Task StopAsync()
    {
        await KillProcessAsync();
        _messageCount = 0;
        _previousCumulativeStats = null;
    }

    /// <summary>Drops the session in memory and removes its file. Send lock held.</summary>
    private void ForgetSession()
    {
        _lastSessionId = null;
        _session = null;
        _unconfirmedResumeId = null;
        _resumeFailure = null;
        _sessionOrigin = null;
        _sessionFile.Remove();
    }

    /// <summary>True while the current process was started with --resume and has not reported its session.</summary>
    private bool ResumeIsUnconfirmed => _unconfirmedResumeId is not null && !_sessionReported;

    /// <summary>
    /// The current process has told which session it runs: its <c>system/init</c>, or failing that
    /// its first turn's own result. For a process started with --resume this is the proof that the
    /// session was loaded. The session file is written when what it should say has changed, which
    /// is the first time a new session's id is known. Send lock held.
    /// </summary>
    private void OnSessionReported(string? sessionId)
    {
        // No hash means no start of this executor's own decided the session; there is nothing to
        // bind the id to, so nothing is recorded.
        if (string.IsNullOrEmpty(sessionId) || _instructionsHash.Length == 0)
            return;

        if (!_sessionReported)
        {
            _sessionReported = true;
            if (_unconfirmedResumeId is null)
            {
                _sessionOrigin = "new";
            }
            else if (_resumeIsFromFile)
            {
                _sessionOrigin = "resumed";
                _logger.LogInformation("Claude session resumed: {SessionId}", sessionId);
            }
            _unconfirmedResumeId = null;
        }

        if (_session is { } held && held.Id == sessionId && held.InstructionsHash == _instructionsHash)
            return;

        _session = new HeldSession(sessionId, _instructionsHash);
        _sessionFile.Save(sessionId, _instructionsHash);
    }

    /// <summary>
    /// Gives up a resume that did not work: the process is killed, the session is forgotten and its
    /// file removed, and the next start is a new session. Returns false, and does nothing, when the
    /// current process was not resuming or has already reported its session, so it can run at most
    /// once per resume and a new session is never abandoned by it. Send lock held.
    /// </summary>
    private async Task<bool> AbandonFailedResumeAsync(string why)
    {
        if (!ResumeIsUnconfirmed)
            return false;

        ForgetFailedResume(why);
        await KillProcessAsync();
        // The exit was the resume's, not the harnessExtra start failure (#460); and whatever id the
        // failed process printed is not a session to go back to.
        _exitedBeforeInit = false;
        _lastSessionId = null;
        return true;
    }

    /// <summary>The session a resume did not load is dropped, with its file; the next start is new. Send lock held.</summary>
    private void ForgetFailedResume(string why)
    {
        _unconfirmedResumeId = null;
        _session = null;
        _resumeFailure = why;
        _sessionFile.Remove();
    }

    public void RequestRestart()
    {
        _restartRequested = true;
        _logger.LogInformation("Process restart requested (deferred until current task completes)");
    }

    public async ValueTask DisposeAsync()
    {
        await KillProcessAsync();
        _sendLock.Dispose();
        _stdinWriteLock.Dispose();
        try { File.Delete(_mcpConfigCopy); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal async Task<string> BuildUserMessageJsonAsync(
        string task,
        IReadOnlyList<MessageImage>? images,
        IReadOnlyList<MessageDocument>? documents,
        CancellationToken ct)
    {
        var hasImages = images is { Count: > 0 };
        var hasDocuments = documents is { Count: > 0 };
        if (!hasImages && !hasDocuments)
        {
            return JsonSerializer.Serialize(new
            {
                type = "user",
                message = new { role = "user", content = task }
            });
        }

        var contentBlocks = new List<object>((images?.Count ?? 0) + (documents?.Count ?? 0) + 1);
        if (hasImages)
        {
            foreach (var img in images!)
            {
                var base64 = Convert.ToBase64String(img.Bytes);
                contentBlocks.Add(new { type = "image", source = new { type = "base64", media_type = img.MimeType, data = base64 } });
            }
        }

        if (hasDocuments)
        {
            foreach (var doc in documents!)
            {
                if (!ShouldEmitDocumentBlock(doc)) continue;
                byte[] pdfBytes;
                try { pdfBytes = await File.ReadAllBytesAsync(doc.FilePath!, ct); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to read document file {FilePath} for LLM block, skipping", doc.FilePath);
                    continue;
                }
                var base64 = Convert.ToBase64String(pdfBytes);
                contentBlocks.Add(new
                {
                    type = "document",
                    source = new { type = "base64", media_type = doc.MimeType, data = base64 }
                });
            }
        }

        contentBlocks.Add(new { type = "text", text = task });
        return JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = contentBlocks }
        });
    }

    private async Task WriteStdinLineAsync(string message, CancellationToken ct)
    {
        await _stdinWriteLock.WaitAsync(ct);
        try { await WriteStdinLineUnlockedAsync(message, ct); }
        finally { ReleaseStdinWriteLock(); }
    }

    private async Task WriteStdinLineUnlockedAsync(string message, CancellationToken ct)
    {
        if (_stdin is null)
            throw new InvalidOperationException("Claude stdin is not available.");

        await _stdin.WriteLineAsync(message.AsMemory(), ct);
        await _stdin.FlushAsync();
    }

    internal void SetStdinForTests(TextWriter writer) => _stdin = writer;

    internal Task WriteStdinLineForTestsAsync(string message, bool useLock, CancellationToken ct = default) =>
        useLock ? WriteStdinLineAsync(message, ct) : WriteStdinLineUnlockedAsync(message, ct);

    internal AgentProgress ParseProgressForTests(ClaudeStreamEvent evt) => ParseProgress(evt);

    internal IReadOnlyList<AgentProgress> ParseAllProgressForTests(ClaudeStreamEvent evt) => ParseAllProgress(evt);
    internal string BuildArgsForTests(string? resumeSessionId = null) =>
        BuildArgs(resumeSessionId, _promptBuilder.WriteSystemPromptFile());
    /// <summary>Starts the claude child. Replaced in tests by a stand-in process.</summary>
    internal Func<ProcessStartInfo, Process?> ProcessStarter { get; set; } = Process.Start;
    internal AgentHarness HarnessForTests => _harness;
    internal bool ExitedBeforeInitForTests => _exitedBeforeInit;
    internal void FallBackIfExitedBeforeInitForTests() => FallBackIfExitedBeforeInit();
    internal bool TurnCommittedToFinalAnswerForTests => _turnCommittedToFinalAnswer;
    internal bool CurrentTurnResultSeenForTests => _currentTurnResultSeen;
    internal int GateReopenCountForTests => _gateReopenCount;
    internal SemaphoreSlim StdinWriteLockForTests => _stdinWriteLock;
    internal int TeardownGenerationForTests => Volatile.Read(ref _teardownGeneration);
    internal int TeardownInProgressForTests => Volatile.Read(ref _teardownsInProgress);
    /// <summary>Calls the same opening helper as the turn start in <see cref="ExecuteAsync"/>.</summary>
    internal void OpenTurnForTests() => OpenTurnFlags();
    internal Task KillProcessForTestsAsync() => KillProcessAsync();
    /// <summary>Invoked by the kill after its closing helper, before the stdin lock wait.</summary>
    internal Action? KillCleanupStartingForTests { get; set; }
    /// <summary>Awaited by the kill after <see cref="KillCleanupStartingForTests"/>, before the lock wait.</summary>
    internal Func<Task>? KillBeforeLockWaitForTests { get; set; }
    /// <summary>Awaited after the kill's lock-timeout Warning, before the reader cancel.</summary>
    internal Func<Task>? KillProceedingWithoutLockForTests { get; set; }
    /// <summary>Awaited, with the checkpoint name, at the four §5 checkpoints of an injection.</summary>
    internal Func<string, Task>? InjectionCheckpointForTests { get; set; }
    internal void SetProcessForTests(Process? process) => _process = process;
    internal void SetEventChannelForTests(System.Threading.Channels.Channel<ClaudeStreamEvent> channel) => _eventChannel = channel;
    internal void DrainStaleTurnEventsForTests() => DrainStaleTurnEvents();
    internal string? PreservedDrainedAnswerTextForTests => _preservedDrainedAnswerText;
    internal IReadOnlyList<RecoveredSegment>? PreservedDrainedSegmentsForTests => _preservedDrainedSegments;

    /// <summary>
    /// Starts the background stdout reader over <paramref name="stdout"/>, as EnsureProcess does for
    /// a real process, feeding the channel set by <see cref="SetEventChannelForTests"/> (or a fresh
    /// one). Cancel <paramref name="ct"/> to cancel it.
    /// </summary>
    internal Task RunStdoutReaderForTests(StreamReader stdout, CancellationToken ct = default)
    {
        var channel = _eventChannel ??= Channel.CreateUnbounded<ClaudeStreamEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        _readerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _readerCts.Token;
        return Task.Run(() => ReadStdoutLoopAsync(stdout, channel.Writer, token), CancellationToken.None);
    }

    // --- Stdout channel helpers ---

    /// <summary>
    /// Drain any events buffered in <see cref="_eventChannel"/> that arrived between
    /// turns (e.g. background subagent task_notification + result events emitted after
    /// the main turn completed). System events were already processed inline by the
    /// background reader; stale "result" events emitted when a background subtask completes
    /// are discarded so they cannot terminate the next turn's read loop prematurely.
    /// Stale "assistant" events are handled specially: their text is extracted into
    /// <see cref="_preservedDrainedAnswerText"/> WITHOUT calling ParseAssistantEvent so
    /// that <see cref="_turnCommittedToFinalAnswer"/> is not set during the drain phase.
    /// Must be called while holding <see cref="_sendLock"/>.
    /// </summary>
    private void DrainStaleTurnEvents()
    {
        if (_eventChannel is null) return;
        var discardedByType = new Dictionary<string, int>();
        // Text since the last stale result: a segment ends at each result, tagged by its origin.
        string? open = null;
        void EndSegment(string origin)
        {
            if (open is null) return;
            (_preservedDrainedSegments ??= []).Add(new RecoveredSegment(open, origin));
            open = null;
        }
        while (_eventChannel.Reader.TryRead(out var stale))
        {
            if (stale.Type == "result")
                EndSegment(IsCurrentTurnResult(stale) ? RecoveredSegment.User : RecoveredSegment.Notification);
            if (stale.Type == "assistant")
            {
                // Extract text without going through ParseAssistantEvent so
                // _turnCommittedToFinalAnswer is not set during the drain phase.
                var blocks = stale.Message?.Content;
                if (blocks is not null)
                {
                    var text = string.Join("\n", blocks
                        .Where(b => b.Type == "text" && b.Text is not null)
                        .Select(b => b.Text!));
                    if (!string.IsNullOrEmpty(text))
                    {
                        // Concatenate in case multiple stale assistant events arrived.
                        _preservedDrainedAnswerText = _preservedDrainedAnswerText is null
                            ? text
                            : _preservedDrainedAnswerText + "\n" + text;
                        open = open is null ? text : open + "\n" + text;
                        _logger.LogInformation(
                            "Preserved {Length}-char stale assistant answer text for out-of-band delivery",
                            text.Length);
                    }
                }
            }
            else if (stale.Type != "system")
            {
                discardedByType[stale.Type] = discardedByType.GetValueOrDefault(stale.Type) + 1;
            }
            else if (stale.Subtype == "init")
            {
                // An init that arrived between turns still says which session the process runs.
                OnSessionReported(stale.SessionId);
            }
        }
        EndSegment(RecoveredSegment.Open);
        if (discardedByType.Count > 0)
        {
            var summary = string.Join(", ", discardedByType.Select(kv => $"{kv.Key}×{kv.Value}"));
            _logger.LogInformation(
                "Drained {Count} stale non-system non-assistant event(s) from stdout channel before new turn: {Types}",
                discardedByType.Values.Sum(), summary);
        }
    }

    /// <summary>
    /// Long-running background task for the lifetime of ONE claude process generation.
    /// Reads every NDJSON line from that process's <paramref name="stdout"/> and writes the parsed
    /// event to that generation's <paramref name="events"/>.  System events are also processed
    /// inline so <see cref="_backgroundTasks"/> stays accurate between turns (the heartbeat
    /// reads it independently of any active turn).
    /// When the process exits or the token is cancelled, the channel writer is
    /// completed so any blocked ReadAsync in ExecuteAsync/SendCommandAsync returns.
    /// </summary>
    /// <remarks>
    /// The stream and the writer are arguments, never re-read from fields. A kill does not wait
    /// for this task, and a process that died on its own is replaced without cancelling it, so it
    /// can still be running when the next process has started. It then reads only its own stream,
    /// completes only its own channel, and judges "exited before init" by its own process's init.
    /// </remarks>
    private async Task ReadStdoutLoopAsync(
        StreamReader stdout, ChannelWriter<ClaudeStreamEvent> events, CancellationToken ct)
    {
        var initSeen = false;
        try
        {
            var endedOnItsOwn = await ProviderChildProcess.ReadLinesAsync(stdout, line =>
            {
                ClaudeStreamEvent? evt;
                try
                {
                    evt = JsonSerializer.Deserialize<ClaudeStreamEvent>(line);
                }
                catch (JsonException)
                {
                    _logger.LogDebug("Skipping malformed Claude stdout event");
                    return ValueTask.CompletedTask;
                }

                if (evt is null) return ValueTask.CompletedTask;

                if (evt.SessionId is not null)
                    _lastSessionId = evt.SessionId;

                if (evt.Type == "rate_limit_event")
                    ObserveRateLimit(evt);

                // Process system events (background task lifecycle) immediately so
                // _backgroundTasks is current even when no turn is active.
                if (evt.Type == "system")
                {
                    if (evt.Subtype == "init") initSeen = true;
                    ParseProgress(evt);
                }

                // Buffer for the active turn's read loop. Stale events that land
                // between turns will be drained by DrainStaleTurnEvents().
                events.TryWrite(evt);
                return ValueTask.CompletedTask;
            }, ct);

            // End of stdout before the first system/init is the harnessExtra start failure
            // (#460) only when nothing asked for it: a kill cancels this token first.
            if (endedOnItsOwn && !initSeen && !ct.IsCancellationRequested) _exitedBeforeInit = true;
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background stdout reader exited unexpectedly");
        }
        finally
        {
            events.TryComplete();
            _logger.LogDebug("Background stdout reader stopped");
        }
    }

    /// <summary>
    /// #726: keeps a <c>rate_limit_event</c>'s snapshot. An event without a known status is not
    /// one, so it neither sets nor clears a limit. A local model's endpoint is not the
    /// subscription, so its events, if any, are not kept.
    /// </summary>
    private void ObserveRateLimit(ClaudeStreamEvent evt)
    {
        if (evt.RateLimitInfo is { } info
            && !ClaudeLocalModel.IsEnabled(_config.Provider, _config.AnthropicBaseUrl)
            && ProviderQuotaReader.FromClaude(info, DateTimeOffset.UtcNow) is { } quota)
            _quota = quota;
    }

    // --- Process lifecycle ---

    private void EnsureProcess()
    {
        if (_process is not null && !_process.HasExited)
            return;

        // A --resume process that ended on its own before reporting its session did not resume. A
        // turn finds that out while it runs (AbandonFailedResumeAsync); a process started by
        // WarmupAsync (#851) can end before any turn, and it is found here. Either way the exit is
        // the resume's, not the harnessExtra start failure (#460).
        if (_process is not null && ResumeIsUnconfirmed)
        {
            _readerCts?.Cancel();
            ForgetFailedResume("claude exited before reporting the session");
            _exitedBeforeInit = false;
            _lastSessionId = null;
        }

        // A fresh process has no open turn, including after a process that died without a kill.
        CloseTurnFlags();

        // Process died or first start — clean up old state
        _process?.Dispose();
        _process = null;
        _stdin = null;
        _messageCount = 0;
        _previousCumulativeStats = null;
        _processGeneration++;

        FallBackIfExitedBeforeInit();

        var systemPromptFile = _promptBuilder.WriteSystemPromptFile(out var resumeInstructions);
        var resumeId = DecideSession(resumeInstructions);

        var args = BuildArgs(resumeId, systemPromptFile);
        _logger.LogInformation("Starting persistent claude process: {Args}", args);

        var psi = ProviderChildProcess.CreateStartInfo("claude", _config.WorkDir);
        psi.Arguments = args;

        // #460: the plan's env on the child only — the local-model entries (#340 D2) and the mode
        // defaults. Cloud adds only CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC.
        if (_harness.Plan is { } plan && ApplyHarnessEnvironment(psi.Environment, _config, plan))
        {
            // #349 observability: what the child will send for thinking. No URL, model content
            // or token — the base URL is logged by the #340 line only as configured.
            var effortArg = ClaudeLocalModel.EffortArgument(_config.Effort);
            _logger.LogInformation(
                "Claude local model mode: base URL {BaseUrl}, model {Model}",
                _config.AnthropicBaseUrl, _config.Model);
            _logger.LogInformation(
                "Claude local thinking: effort={Effort} wire=thinking:{Thinking} effort:{WireEffort}",
                string.IsNullOrEmpty(_config.Effort) ? "default" : _config.Effort,
                _config.Effort == "off" ? "disabled" : "adaptive",
                _config.Effort == "off" ? "none" : effortArg);
        }

        _process = ProviderChildProcess.Start(ProcessStarter, psi, "Failed to start claude process");

        _process.StandardInput.AutoFlush = false;
        _stdin = TextWriter.Synchronized(_process.StandardInput);

        // Read stderr in background for logging (lives for process lifetime)
        _ = ProviderChildProcess.PumpStderr(
            _process.StandardError, line => _logger.LogWarning("[claude stderr] {Line}", line));

        // Start continuous stdout reader — all NDJSON events flow through the channel
        // so stale between-turn events never corrupt the next turn's read loop.
        // The reader gets this generation's stream, writer and token as values: by the time
        // its task runs, the fields may already belong to a later generation.
        _readerCts = new CancellationTokenSource();
        _eventChannel = Channel.CreateUnbounded<ClaudeStreamEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var stdout = _process.StandardOutput;
        var events = _eventChannel.Writer;
        var readerToken = _readerCts.Token;
        _ = Task.Run(() => ReadStdoutLoopAsync(stdout, events, readerToken));

        if (resumeId is not null)
            _logger.LogInformation("Restarted claude process with --resume {SessionId} (PID {Pid})", resumeId, _process.Id);
        else
            _logger.LogInformation("Started new claude process (PID {Pid})", _process.Id);
    }

    /// <summary>
    /// Decides the session of the process about to start and returns the id to pass to --resume, or
    /// null for a new session. A session is resumed only when it was started with exactly these
    /// instructions: a resumed session keeps the system prompt it began with and ignores the one
    /// passed now. The candidate is the session this executor holds, or else the one the session
    /// file names (the first start in a container, and any start after the held one was dropped).
    /// </summary>
    /// <remarks>
    /// Logs the outcome of a start that consulted the file, without the instructions: a new session
    /// and why here, a resumed one in <see cref="OnSessionReported"/> once the process has shown it
    /// loaded the session. A resume that fails is handled by <see cref="AbandonFailedResumeAsync"/>
    /// and reaches this method again as a new session with that reason.
    /// </remarks>
    private string? DecideSession(string instructions)
    {
        _instructionsHash = ProviderSessionFile.HashInstructions(instructions);
        _sessionReported = false;
        _unconfirmedResumeId = null;
        _resumeIsFromFile = false;

        string? resumeId = null;
        string reason;
        if (_resumeFailure is { } failure)
        {
            _resumeFailure = null;
            reason = $"resume failed: {failure}";
        }
        else if (_session is { } held)
        {
            if (held.InstructionsHash == _instructionsHash)
                resumeId = held.Id;
            reason = "instructions changed";
        }
        else
        {
            var decision = _sessionFile.Decide(_instructionsHash);
            resumeId = decision.ResumeId;
            reason = decision.Reason;
            _resumeIsFromFile = resumeId is not null;
        }

        if (resumeId is not null)
        {
            _unconfirmedResumeId = resumeId;
            return resumeId;
        }

        _session = null;
        _lastSessionId = null;
        _newSessionLinePending = true;
        _logger.LogInformation("Claude session new: {Reason}", reason);
        return null;
    }

    /// <summary>
    /// #460 Part 3b, failure at start: the previous process exited before its <c>system/init</c>. With
    /// an extra applied, the next start uses the mode defaults alone — once; <see cref="AgentHarness"/>
    /// logs the one ERROR naming <c>harnessExtra</c>. Without an extra it changes nothing.
    /// </summary>
    private void FallBackIfExitedBeforeInit()
    {
        if (!_exitedBeforeInit) return;
        _exitedBeforeInit = false;
        _harness.FallBackWithoutExtras();
    }

    /// <summary>
    /// Applies the harness plan's environment to the claude child (#460): in local mode it first
    /// removes <see cref="ClaudeLocalModel.RemovedEnvVars"/>, then sets every plan entry — today's
    /// local-model pairs first, then the mode defaults. Returns whether local mode is on.
    /// </summary>
    /// <remarks>
    /// The only place <c>ANTHROPIC_*</c> is set: the claude child's own environment, never this
    /// process or the container (#340 D2). The values come from <see cref="HarnessDefaults.Build"/>
    /// only (MUST NOT 9).
    /// </remarks>
    internal static bool ApplyHarnessEnvironment(IDictionary<string, string?> env, AgentOptions cfg, HarnessPlan plan)
    {
        var local = ClaudeLocalModel.IsEnabled(cfg.Provider, cfg.AnthropicBaseUrl);
        if (local)
        {
            foreach (var name in ClaudeLocalModel.RemovedEnvVars)
                env.Remove(name);
        }

        foreach (var (name, value) in plan.ClaudeEnv!)
            env[name] = value;
        return local;
    }

    /// <summary>
    /// How long a kill waits for an in-flight injection write before proceeding without the
    /// stdin lock (#429 §5b). A kill must never hang behind a stuck write.
    /// </summary>
    internal TimeSpan KillStdinLockWait { get; set; } = TimeSpan.FromSeconds(2);

    private async Task KillProcessAsync()
    {
        // First operation: mark the teardown, so an injection that has not captured its
        // generation yet is refused, and one that has is failed after its write (#429 §5b).
        Interlocked.Increment(ref _teardownsInProgress);
        try
        {
            Interlocked.Increment(ref _teardownGeneration);

            // Closed from here on, and NOT reopened after cleanup: the next ExecuteAsync may yield a
            // recovered answer before its turn start, and an injection written then would be
            // answered as the task's result (#254).
            CloseTurnFlags();
            KillCleanupStartingForTests?.Invoke();
            if (KillBeforeLockWaitForTests is { } beforeLockWait)
                await beforeLockWait();

            bool lockAcquired;
            try
            {
                lockAcquired = await _stdinWriteLock.WaitAsync(KillStdinLockWait);
                if (!lockAcquired)
                {
                    _logger.LogWarning(
                        "Kill proceeding without the stdin lock after {Seconds}s", KillStdinLockWait.TotalSeconds);
                    if (KillProceedingWithoutLockForTests is { } proceeding)
                        await proceeding();
                }
            }
            catch (ObjectDisposedException)
            {
                lockAcquired = false;
            }

            try
            {
                await KillProcessUnderLockAsync();
            }
            finally
            {
                if (lockAcquired)
                    ReleaseStdinWriteLock();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _teardownsInProgress);
        }
    }

    private async Task KillProcessUnderLockAsync()
    {
        // Clear any preserved stale answer — text from one conversation must not surface
        // in a later unrelated conversation when the process is restarted.
        _preservedDrainedAnswerText = null;
        _preservedDrainedSegments = null;
        _currentTurnAssistantText = null;
        _pendingNarration = null;

        if (_process is null) return;

        // Cancel the background reader first so it stops reading from the pipe
        // before we close the process (avoids ObjectDisposedException races).
        if (_readerCts is not null)
        {
            await _readerCts.CancelAsync();
            _readerCts.Dispose();
            _readerCts = null;
        }
        _eventChannel = null;

        // Clear stale background task entries — the new process has no knowledge of
        // tasks that were running in the old process and will never emit task_notification
        // for them. Leaving them in would cause /status and the dashboard to show
        // zombie tasks indefinitely.
        _backgroundTasks.Clear();

        try
        {
            var process = _process;
            if (await ProviderChildProcess.KillAsync(
                    process, () => _logger.LogInformation("Killing claude process (PID {Pid})", process.Id)))
            {
                // A prompted kill of a live process is never the harnessExtra start failure (#460).
                // A process that already exited on its own keeps the flag for the next start.
                _exitedBeforeInit = false;
            }
        }
        catch (InvalidOperationException) { }
        catch (SystemException) { }

        _process.Dispose();
        _process = null;
        _stdin = null;
    }

    // --- Argument building ---

    private string BuildArgs(string? resumeSessionId, string systemPromptFile)
    {
        var sb = new StringBuilder();

        sb.Append("-p ");

        if (resumeSessionId is not null)
            sb.Append($"--resume \"{EscapeArg(resumeSessionId)}\" ");

        sb.Append("--input-format stream-json --output-format stream-json --verbose ");

        if (_config.AllowedTools.Count > 0)
        {
            var tools = string.Join(",", _config.AllowedTools);
            sb.Append($"--allowedTools \"{tools}\" ");
        }

        sb.Append($"--model {_config.Model} ");
        sb.Append($"--max-turns {_config.MaxTurns} ");
        sb.Append($"--permission-mode {_config.PermissionMode} ");

        // #349: local mode owns its own effort vocabulary and default (null → xhigh, off → no
        // flag). The cloud branch below stays byte-identical to today.
        var localMode = ClaudeLocalModel.IsEnabled(_config.Provider, _config.AnthropicBaseUrl);
        var effortArgument = localMode
            ? ClaudeLocalModel.EffortArgument(_config.Effort)
            : (string.IsNullOrWhiteSpace(_config.Effort) ? null : _config.Effort);
        if (effortArgument is not null)
            sb.Append($"--effort {effortArgument} ");

        if (!string.IsNullOrWhiteSpace(_config.JsonSchema))
            sb.Append($"--json-schema \"{EscapeArg(_config.JsonSchema)}\" ");

        if (!string.IsNullOrWhiteSpace(_config.AgentsJson))
            sb.Append($"--agents \"{EscapeArg(_config.AgentsJson)}\" ");

        // Load MCP config from workspace if it exists
        if (McpConfigPath() is { } mcpConfigPath)
        {
            sb.Append($"--mcp-config \"{EscapeArg(mcpConfigPath)}\" ");
        }

        sb.Append($"--append-system-prompt-file \"{EscapeArg(systemPromptFile)}\" ");

        // #460: the harness plan's arguments, last. A flag's value is always its own quoted token,
        // so a variadic flag (--tools, --disallowedTools) ends at the next flag.
        foreach (var arg in _harness.Plan?.ClaudeArgs ?? [])
            sb.Append(arg.StartsWith('-') ? $"{arg} " : $"\"{EscapeArg(arg)}\" ");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The MCP configuration the claude child loads, or null for none: always this executor's private
    /// owner-only (0600) snapshot of the workspace <c>.mcp.json</c>, read once here, checked and written
    /// without any retired <c>local-media</c> server (in any case, #660) as a new file renamed into place.
    /// Claude never reads the workspace file itself, so an edit after this check cannot reach it. A file
    /// that cannot be read, parsed or copied is not loaded at all: it could still carry the stale server.
    /// </summary>
    private string? McpConfigPath()
    {
        var declared = Path.Combine(_config.WorkDir, ".mcp.json");
        if (!File.Exists(declared))
            return null;
        try
        {
            var input = File.ReadAllBytes(declared);
            var output = EntrypointPrepare.WithoutRetiredLocalMedia(input)!;
            EntrypointPrepare.WriteConfigAtomically(_mcpConfigCopy, Encoding.UTF8.GetString(output));
            return _mcpConfigCopy;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "{Path} could not be checked for the retired local-media MCP server ({Error}); claude starts without MCP servers",
                declared, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Send a raw command (e.g. /compact) directly to the claude process stdin.
    /// The command is NOT wrapped in stream-json — it's sent as plain text,
    /// which claude CLI interprets as a slash command.
    /// </summary>
    public async IAsyncEnumerable<AgentProgress> SendCommandAsync(
        string command,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        _lastActivity = DateTimeOffset.UtcNow;
        await _sendLock.WaitAsync(ct);

        try
        {
            if (_process is null || _process.HasExited)
            {
                yield return new AgentProgress
                {
                    IsSignificant = true,
                    Summary = "No running process. Send a task first.",
                    EventType = "error",
                };
                yield break;
            }

            _logger.LogInformation("Sending command to claude stdin: {Command}", command);

            // Discard any stale between-turn events before writing (same as ExecuteAsync).
            DrainStaleTurnEvents();
            // /run is not a conversational turn. If the drain extracted a stale assistant
            // answer it must be discarded here — not carried into the next ExecuteAsync turn
            // where it would surface as a recovered_answer event in an unrelated conversation.
            _preservedDrainedAnswerText = null;
            _preservedDrainedSegments = null;
            _currentTurnAssistantText = null;
            _pendingNarration = null;
            // A raw command is never steerable, and its tool_use events cannot reopen the gate.
            CloseTurnFlags();

            // Wrap as a user message containing the slash command
            var message = JsonSerializer.Serialize(new
            {
                type = "user",
                message = new { role = "user", content = command }
            });
            var usageTurn = _usage?.BeginTurn();
            await WriteStdinLineAsync(message, ct);

            // Read response events until "result" — via the channel, not stdout directly.
            await foreach (var read in ReadTurnEventsAsync(
                _eventChannel!.Reader, endQuietlyOnCancel: true, killOnCancel: false, ct))
            {
                if (read.ProcessExited)
                    break; // process died

                yield return read.Progress!;

                if (read.IsCurrentTurnResult)
                {
                    CompleteUsage(usageTurn, read.Event!);
                    _messageCount++;
                    if (BuildStatsProgress(read.Event!) is { } stats)
                        yield return stats;
                    yield break;
                }
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // --- Event parsing ---

    /// <summary>
    /// Extract token usage stats from the result event's ExtensionData.
    /// Returns per-turn deltas (subtracting previous cumulative stats),
    /// with CumulativeInputTokens set for ctx% calculation.
    /// </summary>
    private ExecutionStats? ParseStats(ClaudeStreamEvent evt)
    {
        if (evt.ExtensionData is null) return null;

        var cumulative = new ExecutionStats();
        var found = false;

        // Try modelUsage first (has contextWindow)
        if (evt.ExtensionData.TryGetValue("modelUsage", out var modelUsageObj)
            && modelUsageObj is JsonElement modelUsage && modelUsage.ValueKind == JsonValueKind.Object)
        {
            // modelUsage is keyed by model name — take the first entry
            foreach (var model in modelUsage.EnumerateObject())
            {
                var m = model.Value;
                cumulative.InputTokens = m.TryGetProperty("inputTokens", out var it) ? it.GetInt32() : 0;
                cumulative.OutputTokens = m.TryGetProperty("outputTokens", out var ot) ? ot.GetInt32() : 0;
                cumulative.CacheReadTokens = m.TryGetProperty("cacheReadInputTokens", out var cr) ? cr.GetInt32() : 0;
                cumulative.CacheCreationTokens = m.TryGetProperty("cacheCreationInputTokens", out var cc) ? cc.GetInt32() : 0;
                cumulative.ContextWindow = m.TryGetProperty("contextWindow", out var cw) ? cw.GetInt32() : 0;
                cumulative.CostUsd = m.TryGetProperty("costUSD", out var cost) ? cost.GetDecimal() : 0;
                found = true;
                break;
            }
        }

        if (evt.ExtensionData.TryGetValue("total_cost_usd", out var totalCostObj)
            && totalCostObj is JsonElement totalCost && totalCost.TryGetDecimal(out var tc))
        {
            cumulative.CostUsd = tc;
            found = true;
        }

        if (evt.ExtensionData.TryGetValue("duration_ms", out var durationObj)
            && durationObj is JsonElement duration && duration.TryGetInt32(out var dm))
        {
            cumulative.DurationMs = dm;
            found = true;
        }

        if (evt.NumTurns is not null)
            cumulative.NumTurns = evt.NumTurns.Value;

        if (!found) return null;

        // Compute per-turn deltas
        var prev = _previousCumulativeStats;
        var delta = new ExecutionStats
        {
            InputTokens = cumulative.InputTokens - (prev?.InputTokens ?? 0),
            OutputTokens = cumulative.OutputTokens - (prev?.OutputTokens ?? 0),
            CacheReadTokens = cumulative.CacheReadTokens - (prev?.CacheReadTokens ?? 0),
            CacheCreationTokens = cumulative.CacheCreationTokens - (prev?.CacheCreationTokens ?? 0),
            CostUsd = cumulative.CostUsd - (prev?.CostUsd ?? 0),
            ContextWindow = cumulative.ContextWindow,
            DurationMs = cumulative.DurationMs,
            NumTurns = cumulative.NumTurns,
        };

        _previousCumulativeStats = cumulative;
        return delta;
    }

    /// <summary>
    /// Every progress value of one event, in order, parsed once. Only an assistant event with more
    /// than one <c>tool_use</c> block has more than one: a value per tool call.
    /// </summary>
    private IReadOnlyList<AgentProgress> ParseAllProgress(ClaudeStreamEvent evt) =>
        evt.Type == "assistant" ? ParseAssistantEvent(this, evt) : [ParseProgress(evt)];

    /// <summary>The event's progress value; for an assistant event that calls several tools, the first call's.</summary>
    private AgentProgress ParseProgress(ClaudeStreamEvent evt)
    {
        // Handle system events — route subtype-specific ones before the generic case
        if (evt.Type == "system")
        {
            switch (evt.Subtype)
            {
                case "task_started":
                    if (evt.TaskId is not null)
                    {
                        var info = new BackgroundTaskInfo
                        {
                            TaskId      = evt.TaskId,
                            Description = evt.Description ?? evt.TaskId,
                            TaskType    = evt.TaskType    ?? "unknown",
                            StartedAt   = DateTimeOffset.UtcNow,
                        };
                        _backgroundTasks[evt.TaskId] = info;
                        _logger.LogInformation("Background task started: {TaskId} ({TaskType}) — {Description}",
                            evt.TaskId, info.TaskType, info.Description);
                    }
                    return new AgentProgress
                    {
                        IsSignificant = false,
                        Summary       = $"Background task started: {evt.Description ?? evt.TaskId}",
                        EventType     = evt.Type,
                        SessionId     = evt.SessionId,
                    };

                case "task_progress":
                    if (evt.TaskId is not null && _backgroundTasks.TryGetValue(evt.TaskId, out var progressTask))
                        progressTask.Summary = evt.TaskSummary;
                    return new AgentProgress
                    {
                        IsSignificant = false,
                        Summary       = $"Background task progress: {evt.TaskSummary ?? evt.TaskId}",
                        EventType     = evt.Type,
                        SessionId     = evt.SessionId,
                    };

                case "task_notification":
                    if (evt.TaskId is not null)
                        _backgroundTasks.TryRemove(evt.TaskId, out _);
                    _logger.LogInformation("Background task {Status}: {TaskId} — {Summary}",
                        evt.TaskStatus, evt.TaskId, evt.TaskSummary);
                    return new AgentProgress
                    {
                        IsSignificant = false,
                        Summary       = $"Background task {evt.TaskStatus}: {evt.TaskSummary ?? evt.TaskId}",
                        EventType     = evt.Type,
                        SessionId     = evt.SessionId,
                    };

                case "init":
                    _logger.LogDebug("System event: init (TaskId={TaskId})", evt.TaskId);
                    return new AgentProgress
                    {
                        IsSignificant = false,
                        Summary       = "Session initialized",
                        EventType     = evt.Type,
                        SessionId     = evt.SessionId,
                    };

                case "api_retry":
                    // Claude CLI emits this when it backs off and retries upstream API calls.
                    // Benign; just note it at debug and keep streaming.
                    _logger.LogDebug("System event: api_retry (TaskId={TaskId})", evt.TaskId);
                    return new AgentProgress
                    {
                        IsSignificant = false,
                        Summary       = "API retry",
                        EventType     = evt.Type,
                        SessionId     = evt.SessionId,
                    };

                default:
                    if (evt.Subtype is not null)
                        _logger.LogDebug("Unhandled system event subtype: {Subtype} (TaskId={TaskId})", evt.Subtype, evt.TaskId);
                    return new AgentProgress
                    {
                        IsSignificant = false,
                        Summary       = $"System event: {evt.Subtype ?? "unknown"}",
                        EventType     = evt.Type,
                        SessionId     = evt.SessionId,
                    };
            }
        }

        return evt.Type switch
        {
            "assistant" => ParseAssistantEvent(this, evt)[0],

            "result" => HandleResultEvent(evt),

            _ => new AgentProgress
            {
                IsSignificant = false,
                Summary = $"Event: {evt.Type}",
                EventType = evt.Type,
            },
        };
    }

    private static readonly JsonSerializerOptions ToolArgsJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The progress of one assistant event: never empty, and one value except when the event holds
    /// several <c>tool_use</c> blocks (parallel tool calls in one message), which are reported one
    /// value per block, in the order of the blocks.
    /// </summary>
    private static IReadOnlyList<AgentProgress> ParseAssistantEvent(ClaudeExecutor self, ClaudeStreamEvent evt)
    {
        var blocks = evt.Message?.Content;
        if (blocks is null or [])
            return [new AgentProgress { IsSignificant = false, Summary = "Assistant (empty)", EventType = evt.Type }];

        // Check for tool_use blocks
        var toolUses = blocks.Where(b => b.Type == "tool_use").ToList();
        if (toolUses.Count > 0)
        {
            // #429 reopen rule: a top-level, current-origin tool call means the text-only event
            // before it was narration, not the final answer, so the turn accepts input again. Never
            // after the turn's own result, and never for nested or background events (#236, #254).
            // Once per event, however many tools it calls.
            if (self._turnCommittedToFinalAnswer &&
                evt.ParentToolUseId is null &&
                IsCurrentOrigin(evt) &&
                !self._currentTurnResultSeen)
            {
                self._turnCommittedToFinalAnswer = false;
                self._gateReopenCount++;
                self._logger.LogDebug(
                    "Final-answer gate reopened by a tool call ({Count} this turn)", self._gateReopenCount);
            }

            // The same rule as the reopen above, read the other way: text followed by a top-level
            // tool call of this turn was a mid-turn message. It leaves with the event's first tool
            // call, together with any text written in the same message as the calls. Nested and
            // background calls prove nothing about this turn's text and carry none.
            string? narration = null;
            if (evt.ParentToolUseId is null && IsCurrentOrigin(evt) && !self._currentTurnResultSeen)
            {
                var alongside = string.Join("\n", blocks.Where(b => b.Type == "text" && !string.IsNullOrEmpty(b.Text)).Select(b => b.Text!));
                narration = JoinNarration(self._pendingNarration, alongside);
                self._pendingNarration = null;
            }

            var calls = new List<AgentProgress>(toolUses.Count);
            foreach (var toolUse in toolUses)
            {
                // The arguments in full: what is shown of them is cut where it is shown
                // (AgentOptions.ToolArgsTruncateLength). Only the log line is cut here.
                var argsJson = toolUse.Input is not null ? JsonSerializer.Serialize(toolUse.Input, ToolArgsJson) : "{}";
                self._logger.LogInformation("Tool call: {ToolName}({Args})", toolUse.Name ?? "unknown", SendToolLog.Preview(toolUse.Name, TruncateText(argsJson, 500)));

                calls.Add(new AgentProgress
                {
                    IsSignificant = true,
                    Summary = DescribeToolUse(toolUse.Name ?? "unknown", toolUse.Input),
                    EventType = evt.Type,
                    ToolName = toolUse.Name,
                    ToolArgs = argsJson,
                    Narration = calls.Count == 0 ? narration : null,
                });
            }

            return calls;
        }

        // Extract text blocks — no tool_use means this is Claude's terminal answer for the turn.
        var text = string.Join("\n", blocks.Where(b => b.Type == "text" && b.Text is not null).Select(b => b.Text!));
        if (!string.IsNullOrEmpty(text))
        {
            if (evt.ParentToolUseId is not null)
            {
                return
                [
                    new AgentProgress
                    {
                        IsSignificant = false,
                        Summary = "Subagent assistant progress",
                        EventType = evt.Type,
                    },
                ];
            }

            self._turnCommittedToFinalAnswer = true;
            self._currentTurnAssistantText = text;
            if (IsCurrentOrigin(evt) && !self._currentTurnResultSeen)
                self._pendingNarration = text;
            return
            [
                new AgentProgress
                {
                    IsSignificant = true,
                    Summary = TruncateText(text, 500),
                    EventType = evt.Type,
                },
            ];
        }

        return [new AgentProgress { IsSignificant = false, Summary = "Assistant event", EventType = evt.Type }];
    }

    private AgentProgress HandleResultEvent(ClaudeStreamEvent evt)
    {
        if (!IsCurrentTurnResult(evt))
        {
            _logger.LogWarning(
                "Skipping non-current Claude result event: origin_kind={OriginKind}, subtype={Subtype}, is_error={IsError}",
                evt.Origin?.Kind ?? "(none)",
                evt.Subtype ?? "(none)",
                evt.IsError ?? false);

            return new AgentProgress
            {
                IsSignificant = false,
                Summary = $"Injected turn completed ({evt.Origin!.Kind})",
                EventType = evt.Type,
                SessionId = evt.SessionId,
            };
        }

        // The result closes the gate and never reopens it. Clearing it here would open a window
        // between result-parse and TaskManager.Closed=true (which includes sending the reply) during
        // which TryInjectMessageAsync would pass all checks, write to the live process stdin, and
        // return Injected — only for the injected message to be discarded by DrainStaleTurnEvents at
        // the start of the next turn. Closing also covers a turn that ended with no final text
        // (max turns, an error). The flags open again only at the next turn start (#236, #429).
        if (!_currentTurnResultSeen && _gateReopenCount > 0)
            _logger.LogInformation("Final-answer gate reopened {Count} time(s) this turn", _gateReopenCount);
        CloseTurnFlags();

        var finalResult = !string.IsNullOrEmpty(evt.Result)
            ? evt.Result
            : _currentTurnAssistantText;
        _currentTurnAssistantText = null;
        _pendingNarration = null;

        return new AgentProgress
        {
            IsSignificant = true,
            Summary = !string.IsNullOrEmpty(finalResult)
                ? TruncateText(finalResult, 500)
                : "Task completed",
            EventType = evt.Type,
            FinalResult = finalResult,
            SessionId = evt.SessionId,
            IsErrorResult = evt.IsError == true,
            StructuredOutput = evt.StructuredOutput.HasValue
                ? evt.StructuredOutput.Value.GetRawText()
                : null,
        };
    }

    private static bool IsCurrentTurnResult(ClaudeStreamEvent evt) =>
        evt.Type == "result" && IsCurrentOrigin(evt);

    /// <summary>Text held from an earlier message, then text written beside the tool call. Null when there is neither.</summary>
    private static string? JoinNarration(string? held, string alongside)
    {
        if (string.IsNullOrWhiteSpace(held)) return string.IsNullOrWhiteSpace(alongside) ? null : alongside;
        return string.IsNullOrWhiteSpace(alongside) ? held : held + "\n\n" + alongside;
    }

    private static bool IsCurrentOrigin(ClaudeStreamEvent evt) =>
        evt.Origin is null || string.Equals(evt.Origin.Kind, "human", StringComparison.Ordinal);

    private static string DescribeToolUse(string name, Dictionary<string, object>? input)
    {
        string? GetInput(string key) =>
            input is not null && input.TryGetValue(key, out var val) ? val?.ToString() : null;

        switch (name)
        {
            case "Read":
                if (GetInput("file_path") is { } readPath) return $"Reading {readPath}";
                break;
            case "Write":
                if (GetInput("file_path") is { } writePath) return $"Writing {writePath}";
                break;
            case "Edit":
                if (GetInput("file_path") is { } editPath) return $"Editing {editPath}";
                break;
            case "Bash":
                if (GetInput("command") is { } cmd)
                {
                    // Whole and on one line: the chat shows it in a collapsed blockquote, and
                    // whoever shows it cuts it (AgentOptions.ToolArgsTruncateLength).
                    cmd = cmd.ReplaceLineEndings(" ").Trim();
                    return $"Running: {cmd}";
                }
                break;
            case "Grep":
                if (GetInput("pattern") is { } grepPattern) return $"Searching for \"{grepPattern}\"";
                break;
            case "Glob":
                if (GetInput("pattern") is { } globPattern) return $"Finding files: {globPattern}";
                break;
            case "WebFetch":
                if (GetInput("url") is { } url) return $"Fetching {url}";
                break;
            case "WebSearch":
                if (GetInput("query") is { } query) return $"Searching web: \"{query}\"";
                break;
            case "Task":
            case "Agent":
                if (GetInput("description") is { } desc) return $"Agent: {desc}";
                break;
            case "TodoWrite":
                return "Updating task list";
        }

        // MCP tools: mcp__serverName__toolName -> "Using toolName"
        if (name.StartsWith("mcp__"))
        {
            var lastSep = name.LastIndexOf("__");
            if (lastSep > 4)
                return $"Using {name[(lastSep + 2)..]}";
        }

        return $"Using tool: {name}";
    }

    private static string EscapeArg(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string TruncateText(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "...";
}
