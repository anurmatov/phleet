using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

/// <summary>
/// <c>AddWidgetCardDashboard</c> (#771) against a real MySQL 8.0: a card stored before it reads as
/// unpinned, order 0, with no refresh, and the migration round-trips.
/// </summary>
/// <remarks>
/// ⚠️ <b>These tests FAIL when the database is absent. They never skip.</b> The main CI job excludes
/// this namespace; the <c>orchestrator-migrations</c> job runs it beside a <c>mysql:8.0</c> service.
/// </remarks>
public sealed class AddWidgetCardDashboardMigrationTests : IAsyncLifetime
{
    public const string ConnectionVariable = "FLEET_ORCHESTRATOR_MIGRATION_CONNECTION";

    private const string Before = "20261214190720_AddWidgetCards";
    private const string Target = "20261215043035_AddWidgetCardDashboard";

    private string _admin = "";
    private string _database = "";
    private string _connectionString = "";

    public async Task InitializeAsync()
    {
        var configured = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException(
                $"{ConnectionVariable} is not set, so the migration tests have no MySQL to run against.\n" +
                "  This FAILS rather than skipping on purpose: a skipped migration test reads as a pass.\n" +
                "  CI supplies a mysql:8.0 service. Locally, point it at any MySQL 8.0 account with DDL rights:\n" +
                $"    export {ConnectionVariable}='Server=127.0.0.1;Port=3306;User ID=root;Password=…;'");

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

    private const string Columns = """
        SELECT GROUP_CONCAT(CONCAT(COLUMN_NAME, ':', COLUMN_TYPE, '|', IS_NULLABLE, '|', IFNULL(COLUMN_DEFAULT, 'null'))
            ORDER BY COLUMN_NAME SEPARATOR ' ')
        FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'widget_cards'
        AND COLUMN_NAME IN ('PinnedOnDashboard', 'DashboardOrder', 'RefreshPrompt', 'RefreshAgent')
        """;

    [Fact]
    public async Task A_card_stored_before_reads_unpinned_first_and_without_refresh()
    {
        await MigrateAsync(Before);
        await ExecAsync(_connectionString, """
            INSERT INTO widget_cards (Id, CreatedByAgent, Title, Accent, Layout, PayloadJson, UpdatedAt)
            VALUES ('build', 'agent1', 'Build', 'blue', 'metric', '{}', UTC_TIMESTAMP(6));
            """);

        await MigrateAsync(Target);

        Assert.Equal("0|0|null|null", await ScalarAsync<string>("""
            SELECT CONCAT(PinnedOnDashboard, '|', DashboardOrder, '|', IFNULL(RefreshPrompt, 'null'), '|', IFNULL(RefreshAgent, 'null'))
            FROM widget_cards WHERE Id = 'build'
            """));
    }

    [Fact]
    public async Task Columns_have_their_types_and_defaults()
    {
        await MigrateAsync(Target);

        Assert.Equal(
            "DashboardOrder:int|NO|0 PinnedOnDashboard:tinyint(1)|NO|0 RefreshAgent:varchar(64)|YES|null RefreshPrompt:varchar(500)|YES|null",
            await ScalarAsync<string>(Columns));

        // An older image inserting without the columns still writes a valid row (rollback path).
        await ExecAsync(_connectionString, """
            INSERT INTO widget_cards (Id, CreatedByAgent, Title, Accent, Layout, PayloadJson, UpdatedAt)
            VALUES ('older', 'agent1', 'Older', 'blue', 'metric', '{}', UTC_TIMESTAMP(6));
            """);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT PinnedOnDashboard FROM widget_cards WHERE Id = 'older'"));
    }

    [Fact]
    public async Task Every_migration_applies_and_contains_this_one()
    {
        await using var db = NewContext();
        await db.Database.MigrateAsync();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Contains(Target, await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task Down_drops_the_columns_and_up_applies_again()
    {
        await MigrateAsync(Target);
        await MigrateAsync(Before);
        Assert.Equal(0L, await ScalarAsync<long>("""
            SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'widget_cards'
            AND COLUMN_NAME IN ('PinnedOnDashboard', 'DashboardOrder', 'RefreshPrompt', 'RefreshAgent')
            """));

        await MigrateAsync(Target);
        Assert.Equal(4L, await ScalarAsync<long>("""
            SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'widget_cards'
            AND COLUMN_NAME IN ('PinnedOnDashboard', 'DashboardOrder', 'RefreshPrompt', 'RefreshAgent')
            """));
    }

    private OrchestratorDbContext NewContext() =>
        new(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0, 0)))
            .Options);

    private async Task MigrateAsync(string target)
    {
        await using var db = NewContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T));
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
