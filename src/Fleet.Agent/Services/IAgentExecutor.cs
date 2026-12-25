using Fleet.Agent.Models;

namespace Fleet.Agent.Services;

/// <summary>
/// Abstraction over the LLM process that executes agent tasks.
/// Implementations manage process lifecycle, streaming I/O, and session state.
/// </summary>
public enum MidTurnInjectionStatus
{
    Injected,
    Unsupported,
    NoActiveTurn,
    Failed,
}

public sealed record MidTurnInjectionResult(MidTurnInjectionStatus Status, string? Error = null)
{
    public static MidTurnInjectionResult Injected { get; } = new(MidTurnInjectionStatus.Injected);
    public static MidTurnInjectionResult Unsupported { get; } = new(MidTurnInjectionStatus.Unsupported);
    public static MidTurnInjectionResult NoActiveTurn(string? error = null) => new(MidTurnInjectionStatus.NoActiveTurn, error);
    public static MidTurnInjectionResult Failed(string error) => new(MidTurnInjectionStatus.Failed, error);
}

public interface IAgentExecutor : IAsyncDisposable
{
    /// <summary>Send a task to the LLM process, streaming progress events.</summary>
    IAsyncEnumerable<AgentProgress> ExecuteAsync(
        string task,
        IReadOnlyList<MessageImage>? images = null,
        IReadOnlyList<MessageDocument>? documents = null,
        CancellationToken ct = default);

    /// <summary>
    /// Starts the provider process ahead of the first task, for <see cref="WarmupService"/>,
    /// without sending it a turn (#851). A turn would be kept in the provider's session, and would
    /// take <see cref="PromptAssembler.NewSessionLine"/> from the first real one. An executor
    /// with no process to start does nothing.
    /// </summary>
    Task WarmupAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Attempts to deliver additional user input into the currently active turn without
    /// waiting for that turn to finish. Providers without a live injection primitive
    /// return Unsupported so TaskManager can queue the message for the next turn.
    /// </summary>
    Task<MidTurnInjectionResult> TryInjectMessageAsync(
        string task,
        IReadOnlyList<MessageImage>? images = null,
        IReadOnlyList<MessageDocument>? documents = null,
        CancellationToken ct = default) =>
        Task.FromResult(MidTurnInjectionResult.Unsupported);

    /// <summary>
    /// After a turn that had messages injected into it, reads the answers of any further turns
    /// the provider started on its own for those messages (#369), one result per such turn.
    /// Called only when an injection happened; the wait for a turn to start is bounded, so an
    /// absorbed injection costs a short pause and nothing else. Providers that always fold an
    /// injection into the running turn, or cannot inject, yield nothing.
    /// </summary>
    IAsyncEnumerable<AgentProgress> ReadInjectedTurnAnswersAsync(int injectedMessages, CancellationToken ct = default) =>
        NoInjectedTurnAnswersAsync();

    private static async IAsyncEnumerable<AgentProgress> NoInjectedTurnAnswersAsync()
    {
        await Task.CompletedTask;
        yield break;
    }

    /// <summary>
    /// Stop the running process and forget its session: the next start is a new session. This is
    /// what <c>/reset</c> and <c>/stop</c> mean, so a provider that keeps a session file
    /// (<see cref="Fleet.Shared.AgentSessionFile"/>) removes it here.
    /// </summary>
    Task StopProcessAsync();

    /// <summary>
    /// Try to stop the process so the next task starts a new one, as a credential change needs;
    /// returns false if it could not be stopped now. The session is kept: a provider that can
    /// resume one does so on that next start.
    /// </summary>
    Task<bool> TryStopProcessAsync();

    /// <summary>Request a process restart on the next execution.</summary>
    void RequestRestart();

    /// <summary>
    /// Send a raw command (e.g. /compact, /status) directly to the executor's stdin.
    /// Returns the result text, or null if the process isn't running.
    /// </summary>
    IAsyncEnumerable<AgentProgress> SendCommandAsync(string command, CancellationToken ct = default);

    /// <summary>
    /// True when the process is alive and has context in memory,
    /// so callers can skip re-sending redundant context.
    /// </summary>
    bool IsProcessWarm { get; }

    /// <summary>
    /// True when the provider keeps the conversation between turns, in a session that outlives the
    /// process (Claude, Codex, Gemini). Prompts for such a provider never carry recent chat
    /// history: the session already holds it. False for an executor that does not say.
    /// </summary>
    bool KeepsConversation => false;

    /// <summary>
    /// How the session in use began: <c>new</c> when this agent started it since its container
    /// came up, <c>resumed</c> when it was taken over from the session file. Null when there is no
    /// session yet, and for a provider that keeps none.
    /// </summary>
    string? SessionOrigin => null;

    /// <summary>
    /// The latest subscription rate-limit snapshot the provider reported during this executor's
    /// turns (#726), carried on the heartbeat. Null until one arrives, and for a provider without one.
    /// </summary>
    ProviderQuota? Quota => null;

    /// <summary>Session/resume token from the last execution.</summary>
    string? LastSessionId { get; }

    /// <summary>When the last task was sent or received.</summary>
    DateTimeOffset LastActivity { get; }

    /// <summary>
    /// Snapshot of currently active background subagent tasks.
    /// Populated from task_started/task_progress/task_notification NDJSON events.
    /// </summary>
    IReadOnlyCollection<BackgroundTaskInfo> GetActiveBackgroundTasks();

    /// <summary>
    /// Request cancellation of a specific background subagent task by ID.
    /// Sends a TaskStop command to the Claude process via stdin.
    /// Returns false if the task ID is not found in the active set.
    /// </summary>
    Task<bool> CancelBackgroundTaskAsync(string taskId, CancellationToken ct = default);
}
