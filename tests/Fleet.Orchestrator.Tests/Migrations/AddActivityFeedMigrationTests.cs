using System.Data;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

/// <summary>
/// The activity feed's tables (#876) on real MySQL: the migration, the indexes its queries use, and
/// what SQLite cannot vouch for. A missing database is a failure, never a skip.
/// </summary>
public sealed class AddActivityFeedMigrationTests : IAsyncLifetime
{
    private const string Before = "20261225162201_AddMultiUserAuth";
    private const string Target = "20261225204613_AddActivityFeed";

    private string _admin = "";
    private string _database = "";
    private string _connectionString = "";

    public async Task InitializeAsync()
    {
        var configured = Environment.GetEnvironmentVariable(RemovedProviderColumnMigrationTests.ConnectionVariable);
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException(
                $"{RemovedProviderColumnMigrationTests.ConnectionVariable} is not set, so the migration tests have no MySQL to run against.\n" +
                "  This FAILS rather than skipping on purpose: a skipped migration test reads as a pass.");

        _admin = new MySqlConnectionStringBuilder(configured) { Database = "" }.ConnectionString;
        _database = $"orch_mig_{Guid.NewGuid():N}"[..30];
        await ExecAsync(_admin, $"CREATE DATABASE `{_database}` CHARACTER SET utf8mb4");
        _connectionString = new MySqlConnectionStringBuilder(configured) { Database = _database }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_database.Length > 0)
            await ExecAsync(_admin, $"DROP DATABASE IF EXISTS `{_database}`");
    }

    [Fact]
    public async Task Up_CreatesBothTables_AndDownRemovesThem()
    {
        await MigrateAsync(Before);
        Assert.Equal(0, await TablesAsync());

        await MigrateAsync(Target);
        Assert.Equal(2, await TablesAsync());

        await MigrateAsync(Before);
        Assert.Equal(0, await TablesAsync());
        await MigrateAsync(Target);
        Assert.Equal(2, await TablesAsync());
    }

    [Fact]
    public async Task Paging1000Cards_WhileOthersArrive_MissesNoneAndRepeatsNone()
    {
        await MigrateAsync(Target);
        await SeedAsync(1_000);

        var read = new List<long>();
        var arriving = 0;
        for (long? before = null; ;)
        {
            await using var db = NewContext();
            var page = await ActivityEndpoints.Query(db, "all", null, before)!.Take(50).Select(i => i.Id).ToListAsync();
            if (page.Count == 0) break;
            read.AddRange(page);
            before = page[^1];
            await SeedAsync(3, from: 1_000 + 3 * arriving++);
        }

        Assert.Equal(Enumerable.Range(1, 1_000).Select(i => (long)i).Reverse(), read);
    }

    /// <summary>One test for all of them: building the schema takes far longer than asking for a plan.</summary>
    [Fact]
    public async Task EveryQueryOfTheFeed_IsAnsweredFromAnIndex()
    {
        await MigrateAsync(Target);
        await SeedAsync(1_000);
        await ExecAsync(_connectionString, "ANALYZE TABLE activity_items");
        await using var db = NewContext();

        foreach (var filter in new[] { "all", "active", "workflows", "relays", "errors" })
        foreach (var agent in new[] { null, "agent1" })
        foreach (var before in new long?[] { null, 500 })
            await AssertIndexedAsync(ActivityEndpoints.Query(db, filter, agent, before)!.Take(50));

        // The turns of a run, the steps of a card, and the cards to prune.
        var old = At.AddMinutes(20);
        await AssertIndexedAsync(db.ActivityItems.Where(i => i.Namespace == "default" && i.RunId == "run-7" && i.Kind == "turn").OrderBy(i => i.Id).Take(200));
        await AssertIndexedAsync(db.ActivitySteps.Where(s => s.ItemId == 7 && s.Seq > 1).OrderBy(s => s.Seq).Take(200));
        await AssertIndexedAsync(db.ActivityItems.Where(i => i.EndedAt < old).OrderBy(i => i.EndedAt).Select(i => i.Id).Take(1_000));
    }

    [Fact]
    public async Task TheFeed_StoresUpdatesAndPrunesOnMySql()
    {
        await MigrateAsync(Target);
        await using var rig = new ActivityRig(Options);

        // Two characters, four bytes each: the limit is in characters and the text column holds bytes.
        var longest = string.Concat(Enumerable.Repeat("😀", AgentActivityEvent.MaxTextChars / 2));
        await rig.ApplyAsync(
            rig.Event("old", 0, AgentActivityKind.Started, longest, ns: "default", workflowId: "wf-1", runId: "run-1"),
            rig.Event("old", 1, AgentActivityKind.Ended, "done", ActivityStatus.Done),
            rig.Event("open", 0, AgentActivityKind.Started, "a request", agent: "agent2"));
        var closed = Enumerable.Range(0, 250)
            .Select(i => rig.Run($"closed-{i}", "Completed", closed: rig.Now.AddSeconds(i))).ToList();
        rig.Closed = (_, _) => closed;
        await rig.PollAsync(rig.Run("listed"));
        await rig.PollAsync(rig.Run("listed"));

        Assert.Equal(253, rig.Cards().Count);
        Assert.Equal(longest, rig.Card("turn:old").Steps.Single(s => s.Seq == 0).Text);
        Assert.Equal((ActivityStatus.Done, "run-1"), (rig.Card("turn:old").Status, rig.Card("turn:old").RunId));

        rig.Time.Advance(ActivityFeedService.Retention + TimeSpan.FromHours(1));
        await rig.Feed.PruneAsync(CancellationToken.None);

        Assert.Equal(["run:default:listed", "turn:open"], rig.Cards().Select(c => c.ItemKey).Order());
        Assert.Equal(1, rig.Read(db => db.ActivitySteps.Count()));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private void Options(DbContextOptionsBuilder options) =>
        options.UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0, 0)), o => o.EnableRetryOnFailure());

    private OrchestratorDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>();
        Options(options);
        return new OrchestratorDbContext(options.Options);
    }

    private async Task MigrateAsync(string target)
    {
        await using var db = NewContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    /// <summary>A history like a real one: nearly every card has ended, a few are open or went wrong.</summary>
    private async Task SeedAsync(int count, int from = 0)
    {
        await using var db = NewContext();
        for (var i = from; i < from + count; i++)
        {
            var status = (i % 50) switch { 0 => ActivityStatus.Running, 1 => ActivityStatus.Waiting, 2 => ActivityStatus.Failed, 3 => ActivityStatus.Unknown, _ => ActivityStatus.Done };
            db.ActivityItems.Add(new ActivityItem
            {
                ItemKey = $"turn:{i}", Kind = "turn", Agent = $"agent{i % 10}", Title = "a title", Status = status,
                Origin = (i % 4) switch { 0 => AgentActivityOrigin.Workflow, 1 => AgentActivityOrigin.Relay, 2 => AgentActivityOrigin.Telegram, _ => AgentActivityOrigin.Chat },
                Namespace = i % 4 == 0 ? "default" : null, RunId = i % 4 == 0 ? $"run-{i}" : null,
                StartedAt = At.AddMinutes(i), UpdatedAt = At.AddMinutes(i),
                EndedAt = status is ActivityStatus.Running or ActivityStatus.Waiting ? null : At.AddMinutes(i),
                Steps = [new ActivityStep { Seq = 1, Kind = "tool", Text = "Read", At = At.AddMinutes(i) }],
            });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>MySQL's own plan for the query names an index for every table it reads.</summary>
    private static async Task AssertIndexedAsync(IQueryable query)
    {
        using var command = query.CreateDbCommand();
        command.CommandText = "EXPLAIN " + command.CommandText;
        await command.Connection!.OpenAsync();
        try
        {
            await using var plan = await command.ExecuteReaderAsync();
            while (await plan.ReadAsync())
            {
                var (type, key) = (plan["type"] as string, plan["key"] as string);
                Assert.True(key is not null && type is not ("ALL" or null), $"type={type} key={key} rows={plan["rows"]}: {command.CommandText}");
            }
        }
        finally
        {
            await command.Connection.CloseAsync();
        }
    }

    private async Task<int> TablesAsync()
    {
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME IN ('activity_items', 'activity_steps')", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
