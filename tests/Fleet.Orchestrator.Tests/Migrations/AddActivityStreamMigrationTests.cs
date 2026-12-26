using System.Data;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

/// <summary>
/// The index behind the activity stream (#889) on real MySQL, and that its pages are read from it. A
/// missing database is a failure, never a skip.
/// </summary>
public sealed class AddActivityStreamMigrationTests : IAsyncLifetime
{
    private const string Before = "20261226035801_AddAvatars";
    private const string Target = "20261226054020_AddActivityStream";
    private const string Index = "IX_activity_steps_at_item_seq";
    private const int Cards = 40;
    private const int StepsOfACard = 500;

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
        await QueryAsync(_admin, $"CREATE DATABASE `{_database}` CHARACTER SET utf8mb4");
        _connectionString = new MySqlConnectionStringBuilder(configured) { Database = _database }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_database.Length > 0)
            await QueryAsync(_admin, $"DROP DATABASE IF EXISTS `{_database}`");
    }

    [Fact]
    public async Task Up_AddsTheIndex_AndDownRemovesIt()
    {
        const string columns =
            "SELECT COLUMN_NAME FROM information_schema.STATISTICS " +
            $"WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'activity_steps' AND INDEX_NAME = '{Index}' ORDER BY SEQ_IN_INDEX";

        await MigrateAsync(Before);
        Assert.Empty(await QueryAsync(_connectionString, columns));

        await MigrateAsync(Target);
        Assert.Equal(["at", "item_id", "seq"], await QueryAsync(_connectionString, columns));

        await MigrateAsync(Before);
        Assert.Empty(await QueryAsync(_connectionString, columns));
    }

    /// <summary>One test for both: seeding takes far longer than reading.</summary>
    [Fact]
    public async Task TheStream_IsReadFromAnIndex_AndItsPagesMissAndRepeatNothing()
    {
        await MigrateAsync(Target);
        await SeedAsync();
        await using var db = NewContext();

        // Down through steps of one instant, a page at a time.
        var read = new List<(long, int)>();
        StreamCursor? cursor = null;
        for (var page = 0; page < 20; page++)
        {
            var entries = await ActivityEndpoints.Stream(db, "all", null, cursor)!.Take(97).ToListAsync();
            read.AddRange(entries.Select(e => (e.ItemId, e.Seq)));
            cursor = StreamCursor.Parse(StreamCursor.Of(entries[^1]).ToString());
        }
        var expected = await db.ActivitySteps.Where(s => s.Kind != "request" && s.Item!.Status != ActivityStatus.Idle)
            .OrderByDescending(s => s.At).ThenByDescending(s => s.ItemId).ThenByDescending(s => s.Seq)
            .Select(s => new { s.ItemId, s.Seq }).Take(read.Count).ToListAsync();
        Assert.Equal(expected.Select(s => (s.ItemId, s.Seq)), read);

        // Steps by time, then the card of each: never every step sorted for one page, however far down it is.
        // Which it would choose depends on its statistics, so it is told to start from the cards, and cannot.
        foreach (var before in new[] { null, cursor, new StreamCursor(At.AddSeconds(StepsOfACard / 4), Cards / 2, 5) })
            Assert.Equal([Index, "PRIMARY"], await IndexesOfAsync(ActivityEndpoints.Stream(db, "all", null, before)!.Take(101)));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Four cards a second, and two steps an instant in each: nearly every step shares its time.</summary>
    private Task SeedAsync() => QueryAsync(_connectionString,
        $"""
         INSERT INTO activity_items (item_key, kind, origin, agent, title, status, step_count, rev, started_at, updated_at)
         WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {Cards})
         SELECT CONCAT('turn:', i), 'turn', ELT(1 + i % 4, 'workflow', 'relay', 'telegram', 'chat'), CONCAT('agent', i % 10), 'a title',
             IF(i > {Cards - 5}, 'running', IF(i % 50 = 2, 'failed', IF(i % 9 = 0, 'idle', 'done'))), {StepsOfACard}, 1,
             '2026-01-01' + INTERVAL i DIV 4 SECOND, '2026-01-01' + INTERVAL i DIV 4 SECOND FROM n;
         INSERT INTO activity_steps (item_id, seq, kind, text, truncated, at)
         WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {StepsOfACard - 1})
         SELECT id, i, IF(i = 0, 'request', IF(i = {StepsOfACard - 1}, 'result', 'tool')), 'Read', 0, started_at + INTERVAL i DIV 2 SECOND
         FROM activity_items JOIN n;
         ANALYZE TABLE activity_items, activity_steps;
         """);

    private OrchestratorDbContext NewContext() => new(new DbContextOptionsBuilder<OrchestratorDbContext>()
        .UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0, 0))).Options);

    private async Task MigrateAsync(string target)
    {
        await using var db = NewContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    /// <summary>
    /// The index MySQL reads each table of the query from, in the order it reads them, when asked to start
    /// with the joined one. Null for a whole table.
    /// </summary>
    private static async Task<List<string?>> IndexesOfAsync(IQueryable query)
    {
        using var command = query.CreateDbCommand();
        Assert.Contains("JOIN `activity_items` AS `a0`", command.CommandText);
        command.CommandText = "EXPLAIN SELECT /*+ JOIN_PREFIX(`a0`) */" + command.CommandText["SELECT".Length..];
        await command.Connection!.OpenAsync();
        try
        {
            await using var plan = await command.ExecuteReaderAsync();
            var indexes = new List<string?>();
            while (await plan.ReadAsync()) indexes.Add(plan["type"] is "ALL" ? null : plan["key"] as string);
            return indexes;
        }
        finally
        {
            await command.Connection.CloseAsync();
        }
    }

    private static async Task<List<string>> QueryAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }
}
