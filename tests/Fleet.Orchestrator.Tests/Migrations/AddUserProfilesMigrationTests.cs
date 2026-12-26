using System.Data.Common;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

/// <summary>
/// Notes and the one-person Telegram id (#891) on real MySQL, over the users a deployment already has.
/// A missing database is a failure, never a skip.
/// </summary>
public sealed class AddUserProfilesMigrationTests : IAsyncLifetime
{
    private const string Before = "20261226054020_AddActivityStream";
    private const string Target = "20261226064502_AddUserProfiles";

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
    public async Task Up_KeepsTheUsers_AddsNotes_AndLetsOneTelegramIdBelongToOnePerson()
    {
        const string columns =
            "SELECT CONCAT(COLUMN_NAME, ' ', COLUMN_TYPE, ' ', IS_NULLABLE, ' ', COLUMN_KEY) FROM information_schema.COLUMNS " +
            "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'auth_users' AND COLUMN_NAME IN ('Notes', 'TelegramUserId') ORDER BY COLUMN_NAME";
        const string users = "SELECT CONCAT(UserId, ' ', IFNULL(TelegramUserId, '-')) FROM auth_users ORDER BY UserId";

        await MigrateAsync(Before);
        await QueryAsync(_connectionString, """
            INSERT INTO auth_users (UserId, DisplayName, Role, TelegramUserId, CreatedAt) VALUES
            ('owner', 'Owner', 'owner', 4242, UTC_TIMESTAMP(6)),
            ('u_member1', 'Member One', 'member', NULL, UTC_TIMESTAMP(6)),
            ('u_member2', 'Member Two', 'member', NULL, UTC_TIMESTAMP(6))
            """);

        await MigrateAsync(Target);
        Assert.Equal(["Notes varchar(300) YES ", "TelegramUserId bigint YES UNI"], await QueryAsync(_connectionString, columns));
        Assert.Equal(["owner 4242", "u_member1 -", "u_member2 -"], await QueryAsync(_connectionString, users));

        var taken = await Assert.ThrowsAsync<MySqlException>(() =>
            QueryAsync(_connectionString, "UPDATE auth_users SET TelegramUserId = 4242 WHERE UserId = 'u_member1'"));
        Assert.Equal(MySqlErrorCode.DuplicateKeyEntry, taken.ErrorCode);
        // 300 characters of any kind fit, not 300 bytes.
        var notes = string.Concat(Enumerable.Repeat("ж", Fleet.Orchestrator.Auth.AuthService.MaxNotesLength));
        await using (var db = NewContext())
        {
            (await db.AuthUsers.SingleAsync(u => u.UserId == "u_member1")).Notes = notes;
            await db.SaveChangesAsync();
        }
        await using (var db = NewContext())
            Assert.Equal(notes, (await db.AuthUsers.AsNoTracking().SingleAsync(u => u.UserId == "u_member1")).Notes);

        await MigrateAsync(Before);
        Assert.Equal(["TelegramUserId bigint YES "], await QueryAsync(_connectionString, columns));
        Assert.Equal(["owner 4242", "u_member1 -", "u_member2 -"], await QueryAsync(_connectionString, users));
    }

    /// <summary>MySQL compares names without regard to case, so only here can a grant to one agent match another.</summary>
    [Fact]
    public async Task TheDirectory_HoldsTheOwnerAndTheAgentsOwnActiveMembers_AndNobodyElse()
    {
        await MigrateAsync(Target);
        await QueryAsync(_connectionString, """
            INSERT INTO auth_users (UserId, DisplayName, Role, TelegramUserId, Notes, CreatedAt, RevokedAt) VALUES
            ('u_a', 'Assigned', 'member', 4343, 'A note', UTC_TIMESTAMP(6), NULL),
            ('u_b', 'Of another agent', 'member', 4344, 'A secret', UTC_TIMESTAMP(6), NULL),
            ('u_c', 'Of the agent in capitals', 'member', NULL, NULL, UTC_TIMESTAMP(6), NULL),
            ('u_d', 'Revoked', 'member', NULL, NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)),
            ('u_e', 'Of no agent', 'member', NULL, NULL, UTC_TIMESTAMP(6), NULL),
            ('owner', 'Sample Owner', 'owner', 4242, NULL, UTC_TIMESTAMP(6), NULL);
            INSERT INTO auth_user_agents (UserId, AgentName, CreatedAt) VALUES
            ('u_a', 'agent1', UTC_TIMESTAMP(6)), ('u_b', 'agent2', UTC_TIMESTAMP(6)),
            ('u_c', 'AGENT1', UTC_TIMESTAMP(6)), ('u_d', 'agent1', UTC_TIMESTAMP(6));
            """);

        await using var db = NewContext();
        Assert.Equal(
            [
                new UserDirectoryEntry("owner", "Sample Owner", "owner", null, 4242),
                new UserDirectoryEntry("u_a", "Assigned", "member", "A note", 4343),
            ],
            await UserDirectoryFiles.ForAgentAsync(db, "agent1", default));
        Assert.Equal(["owner"], (await UserDirectoryFiles.ForAgentAsync(db, "agent3", default)).Select(u => u.UserId));
    }

    /// <summary>The note is for agent2. An edit that lands while agent1's list is being read must not show it to agent1.</summary>
    [Fact]
    public async Task AMemberMovedWhileTheDirectoryIsRead_NeverShowsTheFormerAgentTheirNewNotes()
    {
        await MigrateAsync(Target);
        await QueryAsync(_connectionString, """
            INSERT INTO auth_users (UserId, DisplayName, Role, Notes, CreatedAt) VALUES
            ('u_a', 'Moved', 'member', 'For agent1', UTC_TIMESTAMP(6));
            INSERT INTO auth_user_agents (UserId, AgentName, CreatedAt) VALUES ('u_a', 'agent1', UTC_TIMESTAMP(6));
            """);
        var move = new AfterTheFirstRead(() => QueryAsync(_connectionString, """
            START TRANSACTION;
            UPDATE auth_users SET Notes = 'For agent2 only' WHERE UserId = 'u_a';
            UPDATE auth_user_agents SET AgentName = 'agent2' WHERE UserId = 'u_a';
            COMMIT;
            """));

        await using (var db = NewContext(move))
            Assert.Equal(["For agent1"], (await UserDirectoryFiles.ForAgentAsync(db, "agent1", default)).Select(u => u.Notes));

        Assert.True(move.Ran);
        await using (var db = NewContext())
        {
            Assert.Empty(await UserDirectoryFiles.ForAgentAsync(db, "agent1", default));
            Assert.Equal(["For agent2 only"], (await UserDirectoryFiles.ForAgentAsync(db, "agent2", default)).Select(u => u.Notes));
        }
    }

    private sealed class AfterTheFirstRead(Func<Task> change) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await change();
            }
            return result;
        }
    }

    private OrchestratorDbContext NewContext(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0, 0)))
            .AddInterceptors(interceptors)
            .Options);

    private async Task MigrateAsync(string target)
    {
        await using var db = NewContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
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
