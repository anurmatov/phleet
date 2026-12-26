using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services.HostedProviders;
using Fleet.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Services;

/// <summary>
/// Manages a persistent <c>codex app-server --listen stdio://</c> process and
/// speaks the JSON-RPC 2.0 protocol over stdin/stdout.
/// Threads are saved by codex (<c>ephemeral: false</c>) and the current one is named in the
/// session file (<see cref="ProviderSessionFile"/>): when the process dies, is restarted or the
/// container is replaced, the next start resumes that thread with <c>thread/resume</c> while the
/// instructions and the model provider are the same, and starts a new thread otherwise.
/// </summary>
public sealed class CodexExecutor : IAgentExecutor
{
    private readonly AgentOptions _config;
    private readonly PromptBuilder _promptBuilder;
    private readonly AgentHarness _harness;
    private readonly ILogger<CodexExecutor> _logger;
    private readonly string _normalizedAttachmentDir;

    private Process? _process;
    private StreamWriter? _stdin;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private ConcurrentDictionary<long, TaskCompletionSource<RpcOutcome>> _pendingRequests = new();
    private Channel<JsonObject>? _notificationChannel;
    private CancellationTokenSource? _readerCts;
    private long _nextRequestId;

    // Resolved once from AgentOptions.Model and the environment — see SplitLocalModel.
    // Null provider means a frontier model, which is every agent that does not opt in.
    private readonly string? _localModelProvider;
    private readonly string _threadModel;
    private readonly string? _ossBaseUrl;
    // True when _ossBaseUrl is Agent:CodexOssBaseUrl (#382), which StartProcessAsync sets on the
    // codex child; false when it is the CODEX_OSS_BASE_URL the child inherits (legacy Env Ref).
    private readonly bool _ossBaseUrlFromConfig;
    private readonly string? _inheritedOssBaseUrl;
    private bool _ossOverrideWarningLogged;

    // #382 observability, local provider only: one window report per thread, one line per compaction.
    private bool _contextWindowReported;
    private string? _compactionTurnId;
    private int _compactedNotices;
    private int _compactionItems;

    // Hosted provider (#335), resolved once from AgentOptions.Model. Null for every agent that
    // does not name a hosted prefix, and then nothing below differs from before.
    private readonly HostedModelProvider? _hostedProvider;
    private readonly HostedProviderAdapterHost? _adapterHost;
    private bool _effortWarningLogged;

    private string? _threadId;

    // The session file, and what the last start decided. All under _sendLock.
    private readonly ProviderSessionFile _sessionFile;
    // A new thread has started and no turn has carried PromptAssembler.NewSessionLine yet.
    private bool _newSessionLinePending;
    private string? _sessionOrigin;
    // Why the last thread/resume failed when the app-server did not survive it: the reason of the
    // new thread the next start attempt begins.
    private string? _resumeFailure;
    // A thread /reset or /stop turned away from. The next new thread replaces it, and it is then
    // deleted like any replaced thread.
    private string? _forgottenThreadId;

    private volatile string? _activeTurnId;
    private volatile string? _commandTurnId;
    private ThreadTokenUsageSnapshot? _lastTurnUsage;

    // Usage feed: the current turn, the thread's last reported cumulative total for it, and how many
    // app-server processes have started (a new one's first row is a reset, also when it resumes
    // the thread: nothing says the totals it reports go on from the ones before).
    private readonly UsageReporter? _usage;
    private UsageTurn? _usageTurn;
    private JsonObject? _usageTotal;
    private long? _usageContextWindow;
    private long _processGeneration;
    private int _messageCount;
    // Accumulates assistant text from item/completed notifications of type "agentMessage".
    // Production codex app-server delivers the reply text here — NOT in turn.items of
    // turn/completed (turn.items is always empty on the real wire protocol).
    // Reset at the start of every new turn and cleared on process stop.
    private string _currentTurnAssistantText = "";
    // The latest completed assistant message of the running turn that nothing has followed yet.
    // A tool item starting after it proves it was a mid-turn message, and that item's event carries
    // it out as AgentProgress.Narration. The turn's last message is never followed by a tool, so
    // the answer is never sent this way (#286).
    private string? _pendingNarration;
    // The ids of the running turn's tool items already reported as a tool_use. A tool item that
    // completes without being in here is reported then. Replaced, never cleared in place: only the
    // turn reader adds to it.
    private HashSet<string> _reportedToolItems = new(StringComparer.Ordinal);
    private DateTimeOffset _lastActivity = DateTimeOffset.MinValue;
    private volatile bool _restartRequested;
    private volatile bool _turnHasFinalAnswerPhase;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;

    // #726: the latest rate-limit snapshot codex reported, and whether a new app-server is asked
    // for one once at start. Only on codex's own (ChatGPT) provider: a hosted or local model has none.
    private volatile ProviderQuota? _quota;
    private JsonObject? _codexRateLimits; // the merged snapshot _quota was read from; under _quotaLock
    private long _rateLimitsReadId;       // the latest startup read's request id; its answer is applied on stdout
    private readonly object _quotaLock = new();
    private readonly bool _readRateLimitsAtStart;
    private static readonly TimeSpan RateLimitReadTimeout = TimeSpan.FromSeconds(3);
    internal const string RateLimitsReadMethod = "account/rateLimits/read";
    internal const string RateLimitsUpdatedMethod = "account/rateLimits/updated";

    private const string CodexBin = "codex";
    internal const string OssBaseUrlEnvVar = "CODEX_OSS_BASE_URL";
    private const string InitializedMethod = "initialized";
    private const string ThreadShellCommandMethod = "thread/shellCommand";
    private const string ClientName = "phleet";
    private const string ClientVersion = "0.1.0";
    private const int StartupRetryBudget = 3;
    private static readonly TimeSpan InterruptDrainTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TurnSteerTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ThreadDeleteTimeout = TimeSpan.FromSeconds(5);

    public string? LastSessionId => _threadId;
    public DateTimeOffset LastActivity => _lastActivity;
    public bool IsProcessWarm => _process is not null && !_process.HasExited && _messageCount > 0;

    /// <summary>The thread holds the conversation, in this process and across a resume.</summary>
    public bool KeepsConversation => true;

    public string? SessionOrigin => _sessionOrigin;

    /// <inheritdoc />
    public ProviderQuota? Quota => _quota;

    private bool OnCodexOwnProvider => _hostedProvider is null && _localModelProvider is null;

    /// <summary>
    /// Always returns empty for codex-provider agents. The codex app-server v2 protocol's
    /// <c>item/started</c>/<c>item/completed</c> notifications do not map to Claude's
    /// background-subagent task semantics. <c>/status</c> and <c>/cancel_bg</c> commands
    /// will report no background tasks for this provider.
    /// </summary>
    public IReadOnlyCollection<BackgroundTaskInfo> GetActiveBackgroundTasks() =>
        Array.Empty<BackgroundTaskInfo>();

    public Task<bool> CancelBackgroundTaskAsync(string taskId, CancellationToken ct = default) =>
        Task.FromResult(false);

    public CodexExecutor(
        IOptions<AgentOptions> config,
        IOptions<TelegramOptions> telegramConfig,
        PromptBuilder promptBuilder,
        ILogger<CodexExecutor> logger,
        HostedProviderAdapterHost? adapterHost = null,
        AgentHarness? harness = null,
        UsageReporter? usage = null)
        : this(config, telegramConfig, promptBuilder, logger, Process.Start, adapterHost: adapterHost, harness: harness, usage: usage,
            readRateLimitsAtStart: true)
    {
    }

    internal CodexExecutor(
        IOptions<AgentOptions> config,
        IOptions<TelegramOptions> telegramConfig,
        PromptBuilder promptBuilder,
        ILogger<CodexExecutor> logger,
        Func<ProcessStartInfo, Process?> processStarter,
        Func<string, string?>? environmentReader = null,
        HostedProviderAdapterHost? adapterHost = null,
        AgentHarness? harness = null,
        UsageReporter? usage = null,
        bool readRateLimitsAtStart = false)
    {
        _config = config.Value;
        _readRateLimitsAtStart = readRateLimitsAtStart;
        _promptBuilder = promptBuilder;
        _logger = logger;
        _usage = usage;
        _harness = harness ?? new AgentHarness(_config, environmentReader ?? Environment.GetEnvironmentVariable, logger);
        _normalizedAttachmentDir = Path.GetFullPath(telegramConfig.Value.AttachmentDir);
        _processStarter = processStarter;

        // Resolved here and validated in EnsureProcessReadyAsync rather than thrown from the
        // constructor, so a misconfigured model surfaces as a named startup failure instead of a
        // DI resolution error with no agent name in it.
        (_localModelProvider, _threadModel) = SplitLocalModel(_config.Model);
        // #460: a family alias (sol, terra, luna) runs the id HarnessDefaults maps it to; any other
        // model is sent as stored.
        if (_harness.Plan?.CodexModel is { } resolvedAlias)
            _threadModel = resolvedAlias;
        _inheritedOssBaseUrl = (environmentReader ?? Environment.GetEnvironmentVariable)(OssBaseUrlEnvVar);
        _ossBaseUrlFromConfig = !string.IsNullOrEmpty(_config.CodexOssBaseUrl);
        _ossBaseUrl = _ossBaseUrlFromConfig ? _config.CodexOssBaseUrl : _inheritedOssBaseUrl;

        // The hosted prefixes never overlap the local ones, so at most one of the two is set.
        if (HostedModelProviders.TryResolve("codex", _config.Model, out var hosted, out var bareModel))
        {
            _hostedProvider = hosted;
            _threadModel = bareModel;
        }
        _adapterHost = adapterHost;

        // A thread is resumed only on the model provider it was started on: the id codex is told
        // (hosted, local), or its own default when it is told none.
        _sessionFile = new ProviderSessionFile(
            _config.WorkDir, AgentProviders.Codex,
            _hostedProvider?.CodexProviderId ?? _localModelProvider ?? ProviderSessionFile.Cloud,
            logger);
    }

    /// <summary>
    /// Splits an <c>ollama/…</c> or <c>lmstudio/…</c> model string into the codex
    /// <c>modelProvider</c> id and the bare model id it names.
    /// </summary>
    /// <remarks>
    /// Any other string — including one that merely contains a slash, such as <c>owl/t-lite</c> —
    /// comes back unchanged with a null provider. That is deliberate: an unprefixed model must
    /// produce exactly the <c>thread/start</c> payload it produced before this existed.
    /// <para>
    /// The algorithm lives in <see cref="CodexLocalModelProviders.Split"/>, so the orchestrator's
    /// codex local-model check (#382 C1) and the startup gate split a model exactly as this does.
    /// </para>
    /// </remarks>
    internal static (string? Provider, string Model) SplitLocalModel(string model) =>
        CodexLocalModelProviders.Split(model);

