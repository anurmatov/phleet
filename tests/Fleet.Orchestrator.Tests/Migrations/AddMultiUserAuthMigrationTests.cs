using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

// Runs against CI's real MySQL service; missing database is a failure, never a skip.
public sealed class AddMultiUserAuthMigrationTests : IAsyncLifetime
{
    private const string Before = "20261225062414_AddSkills";
    private const string Target = "20261225162201_AddMultiUserAuth";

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
    public async Task Up_BackfillsOwnerRole_CreatesUserAgentsWithCascade_AndDownRevertsCleanly()
    {
        await MigrateAsync(Before);
        await ExecAsync(_connectionString, """
            INSERT INTO auth_users (UserId, DisplayName, CreatedAt)
            VALUES ('owner', 'Owner', UTC_TIMESTAMP(6))
            """);

        await MigrateAsync(Target);

        Assert.Equal("owner", await ScalarStringAsync("SELECT Role FROM auth_users WHERE UserId = 'owner'"));
        Assert.Equal(0L, await ScalarLongAsync("SELECT COUNT(*) FROM auth_users WHERE UserId = 'owner' AND RevokedAt IS NOT NULL"));

        // Foreign key rejects orphan agent assignments and cascades when a user row is removed.
        var orphan = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync(_connectionString, """
            INSERT INTO auth_user_agents (UserId, AgentName, CreatedAt)
            VALUES ('nobody', 'agent1', UTC_TIMESTAMP(6))
            """));
        Assert.Equal(MySqlErrorCode.NoReferencedRow2, orphan.ErrorCode);

        await ExecAsync(_connectionString, """
            INSERT INTO auth_users (UserId, DisplayName, Role, CreatedAt)
            VALUES ('u_member1', 'Member One', 'member', UTC_TIMESTAMP(6));
            INSERT INTO auth_user_agents (UserId, AgentName, CreatedAt)
            VALUES ('u_member1', 'agent1', UTC_TIMESTAMP(6));
            DELETE FROM auth_users WHERE UserId = 'u_member1';
            """);
        Assert.Equal(0L, await ScalarLongAsync("SELECT COUNT(*) FROM auth_user_agents WHERE UserId = 'u_member1'"));

        // Down removes the table and columns, and Up re-applies cleanly.
        await MigrateAsync(Before);
        Assert.Equal(0L, await ScalarLongAsync(
            "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'auth_user_agents'"));
        await MigrateAsync(Target);
        Assert.Equal(1L, await ScalarLongAsync(
            "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'auth_user_agents'"));
    }

    private OrchestratorDbContext NewContext() => new(
        new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0, 0)))
            .Options);

    private async Task MigrateAsync(string target)
    {
        await using var db = NewContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarLongAsync(string sql)
    {
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task<string?> ScalarStringAsync(string sql)
    {
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }
}
