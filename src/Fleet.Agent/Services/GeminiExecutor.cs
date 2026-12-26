using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// Manages a persistent Antigravity CLI (<c>agy acp --dangerously-skip-permissions</c>) process
/// and speaks the Agent Client Protocol (ACP) JSON-RPC 2.0 wire format over stdio.
/// </summary>
/// <remarks>
/// <para>
/// Runs on Google subscription OAuth credentials stored in
/// <c>~/.gemini/antigravity-cli/antigravity-oauth-token</c> (seeded from host mount and kept fresh
/// by <c>AuthTokenRefreshWorkflow</c>). API-key variables (<c>GEMINI_API_KEY</c>,
/// <c>GOOGLE_API_KEY</c>) are stripped from the child environment so turns never silently fall back
/// to metered API billing.
/// </para>
/// <para>
/// Sessions are persisted on disk under <c>~/.gemini</c> and tracked in
/// <see cref="ProviderSessionFile"/> (<c>.fleet/session.json</c>) bound to the SHA-256 hash of the
/// assembled system prompt. Across process restarts or container reprovisions, the executor resumes
/// via ACP <c>session/load</c> when the instruction hash still matches, or opens a fresh session
/// via <c>session/new</c> with <c>_meta.antigravity.systemPrompt.append</c>.
/// </para>
/// </remarks>
public sealed class GeminiExecutor : IAgentExecutor
{
    /// <summary>The Antigravity CLI binary as installed in the agent image.</summary>
    internal const string CliBin = "agy";

    /// <summary>Disables background self-update in the pinned CLI binary.</summary>
    internal const string DisableAutoUpdateVariable = "AGY_CLI_DISABLE_AUTO_UPDATE";

    private const string ClientName = "phleet";
    private const string ClientVersion = "0.1.0";
    private static readonly TimeSpan CancelDrainTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan InjectWriteTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(5);
    private const int ToolArgsLogPreviewMaxChars = 200;
    private const int MaxRedactInputChars = 2048;
    private const int MaxRedactDepth = 16;
    private static readonly string[] SensitiveArgKeyMarkers =
        ["secret", "token", "password", "passwd", "apikey", "api_key", "api-key", "authorization", "credential", "cookie"];
    private static readonly Regex UrlCredentialsRegex = new(
        @"(?<![A-Za-z0-9+.-])([a-zA-Z][a-zA-Z0-9+.-]*://[^/\s:@]+:)([^/\s@]+)(@)",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex AuthSchemeRegex = new(
        @"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex KeyValueSecretRegex = new(
        @"(\b[A-Za-z0-9_.-]*(?:password|passwd|token|secret|api[_-]?key|authorization|credential|cookie)[A-Za-z0-9_.-]*(?:\\?[""'])?\s*[:=]\s*)(?:\\?""(?:\\.|[^""\\])*(?:\\?""|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s,;&|""'}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FlagSecretRegex = new(
        @"(--[A-Za-z0-9_-]*(?:password|passwd|token|secret|api[_-]?key)\s+)(?:""(?:\\.|[^""\\])*(?:""|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s,;&|""']+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private readonly AgentOptions _config;
    private readonly PromptBuilder _promptBuilder;
    private readonly ILogger<GeminiExecutor> _logger;
    private readonly UsageReporter? _usage;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;
    private readonly AgentHarness _harness;
    private readonly ProviderSessionFile _sessionFile;

    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>
    /// Guards <see cref="_turnPrompts"/>. Lock order: <see cref="_sendLock"/> before this one.
    /// </summary>
    private readonly SemaphoreSlim _promptGate = new(1, 1);

    /// <summary>
    /// The open turn's <c>session/prompt</c> requests in the order they were written: the turn's
    /// own prompt, then one per mid-turn injection (#673). Null when no turn accepts injection: before
    /// the first prompt is written, and from the moment the turn decides to finish or cancel.
    /// </summary>
    private List<TurnPrompt>? _turnPrompts;

    private Process? _process;
    private StreamWriter? _stdin;
    private CancellationTokenSource? _readerCts;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private ConcurrentDictionary<long, TaskCompletionSource<RpcOutcome>> _pendingRequests = new();
    private volatile Channel<TurnFrame>? _activeTurnUpdates;
    private long _nextRequestId;
    private long _turnFramesWritten;

    private string? _sessionId;
    private string? _lastSessionId;
    private string? _sessionOrigin;

    // #726: limited after a turn failed on a quota error (RESOURCE_EXHAUSTED, 429), ok after a turn
    // that succeeded. ACP reports no quota figures, so this is all there is.
    private volatile ProviderQuota? _quota;

    // #728: the 5-hour and weekly windows, read with `agy -p "/usage"` (no turn, no quota spent):
    // once when the process starts and at most every QuotaProbeInterval after turns, at once after
    // a quota error. A probe never clears a limit a failed turn reported; a turn that succeeds does.
    internal static readonly TimeSpan QuotaProbeInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QuotaProbeTimeout = TimeSpan.FromSeconds(20);
    private readonly bool _probeUsage;
    private readonly object _quotaLock = new();
    private bool _limitedByError;                                   // under _quotaLock
    private long _quotaEpoch;                                       // under _quotaLock; a turn clearing a limit bumps it
    private bool _probeRunning;                                     // under _quotaLock
    private DateTimeOffset _lastProbeAt = DateTimeOffset.MinValue;  // under _quotaLock
    internal Task? QuotaProbeForTests { get; private set; }
    private bool _newSessionLinePending;
    // The instructions hash of a new session not yet in the session file; saved with its first
    // prompt. Under _sendLock.
    private string? _unsavedSessionHash;
    private long _processGeneration;
    private int _messageCount;
    private DateTimeOffset _lastActivity = DateTimeOffset.MinValue;
    private volatile bool _restartRequested;
    private int _disposed;

    public string? LastSessionId => _lastSessionId;
    public DateTimeOffset LastActivity => _lastActivity;
    public bool IsProcessWarm => _process is not null && !_process.HasExited && _sessionId is not null && _messageCount > 0;
    public bool KeepsConversation => true;
    public string? SessionOrigin => _sessionOrigin;

    /// <inheritdoc />
    public ProviderQuota? Quota => _quota;

    public IReadOnlyCollection<BackgroundTaskInfo> GetActiveBackgroundTasks() =>
        Array.Empty<BackgroundTaskInfo>();

    public Task<bool> CancelBackgroundTaskAsync(string taskId, CancellationToken ct = default) =>
        Task.FromResult(false);

    public GeminiExecutor(
        IOptions<AgentOptions> config,
        PromptBuilder promptBuilder,
        ILogger<GeminiExecutor> logger,
        UsageReporter? usage = null,
        AgentHarness? harness = null)
        : this(config, promptBuilder, logger, Process.Start, usage, harness, probeUsage: true)
    {
    }

    internal GeminiExecutor(
        IOptions<AgentOptions> config,
        PromptBuilder promptBuilder,
        ILogger<GeminiExecutor> logger,
        Func<ProcessStartInfo, Process?> processStarter,
        UsageReporter? usage = null,
        AgentHarness? harness = null,
        bool probeUsage = false)
    {
        _config = config.Value;
        _probeUsage = probeUsage;
        _promptBuilder = promptBuilder;
        _logger = logger;
        _processStarter = processStarter;
        _usage = usage;
        _harness = harness ?? new AgentHarness(_config, Environment.GetEnvironmentVariable, logger);
        _sessionFile = new ProviderSessionFile(
            _config.WorkDir, AgentProviders.Gemini, ProviderSessionFile.Cloud, logger);
    }

    /// <summary>
    /// Starts <c>agy acp</c> and opens or loads its session, with no <c>session/prompt</c> (#851):
    /// the session holds nothing new, and its first real turn still carries the new-session line.
    /// </summary>
    public async Task WarmupAsync(CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            await EnsureProcessReadyAsync(ct);
        }
        catch
        {
            // A start stopped part-way, by an error or the warmup timeout, can leave a live process
            // whose session is open but whose model is not set. The first real turn starts again
            // rather than use it, as it does after a failed start of its own.
            RequestRestart();
            throw;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async IAsyncEnumerable<AgentProgress> ExecuteAsync(
        string task,
        IReadOnlyList<MessageImage>? images = null,
        IReadOnlyList<MessageDocument>? documents = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        _lastActivity = DateTimeOffset.UtcNow;
        await _turnLock.WaitAsync(ct);

        Channel<TurnFrame>? turnChannel = null;
        TurnPrompt? firstPrompt = null;
        string? sessionId = null;
        UsageTurn? usageTurn = null;
        var sw = Stopwatch.StartNew();
        Exception? startupError = null;
        var startupProcessExit = false;

        try
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                await EnsureProcessReadyAsync(ct);
                sessionId = _sessionId!;

                var withNewSessionLine = _newSessionLinePending;
                var promptText = withNewSessionLine ? PromptAssembler.WithNewSessionLine(task) : task;
                var promptBlocks = BuildPromptBlocks(promptText, images, documents);

                turnChannel = Channel.CreateUnbounded<TurnFrame>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false,
                });
                Interlocked.Exchange(ref _turnFramesWritten, 0);
                _activeTurnUpdates = turnChannel;

                usageTurn = _usage?.BeginTurn();
                var promptParams = new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["prompt"] = promptBlocks,
                };

                // Pass CancellationToken.None so mid-turn cancellation sends ACP session/cancel
                // and lets the server settle cleanly rather than abandoning an active request.
                var written = await WriteRequestAsync("session/prompt", promptParams, CancellationToken.None);
                firstPrompt = new TurnPrompt(written.Id, AwaitResponseAsync(written));
                await _promptGate.WaitAsync(CancellationToken.None);
                _turnPrompts = [firstPrompt];
                _promptGate.Release();

                if (withNewSessionLine)
                    _newSessionLinePending = false;

                // The session holds a prompt now, so it is one to go back to (#851).
                if (_unsavedSessionHash is { } unsavedHash)
                {
                    _sessionFile.Save(sessionId, unsavedHash);
                    _unsavedSessionHash = null;
                }
            }
            catch (RpcErrorException ex)
            {
                _logger.LogError("Gemini ACP startup/session RPC error ({Code}): {Message}", ex.Code, ex.Message);
                if (IsAuthOrSessionFault(ex))
                    RequestRestart();
                startupError = ex;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Gemini ACP failed to start or open session");
                RequestRestart();
                startupError = ex;
                startupProcessExit = true;
            }
            finally
            {
                if (startupError is not null)
                {
                    _activeTurnUpdates = null;
                    turnChannel?.Writer.TryComplete();
                }
                _sendLock.Release();
            }