    /// <summary>
    /// Describes the configuration fault in a codex agent whose model names a local provider but
    /// has no <c>CODEX_OSS_BASE_URL</c> to reach it, or null when the pair is sound.
    /// </summary>
    /// <remarks>
    /// Shared by the host-start check in <c>Program.cs</c> — which refuses to start the host, so
    /// the container is visibly down rather than up and unable to answer — and by
    /// <see cref="EnsureProcessReadyAsync"/>, which backstops the CLI and test paths.
    /// </remarks>
    internal static string? DescribeLocalModelFault(string model, string? ossBaseUrl)
    {
        var (provider, _) = SplitLocalModel(model);
        if (provider is null || !string.IsNullOrWhiteSpace(ossBaseUrl))
            return null;

        return $"Model '{model}' selects the local codex provider '{provider}', but "
             + $"{OssBaseUrlEnvVar} is unset or blank. Set it to the inference server's "
             + "OpenAI-compatible base URL, e.g. http://host.docker.internal:11434/v1. There is "
             + "no default: codex would resolve localhost, which inside a container is the "
             + "container itself.";
    }

    /// <summary>
    /// Starts the app-server and opens or resumes its thread, with no <c>turn/start</c> (#851): the
    /// thread holds nothing new, and its first real turn still carries the new-session line.
    /// </summary>
    public async Task WarmupAsync(CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            await EnsureProcessReadyAsync(ct);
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

        // Serialize concurrent ExecuteAsync calls: the second caller waits here until
        // the first turn completes, mirroring ClaudeExecutor's _sendLock.WaitAsync pattern.
        // This replaces the previous single-flight throw (G2 deviation) with graceful queuing.
        await _turnLock.WaitAsync(ct);

        string? turnId = null;
        var relay = new TurnRelay();
        var (forwardedPaths, skippedCount) = CollectImagePaths(images);

        Exception? startupError = null;

        try
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                await EnsureProcessReadyAsync(ct);

                if (_activeTurnId is { } staleTurnId)
                {
                    // /run streams outside _turnLock. Its live id is not stale.
                    if (staleTurnId == _commandTurnId)
                        throw new InvalidOperationException("CodexExecutor: _activeTurnId non-null despite _turnLock held — state corruption.");

                    _logger.LogError("codex_stale_turn_at_start: turnId={TurnId} path=task", staleTurnId);
                    RequestRestart();
                    await AbandonTurnAsync(staleTurnId, "task", "stale_at_start");
                    await EnsureProcessReadyAsync(ct);
                }

                // The first turn of a new thread says so; a resumed thread gets nothing extra.
                var withNewSessionLine = _newSessionLinePending;
                var startParams = new JsonObject
                {
                    ["threadId"] = _threadId!,
                    ["input"] = BuildUserInputs(
                        withNewSessionLine ? PromptAssembler.WithNewSessionLine(task) : task, forwardedPaths),
                };
                var codexEffort = FilterEffortForProvider(MapEffortToCodex(_config.Effort));
                if (codexEffort is not null)
                    startParams["effort"] = codexEffort;

                _logger.LogDebug("codex turn/start: effort={Effort}, inputCount={InputCount}",
                    codexEffort, startParams["input"]!.AsArray().Count);
                var usageTurn = _usage?.BeginTurn();
                var response = await SendRequestAsync("turn/start", startParams, ct);
                var turn = response.RequireObject("turn");
                turnId = turn.RequireString("id");
                if (withNewSessionLine)
                    _newSessionLinePending = false;
                _activeTurnId = turnId;
                _turnHasFinalAnswerPhase = false;
                _lastTurnUsage = null;
                _usageTurn = usageTurn;
                _usageTotal = null;
                _usageContextWindow = null;
                _currentTurnAssistantText = "";
                ResetTurnItems();
            }
            catch (RpcErrorException ex)
            {
                // Catch all RPC errors per G6 mapping table. Session errors trigger a cold
                // restart so the next task begins with a fresh thread.
                LogRpcError(ex);
                if (ex.IsSessionError) RestartWithNewThread();
                startupError = ex;
            }
            finally
            {
                _sendLock.Release();
            }

            if (startupError is not null)
            {
                yield return BuildRpcErrorProgress((RpcErrorException)startupError);
                yield break;
            }

            if (skippedCount > 0)
            {
                yield return new AgentProgress
                {
                    EventType = "warning",
                    Summary = $"Codex: {skippedCount} image(s) skipped — no persisted file path or file not found.",
                    IsSignificant = true,
                };
            }

