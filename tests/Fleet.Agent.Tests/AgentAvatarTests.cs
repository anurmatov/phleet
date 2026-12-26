using System.Runtime.CompilerServices;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

/// <summary>
/// Issue #899: per-turn avatar path hint when /app/skills/avatar.{png,jpg,webp} exists or changes,
/// removal notice on delete, zero overhead when absent or unchanged, and live delivery across turns
/// on one warm executor without restarting the agent.
/// </summary>
public sealed class AgentAvatarTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private string SkillsDir => Path.Combine(_root, "skills");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("avatar.png")]
    [InlineData("avatar.jpg")]
    [InlineData("avatar.webp")]
    public void Prepare_ReturnsSingleLineHint_WhenAvatarFileExists(string fileName)
    {
        Directory.CreateDirectory(SkillsDir);
        File.WriteAllBytes(Path.Combine(SkillsDir, fileName), [1, 2, 3]);

        var avatar = new AgentAvatar(SkillsDir);
        var prepared = avatar.Prepare();

        Assert.Equal($"Your avatar image is at /app/skills/{fileName}.", prepared.Notice);
        Assert.Equal(fileName, prepared.Snapshot);

        avatar.Delivered(prepared.Snapshot);
        Assert.Null(avatar.Prepare().Notice);
    }

    [Fact]
    public void Prepare_ReturnsNull_WhenAvatarFileOrDirectoryIsAbsent()
    {
        Assert.Null(new AgentAvatar(Path.Combine(_root, "missing")).Prepare().Notice);

        Directory.CreateDirectory(SkillsDir);
        Assert.Null(new AgentAvatar(SkillsDir).Prepare().Notice);
    }

    [Fact]
    public async Task WarmSession_ReceivesUpload_FormatSwitch_AndDeletion_AcrossTurns_WithoutRestart()
    {
        Directory.CreateDirectory(SkillsDir);
        var avatar = new AgentAvatar(SkillsDir);
        var executor = new WarmRecordingExecutor();
        var options = Options.Create(new AgentOptions { Name = "agent1", Role = "test", WorkDir = _root });
        var manager = new TaskManager(
            options, executor, new SessionManager(), NullLogger<TaskManager>.Instance, avatar: avatar);

        async Task<string> RunTurnAsync(string task)
        {
            var beforeCount = executor.Prompts.Count;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(long _, string __, string? ___, TaskSource ____, bool _____, string? ______, string? _______, CompletionKind ________) => done.TrySetResult();
            manager.OnTaskCompleted += Handler;
            try
            {
                await manager.StartTask(1, task, task, isSessionTask: true, source: TaskSource.Relay);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                manager.OnTaskCompleted -= Handler;
            }
            Assert.Equal(beforeCount + 1, executor.Prompts.Count);
            return executor.Prompts[^1];
        }

        // 1. Absent initially: zero overhead.
        Assert.Equal("turn-1", await RunTurnAsync("turn-1"));

        // 2. Upload PNG while session stays warm: next turn gets the single-line path hint.
        var pngPath = Path.Combine(SkillsDir, "avatar.png");
        File.WriteAllBytes(pngPath, [1, 2, 3]);
        Assert.Equal("Your avatar image is at /app/skills/avatar.png.\nturn-2", await RunTurnAsync("turn-2"));

        // 3. Unchanged on subsequent turn: zero overhead.
        Assert.Equal("turn-3", await RunTurnAsync("turn-3"));

        // 4. Format switch (PNG -> WebP) without restart: next turn points to avatar.webp only.
        var webpPath = Path.Combine(SkillsDir, "avatar.webp");
        File.WriteAllBytes(webpPath, [4, 5, 6]);
        File.Delete(pngPath);
        var turn4 = await RunTurnAsync("turn-4");
        Assert.Equal("Your avatar image is at /app/skills/avatar.webp.\nturn-4", turn4);
        Assert.DoesNotContain("avatar.png", turn4, StringComparison.Ordinal);

        // 5. Unchanged after format switch: zero overhead.
        Assert.Equal("turn-5", await RunTurnAsync("turn-5"));

        // 6. Failed turn during deletion does not mark removal delivered; next successful turn delivers it.
        File.Delete(webpPath);
        executor.FailNextTurn = true;
        Assert.Equal($"{AgentAvatar.RemovedNotice}\nturn-6-failed", await RunTurnAsync("turn-6-failed"));
        Assert.Equal($"{AgentAvatar.RemovedNotice}\nturn-6-ok", await RunTurnAsync("turn-6-ok"));

        // 7. Still absent after deletion delivered: zero overhead.
        Assert.Equal("turn-7", await RunTurnAsync("turn-7"));
        Assert.Equal(0, executor.Restarts);
    }

    private sealed class WarmRecordingExecutor : IAgentExecutor
    {
        public List<string> Prompts { get; } = [];
        public bool FailNextTurn { get; set; }
        public int Restarts { get; private set; }
        public string? LastSessionId => "warm-session";
        public DateTimeOffset LastActivity => DateTimeOffset.UtcNow;
        public bool IsProcessWarm => true;

        public async IAsyncEnumerable<AgentProgress> ExecuteAsync(
            string task,
            IReadOnlyList<MessageImage>? images = null,
            IReadOnlyList<MessageDocument>? documents = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Prompts.Add(task);
            await Task.Yield();
            if (FailNextTurn)
            {
                FailNextTurn = false;
                yield return new AgentProgress { EventType = "error", Summary = "transient error" };
                yield break;
            }
            yield return new AgentProgress { EventType = "result", Summary = "ok", FinalResult = "ok" };
        }

        public Task<MidTurnInjectionResult> TryInjectMessageAsync(
            string task, IReadOnlyList<MessageImage>? images = null,
            IReadOnlyList<MessageDocument>? documents = null, CancellationToken ct = default) =>
            Task.FromResult(MidTurnInjectionResult.NoActiveTurn("none"));

        public Task StopProcessAsync() => Task.CompletedTask;
        public Task<bool> TryStopProcessAsync() => Task.FromResult(false);
        public void RequestRestart() => Restarts++;
        public IAsyncEnumerable<AgentProgress> SendCommandAsync(string command, CancellationToken ct = default) =>
            ExecuteAsync(command, ct: ct);
        public IReadOnlyCollection<BackgroundTaskInfo> GetActiveBackgroundTasks() => [];
        public Task<bool> CancelBackgroundTaskAsync(string taskId, CancellationToken ct = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
