using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services.Push;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// The owner's activity feed (#876): one card per agent turn and per workflow run, kept for 14 days,
/// and the frames that tell an open page about them.
/// </summary>
/// <remarks>
/// <para>
/// The only writer of <see cref="ActivityItem"/> and <see cref="ActivityStep"/>. Turns come from the
/// agents' <see cref="AgentActivityEvent"/>s, which the broker consumer hands over without waiting:
/// a database that is slow or gone holds them in a bounded queue here and never holds up a heartbeat.
/// Runs come from the workflow poller's snapshot and from a query for the runs that closed.
/// </para>
/// <para>
/// Best effort: a full queue drops events, steps before starts and endings, and counts them. No log
/// line carries a title or a step's text.
/// </para>
/// </remarks>
public sealed class ActivityFeedService(
    IServiceScopeFactory scopes,
    AgentRegistry agents,
    WorkflowStore workflows,
    TemporalClientRegistry temporal,
    TimeProvider time,
    ILogger<ActivityFeedService> logger) : BackgroundService
{
    public const string TurnKind = "turn";
    public const string RunKind = "run";

    internal const int QueueCapacity = 10_000;

    /// <summary>Steps are refused past this depth, so a start or an ending still finds room.</summary>
    internal const int StepCapacity = 9_000;

    /// <summary>Steps stored per card, its request and result aside. The card's count goes on.</summary>
    internal const int MaxStoredSteps = 500;

    /// <summary>What an open page may fall behind by before its socket is closed and it reads again.</summary>
    internal const int SubscriberCapacity = 5_000;

    private const int BatchSize = 200;
    private const int PruneBatchSize = 1_000;
    private const int LastStepChars = 200;

    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    /// <summary>A turn card is given up once its agent has said it is idle for this long.</summary>
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(60);

    /// <summary>…or has said nothing at all for this long, counted from this process's start.</summary>
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(5);

    /// <summary>A run card is given up after this long without the run being listed, open or closed.</summary>
    internal static readonly TimeSpan MissingRunLimit = TimeSpan.FromMinutes(10);

    /// <summary>How far before the newest recorded close the next query starts: Temporal lists a close late.</summary>
    internal static readonly TimeSpan ClosedRunOverlap = TimeSpan.FromMinutes(10);

    /// <summary>At most one frame per card in this time, a new card or a change of status aside.</summary>
    internal static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> Origins =
    [
        AgentActivityOrigin.Workflow, AgentActivityOrigin.Relay, AgentActivityOrigin.Telegram,
        AgentActivityOrigin.Chat, AgentActivityOrigin.Consultation, AgentActivityOrigin.CheckIn,
    ];

    private static readonly HashSet<string> Endings =
        [ActivityStatus.Done, ActivityStatus.Failed, ActivityStatus.Canceled, ActivityStatus.Unknown, ActivityStatus.Idle];

    private readonly Channel<AgentActivityEvent> _events = Channel.CreateBounded<AgentActivityEvent>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly Channel<bool> _polls = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>One write at a time: a sweep must not close a card whose ending is being stored.</summary>
    private readonly SemaphoreSlim _writes = new(1, 1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastEventAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _idleSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTimeOffset _startedAt = time.GetUtcNow();
    private DateTimeOffset _pruneAt;
    private long _dropped;

    /// <summary>The newest close time recorded per namespace, once it has been read from the cards.</summary>
    private readonly Dictionary<string, DateTimeOffset> _closedUpTo = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DateTimeOffset> _missingSince = [];

    private readonly ConcurrentDictionary<Channel<byte[]>, bool> _subscribers = new();
    private readonly Lock _frameLock = new();
    private readonly Dictionary<long, long> _frameSentAt = [];
    private readonly Dictionary<long, ActivityCard> _heldFrames = [];

    /// <summary>Every run a namespace closed since a time. Throws when the answer is not complete. Replaced in tests.</summary>
    internal Func<string, DateTimeOffset, CancellationToken, Task<IReadOnlyList<WorkflowSummary>>> ListClosed { get; init; } =
        temporal.ListClosedSinceAsync;

    /// <summary>Events dropped so far: refused, queue full, or not storable.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    // ── in: the broker consumer and the workflow poller ──────────────────────────────────────────

    /// <summary>Takes one broker message. Returns at once and never throws.</summary>
    public bool TryEnqueue(string routingKey, ReadOnlyMemory<byte> body)
    {
        if (Read(routingKey, body) is not { } e) return Drop("invalid");

        _lastEventAt[e.Agent] = time.GetUtcNow();
        var isStep = e.Kind is not (AgentActivityKind.Started or AgentActivityKind.Ended);
        return (!isStep || _events.Reader.Count < StepCapacity) && _events.Writer.TryWrite(e) || Drop("queue_full");
    }

    /// <summary>The poller has just replaced the workflow snapshot. Returns at once.</summary>
    public void RunsPolled() => _polls.Writer.TryWrite(true);

    /// <summary>The event a message holds, or null when it is not one from the agent its key names.</summary>
    private static AgentActivityEvent? Read(string routingKey, ReadOnlyMemory<byte> body)
    {
        if (body.Length > AgentActivityEvent.MaxBytes) return null;
        try
        {
            var e = JsonSerializer.Deserialize<AgentActivityEvent>(body.Span);
            if (e is not { Agent.Length: > 0 and <= 100, CardId.Length: > 0 and <= 64, Seq: >= 0 }
                || !string.Equals(routingKey, OrchestratorBroker.AgentKey(OrchestratorBroker.Activity, e.Agent.ToLowerInvariant()), StringComparison.Ordinal)
                || (e.Origin is not null && !Origins.Contains(e.Origin))
                || (e.Kind == AgentActivityKind.Ended && (e.Status is null || !Endings.Contains(e.Status))))
                return null;

            var run = e is { Namespace.Length: > 0 and <= 200, RunId.Length: > 0 and <= 50, WorkflowId.Length: > 0 and <= 1000 };
            return e with
            {
                Agent = e.Agent.ToLowerInvariant(),
                Sender = Cut(e.Sender, 100),
                Title = Cut(e.Title, AgentActivityEvent.MaxTitleChars),
                Text = Cut(e.Text, AgentActivityEvent.MaxTextChars),
                Namespace = run ? e.Namespace : null,
                WorkflowId = run ? e.WorkflowId : null,
                RunId = run ? e.RunId : null,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    // ── the loops ────────────────────────────────────────────────────────────────────────────────

    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        RunUntilStoppedAsync(StoreEventsAsync, ct),
        RunUntilStoppedAsync(FollowRunsAsync, ct),
        RunUntilStoppedAsync(SweepAsync, ct),
        RunUntilStoppedAsync(FlushFramesAsync, ct));

    private static async Task RunUntilStoppedAsync(Func<CancellationToken, Task> loop, CancellationToken ct)
    {
        try { await loop(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task StoreEventsAsync(CancellationToken ct)
    {
        while (await _events.Reader.WaitToReadAsync(ct))
        {
            var batch = new List<AgentActivityEvent>();
            while (batch.Count < BatchSize && _events.Reader.TryRead(out var e)) batch.Add(e);
            await StoreAsync(batch, ct);
        }
    }

    /// <summary>
    /// Stores a batch, whole or not at all, and waits for a database that is away. With the database
    /// there, what cannot be stored is dropped, so one bad event cannot hold up the rest.
    /// </summary>
    private async Task StoreAsync(IReadOnlyList<AgentActivityEvent> batch, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await ApplyAsync(batch, ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Activity events not stored ({Error}), {Waiting} waiting", ex.GetType().Name, _events.Reader.Count);
            }

            if (!await DatabaseAnswersAsync(ct))
            {
                await Task.Delay(RetryDelay, ct);
                continue;
            }
            if (batch.Count == 1)
            {
                Drop("not_storable");
                return;
            }
            foreach (var e in batch) await StoreAsync([e], ct);
            return;
        }
    }

    private async Task<bool> DatabaseAnswersAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.CanConnectAsync(ct);
    }

    private async Task FollowRunsAsync(CancellationToken ct)
    {
        await foreach (var _ in _polls.Reader.ReadAllAsync(ct))
            await LoggedAsync("Following workflow runs", RecordRunsAsync, ct);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            await LoggedAsync("Closing lost turns", CloseLostTurnsAsync, ct);
            if (time.GetUtcNow() < _pruneAt) continue;
            _pruneAt = time.GetUtcNow() + PruneInterval;
            await LoggedAsync("Pruning activity", PruneAsync, ct);
        }
    }

    private async Task LoggedAsync(string what, Func<CancellationToken, Task> pass, CancellationToken ct)
    {
        try { await pass(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The next pass starts over from what is stored.
            logger.LogWarning("{What} failed ({Error})", what, ex.GetType().Name);
        }
    }

    // ── turns ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Stores events in the order they came, in one transaction. Storing one twice changes nothing.</summary>
    internal Task ApplyAsync(IReadOnlyList<AgentActivityEvent> batch, CancellationToken ct) => WriteAsync(async (db, changes) =>
    {
        var keys = batch.Select(TurnKey).Distinct().ToList();
        var names = batch.Select(e => e.Agent).Distinct().ToList();
        var cards = await db.ActivityItems.Where(i => keys.Contains(i.ItemKey)).ToDictionaryAsync(i => i.ItemKey, ct);
        var open = await db.ActivityItems
            .Where(i => i.Status == ActivityStatus.Running && i.Kind == TurnKind && names.Contains(i.Agent!)).ToListAsync(ct);

        // A batch whose commit was not confirmed is stored again.
        var ids = cards.Values.Select(c => c.Id).ToList();
        var firstSeq = batch.Min(e => e.Seq);
        var stored = (await db.ActivitySteps.Where(s => ids.Contains(s.ItemId) && s.Seq >= firstSeq)
            .Select(s => new { s.Item!.ItemKey, s.Seq }).ToListAsync(ct)).Select(s => (s.ItemKey, s.Seq)).ToHashSet();

        foreach (var e in batch)
        {
            var key = TurnKey(e);
            if (!cards.TryGetValue(key, out var card))
            {
                if (e.Origin is null) continue;
                // An agent runs one turn at a time: whatever it had open is over, and how is not known.
                foreach (var left in open.Where(c => c.Agent == e.Agent && c.EndedAt is null))
                    End(changes, left, ActivityStatus.Unknown, time.GetUtcNow());
                var privateChat = IsPrivateChat(e.Origin);
                card = new ActivityItem
                {
                    ItemKey = key, Kind = TurnKind, Origin = e.Origin, Agent = e.Agent, Sender = e.Sender,
                    Title = privateChat ? null : e.Title,
                    Status = ActivityStatus.Running, StartedAt = e.At.UtcDateTime, UpdatedAt = e.At.UtcDateTime,
                    Namespace = e.Namespace, WorkflowId = e.WorkflowId, RunId = e.RunId,
                };
                db.ActivityItems.Add(card);
                cards[key] = card;
                open.Add(card);
                changes[card] = true;
            }

            if (card.Status is not (ActivityStatus.Running or ActivityStatus.Unknown)) continue;

            var isPrivateChat = IsPrivateChat(card.Origin);
            var kind = e.Kind switch
            {
                AgentActivityKind.Started => "request",
                AgentActivityKind.Ended => "result",
                _ => e.Kind,
            };
            if (isPrivateChat)
            {
                if (e.Kind == AgentActivityKind.Tool && e.Text is { Length: > 0 } toolText && e.Seq <= MaxStoredSteps && stored.Add((key, e.Seq)))
                    card.Steps.Add(new ActivityStep { Seq = e.Seq, Kind = kind, Text = toolText, Truncated = e.Truncated == true, At = e.At.UtcDateTime });
                else if (e.Kind == AgentActivityKind.Ended
                    && e.Status is ActivityStatus.Done or ActivityStatus.Failed
                    && stored.Add((key, e.Seq)))
                    card.Steps.Add(new ActivityStep { Seq = e.Seq, Kind = "result", Text = PrivateChatSummary(card.Agent, card.Sender), Truncated = false, At = e.At.UtcDateTime });
            }
            else if (e.Text is { Length: > 0 } text && (e.Seq <= MaxStoredSteps || e.Kind == AgentActivityKind.Ended) && stored.Add((key, e.Seq)))
            {
                card.Steps.Add(new ActivityStep { Seq = e.Seq, Kind = kind, Text = text, Truncated = e.Truncated == true, At = e.At.UtcDateTime });
            }

            // The seq counts the steps, those that were dropped on the way included.
            card.StepCount = Math.Max(card.StepCount, e.Kind == AgentActivityKind.Ended ? e.Seq - 1 : e.Seq);
            card.UpdatedAt = e.At.UtcDateTime;
            changes.TryAdd(card, false);

            if (e.Kind == AgentActivityKind.Ended)
            {
                End(changes, card, e.Status!, e.At);
                continue;
            }
            if (e.Kind == AgentActivityKind.Tool) card.LastStep = Cut(e.Text, LastStepChars);
            // A card given up too early is running after all, unless its agent has gone on to another turn.
            if (card.Status == ActivityStatus.Unknown && !open.Any(c => c.Agent == e.Agent && c.EndedAt is null))
            {
                card.Status = ActivityStatus.Running;
                card.EndedAt = null;
                changes[card] = true;
            }
        }
    }, ct);

    /// <summary>Ends as unknown the turn cards of agents that say they are idle, or say nothing any more.</summary>
    internal Task CloseLostTurnsAsync(CancellationToken ct) => WriteAsync(async (db, changes) =>
    {
        var now = time.GetUtcNow();
        var open = await db.ActivityItems.Where(i => i.Status == ActivityStatus.Running && i.Kind == TurnKind).ToListAsync(ct);
        foreach (var card in open)
        {
            var agent = agents.Get(card.Agent!);
            if (agent?.ReportedStatus == "idle") _idleSince.TryAdd(card.Agent!, now);
            else _idleSince.Remove(card.Agent!);

            var lastEvent = _lastEventAt.TryGetValue(card.Agent!, out var at) ? at : _startedAt;
            var lastSign = new[] { lastEvent, agent?.LastSeen ?? default, _startedAt }.Max();
            var idle = _idleSince.TryGetValue(card.Agent!, out var since) && now - since >= IdleLimit && now - lastEvent >= IdleLimit;
            if (idle || now - lastSign >= SilenceLimit) End(changes, card, ActivityStatus.Unknown, now);
        }
        foreach (var gone in _idleSince.Keys.Except(open.Select(c => c.Agent!), StringComparer.OrdinalIgnoreCase).ToList())
            _idleSince.Remove(gone);
    }, ct);

    private static string TurnKey(AgentActivityEvent e) => $"turn:{e.CardId}";

    private static bool IsPrivateChat(string? origin) =>
        origin is AgentActivityOrigin.Chat or AgentActivityOrigin.Telegram;

    internal static string PrivateChatSummary(string? agent, string? sender) =>
        $"{(string.IsNullOrWhiteSpace(agent) ? "agent" : agent)} → {(string.IsNullOrWhiteSpace(sender) ? "chat" : sender)}";

    // ── workflow runs ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Brings the run cards up to the poller's last snapshot: closed runs first, then the listed ones,
    /// then those that are neither. Everything it compares with is in the database, so a restart
    /// changes nothing.
    /// </summary>
    internal async Task RecordRunsAsync(CancellationToken ct)
    {
        var (listed, covered) = workflows.Snapshot();
        var looked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ns in covered)
        {
            try
            {
                await RecordClosedRunsAsync(ns, ct);
                looked.Add(ns);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Closed workflow runs of namespace {Namespace} not recorded ({Error}); trying again after the next poll",
                    ns, ex.GetType().Name);
            }
        }

        await WriteAsync(async (db, changes) =>
        {
            var now = time.GetUtcNow();
            var runs = listed.Where(HasKey).DistinctBy(RunKey).ToList();
            var cards = await RunCardsAsync(db, runs, ct);
            foreach (var run in runs)
            {
                var card = CardOf(db, changes, cards, run);
                // Closed since the snapshot was taken.
                if (card.EndedAt is not null && card.Status != ActivityStatus.Unknown) continue;

                AddPhase(changes, card, run.Phase, now);
                var status = PushEventDetector.WaitingSignals(run).Any() ? ActivityStatus.Waiting : ActivityStatus.Running;
                if (card.Status == status) continue;
                card.Status = status;
                card.EndedAt = null;
                card.UpdatedAt = now.UtcDateTime;
                changes[card] = true;
            }

            // Not listed, not closed: given up after a while, and only where the poller did look.
            var missing = new Dictionary<string, DateTimeOffset>();
            var open = await db.ActivityItems
                .Where(i => (i.Status == ActivityStatus.Running || i.Status == ActivityStatus.Waiting) && i.Kind == RunKind).ToListAsync(ct);
            foreach (var card in open.Where(c => !cards.ContainsKey(c.ItemKey) && looked.Contains(c.Namespace!)))
            {
                var since = _missingSince.GetValueOrDefault(card.ItemKey, now);
                if (now - since >= MissingRunLimit) End(changes, card, ActivityStatus.Unknown, now);
                else missing[card.ItemKey] = since;
            }
            _missingSince = missing;
        }, ct);
    }

    /// <summary>
    /// Records every run a namespace closed since the newest close already recorded. The whole answer is
    /// read before anything is written and is written oldest close first, so whatever stops this pass,
    /// the next one starts from a mark with nothing missing before it.
    /// </summary>
    private async Task RecordClosedRunsAsync(string ns, CancellationToken ct)
    {
        var oldest = time.GetUtcNow() - Retention;
        if (!_closedUpTo.TryGetValue(ns, out var mark))
            _closedUpTo[ns] = mark = await ReadMarkAsync(ns, ct) ?? oldest;

        var closed = await ListClosed(ns, (mark > oldest ? mark : oldest) - ClosedRunOverlap, ct);
        foreach (var chunk in closed.Where(HasKey).DistinctBy(RunKey).OrderBy(r => r.CloseTime).Chunk(BatchSize))
        {
            await WriteAsync(async (db, changes) =>
            {
                var cards = await RunCardsAsync(db, chunk, ct);
                foreach (var run in chunk)
                {
                    var card = CardOf(db, changes, cards, run);
                    if (card.EndedAt is not null && card.Status != ActivityStatus.Unknown) continue;
                    AddPhase(changes, card, run.Phase, run.CloseTime!.Value);
                    End(changes, card, run.Status switch
                    {
                        "Failed" or "TimedOut" => ActivityStatus.Failed,
                        "Canceled" or "Terminated" => ActivityStatus.Canceled,
                        _ => ActivityStatus.Done,
                    }, run.CloseTime.Value);
                }
            }, ct);
            _closedUpTo[ns] = chunk[^1].CloseTime!.Value > mark ? chunk[^1].CloseTime!.Value : mark;
        }
    }

    private async Task<DateTimeOffset?> ReadMarkAsync(string ns, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var newest = await db.ActivityItems
            .Where(i => i.Namespace == ns && i.Kind == RunKind && i.Status != ActivityStatus.Unknown).MaxAsync(i => i.EndedAt, ct);
        return newest is { } at ? new DateTimeOffset(at, TimeSpan.Zero) : null;
    }

    private static bool HasKey(WorkflowSummary run) =>
        run is { Namespace.Length: > 0 and <= 200, RunId.Length: > 0 and <= 50 } && (run.Status == "Running" || run.CloseTime is not null);

    private static string RunKey(WorkflowSummary run) => $"run:{run.Namespace}:{run.RunId}";

    private static Task<Dictionary<string, ActivityItem>> RunCardsAsync(
        OrchestratorDbContext db, IEnumerable<WorkflowSummary> runs, CancellationToken ct)
    {
        var keys = runs.Select(RunKey).ToList();
        return db.ActivityItems.Where(i => keys.Contains(i.ItemKey)).ToDictionaryAsync(i => i.ItemKey, StringComparer.OrdinalIgnoreCase, ct);
    }

    private static ActivityItem CardOf(OrchestratorDbContext db, Dictionary<ActivityItem, bool> changes,
        Dictionary<string, ActivityItem> cards, WorkflowSummary run)
    {
        if (cards.TryGetValue(RunKey(run), out var card)) return card;
        card = new ActivityItem
        {
            ItemKey = RunKey(run), Kind = RunKind, Origin = AgentActivityOrigin.Workflow,
            Title = Cut(run.Title ?? $"{run.WorkflowType} · {run.WorkflowId}", AgentActivityEvent.MaxTitleChars),
            Status = ActivityStatus.Running, StartedAt = run.StartTime.UtcDateTime, UpdatedAt = run.StartTime.UtcDateTime,
            Namespace = run.Namespace, WorkflowId = Cut(run.WorkflowId, 1000), RunId = run.RunId,
        };
        db.ActivityItems.Add(card);
        changes[card] = true;
        return cards[RunKey(run)] = card;
    }

    private static void AddPhase(Dictionary<ActivityItem, bool> changes, ActivityItem card, string? phase, DateTimeOffset at)
    {
        var step = Cut(phase, LastStepChars);
        if (string.IsNullOrEmpty(step) || step == card.LastStep) return;
        card.LastStep = step;
        card.StepCount++;
        card.UpdatedAt = at.UtcDateTime;
        if (card.StepCount <= MaxStoredSteps)
            card.Steps.Add(new ActivityStep { Seq = card.StepCount, Kind = "phase", Text = step, At = at.UtcDateTime });
        changes.TryAdd(card, false);
    }

    // ── writing ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Runs <paramref name="change"/> and saves it in one transaction, one write at a time. It lists the
    /// cards it changed, with true for a new one or a changed status; each gets a new revision and,
    /// once it is saved, a frame. So does each new step that the stream lists.
    /// </summary>
    private async Task WriteAsync(Func<OrchestratorDbContext, Dictionary<ActivityItem, bool>, Task> change, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var changes = new Dictionary<ActivityItem, bool>();
            await change(db, changes);
            if (changes.Count == 0) return;

            foreach (var card in changes.Keys) card.Rev++;
            var steps = db.ChangeTracker.Entries<ActivityStep>().Where(e => e.State == EntityState.Added)
                .Select(e => e.Entity).Where(s => ActivityStreamEntry.Kinds.Contains(s.Kind)).ToList();
            await db.SaveChangesAsync(ct);
            foreach (var (card, atOnce) in changes.OrderBy(c => c.Key.Id)) Announce(ActivityCard.Of(card), atOnce);
            foreach (var step in steps.OrderBy(s => s.At).ThenBy(s => s.ItemId).ThenBy(s => s.Seq))
                Broadcast(new { type = "step", step = ActivityStreamEntry.Of(step.Item!, step) });
        }
        finally
        {
            _writes.Release();
        }
    }

    private static void End(Dictionary<ActivityItem, bool> changes, ActivityItem card, string status, DateTimeOffset at)
    {
        if (card.Status == status) return;
        card.Status = status;
        card.EndedAt = card.UpdatedAt = at.UtcDateTime;
        changes[card] = true;
    }

    /// <summary>Deletes cards that ended more than <see cref="Retention"/> ago, with their steps. Open cards stay.</summary>
    internal async Task PruneAsync(CancellationToken ct)
    {
        var before = (time.GetUtcNow() - Retention).UtcDateTime;
        while (true)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var ids = await db.ActivityItems.Where(i => i.EndedAt < before).OrderBy(i => i.EndedAt)
                .Select(i => i.Id).Take(PruneBatchSize).ToListAsync(ct);
            if (ids.Count == 0) return;
            await db.ActivityItems.Where(i => ids.Contains(i.Id)).ExecuteDeleteAsync(ct);
        }
    }

    private bool Drop(string reason)
    {
        var dropped = Interlocked.Increment(ref _dropped);
        // The first, then every hundredth.
        if (dropped % 100 == 1)
            logger.LogWarning("Activity event dropped ({Reason}); {Dropped} dropped since start", reason, dropped);
        return false;
    }

    private static string? Cut(string? text, int max) =>
        text is null || text.Length <= max ? text : text[..TextTruncation.SafeCutIndex(text, max)];

    // ── out: the frames of /ws/activity ──────────────────────────────────────────────────────────

    /// <summary>
    /// The frames from now on. The reader completes when this subscriber falls too far behind: it has
    /// to read the feed again then, as after any lost connection.
    /// </summary>
    public Channel<byte[]> Subscribe()
    {
        var channel = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(SubscriberCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        _subscribers[channel] = true;
        return channel;
    }

    public void Unsubscribe(Channel<byte[]> channel) => _subscribers.TryRemove(channel, out _);

    private void Announce(ActivityCard card, bool atOnce)
    {
        lock (_frameLock)
        {
            if (!atOnce && _frameSentAt.TryGetValue(card.Id, out var sentAt) && time.GetElapsedTime(sentAt) < FrameInterval)
                _heldFrames[card.Id] = card;
            else
                Send(card);
        }
    }

    private async Task FlushFramesAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(FrameInterval / 4);
        while (await timer.WaitForNextTickAsync(ct)) FlushFrames();
    }

    /// <summary>Sends the held frames whose second has passed.</summary>
    internal void FlushFrames()
    {
        lock (_frameLock)
        {
            foreach (var id in _frameSentAt.Where(f => time.GetElapsedTime(f.Value) >= FrameInterval).Select(f => f.Key).ToList())
            {
                if (_heldFrames.TryGetValue(id, out var card)) Send(card);
                else _frameSentAt.Remove(id);
            }
        }
    }

    private void Send(ActivityCard card)
    {
        _heldFrames.Remove(card.Id);
        _frameSentAt[card.Id] = time.GetTimestamp();
        Broadcast(new { type = "item", item = card });
    }

    /// <summary>To every open page. One that has fallen too far behind is let go.</summary>
    private void Broadcast(object message)
    {
        if (_subscribers.IsEmpty) return;

        var frame = JsonSerializer.SerializeToUtf8Bytes(message, Web);
        foreach (var (channel, _) in _subscribers)
        {
            if (channel.Writer.TryWrite(frame)) continue;
            Unsubscribe(channel);
            channel.Writer.TryComplete();
        }
    }
}

