using System.Runtime.CompilerServices;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Fleet.Shared;
using Microsoft.Extensions.Logging;

namespace Fleet.Agent.Tests;

/// <summary>
/// #357: <see cref="WarmupService"/> must run its startup warmup under the per-agent
/// <c>WarmupTimeoutSeconds</c> instead of the old hard-coded 60 s, and a timeout must stay
/// non-fatal. The configured seconds appear in the start and timeout log lines so operators can
/// tell configuration apart from a slow or wedged provider. #851: the warmup is
/// <see cref="IAgentExecutor.WarmupAsync"/>, never a turn.
/// </summary>
/// <remarks>
/// The startup delay is injected as zero so no test waits the fixed 3 s host grace period. The
/// timeout itself is the production <c>CancellationTokenSource.CancelAfter</c> path exercised with
/// a 1 s configured value — the service trusts provisioned config, so range enforcement belongs
/// to the orchestrator write paths, not here.
/// </remarks>
public class WarmupServiceTests
{
    [Fact]
    public void AgentOptions_DefaultsToTheSharedDefault()
    {
        var defaults = new AgentOptions { Name = "agent1", Role = "r", WorkDir = "/tmp" };
        Assert.Equal(WarmupTimeout.DefaultSeconds, defaults.WarmupTimeoutSeconds);
    }

    [Fact]
    public async Task ConfiguredTimeout_CancelsTheWarmup_AndStaysNonFatal()
    {
        var logger = new CapturingLogger<WarmupService>();
        // Never finishes: the only way the warmup ends is CancelAfter firing.
        var executor = new WarmupExecutor(hang: true);
        using var service = new WarmupService(executor, warmupTimeoutSeconds: 1, logger, startupDelay: TimeSpan.Zero);

        await service.StartAsync(CancellationToken.None);
        await RunTask(service.ExecuteTask!);

        var timeout = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.Contains("cold-start", timeout.Message);
        Assert.Contains("after 1s", timeout.Message);
    }

    /// <summary>#851: the executor is warmed, and no turn — no "ping" — is sent to it.</summary>
    [Fact]
    public async Task Warmup_StartsTheExecutor_WithoutSendingATurn()
    {
        var logger = new CapturingLogger<WarmupService>();
        var executor = new WarmupExecutor();
        using var service = new WarmupService(executor, warmupTimeoutSeconds: 180, logger, startupDelay: TimeSpan.Zero);

        await service.StartAsync(CancellationToken.None);
        await RunTask(service.ExecuteTask!);

        Assert.Equal(1, executor.Warmups);
        Assert.Empty(executor.Turns);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information && e.Message.Contains("timeout 180s"));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information && e.Message.Contains("warmup complete"));
    }

    [Fact]
    public async Task AFailedWarmup_IsLoggedNotThrown()
    {
        var logger = new CapturingLogger<WarmupService>();
        var executor = new WarmupExecutor(failure: new InvalidOperationException("synthetic start failure"));
        using var service = new WarmupService(executor, warmupTimeoutSeconds: 60, logger, startupDelay: TimeSpan.Zero);

        await service.StartAsync(CancellationToken.None);
        await RunTask(service.ExecuteTask!);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("warmup failed"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("warmup complete"));
        Assert.Empty(executor.Turns);
    }

    [Fact]
    public async Task TheWarmup_IsMarkedAsExecutorUseTheTaskQueueDidNotStart()
    {
        // While the warmup runs, the task queue must not inject a real message into it.
        var executor = new WarmupExecutor(hang: true);
        var manager = new TaskManager(
            Microsoft.Extensions.Options.Options.Create(new AgentOptions { Name = "agent1", Role = "r", WorkDir = "/tmp" }),
            executor, new SessionManager(), Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskManager>.Instance);
        using var service = new WarmupService(executor, warmupTimeoutSeconds: 1, new CapturingLogger<WarmupService>(),
            startupDelay: TimeSpan.Zero, taskManager: manager);
        Assert.False(manager.ExecutorBusyElsewhere);

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var seenBusy = false;
        while (!service.ExecuteTask!.IsCompleted && DateTime.UtcNow < deadline)
        {
            seenBusy |= manager.ExecutorBusyElsewhere;
            if (seenBusy) break;
            await Task.Delay(5);
        }
        await RunTask(service.ExecuteTask!);

        Assert.True(seenBusy);
        Assert.False(manager.ExecutorBusyElsewhere);
    }

    private static Task RunTask(Task task) =>
        task.WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>An executor whose warmup completes, hangs until cancelled, or throws; every turn is recorded.</summary>
    private sealed class WarmupExecutor(bool hang = false, Exception? failure = null) : IAgentExecutor
    {
        private int _warmups;
        public int Warmups => _warmups;
        public List<string> Turns { get; } = [];
        public string? LastSessionId => null;
        public DateTimeOffset LastActivity => DateTimeOffset.UtcNow;
        public bool IsProcessWarm => false;

        public async Task WarmupAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _warmups);
            if (failure is not null) throw failure;
            if (hang) await Task.Delay(Timeout.Infinite, ct);
        }

#pragma warning disable CS1998
        public async IAsyncEnumerable<AgentProgress> ExecuteAsync(
            string task,
            IReadOnlyList<MessageImage>? images = null,
            IReadOnlyList<MessageDocument>? documents = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Turns.Add(task);
            yield return new AgentProgress { EventType = "result", Summary = "", FinalResult = "" };
        }
#pragma warning restore CS1998

        public Task<MidTurnInjectionResult> TryInjectMessageAsync(string task, IReadOnlyList<MessageImage>? images = null, IReadOnlyList<MessageDocument>? documents = null, CancellationToken ct = default)
            => Task.FromResult(MidTurnInjectionResult.NoActiveTurn());
        public Task StopProcessAsync() => Task.CompletedTask;
        public Task<bool> TryStopProcessAsync() => Task.FromResult(false);
        public void RequestRestart() { }
        public IAsyncEnumerable<AgentProgress> SendCommandAsync(string command, CancellationToken ct = default) => ExecuteAsync(command, ct: ct);
        public IReadOnlyCollection<BackgroundTaskInfo> GetActiveBackgroundTasks() => [];
        public Task<bool> CancelBackgroundTaskAsync(string taskId, CancellationToken ct = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
