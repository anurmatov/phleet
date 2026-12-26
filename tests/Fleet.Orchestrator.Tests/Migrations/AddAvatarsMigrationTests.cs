using System.Security.Cryptography;
using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

/// <summary>
/// The pictures table (#878) on real MySQL: the columns, and that the largest picture fits, which a
/// plain <c>BLOB</c> would cut. A missing database is a failure, never a skip.
/// </summary>
public sealed class AddAvatarsMigrationTests : IAsyncLifetime
{
    private const string Before = "20261225204613_AddActivityFeed";
    private const string Target = "20261226035801_AddAvatars";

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
    public async Task Up_CreatesTheTable_ItHoldsTheLargestPicture_AndDownRemovesIt()
    {
        const string columns =
            "SELECT CONCAT(COLUMN_NAME, ' ', COLUMN_TYPE, ' ', COLUMN_KEY) FROM information_schema.COLUMNS " +
            "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'avatars' ORDER BY ORDINAL_POSITION";

        await MigrateAsync(Before);
        Assert.Empty(await QueryAsync(_connectionString, columns));

        await MigrateAsync(Target);
        Assert.Equal(
            ["owner_kind varchar(16) PRI", "owner_id varchar(128) PRI", "content_type varchar(32) ", "sha256 char(64) ",
             "data mediumblob ", "updated_at datetime(6) "],
            await QueryAsync(_connectionString, columns));

        var picture = RandomNumberGenerator.GetBytes(Fleet.Shared.Avatars.MaxBytes);
        await using (var db = NewContext())
        {
            db.Avatars.Add(new Avatar
            {
                OwnerKind = "user", OwnerId = "owner", ContentType = "image/png",
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(picture)), Data = picture, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await using (var db = NewContext())
            Assert.Equal(picture, (await db.Avatars.AsNoTracking().SingleAsync()).Data);

        await MigrateAsync(Before);
        Assert.Empty(await QueryAsync(_connectionString, columns));
    }

    private OrchestratorDbContext NewContext() => new(new DbContextOptionsBuilder<OrchestratorDbContext>()
        .UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0, 0))).Options);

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