/// <summary>A card as clients read it: an <see cref="ActivityItem"/> without its key.</summary>
public sealed record ActivityCard(
    long Id, string Kind, string Origin, string? Agent, string? Sender, string? Title, string Status,
    string? LastStep, int StepCount, int Rev, string? Namespace, string? WorkflowId, string? RunId,
    DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, DateTimeOffset? EndedAt)
{
    public static ActivityCard Of(ActivityItem i) => new(
        i.Id, i.Kind, i.Origin, i.Agent, i.Sender, i.Title, i.Status, i.LastStep, i.StepCount, i.Rev,
        i.Namespace, i.WorkflowId, i.RunId, Utc(i.StartedAt), Utc(i.UpdatedAt), i.EndedAt is { } ended ? Utc(ended) : null);

    /// <summary>The database keeps UTC and forgets that it did.</summary>
    internal static DateTimeOffset Utc(DateTime at) => new(DateTime.SpecifyKind(at, DateTimeKind.Utc));
}

/// <summary>
/// One step as the stream lists it, with what a client needs to know of its card: a tool call, a
/// result or a phase. A request and what an agent said on the way are read with the card only.
/// </summary>
public sealed record ActivityStreamEntry(
    long ItemId, int Seq, string Kind, string Text, bool Truncated, DateTimeOffset At,
    string? Agent, string ItemKind, string Origin, string Status, string? Title,
    string? Namespace, string? WorkflowId, string? RunId)
{
    /// <summary>A list: EF Core 9 cannot translate <c>Contains</c> of an array, which C# 14 reads as a span.</summary>
    internal static readonly List<string> Kinds = ["tool", "result", "phase"];

    public static ActivityStreamEntry Of(ActivityItem i, ActivityStep s) => new(
        s.ItemId, s.Seq, s.Kind, s.Text, s.Truncated, ActivityCard.Utc(s.At),
        i.Agent, i.Kind, i.Origin, i.Status, i.Title, i.Namespace, i.WorkflowId, i.RunId);
}
