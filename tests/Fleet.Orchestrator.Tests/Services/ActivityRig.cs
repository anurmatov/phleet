using System.Text.Json;
using System.Threading.Channels;
using Fleet.Contracts;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// The activity feed with its real neighbours over a real relational database: SQLite in memory by
/// default, MySQL in the migration tests. <see cref="Restart"/> is a new process on the same database.
/// </summary>
internal sealed class ActivityRig : IAsyncDisposable
{
    public const string Namespace = "default";

    private readonly SqliteConnection? _sqlite;
    private readonly ServiceProvider _services;

    public ActivityRig(Action<DbContextOptionsBuilder>? database = null)
    {
        if (database is null)
        {
            _sqlite = new SqliteConnection("Data Source=:memory:");
            _sqlite.Open();
            database = o => o.UseSqlite(_sqlite);
        }
        _services = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(o => { database(o); o.AddInterceptors(new Saves(this)); }).BuildServiceProvider();
        if (_sqlite is not null) Read(db => db.Database.EnsureCreated());
        Feed = null!;
        Restart();
    }

    public TestTimeProvider Time { get; } = new();
    public DateTimeOffset Now => Time.GetUtcNow();
    public ActivityFeedService Feed { get; private set; }
    public AgentRegistry Agents { get; private set; } = null!;
    public WorkflowStore Workflows { get; private set; } = null!;

    /// <summary>What Temporal answers for the closed runs of a namespace, given the time asked from.</summary>
    public Func<string, DateTimeOffset, IReadOnlyList<WorkflowSummary>> Closed { get; set; } = (_, _) => [];

    /// <summary>Set to make a save fail. Given how many were made before it since this was set.</summary>
    public Func<int, bool>? FailSave { get => _failSave; set { _failSave = value; _saves = 0; } }
    private Func<int, bool>? _failSave;
    private int _saves;

    private sealed class Saves(ActivityRig rig) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            rig._failSave?.Invoke(rig._saves++) == true ? throw new InvalidOperationException("the database went away") : new(result);
    }

    public void Restart()
    {
        Agents = new AgentRegistry(new TaskHistoryStore(), NullLogger<AgentRegistry>.Instance);
        Workflows = new WorkflowStore();
        Feed = new ActivityFeedService(_services.GetRequiredService<IServiceScopeFactory>(), Agents, Workflows,
            new TemporalClientRegistry(Options.Create(new TemporalOptions()), NullLogger<TemporalClientRegistry>.Instance),
            Time, NullLogger<ActivityFeedService>.Instance)
        {
            ListClosed = (ns, since, _) => Task.FromResult(Closed(ns, since)),
        };
    }

    public T Read<T>(Func<OrchestratorDbContext, T> read)
    {
        using var scope = _services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>());
    }

    public List<ActivityItem> Cards() => Read(db => db.ActivityItems.AsNoTracking().Include(i => i.Steps).OrderBy(i => i.Id).ToList());

    public ActivityItem Card(string key) => Cards().Single(c => c.ItemKey == key);

    public Task ApplyAsync(params AgentActivityEvent[] events) => Feed.ApplyAsync(events, CancellationToken.None);

    /// <summary>One event of a turn that started now, unless told otherwise.</summary>
    public AgentActivityEvent Event(string card, int seq, string kind, string? text = null, string? status = null,
        string agent = "agent1", string origin = AgentActivityOrigin.Relay, string? ns = null, string? workflowId = null, string? runId = null) =>
        new(agent, card, seq, kind, Now, origin, Title: "a title", Namespace: ns, WorkflowId: workflowId, RunId: runId, Text: text, Status: status);

    public static byte[] Body(AgentActivityEvent e) => JsonSerializer.SerializeToUtf8Bytes(e);

    public void Heartbeat(string status, string agent = "agent1") =>
        Agents.UpdateAgent(new AgentHeartbeat(agent, status, Now));

    public WorkflowSummary Run(string runId, string status = "Running", string? phase = null, string workflowId = "wf-1",
        string ns = Namespace, string type = "ExampleWorkflow", DateTimeOffset? closed = null) =>
        new(workflowId, runId, type, ns, "queue", status, Now, closed, Phase: phase);

    /// <summary>One pass of the poller with these runs open.</summary>
    public Task PollAsync(params WorkflowSummary[] open) => PollAsync([Namespace], open);

    public Task PollAsync(string[] covered, params WorkflowSummary[] open)
    {
        Workflows.Update(open, covered);
        return Feed.RecordRunsAsync(CancellationToken.None);
    }

    /// <summary>The cards an open page was sent so far. Read once: it takes the frames of steps with them.</summary>
    public static List<ActivityCard> Frames(Channel<byte[]> subscription) =>
        [.. AllFrames(subscription).OfType<ActivityCard>()];

    /// <summary>Every frame so far, in order: an <see cref="ActivityCard"/> or an <see cref="ActivityStreamEntry"/>.</summary>
    public static List<object> AllFrames(Channel<byte[]> subscription)
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var frames = new List<object>();
        while (subscription.Reader.TryRead(out var frame))
        {
            using var json = JsonDocument.Parse(frame);
            frames.Add(json.RootElement.GetProperty("type").GetString() switch
            {
                "item" => json.RootElement.GetProperty("item").Deserialize<ActivityCard>(web)!,
                "step" => json.RootElement.GetProperty("step").Deserialize<ActivityStreamEntry>(web)!,
                var other => throw new InvalidOperationException($"a frame of type {other}"),
            });
        }
        return frames;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        if (_sqlite is not null) await _sqlite.DisposeAsync();
    }
}