            if (startupError is not null)
            {
                var errMsg = $"Gemini ACP error: {startupError.Message}";
                yield return new AgentProgress
                {
                    EventType = "result",
                    IsSignificant = true,
                    IsErrorResult = true,
                    IsProcessExit = startupProcessExit,
                    FinalResult = errMsg,
                    Summary = errMsg,
                    SessionId = _lastSessionId,
                };
                yield break;
            }

            _logger.LogInformation(
                "Gemini turn started (session {SessionId}, message #{Count}, {Chars} chars)",
                sessionId, _messageCount + 1, task.Length);

            // Stream session/update notifications while session/prompt is in flight.
            var segmentText = new StringBuilder();
            var reportedTools = new HashSet<string>(StringComparer.Ordinal);
            long? contextWindow = null;

            using var cancelReg = ct.Register(() =>
            {
                // Best-effort ACP session/cancel; the loop below handles draining and cleanup.
                _ = SendCancelBestEffortAsync(sessionId!);
            });

            var reader = turnChannel!.Reader;
            // The prompt this turn waits on. agy resolves a prompt early when a later session/prompt
            // supersedes it, with the usage so far; the turn then follows the later one (#673).
            // A prompt's completion is read from the turn channel, in stdout order with the updates,
            // so the text it left is settled before the next prompt's updates are read.
            var current = firstPrompt!;
            var promptIndex = 0;
            var resolvedIds = new HashSet<long>();
            var mcpImages = new TurnMcpImages(_logger);
            var reactions = new TurnReactions();
            List<JsonObject>? supersededUsage = null;
            // Answer text a finished prompt left, kept for the final result rather than becoming the
            // narration of the next prompt's first tool call.
            var earlierAnswers = new StringBuilder();
            var turnOver = false;
            while (true)
            {
                var more = true;
                if (!ct.IsCancellationRequested)
                {
                    try { more = await reader.WaitToReadAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }

                while (!turnOver && reader.TryRead(out var frame))
                {
                    _lastActivity = DateTimeOffset.UtcNow;
                    if (frame.Update is { } update)
                    {
                        if (ProcessUpdate(update, sessionId!, segmentText, reportedTools, mcpImages, reactions, ref contextWindow) is { } progress)
                            yield return progress;
                        continue;
                    }

                    resolvedIds.Add(frame.ResolvedId);
                    while (resolvedIds.Contains(current.Id))
                    {
                        if (await NextTurnPromptOrCloseAsync(promptIndex) is not { } next)
                        {
                            turnOver = true;
                            break;
                        }
                        // The completion frame means the outcome is set; the response task resumes just
                        // after, so it is awaited, never polled.
                        try
                        {
                            if ((await current.Response)["usage"] is JsonObject partialUsage)
                                (supersededUsage ??= []).Add(partialUsage);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogWarning(
                                "Gemini ACP session/prompt superseded by an injected message ended without a result ({Error})",
                                ex.GetType().Name);
                        }
                        // A prompt that finished on its own just before the injection was written leaves
                        // its answer in the text.
                        if (segmentText.ToString().Trim() is { Length: > 0 } earlier)
                            earlierAnswers.Append(earlier).Append("\n\n");
                        segmentText.Clear();
                        current = next;
                        promptIndex++;
                    }
                }

                if (turnOver)
                    break;

                if (ct.IsCancellationRequested)
                {
                    // No injection after this point. One written before it is the active prompt
                    // now, so the cancel is sent again for it.
                    current = await CloseTurnPromptsAsync() ?? current;
                    _ = SendCancelBestEffortAsync(sessionId!);
                    // Wait briefly for ACP server to acknowledge cancellation.
                    var finished = await Task.WhenAny(current.Response, Task.Delay(CancelDrainTimeout));
                    if (finished != current.Response)
                        RequestRestart();
                    break;
                }

                // The stdout reader stopped: the process is gone.
                if (!more)
                    break;
            }

            // The stdout reader stopped or the turn was cancelled: nothing is injected from here on,
            // and the turn reports the last prompt written.
            current = await CloseTurnPromptsAsync() ?? current;

            // Detach and drain any buffered trailing updates before finalizing.
            _activeTurnUpdates = null;
            turnChannel.Writer.TryComplete();
            while (reader.TryRead(out var trailing))
            {
                _lastActivity = DateTimeOffset.UtcNow;
                if (trailing.Update is { } update &&
                    ProcessUpdate(update, sessionId!, segmentText, reportedTools, mcpImages, reactions, ref contextWindow) is { } progress)
                    yield return progress;
            }

            // Cancelled however the loop ended: session/cancel is sent when the token fires, and its
            // "cancelled" answer can be read, ending the turn, before the loop looks at the token.
            ct.ThrowIfCancellationRequested();

            JsonObject? resultObj = null;
            string? turnError = null;
            var isProcessExit = false;

            try
            {
                resultObj = await current.Response;
            }
            catch (RpcErrorException ex)
            {
                _logger.LogError("Gemini ACP session/prompt RPC error ({Code}): {Message}", ex.Code, ex.Message);
                if (IsAuthOrSessionFault(ex))
                {
                    if (IsInvalidSessionError(ex))
                        _sessionFile.Remove();
                    RequestRestart();
                }
                turnError = $"Gemini ACP error ({ex.Code}): {ex.Message}";
                if (ProviderQuotaReader.FromGeminiError(ex.Message, DateTimeOffset.UtcNow) is { } limited)
                {
                    lock (_quotaLock)
                    {
                        _quota = limited;
                        _limitedByError = true;
                    }
                    StartQuotaProbe(force: true);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Gemini ACP process failed mid-turn");
                RequestRestart();
                turnError = $"Gemini ACP process exited unexpectedly: {ex.Message}";
                isProcessExit = true;
            }

            sw.Stop();
            var durationMs = (int)sw.ElapsedMilliseconds;

            if (turnError is not null)
            {
                // The prompts an injection superseded did run and reported usage; it is kept.
                var observedUsage = SumUsage(supersededUsage, null);
                if (usageTurn is not null)
                {
                    _usage?.Complete(usageTurn, ProviderUsageSnapshot.ForGeminiAcp(
                        _config.Model, durationMs, usage: observedUsage, sessionId: sessionId, processGeneration: _processGeneration));
                }

                yield return new AgentProgress
                {
                    EventType = "result",
                    IsSignificant = true,
                    IsErrorResult = true,
                    IsProcessExit = isProcessExit,
                    FinalResult = turnError,
                    Summary = turnError,
                    SessionId = sessionId,
                    Stats = observedUsage is null
                        ? new ExecutionStats { DurationMs = durationMs }
                        : BuildExecutionStats(observedUsage, contextWindow, durationMs),
                };
                yield break;
            }

            _messageCount++;
            _lastActivity = DateTimeOffset.UtcNow;

            var stopReason = resultObj?["stopReason"]?.GetValue<string>() ?? "end_turn";
            var usageObj = SumUsage(supersededUsage, resultObj?["usage"] as JsonObject);
            var finalText = (earlierAnswers.ToString() + segmentText).Trim();
            var isErrorResult = stopReason is not ("end_turn" or "max_tokens");
            if (!isErrorResult)
            {
                lock (_quotaLock)
                {
                    // Clears a limit a failed turn reported; the windows a probe read stay.
                    if (_quota is null || _limitedByError)
                        _quota = ProviderQuotaReader.GeminiOk(DateTimeOffset.UtcNow);
                    // A probe started before this cleared a limit must not bring it back.
                    if (_limitedByError)
                        _quotaEpoch++;
                    _limitedByError = false;
                }
                StartQuotaProbe(force: false);
            }

            if (string.IsNullOrEmpty(finalText) && isErrorResult)
                finalText = $"Gemini turn ended with stopReason '{stopReason}'.";

            var stats = BuildExecutionStats(usageObj, contextWindow, durationMs);

            if (usageObj is not null)
            {
                _logger.LogInformation(
                    "Gemini turn completed (session {SessionId}, stopReason={StopReason}, duration={DurationMs}ms, in={InputTokens}, out={OutputTokens}, cacheRead={CacheReadTokens})",
                    sessionId, stopReason, durationMs, stats.InputTokens, stats.OutputTokens, stats.CacheReadTokens);
            }
            else
            {
                _logger.LogInformation(
                    "Gemini turn completed (session {SessionId}, stopReason={StopReason}, duration={DurationMs}ms)",
                    sessionId, stopReason, durationMs);
            }

            if (usageTurn is not null)
            {
                _usage?.Complete(usageTurn, ProviderUsageSnapshot.ForGeminiAcp(
                    _config.Model,
                    durationMs,
                    usage: usageObj,
                    contextWindow: contextWindow,
                    sessionId: sessionId,
                    processGeneration: _processGeneration));
            }

            yield return new AgentProgress
            {
                EventType = "result",
                IsSignificant = true,
                IsErrorResult = isErrorResult,
                FinalResult = finalText,
                Summary = finalText,
                SessionId = sessionId,
                Stats = stats,
                McpImages = isErrorResult ? null : mcpImages.Images,
                Reacted = reactions.Reacted,
            };
        }
        finally
        {
            // A turn left before its prompts resolved (enumeration stopped early) still has them on
            // the wire: their updates would reach the next turn, so that turn starts a new process.
            if (await TakeTurnPromptsAsync() is { } open && open.Any(p => !p.Response.IsCompleted))
                RequestRestart();
            _activeTurnUpdates = null;
            turnChannel?.Writer.TryComplete();
            _turnLock.Release();
        }
    }