            await foreach (var progress in RelayTurnAsync(StreamTurnAsync(turnId!, ct), relay, ct))
                yield return progress;
        }
        finally
        {
            if (turnId is not null && _activeTurnId == turnId)
                await AbandonOwnedTurnAsync(turnId, "task", relay.AbandonReason, acquireTurnLock: false);
            _turnLock.Release();
        }
    }

    /// <summary>Why a turn's stream stopped, for the abandon log when the turn is still active.</summary>
    private sealed class TurnRelay
    {
        /// <summary>
        /// <c>consumer_exit</c> until the stream itself says otherwise: it ended without a terminal
        /// (<c>stream_ended</c>) or it threw (<c>producer_exception</c>).
        /// </summary>
        public string AbandonReason { get; set; } = "consumer_exit";
    }

    /// <summary>
    /// The one read loop behind a task turn (<see cref="ExecuteAsync"/>) and a shell command
    /// (<see cref="SendCommandAsync"/>): relays the turn's progress until its terminal result,
    /// stamps the activity time on every event and records in <paramref name="relay"/> why the
    /// stream stopped. The caller's <c>finally</c> reads that after this enumerator is disposed.
    /// </summary>
    private async IAsyncEnumerable<AgentProgress> RelayTurnAsync(
        IAsyncEnumerable<AgentProgress> turn, TurnRelay relay,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = turn.GetAsyncEnumerator(ct);
        while (true)
        {
            bool moved;
            try { moved = await stream.MoveNextAsync(); }
            catch
            {
                relay.AbandonReason = "producer_exception";
                throw;
            }
            if (!moved)
            {
                relay.AbandonReason = "stream_ended";
                break;
            }
            _lastActivity = DateTimeOffset.UtcNow;
            yield return stream.Current;
            if (stream.Current.FinalResult is not null) yield break;
        }
    }

    public async Task<MidTurnInjectionResult> TryInjectMessageAsync(
        string task,
        IReadOnlyList<MessageImage>? images = null,
        IReadOnlyList<MessageDocument>? documents = null,
        CancellationToken ct = default)
    {
        if (_turnHasFinalAnswerPhase)
            return MidTurnInjectionResult.NoActiveTurn("Codex turn has already emitted its final answer (phase=final_answer); injecting now cannot affect the current turn's response.");

        if (_threadId is null || _activeTurnId is null || _process is null || _process.HasExited)
            return MidTurnInjectionResult.NoActiveTurn("Codex has no active turn to steer.");

        var expectedTurnId = _activeTurnId;
        var (forwardedPaths, _) = CollectImagePaths(images);
        var steerParams = new JsonObject
        {
            ["threadId"] = _threadId,
            ["expectedTurnId"] = expectedTurnId,
            ["input"] = BuildUserInputs(task, forwardedPaths),
        };

        try
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                using var steerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                steerCts.CancelAfter(TurnSteerTimeout);
                var response = await SendRequestAsync("turn/steer", steerParams, steerCts.Token);
                var acceptedTurnId = response["turnId"]?.GetValue<string>();
                return string.Equals(acceptedTurnId, expectedTurnId, StringComparison.Ordinal)
                    ? MidTurnInjectionResult.Injected
                    : MidTurnInjectionResult.Failed($"turn/steer returned unexpected turnId '{acceptedTurnId}'.");
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (RpcErrorException ex) when (IsTurnSteerPreconditionFailure(ex))
        {
            return MidTurnInjectionResult.NoActiveTurn(ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return MidTurnInjectionResult.Failed($"turn/steer timed out after {TurnSteerTimeout.TotalSeconds:0}s.");
        }
        catch (Exception ex) when (ex is RpcErrorException or InvalidOperationException or IOException or ObjectDisposedException)
        {
            return MidTurnInjectionResult.Failed(ex.Message);
        }
    }

    public async IAsyncEnumerable<AgentProgress> SendCommandAsync(
        string command,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        _lastActivity = DateTimeOffset.UtcNow;
        await _sendLock.WaitAsync(ct);

        Exception? commandError = null;

        try
        {
            await EnsureProcessReadyAsync(ct);

            if (_activeTurnId is { } staleTurnId)
            {
                // Never wait for _turnLock while holding _sendLock: task startup uses the
                // opposite order. A held task lock or live command keeps today's refusal.
                if (!_turnLock.Wait(0))
                    throw new InvalidOperationException("CodexExecutor refused to start a shell command while a turn is already active.");
                try
                {
                    if (staleTurnId == _commandTurnId)
                        throw new InvalidOperationException("CodexExecutor refused to start a shell command while a turn is already active.");
                    _logger.LogError("codex_stale_turn_at_start: turnId={TurnId} path=run", staleTurnId);
                    RequestRestart();
                    await AbandonTurnAsync(staleTurnId, "run", "stale_at_start");
                    await EnsureProcessReadyAsync(ct);
                }
                finally { _turnLock.Release(); }
            }

            var shellParams = new JsonObject
            {
                ["threadId"] = _threadId!,
                ["command"] = command,
            };

            // Intentional: `thread/shellCommand` is the v2 thread-scoped shell entrypoint.
            // It preserves shell syntax (pipes, redirects, quoting) unlike `command/exec`.
            await SendRequestAsync(ThreadShellCommandMethod, shellParams, ct);
            _lastTurnUsage = null;
            _currentTurnAssistantText = "";
            ResetTurnItems();
        }
        catch (RpcErrorException ex)
        {
            LogRpcError(ex);
            if (ex.IsSessionError) RestartWithNewThread();
            commandError = ex;
        }
        finally
        {
            _sendLock.Release();
        }

        if (commandError is not null)
        {
            yield return BuildRpcErrorProgress((RpcErrorException)commandError);
            yield break;
        }

        var relay = new TurnRelay();
        string? commandTurnId = null;
        try
        {
            // Capture this enumeration's id at discovery, not from the shared live marker on
            // dispose: a new command can start after this one's terminal was yielded.
            var turn = StreamTurnAsync(expectedTurnId: null, ct, onTurnResolved: id => commandTurnId = id);
            await foreach (var progress in RelayTurnAsync(turn, relay, ct))
                yield return progress;
        }
        finally
        {
            try
            {
                if (commandTurnId is not null)
                    await AbandonOwnedTurnAsync(commandTurnId, "run", relay.AbandonReason, acquireTurnLock: true);
            }
            finally
            {
                if (_commandTurnId == commandTurnId)
                    _commandTurnId = null;
            }
        }
    }

    public void RequestRestart() => _restartRequested = true;

    /// <summary>
    /// codex no longer knows the thread: restart, and do not go back to it. Without the removal
    /// the next start would resume the thread the session file names, which is this one.
    /// </summary>
    private void RestartWithNewThread()
    {
        _sessionFile.Remove();
        RequestRestart();
    }

    /// <summary>
    /// Stop the app-server and forget the thread (/reset and /stop): the session file is removed,
    /// so the next start begins a new thread, in this container or the next.
    /// </summary>
    public async Task StopProcessAsync()
    {
        await _sendLock.WaitAsync();
        try
        {
            _forgottenThreadId = _threadId ?? _forgottenThreadId;
            await StopInternalAsync();
            _sessionFile.Remove();
            _sessionOrigin = null;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Stops the app-server for a credential change. The session file is kept, so the next start
    /// resumes the thread and the conversation goes on under the new credentials.
    /// </summary>
    public async Task<bool> TryStopProcessAsync()
    {
        if (!await _sendLock.WaitAsync(TimeSpan.Zero))
            return false;

        try
        {
            if (_process is null && _threadId is null)
                return false;

            await StopInternalAsync();
            return true;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopInternalAsync();
        _sendLock.Dispose();
        _turnLock.Dispose();
    }

    internal Task EnsureProcessReadyForTestsAsync(CancellationToken ct = default) =>
        EnsureProcessReadyAsync(ct);

    internal IAsyncEnumerable<AgentProgress> StreamTurnForTests(string? expectedTurnId, CancellationToken ct = default) =>
        StreamTurnAsync(expectedTurnId, ct);

    internal void SetNotificationChannelForTests(Channel<JsonObject>? channel) =>
        _notificationChannel = channel;

    /// <summary>The usage turn a real <c>turn/start</c> would have opened.</summary>
    internal void SetUsageTurnForTests(UsageTurn? turn) => _usageTurn = turn;

    internal void SetThreadStateForTests(string? threadId, string? activeTurnId)
    {
        _threadId = threadId;
        _activeTurnId = activeTurnId;
    }

    internal string? ActiveTurnIdForTests => _activeTurnId;
    internal string? CommandTurnIdForTests => _commandTurnId;
    internal bool RestartRequestedForTests => _restartRequested;

    internal IReadOnlyList<Task> PendingRequestTasksForTests =>
        Volatile.Read(ref _pendingRequests).Values.Select(tcs => (Task)tcs.Task).ToArray();

    internal SemaphoreSlim TurnLockForTests => _turnLock;
    internal SemaphoreSlim SendLockForTests => _sendLock;

    internal AgentProgress? BuildItemStartedProgressForTests(JsonObject @params) =>
        BuildItemStartedProgress(@params);

    internal AgentProgress? BuildItemCompletedProgressForTests(JsonObject @params) =>
        BuildItemCompletedProgress(@params);

    internal bool TurnHasFinalAnswerPhaseForTests => _turnHasFinalAnswerPhase;

    internal void SetProcessForTests(System.Diagnostics.Process? process) => _process = process;

    internal void SetStdinForTests(StreamWriter? writer) => _stdin = writer;

    /// <summary>
    /// Starts the stdout reader over <paramref name="stdout"/>, as StartProcessAsync does for a real
    /// app-server, feeding the channel set by <see cref="SetNotificationChannelForTests"/> (or a
    /// fresh one). Cancel <paramref name="ct"/> to cancel it.
    /// </summary>
    internal Task RunStdoutReaderForTests(StreamReader stdout, CancellationToken ct = default)
    {
        var channel = _notificationChannel ??= Channel.CreateUnbounded<JsonObject>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        _readerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _readerCts.Token;
        var pending = Volatile.Read(ref _pendingRequests);
        return Task.Run(() => ReadStdoutAsync(stdout, channel.Writer, pending, token), CancellationToken.None);
    }

    // Polls _pendingRequests until a TCS appears, resolves it with the given result, and returns.
    // Use in tests to stand in for a codex app-server answering one JSON-RPC request — turn/steer
    // for the injection tests, initialize and thread/start for the startup ones.
    internal Task<bool> WaitAndCompleteNextPendingRequestForTests(JsonObject result, CancellationToken ct = default) =>
        WaitAndAnswerNextPendingRequestAsync(new RpcOutcome(result, null), ct);

    /// <summary>As <see cref="WaitAndCompleteNextPendingRequestForTests"/>, answering with a JSON-RPC error.</summary>
    internal Task<bool> WaitAndFailNextPendingRequestForTests(JsonObject error, CancellationToken ct = default) =>
        WaitAndAnswerNextPendingRequestAsync(new RpcOutcome(null, error), ct);

    private async Task<bool> WaitAndAnswerNextPendingRequestAsync(RpcOutcome outcome, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pending = Volatile.Read(ref _pendingRequests);
            foreach (var (id, tcs) in pending)
            {
                if (pending.TryRemove(id, out var found) && found.TrySetResult(outcome))
                    return true;
            }
            await Task.Delay(1, ct);
        }
        return false;
    }

    internal (List<string> ForwardedPaths, int SkippedCount) CollectImagePaths(IReadOnlyList<MessageImage>? images)
    {
        if (images is not { Count: > 0 })
            return ([], 0);

        var forwarded = new List<string>(images.Count);
        var skipped = 0;

        foreach (var img in images)
        {
            if (string.IsNullOrEmpty(img.FilePath))
            {
                skipped++;
                continue;
            }

            string normalized;
            try { normalized = Path.GetFullPath(img.FilePath); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CodexExecutor: image path '{Path}' is invalid — skipping", img.FilePath);
                skipped++;
                continue;
            }

            // Only allow files inside AttachmentDir. This blocks path-prefix tricks and
            // traversal like `/attachments/../secret` after full-path normalization.
            if (!normalized.StartsWith(_normalizedAttachmentDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !string.Equals(normalized, _normalizedAttachmentDir, StringComparison.Ordinal))
            {
                _logger.LogError(
                    "CodexExecutor: image path '{Path}' is outside AttachmentDir '{Dir}' — skipping",
                    img.FilePath, _normalizedAttachmentDir);
                skipped++;
                continue;
            }

            if (!File.Exists(img.FilePath))
            {
                skipped++;
                continue;
            }

            forwarded.Add(img.FilePath);
        }

        return (forwarded, skipped);
    }

    internal static string NormalizeSandboxMode(string? sandboxMode) =>
        sandboxMode switch
        {
            null or "" => "danger-full-access",
            "read-only" => "read-only",
            "workspace-write" => "workspace-write",
            "danger-full-access" => "danger-full-access",
            _ => "danger-full-access",
        };

    // Forward the supported Codex effort tiers verbatim. Qwen3.8 on Codex needs none to
    // reliably emit a final message (#382).
    internal static string? MapEffortToCodex(string? effort) =>
        effort switch
        {
            null or "" => null,
            "none"    => "none",
            "minimal" => "minimal",
            "low"     => "low",
            "medium"  => "medium",
            "high"    => "high",
            "xhigh"   => "xhigh",
            "max"     => "max",
            _         => null,
        };

    /// <summary>
    /// Merges <c>model_context_window</c> into the <c>thread/start</c> <c>config</c> overrides,
    /// creating the object when absent and keeping every key already in it.
    /// </summary>
    internal static void MergeModelContextWindow(JsonObject startParams, int contextWindow)
    {
        if (startParams["config"] is not JsonObject config)
            startParams["config"] = config = new JsonObject();

        config["model_context_window"] = contextWindow;
    }

    /// <summary>
    /// Merges the harness plan's thread entries (#460) into the <c>thread/start</c> <c>config</c>
    /// overrides, creating the object when absent. A key already there — a hosted-provider key or
    /// <c>model_context_window</c> — is never overwritten (MUST NOT 3).
    /// </summary>
    internal static void MergeHarnessThreadConfig(JsonObject startParams, IReadOnlyList<HarnessSetting> settings)
    {
        if (settings.Count == 0) return;
        if (startParams["config"] is not JsonObject config)
            startParams["config"] = config = new JsonObject();

        foreach (var setting in settings)
        {
            if (!setting.IsOverride && config.ContainsKey(setting.Name)) continue;
            config[setting.Name] = setting.Value switch
            {
                bool b => JsonValue.Create(b),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                string str => JsonValue.Create(str),
                _ => throw new ArgumentException($"Unsupported harness setting type {setting.Value.GetType().Name}."),
            };
        }
    }

    /// <summary>
    /// D7: a hosted provider receives <c>effort</c> only when the value is in its forwarded set.
    /// Otherwise the field is omitted — never remapped — and one Warning names the value.
    /// </summary>
    internal string? FilterEffortForProvider(string? codexEffort)
    {
        if (codexEffort is null || _hostedProvider is null || _hostedProvider.ForwardsEffort(codexEffort))
            return codexEffort;

        if (!_effortWarningLogged)
        {
            _effortWarningLogged = true;
            _logger.LogWarning(
                "CodexExecutor: effort '{Effort}' is not forwarded to hosted provider {Prefix}; "
                + "sending no effort, so the provider default applies",
                codexEffort, _hostedProvider.Prefix);
        }
        return null;
    }

    /// <summary>
    /// The <c>thread/start</c> <c>config</c> overrides that define a hosted provider for this thread
    /// only (D3). Codex gets no <c>env_key</c>: the forwarder holds the key. The per-start forwarder
    /// token goes in <c>http_headers</c>, which Codex sends on every request to this provider (D10).
    /// That is the token's only route out of this process: never an environment variable
    /// (<c>env_http_headers</c>), a file or argv, which the model's shell could read.
    /// </summary>
    internal static JsonObject BuildHostedProviderConfig(HostedModelProvider provider, HostedProviderEndpoint endpoint)
    {
        var prefix = $"model_providers.{provider.CodexProviderId}.";
        return new JsonObject
        {
            [prefix + "name"] = provider.DisplayName,
            [prefix + "base_url"] = $"{endpoint.BaseAddress.GetLeftPart(UriPartial.Authority)}/{provider.Prefix}",
            [prefix + "wire_api"] = "responses",
            [prefix + "requires_openai_auth"] = false,
            [prefix + "supports_websockets"] = false,
            [prefix + "stream_idle_timeout_ms"] = 300000,
            [prefix + "request_max_retries"] = 2,
            [prefix + "stream_max_retries"] = 2,
            [prefix + "http_headers"] = new JsonObject { [HostedProviderForwarder.TokenHeader] = endpoint.Token },
        };
    }

    internal static JsonArray BuildUserInputs(string task, IReadOnlyList<string> imagePaths)
    {
        var inputs = new JsonArray();
        foreach (var path in imagePaths)
        {
            inputs.Add(new JsonObject
            {
                ["type"] = "localImage",
                ["path"] = path,
            });
        }

        inputs.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = task,
            // The v2 UserInput schema defines text_elements with default [].
            ["text_elements"] = new JsonArray(),
        });

        return inputs;
    }

    private async Task EnsureProcessReadyAsync(CancellationToken ct)
    {
        // Backstop only — the daemon and CLI hosts refuse to start on this fault, so in a
        // container it is already unreachable. It stays for the paths that construct an executor
        // without going through the host, and it fails before the retry budget is touched and
        // before codex is spawned: a configuration fault is not a transient start failure.
        if (DescribeLocalModelFault(_config.Model, _ossBaseUrl) is { } fault)
            throw new InvalidOperationException($"CodexExecutor: {fault}");

        Exception? lastError = null;

        // 3-strike budget is in-memory and resets on each call (not on container restart).
        // This is intentional for now: the budgeted exhaustion gate is primarily a guard
        // against tight boot-loop crashes within a single agent lifetime, not across
        // container restarts. Each call gets a fresh 3 attempts.
        for (var attempt = 1; attempt <= StartupRetryBudget; attempt++)
        {
            try
            {
                if (_restartRequested || _process is null || _process.HasExited)
                {
                    _restartRequested = false;
                    await StopInternalAsync();
                    await StartProcessAsync(ct);
                }

                if (_threadId is null)
                    await InitializeThreadAsync(ct);

                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _logger.LogWarning(ex, "CodexExecutor startup attempt {Attempt}/{Budget} failed", attempt, StartupRetryBudget);
                await StopInternalAsync();
            }
        }

        throw new InvalidOperationException(
            $"CodexExecutor startup failed after {StartupRetryBudget} attempts: {lastError?.Message}",
            lastError);
    }

    private Task StartProcessAsync(CancellationToken ct)
    {
        var psi = ProviderChildProcess.CreateStartInfo(CodexBin, _config.WorkDir);
        psi.Arguments = "app-server --listen stdio://";

        // D5.5, for every model: codex runs a root shell for the model, so a key in its
        // environment is one `env` call from the transcript. entrypoint.sh already unset these
        // before exec; this is the belt to that brace.
        foreach (var keyEnvVar in HostedModelProviders.KeyEnvVars)
            psi.Environment.Remove(keyEnvVar);

        // #382: the orchestrator's URL replaces whatever the container inherited, so a stale Env Ref
        // cannot point the agent at another server. The legacy route leaves the environment as is.
        if (_localModelProvider is not null && _ossBaseUrlFromConfig)
        {
            psi.Environment[OssBaseUrlEnvVar] = _ossBaseUrl;

            // Names the variable only; the inherited value is not logged.
            if (!_ossOverrideWarningLogged
                && !string.IsNullOrWhiteSpace(_inheritedOssBaseUrl)
                && !string.Equals(_inheritedOssBaseUrl, _ossBaseUrl, StringComparison.Ordinal))
            {
                _ossOverrideWarningLogged = true;
                _logger.LogWarning(
                    "CodexExecutor: the inherited {EnvVar} is superseded by Agent:CodexOssBaseUrl; "
                    + "the Env Ref can be removed from this agent",
                    OssBaseUrlEnvVar);
            }
        }

        var pending = new ConcurrentDictionary<long, TaskCompletionSource<RpcOutcome>>();
        Volatile.Write(ref _pendingRequests, pending);
        _process = ProviderChildProcess.Start(_processStarter, psi, "Failed to start codex app-server");
        Volatile.Write(ref _stdin, new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true });
        _notificationChannel = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        _readerCts = new CancellationTokenSource();
        var stdout = _process.StandardOutput;
        var stderr = _process.StandardError;
        var writer = _notificationChannel.Writer;
        var token = _readerCts.Token;
        _ = Task.Run(() => ReadStdoutAsync(stdout, writer, pending, token));
        _ = ProviderChildProcess.PumpStderr(stderr, line =>
        {
            if (!string.IsNullOrWhiteSpace(line))
                _logger.LogWarning("[codex stderr] {Line}", line);
        }, token);

        _threadId = null;
        _activeTurnId = null;
        _lastTurnUsage = null;
        _messageCount = 0;
        // A new app-server: its first row is a reset, whether its thread is new or resumed.
        _processGeneration++;
        _usageTurn = null;
        _logger.LogInformation("CodexExecutor: app-server started (pid {Pid})", _process.Id);

        if (_localModelProvider is not null)
        {
            _logger.LogInformation(
                "CodexExecutor: local inference — provider {Provider}, model {Model}, {EnvVar}={BaseUrl}, "
                + "source={Source}, contextWindow={ContextWindow}",
                _localModelProvider, _threadModel, OssBaseUrlEnvVar, _ossBaseUrl,
                _ossBaseUrlFromConfig ? "agent config" : "legacy env",
                (object?)_config.ContextWindow ?? "unset");
        }

        return Task.CompletedTask;
    }

    private async Task InitializeThreadAsync(CancellationToken ct)
    {
        var initResult = await SendRequestAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject
            {
                ["name"] = ClientName,
                ["title"] = "Phleet",
                ["version"] = ClientVersion,
            },
            ["capabilities"] = new JsonObject
            {
                ["experimentalApi"] = false,
            },
        }, ct);

        _logger.LogDebug(
            "CodexExecutor initialized (codexHome={Home}, platform={Family}/{Os})",
            initResult["codexHome"]?.ToString(),
            initResult["platformFamily"]?.ToString(),
            initResult["platformOs"]?.ToString());

        await SendNotificationAsync(InitializedMethod, null, ct);

        if (_readRateLimitsAtStart && OnCodexOwnProvider)
            await ReadRateLimitsAsync(ct);

        var systemPromptPath = _promptBuilder.WriteSystemPromptFile(out var resumeInstructions);
        var baseInstructions = await File.ReadAllTextAsync(systemPromptPath, ct);
        var instructionsHash = ProviderSessionFile.HashInstructions(resumeInstructions);

        // Hosted provider (#335 D3): defined per thread through config overrides, pointed at the
        // loopback forwarder. No config.toml is written. The endpoint and its token are this
        // process's own, so a resumed thread is given them again, exactly as a new one is.
        HostedProviderEndpoint? hostedEndpoint = null;
        if (_hostedProvider is not null)
        {
            hostedEndpoint = await (_adapterHost?.Endpoint ?? throw new InvalidOperationException(
                $"CodexExecutor: model '{_config.Model}' selects hosted provider '{_hostedProvider.Prefix}', "
                + "but no loopback adapter is registered (Agent:HostedProvider is false)."))
                .WaitAsync(ct);
        }

        // The start rule: resume the thread the session file names only when it was started with
        // exactly these instructions on this model provider. A resumed thread keeps the
        // instructions it began with beside the ones passed now, so changed instructions always
        // mean a new thread.
        string? replacedThreadId = _forgottenThreadId;
        string reason;
        if (_resumeFailure is { } earlierFailure)
        {
            _resumeFailure = null;
            reason = $"resume failed: {earlierFailure}";
        }
        else
        {
            var decision = _sessionFile.Decide(instructionsHash);
            reason = decision.Reason;
            replacedThreadId = decision.ReplacedId ?? replacedThreadId;

            if (decision.ResumeId is { } resumeId)
            {
                var failure = await TryResumeThreadAsync(resumeId, baseInstructions, hostedEndpoint, ct);
                if (failure is null)
                {
                    _sessionOrigin = "resumed";
                    _logger.LogInformation("Codex session resumed: {ThreadId}", _threadId);
                    return;
                }

                // Never tried again: the file is gone before the new thread is asked for.
                _sessionFile.Remove();
                replacedThreadId = resumeId;
                reason = $"resume failed: {failure}";
            }
        }

        var threadResponse = await SendRequestAsync(
            "thread/start", BuildThreadParams(baseInstructions, hostedEndpoint, resumeThreadId: null), ct);

        // A codex that ignored the config overrides would silently run the thread on its default
        // provider — with an OpenAI credential this container does not hold. Fail instead.
        if (_hostedProvider is not null)
        {
            var echoed = EchoedModelProvider(threadResponse);
            if (!string.Equals(echoed, _hostedProvider.CodexProviderId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"CodexExecutor: thread/start did not echo modelProvider '{_hostedProvider.CodexProviderId}' "
                    + $"(got '{echoed ?? "<none>"}'); codex did not accept the hosted provider definition.");
        }

        var thread = threadResponse.RequireObject("thread");
        _threadId = thread.RequireString("id");
        _contextWindowReported = false;
        _sessionOrigin = "new";
        _newSessionLinePending = true;
        _forgottenThreadId = null;
        _logger.LogInformation("Codex session new: {Reason} (thread {ThreadId})", reason, _threadId);

        // A saved thread is the expectation now: not ephemeral, with a rollout path. One that
        // codex did not save cannot be resumed, so it is not recorded either.
        var ephemeral = thread["ephemeral"]?.GetValue<bool>() ?? false;
        var path = thread["path"];
        var hasPath = path is not null && path.GetValueKindSafe() != JsonValueKind.Null;
        if (ephemeral || !hasPath)
        {
            _logger.LogWarning(
                "CodexExecutor thread/start returned unexpected persistence state (ephemeral={Ephemeral}, path={Path})",
                ephemeral, path?.ToJsonString());
        }

        if (!ephemeral)
            _sessionFile.Save(_threadId, instructionsHash);

        if (replacedThreadId is not null && replacedThreadId != _threadId)
            await DeleteThreadBestEffortAsync(replacedThreadId, ct);
    }

    /// <summary>
    /// The parameters <c>thread/start</c> and <c>thread/resume</c> share: model, model provider,
    /// the hosted-provider and local-model config overrides, the harness thread config, cwd,
    /// approval policy, sandbox and base instructions. A resume carries all of them, because a
    /// thread is resumed in a new app-server that knows none of it, and the hosted provider's
    /// loopback address and token are new with every agent start.
    /// </summary>
    /// <remarks>
    /// The two differ only in what the protocol defines for one of them: <c>threadId</c> and
    /// <c>excludeTurns</c> (the answer then leaves out the thread's whole history, which nothing
    /// here reads) on a resume; <c>serviceName</c> and <c>ephemeral</c> on a start.
    /// </remarks>
    internal JsonObject BuildThreadParams(string baseInstructions, HostedProviderEndpoint? hostedEndpoint, string? resumeThreadId)
    {
        var threadParams = new JsonObject();
        if (resumeThreadId is not null)
            threadParams["threadId"] = resumeThreadId;

        threadParams["model"] = _threadModel;

        // codex resolves the local provider's base URL from CODEX_OSS_BASE_URL in the app-server's
        // environment: set by StartProcessAsync from Agent:CodexOssBaseUrl, else inherited (legacy).
        if (_localModelProvider is not null)
            threadParams["modelProvider"] = _localModelProvider;

        if (_hostedProvider is not null)
        {
            threadParams["modelProvider"] = _hostedProvider.CodexProviderId;
            threadParams["config"] = BuildHostedProviderConfig(_hostedProvider, hostedEndpoint!);
        }

        // #382, local provider only. codex derives its auto-compaction threshold from this window,
        // so Fleet sets no second one; cloud and hosted models keep their model-owned limits.
        if (_localModelProvider is not null && _config.ContextWindow is int contextWindow)
            MergeModelContextWindow(threadParams, contextWindow);

        // #460: the per-mode defaults and harnessExtra, after the keys above so they never win.
        if (_harness.Plan?.CodexThreadConfig is { } harnessThread)
            MergeHarnessThreadConfig(threadParams, harnessThread);

        threadParams["cwd"] = _config.WorkDir;
        threadParams["approvalPolicy"] = "never";
        threadParams["sandbox"] = NormalizeSandboxMode(_config.CodexSandboxMode);
        if (resumeThreadId is null)
            threadParams["serviceName"] = ClientName;
        threadParams["baseInstructions"] = baseInstructions;
        if (resumeThreadId is null)
            threadParams["ephemeral"] = false;
        else
            threadParams["excludeTurns"] = true;

        return threadParams;
    }

    /// <summary>
    /// Asks codex to resume <paramref name="threadId"/>. Returns null when the thread is now the
    /// current one, or why it is not. A refusal by codex and a thread on another model provider
    /// leave the app-server usable, so the caller starts a new thread in it; when the app-server
    /// itself fails, the session file is removed here and the failure goes to the start retry,
    /// whose next attempt then begins a new thread. Either way the resume is asked for once.
    /// </summary>
    private async Task<string?> TryResumeThreadAsync(
        string threadId, string baseInstructions, HostedProviderEndpoint? hostedEndpoint, CancellationToken ct)
    {
        JsonObject response;
        try
        {
            response = await SendRequestAsync(
                "thread/resume", BuildThreadParams(baseInstructions, hostedEndpoint, threadId), ct);
        }
        catch (RpcErrorException ex) when (!ex.IsAuthFailure)
        {
            return $"thread/resume: {ex.Message}";
        }
        catch (Exception ex) when (ex is not RpcErrorException && !ct.IsCancellationRequested)
        {
            _sessionFile.Remove();
            _resumeFailure = $"the app-server failed during thread/resume ({ex.GetType().Name})";
            throw;
        }

        // The echo check of thread/start, held on resume: a hosted thread that came back on any
        // other provider would run with a credential this container does not hold. A local one is
        // held to it as well whenever codex names the provider.
        var echoed = EchoedModelProvider(response);
        if (_hostedProvider is not null
            && !string.Equals(echoed, _hostedProvider.CodexProviderId, StringComparison.Ordinal))
        {
            return $"the thread came back on model provider '{echoed ?? "<none>"}', not '{_hostedProvider.CodexProviderId}'";
        }

        if (_localModelProvider is not null && echoed is not null
            && !string.Equals(echoed, _localModelProvider, StringComparison.Ordinal))
        {
            return $"the thread came back on model provider '{echoed}', not '{_localModelProvider}'";
        }

        if ((response["thread"] as JsonObject)?["id"] is not JsonValue id || !id.TryGetValue<string>(out var resumedId))
            return "thread/resume answered without a thread";

        _threadId = resumedId;
        _contextWindowReported = false;
        return null;
    }

    private static string? EchoedModelProvider(JsonObject threadResponse) =>
        threadResponse["modelProvider"] is JsonValue v && v.TryGetValue<string>(out var p) ? p : null;

    /// <summary>
    /// Asks codex to delete a saved thread that a new one has replaced, so saved threads do not
    /// pile up. Best-effort: bounded, and no outcome of it changes anything else.
    /// </summary>
    private async Task DeleteThreadBestEffortAsync(string threadId, CancellationToken ct)
    {
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(ThreadDeleteTimeout);
            await SendRequestAsync("thread/delete", new JsonObject { ["threadId"] = threadId }, bounded.Token);
            _logger.LogInformation("Codex deleted the replaced thread {ThreadId}", threadId);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(
                "Codex did not delete the replaced thread {ThreadId} ({Error}); it stays saved", threadId, ex.GetType().Name);
        }
    }

    private async Task ReadStdoutAsync(
        StreamReader reader, ChannelWriter<JsonObject> writer,
        ConcurrentDictionary<long, TaskCompletionSource<RpcOutcome>> pending, CancellationToken ct)
    {
        try
        {
            await ProviderChildProcess.ReadLinesAsync(reader, async line =>
            {
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    _logger.LogWarning("CodexExecutor: malformed JSON-RPC line from app-server");
                    return;
                }

                if (node is not JsonObject obj)
                    return;

                if (TryGetRequestId(obj, out var requestId))
                {
                    // #726: the startup read's answer is applied here, in stdout order with the
                    // rate-limit notifications around it, and replaces what was kept.
                    if (requestId == Volatile.Read(ref _rateLimitsReadId) && obj["result"] is JsonObject rateLimits)
                        ApplyRateLimits(ProviderQuotaReader.CodexReadBucket(rateLimits), replace: true);

                    // Each process generation has exactly one reader and its own pending map.
                    // SendRequestAsync captures that map once: generation swaps happen under
                    // _sendLock (EnsureProcessReadyAsync, StopProcessAsync, TryStopProcessAsync)
                    // or DisposeAsync, and every request caller holds _sendLock while awaiting.
                    // Review any future caller outside that lock against this assumption.
                    if (pending.TryRemove(requestId, out var tcs))
                        tcs.TrySetResult(new RpcOutcome(obj["result"] as JsonObject, obj["error"] as JsonObject));
                    return;
                }

                // #726: applied here, not when a turn drains the channel: it names no turn, and an
                // idle agent may not run one for hours.
                if (StringOf(obj["method"]) == RateLimitsUpdatedMethod)
                {
                    ApplyRateLimits((obj["params"] as JsonObject)?["rateLimits"] as JsonObject);
                    return;
                }

                if (obj["method"] is JsonValue)
                {
                    await writer.WriteAsync(obj, ct);
                }
            }, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CodexExecutor stdout reader stopped");
        }
        finally
        {
            FailPendingRequests(pending, new InvalidOperationException("Codex app-server stdout reader stopped before the request completed."));
            writer.TryComplete();
        }
    }

    private async Task<JsonObject> SendRequestAsync(string method, JsonObject? @params, CancellationToken ct, long? requestId = null)
    {
        var stdin = Volatile.Read(ref _stdin);
        if (stdin is null)
            throw new InvalidOperationException("CodexExecutor stdin is not available.");
        var pending = Volatile.Read(ref _pendingRequests);

        var id = requestId ?? Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<RpcOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };

        if (@params is not null)
            message["params"] = @params;

        await stdin.WriteLineAsync(message.ToJsonString());

        using var registration = ct.Register(() =>
        {
            if (pending.TryRemove(id, out var request))
                request.TrySetCanceled(ct);
        });

        var outcome = await tcs.Task;
        if (outcome.Error is not null)
        {
            var rpcError = RpcErrorException.From(method, outcome.Error);
            // Auth failures request a restart here so the token is re-read on next attempt.
            // Full error logging and G6 classification happen in the caller catch blocks.
            if (rpcError.IsAuthFailure)
                RequestRestart();
            throw rpcError;
        }

        return outcome.Result ?? new JsonObject();
    }

    private async Task SendNotificationAsync(string method, JsonObject? @params, CancellationToken ct)
    {
        if (_stdin is null)
            throw new InvalidOperationException("CodexExecutor stdin is not available.");

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };

        if (@params is not null)
            message["params"] = @params;

        await _stdin.WriteLineAsync(message.ToJsonString());
    }

    private async IAsyncEnumerable<AgentProgress> StreamTurnAsync(
        string? expectedTurnId,
        [EnumeratorCancellation] CancellationToken ct,
        Action<string?>? onTurnResolved = null)
    {
        if (_notificationChannel is null)
            yield break;

        var resolvedTurnId = expectedTurnId;
        var mcpImages = new TurnMcpImages(_logger);
        var reactions = new TurnReactions();

        while (true)
        {
            JsonObject? notification = null;
            var channelClosed = false;
            try
            {
                notification = await _notificationChannel.Reader.ReadAsync(ct);
            }
            catch (OperationCanceledException)
            {
                if (resolvedTurnId is not null)
                    await DrainInterruptedTurnAsync(resolvedTurnId);
                throw;
            }
            catch (ChannelClosedException)
            {
                channelClosed = true;
            }

            if (channelClosed)
            {
                _activeTurnId = null;
                yield return new AgentProgress
                {
                    EventType = "result",
                    Summary = "Codex app-server exited unexpectedly",
                    FinalResult = "Codex app-server exited unexpectedly",
                    IsErrorResult = true,
                    IsProcessExit = true,
                    IsSignificant = true,
                };
                yield break;
            }

            if (notification is null)
                continue;

            var method = notification["method"]?.GetValue<string>();
            var @params = notification["params"] as JsonObject;
            if (method is null || @params is null)
                continue;

            ObserveLocalContext(method, @params);

            if (method == "thread/tokenUsage/updated")
            {
                var turnId = @params["turnId"]?.GetValue<string>();
                if (resolvedTurnId is not null && turnId == resolvedTurnId)
                    ObserveTokenUsage(@params);
                continue;
            }

            if (method == "turn/started")
            {
                var turn = @params["turn"] as JsonObject;
                var startedTurnId = turn?["id"]?.GetValue<string>();
                if (resolvedTurnId is null)
                {
                    resolvedTurnId = startedTurnId;
                    _activeTurnId = resolvedTurnId;
                    _commandTurnId = resolvedTurnId;
                    onTurnResolved?.Invoke(resolvedTurnId);
                    _turnHasFinalAnswerPhase = false;
                }

                if (startedTurnId == resolvedTurnId)
                {
                    yield return new AgentProgress
                    {
                        EventType = "system",
                        Summary = "Processing...",
                        IsSignificant = false,
                    };
                }
                continue;
            }

            if (resolvedTurnId is null)
            {
                var discovered = @params["turnId"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(discovered))
                {
                    resolvedTurnId = discovered;
                    _activeTurnId = discovered;
                    _commandTurnId = discovered;
                    onTurnResolved?.Invoke(discovered);
                    _turnHasFinalAnswerPhase = false;
                }
            }

            if (!AppliesToTurn(@params, resolvedTurnId))
                continue;

            if (method == "item/completed" && @params["item"] is JsonObject item
                && StringOf(item["type"]) == "mcpToolCall")
            {
                mcpImages.Capture((item["result"] as JsonObject)?["content"] as JsonArray);
                if (StringOf(item["server"]) == SignIn.SendServer && StringOf(item["tool"]) == SignIn.SetReactionTool)
                    reactions.Read(item["result"]);
            }

            var progress = MapNotification(method, @params, resolvedTurnId!);
            if (progress is not null)
            {
                if (progress.FinalResult is not null && !progress.IsErrorResult)
                    progress.McpImages = mcpImages.Images;
                progress.Reacted = reactions.Reacted;
                yield return progress;
                if (progress.FinalResult is not null)
                    yield break;
            }
        }
    }

    /// <summary>
    /// #382, local provider only: logs the context window codex actually applied, once per thread,
    /// and each context compaction. Both channel readers call it before any turn filter, so no
    /// notification is missed. Counts only — never prompt text or the token-usage payload.
    /// </summary>
    private void ObserveLocalContext(string method, JsonObject @params)
    {
        if (_localModelProvider is null)
            return;

        if (method == "thread/tokenUsage/updated")
        {
            if (_contextWindowReported
                || (@params["tokenUsage"] as JsonObject)?["modelContextWindow"] is not JsonValue window
                || !window.TryGetValue<long>(out var reported))
            {
                return;
            }

            _contextWindowReported = true;
            _logger.LogInformation(
                "CodexExecutor: codex reports modelContextWindow {Reported} (configured {Configured})",
                reported, (object?)_config.ContextWindow ?? "unset");
            if (_config.ContextWindow is int configured && reported > configured)
            {
                _logger.LogWarning(
                    "CodexExecutor: codex did not apply model_context_window (reported {Reported}, configured {Configured})",
                    reported, configured);
            }
            return;
        }

        var isItem = method == "item/completed"
            && (@params["item"] as JsonObject)?["type"]?.GetValue<string>() == "contextCompaction";
        if (!isItem && method != "thread/compacted")
            return;

        // codex can announce one compaction twice: the deprecated thread/compacted notification and
        // a contextCompaction item. Per turn, only a rise in the higher of the two counts is new.
        var turnId = @params["turnId"]?.GetValue<string>();
        if (!string.Equals(turnId, _compactionTurnId, StringComparison.Ordinal))
            (_compactionTurnId, _compactedNotices, _compactionItems) = (turnId, 0, 0);

        var seen = Math.Max(_compactedNotices, _compactionItems);
        if (isItem)
            _compactionItems++;
        else
            _compactedNotices++;

        if (Math.Max(_compactedNotices, _compactionItems) > seen)
            _logger.LogInformation("CodexExecutor: codex compacted the thread context");
    }

    /// <summary>
    /// #726: keeps a Codex rate-limit snapshot, stamped now. Called only by the stdout reader, as it
    /// receives an <c>account/rateLimits/updated</c> notification (sparse: folded into the last
    /// snapshot) or the startup read's answer (full: <paramref name="replace"/>s it, so a window a
    /// new app-server no longer reports is gone). In stdout order, and never stamped later.
    /// </summary>
    private void ApplyRateLimits(JsonObject? snapshot, bool replace = false)
    {
        if (!OnCodexOwnProvider || snapshot is null || !ProviderQuotaReader.IsCodexBucket(snapshot))
            return;
        lock (_quotaLock)
        {
            _codexRateLimits = replace
                ? (JsonObject)snapshot.DeepClone()
                : ProviderQuotaReader.MergeCodex(_codexRateLimits, snapshot);
            _quota = ProviderQuotaReader.FromCodex(_codexRateLimits, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// #726: one <c>account/rateLimits/read</c> when a new app-server starts, so an idle agent has a
    /// snapshot before its first turn. A usage read, not a model turn. Best effort and bounded: a
    /// failure leaves the snapshot as it was and the start goes on; a late answer still counts.
    /// </summary>
    private async Task ReadRateLimitsAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RateLimitReadTimeout);
        try
        {
            // The answer is applied by the stdout reader, not here: a notification after it on stdout
            // must win even when this continuation runs later.
            var id = Interlocked.Increment(ref _nextRequestId);
            Volatile.Write(ref _rateLimitsReadId, id);
            await SendRequestAsync(
                RateLimitsReadMethod, new JsonObject { ["excludeResetCreditDetails"] = true }, timeout.Token, id);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug("CodexExecutor: {Method} did not answer within {Timeout}", RateLimitsReadMethod, RateLimitReadTimeout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("CodexExecutor: {Method} failed: {Error}", RateLimitsReadMethod, ex.Message);
        }
    }

    private AgentProgress? MapNotification(string method, JsonObject @params, string turnId)
    {
        return method switch
        {
            "thread/started" => new AgentProgress
            {
                EventType = "system",
                Summary = "Connected",
                SessionId = _threadId,
                IsSignificant = false,
            },
            "item/agentMessage/delta" => new AgentProgress
            {
                EventType = "assistant",
                Summary = @params["delta"]?.GetValue<string>() ?? "",
                IsSignificant = true,
            },
            "item/started" => BuildItemStartedProgress(@params),
            "item/completed" => BuildItemCompletedProgress(@params),
            "turn/completed" => BuildTurnCompletedProgress(@params, turnId),
            _ => null,
        };
    }

    /// <summary>
    /// Forgets what the turn reader holds about a turn's items: the message waiting to be proved
    /// narration, and which tool items were reported. Called at every turn boundary.
    /// </summary>
    private void ResetTurnItems()
    {
        _pendingNarration = null;
        _reportedToolItems = new HashSet<string>(StringComparer.Ordinal);
    }

    private AgentProgress? BuildItemStartedProgress(JsonObject @params)
    {
        var item = @params["item"] as JsonObject;
        var itemType = item?["type"]?.GetValue<string>();

        if (itemType == "agentMessage")
        {
            var phase = item?["phase"]?.GetValue<string>();
            if (string.Equals(phase, "final_answer", StringComparison.OrdinalIgnoreCase))
                _turnHasFinalAnswerPhase = true;
            return null;
        }

        if (item is null || DescribeToolCall(itemType, item) is not { } call)
            return null;

        // An item that starts with nothing to show yet (a web search whose query arrives only
        // with its completion) is reported when it completes: see BuildItemCompletedProgress.
        if (!call.Ready && ItemId(item) is not null)
            return null;

        return ReportToolCall(itemType, item, call);
    }

    /// <summary>
    /// The one place a Codex tool item becomes a <c>tool_use</c> event, whichever notification
    /// reported it. A tool after an assistant message proves the message was mid-turn text, and it
    /// leaves with this event as <see cref="AgentProgress.Narration"/>.
    /// </summary>
    private AgentProgress ReportToolCall(string? itemType, JsonObject item, ToolCall call)
    {
        if (ItemId(item) is { } id)
            _reportedToolItems.Add(id);

        var narration = _pendingNarration;
        _pendingNarration = null;

        var rawArgs = call.Args ?? "";
        var argsPreview = rawArgs.Length > 200 ? rawArgs[..TextTruncation.SafeCutIndex(rawArgs, 200)] + "…" : rawArgs;
        _logger.LogInformation("[codex tool_use:{Tool}] {Args}", call.Name ?? itemType ?? "unknown", SendToolLog.Preview(call.Name, argsPreview));

        return new AgentProgress
        {
            Narration = narration,
            EventType = "tool_use",
            Summary = call.Summary,
            ToolName = call.Name,
            ToolArgs = call.Args,
            IsSignificant = true,
        };
    }

    /// <summary>
    /// A tool item as a tool call. <paramref name="Name"/> is a tool NAME and nothing else: it
    /// reaches clients in <c>turn.progress</c>, so no command line, path or query may be in it.
    /// <paramref name="Ready"/> is false while the item carries nothing worth showing yet.
    /// </summary>
    private readonly record struct ToolCall(string? Name, string Summary, string? Args, bool Ready = true);

    // Tool names of the item kinds that have none of their own. Plain words, kept stable: they
    // are shown in the chat, logged, and sent to clients.
    internal const string ShellToolName = "shell";
    internal const string EditToolName = "edit";
    internal const string WebSearchToolName = "web_search";
    internal const string AgentToolName = "agent";
    internal const string ImageViewToolName = "image_view";
    internal const string ImageGenerationToolName = "image_generation";

    /// <summary>How much of a sub-agent prompt the summary of a <c>collabAgentToolCall</c> shows.</summary>
    private const int AgentPromptSummaryChars = 120;

    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Maps a <c>ThreadItem</c> of the pinned protocol to a tool call, or null for an item that is
    /// not one (a message, reasoning, a plan, …). Summaries are single lines; none carries a diff,
    /// a file's content or a tool's output.
    /// </summary>
    private static ToolCall? DescribeToolCall(string? itemType, JsonObject item)
    {
        switch (itemType)
        {
            case "commandExecution":
            {
                // `command` is the whole command line; the item has no separate arguments. It is
                // the call's argument, never its name.
                var command = SingleLine(StringOf(item["command"]));
                return command.Length == 0
                    ? new ToolCall(ShellToolName, "Running a shell command", "{}")
                    : new ToolCall(ShellToolName, $"Running: {command}", command);
            }

            case "mcpToolCall":
                return new ToolCall(
                    StringOf(item["tool"]), $"Using {StringOf(item["tool"]) ?? "mcp tool"}", item["arguments"]?.ToJsonString());

            case "dynamicToolCall":
                return new ToolCall(
                    StringOf(item["tool"]), $"Using {StringOf(item["tool"]) ?? "tool"}", item["arguments"]?.ToJsonString());

            case "fileChange":
            {
                var paths = DescribeFileChanges(item["changes"] as JsonArray);
                return paths.Length == 0
                    ? new ToolCall(EditToolName, "Editing files", "{}", Ready: false)
                    : new ToolCall(EditToolName, $"Editing {paths}", paths);
            }

            case "webSearch":
            {
                var action = item["action"] as JsonObject;
                var url = SingleLine(StringOf(action?["url"]));
                var pattern = SingleLine(StringOf(action?["pattern"]));
                switch (StringOf(action?["type"]))
                {
                    case "openPage" when url.Length > 0:
                        return new ToolCall(WebSearchToolName, $"Opening page: {url}", url);
                    case "findInPage" when pattern.Length > 0:
                        return new ToolCall(
                            WebSearchToolName,
                            url.Length > 0 ? $"Finding in page: \"{pattern}\" in {url}" : $"Finding in page: \"{pattern}\"",
                            pattern);
                }

                var query = SingleLine(StringOf(item["query"]));
                if (query.Length == 0 && action?["queries"] is JsonArray queries)
                    query = string.Join("; ", queries.Select(q => SingleLine(StringOf(q))).Where(q => q.Length > 0));
                return query.Length == 0
                    ? new ToolCall(WebSearchToolName, "Searching web", "{}", Ready: false)
                    : new ToolCall(WebSearchToolName, $"Searching web: \"{query}\"", query);
            }

            case "collabAgentToolCall":
            {
                var tool = StringOf(item["tool"]) ?? "call";
                var prompt = StringOf(item["prompt"]);
                var args = new JsonObject { ["tool"] = tool };
                if (StringOf(item["model"]) is { Length: > 0 } model)
                    args["model"] = model;
                if (!string.IsNullOrEmpty(prompt))
                    args["prompt"] = prompt;

                var brief = SingleLine(prompt);
                if (brief.Length > AgentPromptSummaryChars)
                    brief = brief[..TextTruncation.SafeCutIndex(brief, AgentPromptSummaryChars)] + "...";
                return new ToolCall(
                    AgentToolName,
                    brief.Length == 0 ? $"Agent {tool}" : $"Agent {tool}: {brief}",
                    args.ToJsonString(RelaxedJson));
            }

            case "imageView":
            {
                var path = SingleLine(StringOf(item["path"]));
                return path.Length == 0
                    ? new ToolCall(ImageViewToolName, "Viewing an image", "{}")
                    : new ToolCall(ImageViewToolName, $"Viewing image {path}", path);
            }

            case "imageGeneration":
                return new ToolCall(ImageGenerationToolName, "Generating an image", "{}");

            default:
                return null;
        }
    }

    /// <summary>
    /// The paths of a <c>fileChange</c> item's <c>changes</c> (<c>FileUpdateChange</c>: path, kind,
    /// diff), comma-separated, each marked when it is added, deleted or moved. Never the diff.
    /// </summary>
    private static string DescribeFileChanges(JsonArray? changes)
    {
        if (changes is null)
            return "";

        var paths = new List<string>();
        foreach (var change in changes)
        {
            if (change is not JsonObject entry)
                continue;
            var path = SingleLine(StringOf(entry["path"]));
            if (path.Length == 0)
                continue;

            var kind = entry["kind"] as JsonObject;
            var moved = SingleLine(StringOf(kind?["move_path"]));
            paths.Add((StringOf(kind?["type"]) ?? StringOf(entry["kind"])) switch
            {
                "add" => $"{path} (new)",
                "delete" => $"{path} (deleted)",
                _ when moved.Length > 0 => $"{path} → {moved}",
                _ => path,
            });
        }

        return string.Join(", ", paths);
    }

    /// <summary>The item kinds reported on completion when their start was not: they may start with nothing to show.</summary>
    private static bool IsReportedLate(string? itemType) =>
        itemType is "fileChange" or "webSearch" or "collabAgentToolCall" or "imageView" or "imageGeneration";

    private static string? ItemId(JsonObject item) =>
        StringOf(item["id"]) is { Length: > 0 } id ? id : null;

    /// <summary>The node's string, or null when it is absent or not a string.</summary>
    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string SingleLine(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.ReplaceLineEndings(" ").Trim();

    private AgentProgress? BuildItemCompletedProgress(JsonObject @params)
    {
        var item = @params["item"] as JsonObject;
        var itemType = item?["type"]?.GetValue<string>();

        if (itemType == "agentMessage")
        {
            var phase = item?["phase"]?.GetValue<string>();
            if (string.Equals(phase, "final_answer", StringComparison.OrdinalIgnoreCase))
                _turnHasFinalAnswerPhase = true;
            // Production codex app-server delivers the assistant's full reply text here —
            // NOT inside turn.items of the subsequent turn/completed notification.
            // Accumulate it so BuildTurnCompletedProgress can return the correct FinalResult.
            // Streaming deltas are already surfaced via item/agentMessage/delta, so no
            // additional AgentProgress event is emitted here.
            var assistantText = item?["text"]?.GetValue<string>();
            if (assistantText is not null)
                _currentTurnAssistantText = assistantText;
            // A message the model declared its final answer is never narration, whatever follows.
            _pendingNarration = string.IsNullOrWhiteSpace(assistantText)
                || string.Equals(phase, "final_answer", StringComparison.OrdinalIgnoreCase)
                ? null
                : assistantText;
            return null;
        }

        // A tool item whose start was not reported — it started with nothing to show, or its
        // start never arrived — is reported now, with what the completed item carries.
        if (item is not null && IsReportedLate(itemType)
            && ItemId(item) is { } id && !_reportedToolItems.Contains(id)
            && DescribeToolCall(itemType, item) is { } late)
        {
            return ReportToolCall(itemType, item, late);
        }

        // Every reported tool item ends in a tool_result, as the first three kinds always did.
        // The kinds without output text carry their final status, or nothing.
        var text = itemType switch
        {
            "commandExecution" => item?["aggregatedOutput"]?.GetValue<string>() ?? "",
            "mcpToolCall" => ExtractMcpToolResultText(item),
            "dynamicToolCall" => ExtractDynamicToolResultText(item),
            "fileChange" or "collabAgentToolCall" or "imageGeneration" => StringOf(item?["status"]) ?? "",
            "webSearch" or "imageView" => "",
            _ => null,
        };

        return text is null ? null : new AgentProgress
        {
            EventType = "tool_result",
            Summary = text,
            IsSignificant = false,
        };
    }

    private AgentProgress BuildTurnCompletedProgress(JsonObject @params, string turnId)
    {
        // A reported terminal must clear ownership even if its payload is malformed.
        _activeTurnId = null;
        _turnHasFinalAnswerPhase = false;
        if (@params["turn"] is not JsonObject turn)
        {
            _currentTurnAssistantText = "";
            ResetTurnItems();
            CompleteUsage(null);
            return new AgentProgress
            {
                EventType = "result",
                Summary = "Codex turn ended with a malformed completion",
                FinalResult = "Codex turn ended with a malformed completion",
                IsErrorResult = true,
                IsSignificant = true,
            };
        }
        var status = turn["status"]?.GetValue<string>() ?? "failed";
        // Primary: text accumulated from item/completed(agentMessage) notifications.
        // Fallback: scan turn.items in case a future protocol version re-populates it.
        var finalText = string.IsNullOrEmpty(_currentTurnAssistantText)
            ? ExtractAssistantText(turn)
            : _currentTurnAssistantText;
        _currentTurnAssistantText = "";
        ResetTurnItems();
        var durationMs = turn["durationMs"]?.GetValue<int?>() ?? 0;
        CompleteUsage(turn);
        var stats = _lastTurnUsage is null
            ? new ExecutionStats { DurationMs = durationMs }
            : new ExecutionStats
            {
                InputTokens = _lastTurnUsage.InputTokens,
                OutputTokens = _lastTurnUsage.OutputTokens,
                DurationMs = durationMs,
            };

        if (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            _messageCount++;
            return new AgentProgress
            {
                EventType = "result",
                Summary = finalText,
                FinalResult = finalText,
                SessionId = _threadId,
                Stats = stats,
                IsSignificant = true,
            };
        }

        var error = turn["error"] as JsonObject;
        var errorMessage = error?["message"]?.GetValue<string>() ?? (status == "interrupted" ? "Interrupted" : "Codex turn failed");
        return new AgentProgress
        {
            EventType = "result",
            Summary = errorMessage,
            FinalResult = errorMessage,
            SessionId = _threadId,
            Stats = stats,
            IsErrorResult = true,
            IsSignificant = true,
        };
    }

    private async Task<bool> InterruptTurnAsync(string turnId)
    {
        if (_stdin is null || _threadId is null)
            return false;

        try
        {
            var id = Interlocked.Increment(ref _nextRequestId);
            var message = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "turn/interrupt",
                ["params"] = new JsonObject
                {
                    ["threadId"] = _threadId,
                    ["turnId"] = turnId,
                },
            };

            await _stdin.WriteLineAsync(message.ToJsonString());
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CodexExecutor failed to interrupt active turn {TurnId}", turnId);
            return false;
        }
    }

    private enum DrainOutcome { Completed, Timeout, ChannelClosed, WriteFailed }

    /// <summary>Keep the channel single-reader until cleanup ends, including both start paths.</summary>
    private async Task AbandonOwnedTurnAsync(string turnId, string path, string reason, bool acquireTurnLock)
    {
        if (_activeTurnId != turnId)
            return;

        // Only our own deadline, never the caller's cancellation. Locks and drain share the
        // existing three-second budget, so contention cannot turn disposal into a long wait.
        using var cleanupCts = new CancellationTokenSource(InterruptDrainTimeout);
        var turnLockTaken = false;
        var sendLockTaken = false;
        var waitingFor = "turn";
        try
        {
            // /run has released _sendLock before reaching its streaming finally. Acquire in
            // the same order as task startup; D1 already owns _turnLock.
            if (acquireTurnLock)
            {
                turnLockTaken = await _turnLock.WaitAsync(InterruptDrainTimeout, cleanupCts.Token);
                if (!turnLockTaken)
                {
                    DeferAbandonedTurnRestart(turnId, path, reason, waitingFor);
                    return;
                }
            }
            waitingFor = "send";
            sendLockTaken = await _sendLock.WaitAsync(InterruptDrainTimeout, cleanupCts.Token);
            if (!sendLockTaken)
            {
                DeferAbandonedTurnRestart(turnId, path, reason, waitingFor);
                return;
            }

            // Another enumeration may own the id by the time both locks are acquired.
            if (_activeTurnId == turnId)
                await AbandonTurnAsync(turnId, path, reason, cleanupCts.Token);
        }
        catch (Exception)
        {
            // No second channel reader when locking fails, and never mask the consumer error.
            DeferAbandonedTurnRestart(turnId, path, reason, waitingFor);
        }
        finally
        {
            if (sendLockTaken) _sendLock.Release();
            if (turnLockTaken) _turnLock.Release();
        }
    }

    private void DeferAbandonedTurnRestart(string turnId, string path, string reason, string cleanupLock)
    {
        if (_activeTurnId != turnId)
            return;
        _activeTurnId = null;
        _turnHasFinalAnswerPhase = false;
        RequestRestart();
        try
        {
            _logger.LogWarning(
                "codex_turn_abandoned: turnId={TurnId} path={Path} reason={Reason} drain=write_failed restartRequested=true cleanupLock={CleanupLock}",
                turnId, path, reason, cleanupLock);
        }
        catch { } // Cleanup diagnostics cannot replace the original consumer exception.
    }

    /// <summary>Cleanup cannot replace the consumer's original exception or replay its task.</summary>
    private async Task AbandonTurnAsync(string turnId, string path, string reason, CancellationToken cleanupToken = default)
    {
        _activeTurnId = null;
        _turnHasFinalAnswerPhase = false;
        try
        {
            var outcome = await DrainInterruptedTurnAsync(turnId, cleanupToken);
            if (outcome != DrainOutcome.Completed)
                RequestRestart();
            var drain = outcome switch
            {
                DrainOutcome.Completed => "completed",
                DrainOutcome.Timeout => "timeout",
                DrainOutcome.ChannelClosed => "channel_closed",
                _ => "write_failed",
            };
            _logger.LogWarning(
                "codex_turn_abandoned: turnId={TurnId} path={Path} reason={Reason} drain={Drain} restartRequested={RestartRequested}",
                turnId, path, reason, drain, _restartRequested);
        }
        catch (Exception ex)
        {
            RequestRestart();
            // Even a failing diagnostic sink cannot mask the original consumer exception.
            try
            {
                _logger.LogWarning(ex, "codex_turn_abandoned: turnId={TurnId} path={Path} reason={Reason} drain=write_failed restartRequested=true", turnId, path, reason);
            }
            catch { }
        }
    }

    private async Task<DrainOutcome> DrainInterruptedTurnAsync(string turnId, CancellationToken cleanupToken = default)
    {
        _activeTurnId = null;
        _turnHasFinalAnswerPhase = false;
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cleanupToken);
        drainCts.CancelAfter(InterruptDrainTimeout);
        var written = false;
        try
        {
            // Bound the write as well as notification draining; neither uses the caller's token.
            written = await InterruptTurnAsync(turnId).WaitAsync(drainCts.Token);
            if (_notificationChannel is null)
            {
                return written ? DrainOutcome.ChannelClosed : DrainOutcome.WriteFailed;
            }
            while (true)
            {
                var notification = await _notificationChannel.Reader.ReadAsync(drainCts.Token);
                var method = notification["method"]?.GetValue<string>();
                var @params = notification["params"] as JsonObject;
                if (method is null || @params is null)
                    continue;

                ObserveLocalContext(method, @params);

                if (method == "thread/tokenUsage/updated")
                {
                    var updateTurnId = @params["turnId"]?.GetValue<string>();
                    if (updateTurnId == turnId)
                        ObserveTokenUsage(@params);
                    continue;
                }

                if (!AppliesToTurn(@params, turnId))
                    continue;

                if (method == "turn/completed")
                {
                    _currentTurnAssistantText = "";
                    ResetTurnItems();
                    // An interrupted turn still reached its own terminal: it gets its row.
                    CompleteUsage(@params["turn"] as JsonObject);
                    return DrainOutcome.Completed;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("CodexExecutor timed out draining interrupted turn {TurnId}", turnId);
            return written ? DrainOutcome.Timeout : DrainOutcome.WriteFailed;
        }
        catch (ChannelClosedException)
        {
            _logger.LogWarning("CodexExecutor notification channel closed while draining interrupted turn {TurnId}", turnId);
            return written ? DrainOutcome.ChannelClosed : DrainOutcome.WriteFailed;
        }
    }

    private async Task StopInternalAsync()
    {
        var pending = Volatile.Read(ref _pendingRequests);
        _readerCts?.Cancel();
        _readerCts?.Dispose();
        _readerCts = null;

        if (_process is not null)
        {
            try { await ProviderChildProcess.KillAsync(_process); }
            catch { }

            _process.Dispose();
            _process = null;
        }

        FailPendingRequests(pending, new InvalidOperationException("Codex app-server stopped before the request completed."));

        _stdin?.Dispose();
        _stdin = null;
        _notificationChannel = null;
        _threadId = null;
        _activeTurnId = null;
        _commandTurnId = null;
        _turnHasFinalAnswerPhase = false;
        _lastTurnUsage = null;
        // No terminal arrived: the turn gets no row.
        _usageTurn = null;
        _currentTurnAssistantText = "";
        ResetTurnItems();
        _messageCount = 0;
    }

    private void FailPendingRequests(
        ConcurrentDictionary<long, TaskCompletionSource<RpcOutcome>> pending, Exception ex)
    {
        foreach (var (id, tcs) in pending)
        {
            if (pending.TryRemove(id, out var request))
                request.TrySetException(ex);
            else
                tcs.TrySetException(ex);
        }
    }

    // G6 error mapping table — classify RpcErrorException and return structured AgentProgress.
    private AgentProgress BuildRpcErrorProgress(RpcErrorException ex)
    {
        if (ex.IsAuthFailure)
            return new AgentProgress
            {
                EventType = "result",
                Summary = "Codex authentication expired; restart requested while refreshed credentials are applied.",
                FinalResult = $"Codex authentication expired: {ex.Message}",
                IsErrorResult = true,
                IsSignificant = true,
            };

        if (ex.IsSessionError)
            return new AgentProgress
            {
                EventType = "result",
                Summary = "Codex session not found; cold restart requested for next task.",
                FinalResult = $"Codex session error: {ex.Message}",
                IsErrorResult = true,
                IsSignificant = true,
            };

        if (ex.IsContextError)
            return new AgentProgress
            {
                EventType = "result",
                Summary = "Codex context window or turn limit exceeded.",
                FinalResult = $"Codex context error: {ex.Message}",
                IsErrorResult = true,
                IsSignificant = true,
            };

        return new AgentProgress
        {
            EventType = "result",
            Summary = $"Codex RPC error ({ex.Method}): {ex.Message}",
            FinalResult = $"Codex RPC error: {ex.Message}",
            IsErrorResult = true,
            IsSignificant = true,
        };
    }

    private void LogRpcError(RpcErrorException ex)
    {
        if (ex.IsAuthFailure)
            _logger.LogWarning(
                "Codex auth error from {Method}; restart requested (statusCode={StatusCode}, action={Action})",
                ex.Method, ex.StatusCode, ex.Action ?? "none");
        else if (ex.IsSessionError)
            _logger.LogWarning("Codex session error from {Method}: {Message}", ex.Method, ex.Message);
        else if (ex.IsContextError)
            _logger.LogWarning("Codex context error from {Method}: {Message}", ex.Method, ex.Message);
        else
            _logger.LogError("Codex RPC error from {Method} (code={Code}): {Message}", ex.Method, ex.Code, ex.Message);
    }

    private static bool TryGetRequestId(JsonObject obj, out long id)
    {
        id = 0;
        if (obj["id"] is not JsonValue value)
            return false;

        try
        {
            id = value.GetValue<long>();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool AppliesToTurn(JsonObject @params, string? turnId) =>
        turnId is not null && string.Equals(@params["turnId"]?.GetValue<string>(), turnId, StringComparison.Ordinal)
        || turnId is not null && string.Equals((@params["turn"] as JsonObject)?["id"]?.GetValue<string>(), turnId, StringComparison.Ordinal);

    /// <summary>
    /// One <c>thread/tokenUsage/updated</c> for the current turn: the display stats keep reading
    /// <c>last</c>, the usage feed keeps the thread's cumulative <c>total</c> for this thread only.
    /// </summary>
    private void ObserveTokenUsage(JsonObject @params)
    {
        var tokenUsage = @params["tokenUsage"] as JsonObject;
        _lastTurnUsage = ParseTokenUsage(tokenUsage);

        var threadId = @params["threadId"]?.GetValue<string>();
        if (threadId is not null && threadId != _threadId)
            return;
        _usageTotal = tokenUsage?["total"] as JsonObject;
        _usageContextWindow = ProviderUsageSnapshot.ReadCount(tokenUsage?["modelContextWindow"]);
    }

    /// <summary>
    /// The usage row of the turn that just reached <c>turn/completed</c>, interrupted and failed
    /// turns included. An app-server that exits first leaves no terminal and no row.
    /// </summary>
    private void CompleteUsage(JsonObject? turn)
    {
        var usageTurn = _usageTurn;
        _usageTurn = null;
        if (usageTurn is null)
            return;
        try
        {
            _usage!.Complete(usageTurn, ProviderUsageSnapshot.ForCodex(
                _usageTotal, _usageContextWindow, ProviderUsageSnapshot.ReadCount(turn?["durationMs"]), _threadId,
                ProviderUsageSnapshot.ModelOrFallback(_threadModel, _config.Model), _processGeneration));
        }
        catch (Exception ex)
        {
            _usage!.RecordDrop(ex.GetType().Name);
        }
    }

    private static ThreadTokenUsageSnapshot? ParseTokenUsage(JsonObject? tokenUsage)
    {
        var last = tokenUsage?["last"] as JsonObject;
        if (last is null)
            return null;

        return new ThreadTokenUsageSnapshot(
            last["inputTokens"]?.GetValue<int>() ?? 0,
            last["outputTokens"]?.GetValue<int>() ?? 0);
    }

    private static string ExtractAssistantText(JsonObject turn)
    {
        if (turn["items"] is not JsonArray items)
            return "";

        string finalText = "";
        foreach (var itemNode in items)
        {
            if (itemNode is not JsonObject item)
                continue;

            if (item["type"]?.GetValue<string>() == "agentMessage")
                finalText = item["text"]?.GetValue<string>() ?? finalText;
        }

        return finalText;
    }

    private static string ExtractMcpToolResultText(JsonObject? item)
    {
        var result = item?["result"] as JsonObject;
        if (result?["content"] is JsonArray content)
        {
            var parts = new List<string>(content.Count);
            foreach (var partNode in content)
            {
                if (partNode is JsonObject part && StringOf(part["type"]) != "image" && StringOf(part["text"]) is { } text)
                    parts.Add(text);
            }
            return string.Join("", parts);
        }

        return item?["error"]?["message"]?.GetValue<string>() ?? "";
    }

    private static string ExtractDynamicToolResultText(JsonObject? item)
    {
        if (item?["contentItems"] is not JsonArray items)
            return item?["success"]?.GetValue<bool>() == true ? "Tool completed." : "";

        var parts = new List<string>(items.Count);
        foreach (var partNode in items)
        {
            if (partNode is JsonObject part && part["text"] is JsonValue text)
                parts.Add(text.GetValue<string>());
        }
        return string.Join("", parts);
    }

    internal static bool IsTurnSteerPreconditionFailureForTests(long code, string message) =>
        IsTurnSteerPreconditionFailure(new RpcErrorException("turn/steer", code, message, null));

    private static bool IsTurnSteerPreconditionFailure(RpcErrorException ex) =>
        string.Equals(ex.Method, "turn/steer", StringComparison.Ordinal)
        && ex.Code == -32600
        && (ex.Message.Contains("no active turn to steer", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("expected active turn id", StringComparison.OrdinalIgnoreCase));

    private sealed record RpcOutcome(JsonObject? Result, JsonObject? Error);

    private sealed record ThreadTokenUsageSnapshot(int InputTokens, int OutputTokens);

    private sealed class RpcErrorException(string method, long code, string message, JsonNode? errorData) : Exception(message)
    {
        public string Method { get; } = method;
        public long Code { get; } = code;
        public JsonNode? ErrorData { get; } = errorData;
        public string? ErrorCode { get; init; }
        public int? StatusCode { get; init; }
        public string? Action { get; init; }
        public bool IsAuthFailure =>
            string.Equals(ErrorCode, "Auth", StringComparison.OrdinalIgnoreCase)
            && StatusCode == 401
            && string.Equals(Action, "relogin", StringComparison.OrdinalIgnoreCase);

        // Thread-not-found: triggers cold restart so the next task starts a fresh thread.
        public bool IsSessionError =>
            (ErrorCode?.Contains("NotFound", StringComparison.OrdinalIgnoreCase) ?? false)
            || Message.Contains("thread", StringComparison.OrdinalIgnoreCase) && Message.Contains("not found", StringComparison.OrdinalIgnoreCase);

        // Context-window / turn-limit exceeded.
        public bool IsContextError =>
            (ErrorCode?.Contains("ContextWindow", StringComparison.OrdinalIgnoreCase) ?? false)
            || (ErrorCode?.Contains("TurnLimit", StringComparison.OrdinalIgnoreCase) ?? false)
            || Message.Contains("context window", StringComparison.OrdinalIgnoreCase);

        public static RpcErrorException From(string method, JsonObject error)
        {
            var code = error["code"]?.GetValue<long>() ?? 0;
            var message = error["message"]?.GetValue<string>() ?? "JSON-RPC error";
            var data = error["data"];
            var dataObject = data as JsonObject;
            return new RpcErrorException(method, code, message, data)
            {
                ErrorCode = dataObject?["errorCode"]?.GetValue<string>(),
                StatusCode = dataObject?["statusCode"]?.GetValue<int?>(),
                Action = dataObject?["action"]?.GetValue<string>(),
            };
        }
    }
}

file static class JsonNodeExtensions
{
    public static JsonObject RequireObject(this JsonObject obj, string propertyName) =>
        obj[propertyName] as JsonObject ?? throw new InvalidOperationException($"Expected object property '{propertyName}'.");

    public static string RequireString(this JsonObject obj, string propertyName) =>
        obj[propertyName]?.GetValue<string>() ?? throw new InvalidOperationException($"Expected string property '{propertyName}'.");

    public static JsonValueKind? GetValueKindSafe(this JsonNode? node)
    {
        if (node is null)
            return null;

        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.ValueKind;
    }
}