    /// <summary>
    /// Sends the message as another <c>session/prompt</c> on the active session (#673). agy accepts
    /// it while the turn's prompt is in flight, lets a running tool call finish, resolves the earlier
    /// prompt with <c>end_turn</c>, and answers the new one within the same turn.
    /// </summary>
    public async Task<MidTurnInjectionResult> TryInjectMessageAsync(
        string task,
        IReadOnlyList<MessageImage>? images = null,
        IReadOnlyList<MessageDocument>? documents = null,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return MidTurnInjectionResult.NoActiveTurn("Gemini turn is being cancelled.");

        // Checked before any wait: while a turn is starting (the process is being started or the
        // session opened) no turn accepts injection, and the refusal must not wait behind startup.
        if (Volatile.Read(ref _turnPrompts) is not { } openTurn)
            return MidTurnInjectionResult.NoActiveTurn("Gemini has no active turn to steer.");

        try
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                await _promptGate.WaitAsync(ct);
                try
                {
                    // The same turn, still open: never a turn that opened while this call waited.
                    if (!ReferenceEquals(_turnPrompts, openTurn))
                        return MidTurnInjectionResult.NoActiveTurn("Gemini turn ended before the message was written.");
                    if (_process is null || _process.HasExited || _sessionId is null)
                        return MidTurnInjectionResult.NoActiveTurn("Gemini ACP process is not running.");

                    var promptParams = new JsonObject
                    {
                        ["sessionId"] = _sessionId,
                        ["prompt"] = BuildPromptBlocks(task, images, documents),
                    };
                    using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    writeCts.CancelAfter(InjectWriteTimeout);
                    TurnPrompt injected;
                    try
                    {
                        var written = await WriteRequestAsync("session/prompt", promptParams, writeCts.Token);
                        injected = new TurnPrompt(written.Id, AwaitResponseAsync(written));
                    }
                    catch (OperationCanceledException)
                    {
                        // The frame may be half written; the next turn starts a new process.
                        RequestRestart();
                        throw;
                    }
                    openTurn.Add(injected);
                    _lastActivity = DateTimeOffset.UtcNow;
                    return MidTurnInjectionResult.Injected;
                }
                finally
                {
                    _promptGate.Release();
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return MidTurnInjectionResult.NoActiveTurn("Gemini turn is being cancelled.");
        }
        catch (OperationCanceledException)
        {
            return MidTurnInjectionResult.Failed($"Gemini session/prompt write timed out after {InjectWriteTimeout.TotalSeconds:0}s.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return MidTurnInjectionResult.Failed(ex.Message);
        }
    }

    /// <summary>Test seam: stdout items written to the current turn's channel so far.</summary>
    internal long TurnFramesWrittenForTest => Interlocked.Read(ref _turnFramesWritten);

    private void WriteTurnFrame(TurnFrame frame)
    {
        if (_activeTurnUpdates?.Writer.TryWrite(frame) == true)
            Interlocked.Increment(ref _turnFramesWritten);
    }

    /// <summary>Test hook: runs when a turn's prompt resolved, before the turn decides whether to finish.</summary>
    internal Func<Task>? TurnPromptResolvedForTest { get; set; }

    /// <summary>
    /// The prompt written after the one at <paramref name="index"/>, or null after closing the turn to
    /// injection when there is none. Deciding under the gate is what keeps an injection that is
    /// being written at this moment from being left behind on the wire.
    /// </summary>
    private async Task<TurnPrompt?> NextTurnPromptOrCloseAsync(int index)
    {
        if (TurnPromptResolvedForTest is { } hook)
            await hook();
        await _promptGate.WaitAsync(CancellationToken.None);
        try
        {
            if (_turnPrompts is { } prompts && index + 1 < prompts.Count)
                return prompts[index + 1];
            _turnPrompts = null;
            return null;
        }
        finally
        {
            _promptGate.Release();
        }
    }

    /// <summary>Closes the turn to injection and returns its last prompt; null when it was already closed.</summary>
    private async Task<TurnPrompt?> CloseTurnPromptsAsync()
    {
        var prompts = await TakeTurnPromptsAsync();
        return prompts is { Count: > 0 } ? prompts[^1] : null;
    }

    /// <summary>Closes the turn to injection and returns every prompt it had; null when it was already closed.</summary>
    private async Task<List<TurnPrompt>?> TakeTurnPromptsAsync()
    {
        await _promptGate.WaitAsync(CancellationToken.None);
        try
        {
            var prompts = _turnPrompts;
            _turnPrompts = null;
            return prompts;
        }
        finally
        {
            _promptGate.Release();
        }
    }

    /// <summary>The usage of the prompts a turn ran through, summed key by key; null when none reported any.</summary>
    private static JsonObject? SumUsage(List<JsonObject>? superseded, JsonObject? last)
    {
        if (superseded is null)
            return last;
        var sum = new JsonObject();
        foreach (var usage in superseded.Append(last).OfType<JsonObject>())
        {
            foreach (var (key, value) in usage)
            {
                if (ProviderUsageSnapshot.ReadCount(value) is { } count)
                    sum[key] = (ProviderUsageSnapshot.ReadCount(sum[key]) ?? 0) + count;
            }
        }
        return sum.Count == 0 ? null : sum;
    }

    public IAsyncEnumerable<AgentProgress> SendCommandAsync(string command, CancellationToken ct = default) =>
        ExecuteAsync(command, ct: ct);

    public void RequestRestart() => _restartRequested = true;

    /// <summary>
    /// Stops the ACP process and forgets the persisted session (<c>/reset</c>, <c>/stop</c>).
    /// </summary>
    public async Task StopProcessAsync()
    {
        await _sendLock.WaitAsync();
        try
        {
            await StopInternalAsync();
            _sessionFile.Remove();
            _sessionId = null;
            _lastSessionId = null;
            _sessionOrigin = null;
            _newSessionLinePending = false;
            _unsavedSessionHash = null;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Stops an idle ACP process while keeping the persisted session file intact so the next turn
    /// reloads fresh OAuth credentials and resumes via <c>session/load</c>.
    /// </summary>
    public async Task<bool> TryStopProcessAsync()
    {
        if (!await _turnLock.WaitAsync(0))
            return false;

        try
        {
            await _sendLock.WaitAsync();
            try
            {
                await StopInternalAsync();
                _sessionId = null;
                return true;
            }
            finally
            {
                _sendLock.Release();
            }
        }
        finally
        {
            _turnLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _sendLock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _sendLock.Release();
            _turnLock.Dispose();
            _sendLock.Dispose();
            _writeLock.Dispose();
            _promptGate.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Process & Session Lifecycle (called under _sendLock)
    // -------------------------------------------------------------------------

    private async Task EnsureProcessReadyAsync(CancellationToken ct)
    {
        if (!_restartRequested && _process is not null && !_process.HasExited && _sessionId is not null)
            return;

        await StopInternalAsync();
        _restartRequested = false;
        _sessionId = null;

        StartProcess();
        StartQuotaProbe(force: false);

        // 1. ACP initialize handshake
        var initResult = await SendRequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = ClientName,
                ["version"] = ClientVersion,
            },
        }, ct);

        var version = initResult["protocolVersion"]?.GetValue<int>() ?? 0;
        if (version != 1)
            throw new InvalidOperationException($"Unsupported Antigravity ACP protocolVersion: {version}");

        // 2. Assemble system prompt & decide resume vs new session
        var instructions = _promptBuilder.BuildSystemPrompt(out var resumeInstructions);
        var instructionsHash = ProviderSessionFile.HashInstructions(resumeInstructions);
        var decision = _sessionFile.Decide(instructionsHash);

        JsonObject? sessionResult = null;
        if (decision.ResumeId is { } resumeId)
        {
            try
            {
                _logger.LogInformation("Resuming Gemini ACP session {SessionId}", resumeId);
                sessionResult = await SendRequestAsync("session/load", new JsonObject
                {
                    ["sessionId"] = resumeId,
                    ["cwd"] = _config.WorkDir,
                    ["mcpServers"] = new JsonArray(),
                }, ct);

                _sessionId = sessionResult["sessionId"]?.GetValue<string>() ?? resumeId;
                _lastSessionId = _sessionId;
                _sessionOrigin = "resumed";
                _newSessionLinePending = false;
                _unsavedSessionHash = null;
            }
            catch (RpcErrorException ex)
            {
                _logger.LogWarning(
                    "Gemini ACP session/load failed for {SessionId} ({Code}: {Message}); starting a fresh session",
                    resumeId, ex.Code, ex.Message);
                _sessionFile.Remove();
                sessionResult = null;
            }
        }

        if (_sessionId is null)
        {
            _logger.LogInformation("Starting new Gemini ACP session (reason: {Reason})",
                string.IsNullOrEmpty(decision.Reason) ? "resume failed" : decision.Reason);

            var newParams = new JsonObject
            {
                ["cwd"] = _config.WorkDir,
                ["mcpServers"] = new JsonArray(),
            };
            if (!string.IsNullOrWhiteSpace(instructions))
            {
                newParams["_meta"] = new JsonObject
                {
                    ["antigravity"] = new JsonObject
                    {
                        ["systemPrompt"] = new JsonObject
                        {
                            ["append"] = instructions,
                        },
                    },
                };
            }

            sessionResult = await SendRequestAsync("session/new", newParams, ct);
            var createdId = sessionResult["sessionId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(createdId))
                throw new InvalidOperationException("Gemini ACP session/new returned an empty sessionId.");

            _sessionId = createdId;
            _lastSessionId = createdId;
            _sessionOrigin = "new";
            _newSessionLinePending = true;
            // Not saved until its first prompt (#851). A session that was never prompted — after a
            // warmup that failed at its configuration, or a restart before the first turn, in this
            // container or the next — is not resumed: the next start opens a new one, and its first
            // prompt still carries the new-session line.
            _unsavedSessionHash = instructionsHash;
        }

        // 3. Apply configured model (combined slugs such as gemini-4-neon-high set both model and thought_level)
        if (!string.IsNullOrWhiteSpace(_config.Model))
        {
            await SendRequestAsync("session/set_config_option", new JsonObject
            {
                ["sessionId"] = _sessionId,
                ["configId"] = "model",
                ["value"] = _config.Model,
            }, ct);
        }

        if (!string.IsNullOrWhiteSpace(_config.Effort))
        {
            await SendRequestAsync("session/set_config_option", new JsonObject
            {
                ["sessionId"] = _sessionId,
                ["configId"] = "thought_level",
                ["value"] = _config.Effort,
            }, ct);
        }
    }

    internal ProcessStartInfo BuildStartInfo()
    {
        var psi = new ProcessStartInfo
        {
            FileName = CliBin,
            WorkingDirectory = Directory.Exists(_config.WorkDir) ? _config.WorkDir : "/workspace",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("acp");
        psi.ArgumentList.Add("--dangerously-skip-permissions");
        foreach (var arg in _harness.Plan?.GeminiArgs ?? [])
            psi.ArgumentList.Add(arg);

        psi.Environment[DisableAutoUpdateVariable] = "true";
        // Subscription mode never falls back to API-key billing.
        psi.Environment.Remove("GEMINI_API_KEY");
        psi.Environment.Remove("GOOGLE_API_KEY");
        foreach (var (name, value) in _harness.Plan?.GeminiEnv ?? [])
            psi.Environment[name] = value;

        return psi;
    }

    /// <summary>#728: <c>agy -p "/usage" --output-format json</c>, with the ACP process's environment.</summary>
    internal ProcessStartInfo BuildUsageProbeStartInfo()
    {
        var psi = BuildStartInfo();
        psi.ArgumentList.Clear();
        foreach (var arg in new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "10s" })
            psi.ArgumentList.Add(arg);
        return psi;
    }

    /// <summary>Starts a usage probe in the background unless one runs or one ran within the interval.</summary>
    private void StartQuotaProbe(bool force)
    {
        if (!_probeUsage)
            return;
        var now = DateTimeOffset.UtcNow;
        long epoch;
        lock (_quotaLock)
        {
            if (_probeRunning || (!force && now - _lastProbeAt < QuotaProbeInterval))
                return;
            _probeRunning = true;
            _lastProbeAt = now;
            epoch = _quotaEpoch;
        }
        QuotaProbeForTests = Task.Run(() => RunQuotaProbeAsync(epoch));
    }

    private async Task RunQuotaProbeAsync(long epoch)
    {
        try
        {
            if (ProviderQuotaReader.FromGeminiUsage(await ReadUsageAsync(), DateTimeOffset.UtcNow) is { } quota)
            {
                lock (_quotaLock)
                {
                    if (epoch == _quotaEpoch && (!_limitedByError || quota.Status == ProviderQuota.Limited))
                        _quota = quota;
                }
            }
        }
        catch (Exception ex)
        {
            // Best effort: the type only, never the output, which names the account.
            _logger.LogDebug("Gemini usage probe failed ({Error})", ex.GetType().Name);
        }
        finally
        {
            lock (_quotaLock)
                _probeRunning = false;
        }
    }

    /// <summary>The probe's stdout when it exits 0 within the timeout; null otherwise. Stderr is read, never logged.</summary>
    private async Task<string?> ReadUsageAsync()
    {
        using var process = _processStarter(BuildUsageProbeStartInfo());
        if (process is null)
            return null;
        using var cts = new CancellationTokenSource(QuotaProbeTimeout);
        try
        {
            try { process.StandardInput.Close(); } catch { }
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            await stderr;
            return process.ExitCode == 0 ? await stdout : null;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    private void StartProcess()
    {
        var process = _processStarter(BuildStartInfo())
            ?? throw new InvalidOperationException($"Failed to start '{CliBin} acp'.");

        _process = process;
        _stdin = process.StandardInput;
        _processGeneration++;
        _pendingRequests = new ConcurrentDictionary<long, TaskCompletionSource<RpcOutcome>>();
        _readerCts = new CancellationTokenSource();
        var readerToken = _readerCts.Token;

        _stdoutTask = Task.Run(() => ReadStdoutLoopAsync(process, readerToken), CancellationToken.None);
        _stderrTask = Task.Run(() => ReadStderrLoopAsync(process, readerToken), CancellationToken.None);
    }

    private async Task StopInternalAsync()
    {
        var proc = _process;
        var cts = _readerCts;
        var stdin = _stdin;

        _process = null;
        _stdin = null;
        _readerCts = null;
        _messageCount = 0;

        try { cts?.Cancel(); } catch { }
        try { stdin?.Close(); } catch { }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    using var waitCts = new CancellationTokenSource(ProcessExitTimeout);
                    try { await proc.WaitForExitAsync(waitCts.Token); } catch { }
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        FailAllPendingRequests(new IOException("Gemini ACP process stopped."));

        if (_stdoutTask is not null)
        {
            try { await _stdoutTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            _stdoutTask = null;
        }
        if (_stderrTask is not null)
        {
            try { await _stderrTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            _stderrTask = null;
        }

        cts?.Dispose();
    }

    // -------------------------------------------------------------------------
    // JSON-RPC 2.0 Transport
    // -------------------------------------------------------------------------

    private async Task<JsonObject> SendRequestAsync(string method, JsonObject @params, CancellationToken ct)
    {
        var (id, pending) = await WriteRequestAsync(method, @params, ct);

        using var reg = ct.Register(() =>
        {
            if (_pendingRequests.TryRemove(id, out var removed))
                removed.TrySetCanceled(ct);
        });

        return Unwrap(await pending.Task);
    }

    /// <summary>Writes a request and returns its pending response, without waiting for it.</summary>
    private async Task<(long Id, TaskCompletionSource<RpcOutcome> Pending)> WriteRequestAsync(
        string method, JsonObject @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<RpcOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = tcs;

        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params,
        };

        try
        {
            await WriteFrameAsync(frame, ct);
        }
        catch
        {
            _pendingRequests.TryRemove(id, out _);
            throw;
        }

        return (id, tcs);
    }

    private static async Task<JsonObject> AwaitResponseAsync((long Id, TaskCompletionSource<RpcOutcome> Pending) request) =>
        Unwrap(await request.Pending.Task);

    private static JsonObject Unwrap(RpcOutcome outcome)
    {
        if (outcome.TransportError is not null)
            throw outcome.TransportError;
        if (outcome.RpcError is not null)
            throw outcome.RpcError;
        return outcome.Result ?? new JsonObject();
    }

    private async Task SendCancelBestEffortAsync(string sessionId)
    {
        try
        {
            var frame = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/cancel",
                ["params"] = new JsonObject { ["sessionId"] = sessionId },
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await WriteFrameAsync(frame, cts.Token);
        }
        catch
        {
            // Best effort only.
        }
    }

    private async Task WriteFrameAsync(JsonObject frame, CancellationToken ct)
    {
        var stdin = _stdin ?? throw new IOException("Gemini ACP stdin is closed.");
        var line = frame.ToJsonString();

        await _writeLock.WaitAsync(ct);
        try
        {
            await stdin.WriteLineAsync(line.AsMemory(), ct);
            await stdin.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(Process process, CancellationToken ct)
    {
        try
        {
            var reader = process.StandardOutput;
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Ignoring malformed JSON line from Gemini ACP stdout");
                    continue;
                }

                if (node is not JsonObject msg)
                    continue;

                var hasId = msg.TryGetPropertyValue("id", out var idNode) && idNode is not null;
                var method = msg["method"]?.GetValue<string>();

                // Server-initiated request (has both method and id)
                if (method is not null && hasId)
                {
                    await HandleServerRequestAsync(idNode!, method, msg["params"] as JsonObject, ct);
                    continue;
                }

                // Notification (method, no id)
                if (method is not null)
                {
                    if (method == "session/update" && msg["params"] is JsonObject updateParams)
                    {
                        WriteTurnFrame(new TurnFrame(updateParams, 0));
                    }
                    continue;
                }

                // Response to our request (id, no method)
                if (hasId && TryReadLong(idNode, out var respId) && _pendingRequests.TryRemove(respId, out var tcs))
                {
                    if (msg["error"] is JsonObject errObj)
                    {
                        var code = errObj["code"]?.GetValue<int>() ?? -1;
                        var message = errObj["message"]?.GetValue<string>() ?? "Unknown RPC error";
                        tcs.TrySetResult(RpcOutcome.FromRpcError(new RpcErrorException(code, message)));
                    }
                    else
                    {
                        tcs.TrySetResult(RpcOutcome.FromResult(msg["result"] as JsonObject ?? new JsonObject()));
                    }
                    // After the outcome is set: the turn reads a prompt's completion at its place
                    // between the updates, and finds the outcome there.
                    WriteTurnFrame(new TurnFrame(null, respId));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gemini ACP stdout reader terminated with error");
        }
        finally
        {
            FailAllPendingRequests(new IOException("Gemini ACP stdout closed unexpectedly."));
            _activeTurnUpdates?.Writer.TryComplete();
        }
    }

    private async Task HandleServerRequestAsync(JsonNode idNode, string method, JsonObject? @params, CancellationToken ct)
    {
        JsonObject response;
        if (method == "session/request_permission")
        {
            var optionId = PickAllowOptionId(@params);
            var outcome = optionId is not null
                ? new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId }
                : new JsonObject { ["outcome"] = "cancelled" };

            response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode.DeepClone(),
                ["result"] = new JsonObject { ["outcome"] = outcome },
            };
        }
        else
        {
            response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = $"Method not supported by Fleet ACP client: {method}",
                },
            };
        }

        try { await WriteFrameAsync(response, ct); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to answer Gemini ACP server request {Method}", method); }
    }

    private static string? PickAllowOptionId(JsonObject? @params)
    {
        if (@params?["options"] is not JsonArray options || options.Count == 0)
            return null;

        string? fallback = null;
        foreach (var item in options)
        {
            if (item is not JsonObject opt)
                continue;
            var id = opt["optionId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id))
                continue;
            fallback ??= id;
            var kind = opt["kind"]?.GetValue<string>();
            if (kind is "allow_always" or "allow_once")
                return id;
        }
        return fallback;
    }

    private async Task ReadStderrLoopAsync(Process process, CancellationToken ct)
    {
        try
        {
            var reader = process.StandardError;
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                    break;
                if (!string.IsNullOrWhiteSpace(line))
                    _logger.LogDebug("[agy acp stderr] {Line}", line);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Gemini ACP stderr reader exited");
        }
    }

    private void FailAllPendingRequests(Exception ex)
    {
        foreach (var (id, _) in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(id, out var tcs))
                tcs.TrySetResult(RpcOutcome.FromTransportError(ex));
        }
    }

    // -------------------------------------------------------------------------
    // Update Parsing & Prompt Construction
    // -------------------------------------------------------------------------

    private static JsonArray BuildPromptBlocks(
        string promptText,
        IReadOnlyList<MessageImage>? images,
        IReadOnlyList<MessageDocument>? documents)
    {
        var blocks = new JsonArray();
        var textBuilder = new StringBuilder(promptText);

        if (images is { Count: > 0 })
        {
            foreach (var img in images)
            {
                if (!string.IsNullOrWhiteSpace(img.FilePath) &&
                    !promptText.Contains(img.FilePath, StringComparison.Ordinal))
                {
                    textBuilder.Append($"\n[image attachment: {img.FilePath}]");
                }
            }
        }

        if (documents is { Count: > 0 })
        {
            foreach (var doc in documents)
            {
                if (!string.IsNullOrWhiteSpace(doc.FilePath) &&
                    !promptText.Contains(doc.FilePath, StringComparison.Ordinal))
                {
                    textBuilder.Append($"\n[document attachment: {doc.FilePath}]");
                }
            }
        }

        blocks.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = textBuilder.ToString(),
        });

        // ACP advertises promptCapabilities.image = true: attach inline image bytes when present.
        if (images is { Count: > 0 })
        {
            foreach (var img in images)
            {
                if (img.Bytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(img.MimeType))
                {
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["data"] = Convert.ToBase64String(img.Bytes),
                        ["mimeType"] = img.MimeType,
                    });
                }
            }
        }

        return blocks;
    }

    private AgentProgress? ProcessUpdate(
        JsonObject updateParams,
        string sessionId,
        StringBuilder segmentText,
        HashSet<string> reportedTools,
        TurnMcpImages mcpImages,
        TurnReactions reactions,
        ref long? contextWindow)
    {
        var updateSessionId = updateParams["sessionId"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(updateSessionId) && !string.Equals(updateSessionId, sessionId, StringComparison.Ordinal))
            return null;

        if (updateParams["update"] is not JsonObject update)
            return null;

        var kind = update["sessionUpdate"]?.GetValue<string>();
        switch (kind)
        {
            case "agent_message_chunk":
            {
                if (update["content"] is JsonObject content &&
                    content["type"]?.GetValue<string>() == "text" &&
                    content["text"]?.GetValue<string>() is { } text)
                {
                    segmentText.Append(text);
                }
                return null;
            }

            case "tool_call":
            case "tool_call_update":
            {
                // ACP may expose the native MCP result as rawOutput. Do not interpret
                // text, prompts, or unrelated ACP content as an image result.
                if (update["status"]?.GetValue<string>() == "completed"
                    && update["rawOutput"] is JsonObject rawOutput)
                    mcpImages.Capture(rawOutput["content"] as JsonArray);

                var toolCallId = update["toolCallId"]?.GetValue<string>();
                if (IsReactionCall(update))
                    reactions.Started(toolCallId);
                if (update["status"]?.GetValue<string>() == "completed")
                    reactions.Finished(toolCallId, update["rawOutput"] ?? update["content"]);

                if (!string.IsNullOrEmpty(toolCallId) && !reportedTools.Add(toolCallId))
                    return null;

                // ACP titles may contain arguments; only the tool name goes to client progress.
                var name = update["name"]?.GetValue<string>();
                var toolName = string.IsNullOrWhiteSpace(name) ? "tool" : name;
                var toolArgs = FormatToolArgs(update);
                var isPrivateSend = SendToolLog.IsPrivateSendTool(update.ToJsonString());
                var argsPreview = FormatToolArgsForLog(update, toolArgs, _config.ToolArgsTruncateLength);
                // The whole update is searched: an MCP call can come through call_mcp_tool, or without a
                // name, and then only its arguments or its title say which tool it is.
                _logger.LogInformation("[gemini tool_use:{Tool}] {Args}", toolName, isPrivateSend ? SendToolLog.NotLogged : argsPreview);

                string? narration = null;
                if (segmentText.Length > 0)
                {
                    var candidate = segmentText.ToString().Trim();
                    segmentText.Clear();
                    if (!string.IsNullOrEmpty(candidate))
                        narration = candidate;
                }

                var exposedArgs = isPrivateSend ? null : toolArgs;
                return new AgentProgress
                {
                    EventType = "tool_use",
                    IsSignificant = true,
                    ToolName = toolName,
                    ToolArgs = exposedArgs,
                    Narration = narration,
                    Summary = string.IsNullOrEmpty(exposedArgs) ? $"Using {toolName}" : $"Using {toolName}: {exposedArgs}",
                    SessionId = sessionId,
                };
            }

            case "usage_update":
            {
                if (ProviderUsageSnapshot.ReadCount(update["size"]) is { } size && size > 0)
                    contextWindow = size;
                return null;
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// Whether a call is the chat service's <c>set_reaction</c> (#878): under its own name, through
    /// <c>call_mcp_tool</c>, or named only by its title.
    /// </summary>
    private static bool IsReactionCall(JsonObject update)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var input = (update["args"] ?? update["rawInput"]) as JsonObject;
        return Text(update["name"]) == TurnReactions.Tool
            || (Text(input?["ServerName"]) == SignIn.SendServer && Text(input?["ToolName"]) == SignIn.SetReactionTool)
            || Text(update["title"]) == $"{SignIn.SendServer}/{SignIn.SetReactionTool}";
    }

    private static string FormatToolArgs(JsonObject update)
    {
        var input = update["args"] ?? update["rawInput"];
        if (input is JsonObject obj)
        {
            if (obj["CommandLine"]?.GetValue<string>() is { Length: > 0 } cmdLine)
                return cmdLine;
            if (obj["command"]?.GetValue<string>() is { Length: > 0 } cmd)
                return cmd;
            if (obj["Path"]?.GetValue<string>() is { Length: > 0 } path)
                return path;
            if (obj["path"]?.GetValue<string>() is { Length: > 0 } lowerPath)
                return lowerPath;
            return obj.ToJsonString();
        }
        return update["title"]?.GetValue<string>() ?? "";
    }

    internal static string FormatToolArgsForLog(JsonObject update, string toolArgs, int configuredLimit)
    {
        string raw;
        try
        {
            var input = update["args"] ?? update["rawInput"];
            if (input is JsonObject obj
                && obj["CommandLine"]?.GetValue<string>() is not { Length: > 0 }
                && obj["command"]?.GetValue<string>() is not { Length: > 0 }
                && obj["Path"]?.GetValue<string>() is not { Length: > 0 }
                && obj["path"]?.GetValue<string>() is not { Length: > 0 })
            {
                raw = RedactJsonNode(obj, 0)?.ToJsonString() ?? "";
            }
            else
            {
                raw = ScrubInlineSecrets(toolArgs);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return "[REDACTED]";
        }

        var singleLine = raw.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        var limit = configuredLimit > 0
            ? Math.Min(configuredLimit, ToolArgsLogPreviewMaxChars)
            : ToolArgsLogPreviewMaxChars;
        return singleLine.Length > limit
            ? singleLine[..TextTruncation.SafeCutIndex(singleLine, limit)] + "…"
            : singleLine;
    }

    private static JsonNode? RedactJsonNode(JsonNode? node, int depth)
    {
        if (node is null)
            return null;
        if (depth >= MaxRedactDepth)
            return JsonValue.Create("[REDACTED]");

        if (node is JsonObject obj)
        {
            var sanitized = new JsonObject();
            foreach (var (key, value) in obj)
            {
                sanitized[key] = IsSensitiveArgKey(key)
                    ? JsonValue.Create("[REDACTED]")
                    : RedactJsonNode(value, depth + 1);
            }
            return sanitized;
        }

        if (node is JsonArray arr)
        {
            var sanitized = new JsonArray();
            foreach (var item in arr)
                sanitized.Add(RedactJsonNode(item, depth + 1));
            return sanitized;
        }

        if (node is JsonValue val && val.TryGetValue<string>(out var s))
            return JsonValue.Create(ScrubInlineSecrets(s));

        return node.DeepClone();
    }

    private static string ScrubInlineSecrets(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var bounded = text.Length > MaxRedactInputChars
            ? text[..TextTruncation.SafeCutIndex(text, MaxRedactInputChars)] + "…"
            : text;

        try
        {
            var scrubbed = UrlCredentialsRegex.Replace(bounded, "$1[REDACTED]$3");
            scrubbed = AuthSchemeRegex.Replace(scrubbed, "$1 [REDACTED]");
            scrubbed = KeyValueSecretRegex.Replace(scrubbed, "$1[REDACTED]");
            scrubbed = FlagSecretRegex.Replace(scrubbed, "$1[REDACTED]");
            return scrubbed;
        }
        catch (RegexMatchTimeoutException)
        {
            return "[REDACTED]";
        }
    }

    private static bool IsSensitiveArgKey(string key)
    {
        foreach (var marker in SensitiveArgKeyMarkers)
        {
            if (key.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static ExecutionStats BuildExecutionStats(
        JsonObject? usageObj, long? contextWindow, int durationMs) => new()
    {
        InputTokens = (int)(ProviderUsageSnapshot.ReadCount(usageObj?["inputTokens"]) ?? 0),
        OutputTokens = (int)(ProviderUsageSnapshot.ReadCount(usageObj?["outputTokens"]) ?? 0),
        CacheReadTokens = (int)(ProviderUsageSnapshot.ReadCount(usageObj?["cachedReadTokens"]) ?? 0),
        CacheCreationTokens = (int)(ProviderUsageSnapshot.ReadCount(usageObj?["cachedWriteTokens"]) ?? 0),
        ContextWindow = (int)(contextWindow ?? 0),
        NumTurns = 1,
        DurationMs = durationMs,
    };

    private static bool IsAuthOrSessionFault(RpcErrorException ex) =>
        ex.Code is -32000 or -32603 || IsInvalidSessionError(ex);

    private static bool IsInvalidSessionError(RpcErrorException ex) =>
        ex.Message.Contains("session", StringComparison.OrdinalIgnoreCase) &&
        (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("unknown", StringComparison.OrdinalIgnoreCase));

    private static bool TryReadLong(JsonNode? node, out long value)
    {
        if (node is JsonValue v && v.TryGetValue<long>(out value))
            return true;
        value = 0;
        return false;
    }

    private sealed class RpcErrorException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    /// <summary>One <c>session/prompt</c> of the open turn: its request id and its response.</summary>
    private sealed record TurnPrompt(long Id, Task<JsonObject> Response);

    /// <summary>
    /// One stdout item of the open turn, in stdout order: a <c>session/update</c>, or the id of a
    /// request whose response arrived (<see cref="ResolvedId"/>; request ids start at 1).
    /// </summary>
    private readonly record struct TurnFrame(JsonObject? Update, long ResolvedId);

    private readonly record struct RpcOutcome(JsonObject? Result, RpcErrorException? RpcError, Exception? TransportError)
    {
        public static RpcOutcome FromResult(JsonObject result) => new(result, null, null);
        public static RpcOutcome FromRpcError(RpcErrorException error) => new(null, error, null);
        public static RpcOutcome FromTransportError(Exception error) => new(null, null, error);
    }
}
