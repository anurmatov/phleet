using Fleet.Orchestrator.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

public sealed class AddProjectRepositoriesMigrationTests : IAsyncLifetime
{
    public const string ConnectionVariable = "FLEET_ORCHESTRATOR_MIGRATION_CONNECTION";

    private const string Before = "20261215043035_AddWidgetCardDashboard";
    private const string Target = "20261215120109_AddProjectRepositories";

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

    [Fact]
    public async Task ExistingProjectsAndAliasesSurviveUpAndDown()
    {
        await MigrateAsync(Before);
        await ExecAsync(_connectionString, """
            INSERT INTO project_contexts (Name, CurrentVersion, IsActive, CreatedAt, UpdatedAt)
              VALUES ('shop', 2, TRUE, UTC_TIMESTAMP(), UTC_TIMESTAMP());
            INSERT INTO repositories (Name, FullName, IsActive, CreatedAt, UpdatedAt)
              VALUES ('main', 'example/shop', TRUE, UTC_TIMESTAMP(), UTC_TIMESTAMP());
            """);
        await MigrateAsync(Target);
        await using (var db = NewContext())
        {
            var project = await db.ProjectContexts.SingleAsync();
            var repo = await db.Repositories.SingleAsync();
            Assert.Null(project.Description);
            Assert.Null(repo.GitHubAppId);
            db.ProjectRepositories.Add(new ProjectRepository { Project = project, Repository = repo });
            await db.SaveChangesAsync();
            Assert.Equal("main", await db.ProjectRepositories.Select(link => link.Repository.Name).SingleAsync());
        }
        await MigrateAsync(Before);
        Assert.Equal(2, await ScalarAsync<int>("SELECT CurrentVersion FROM project_contexts WHERE Name='shop'"));
        Assert.Equal("example/shop", await ScalarAsync<string>("SELECT FullName FROM repositories WHERE Name='main'"));
        await MigrateAsync(Target);
    }

    [Fact]
    public async Task ExistingAgentsNeedFreshGitHubGrantsAfterUpgrade()
    {
        await MigrateAsync(Target);
        await ExecAsync(_connectionString, """
            INSERT INTO agents (Name, DisplayName, Role, Model, ContainerName, MemoryLimitMb, IsEnabled,
                                GroupDebounceSeconds, PrefixMessages, ProactiveIntervalMinutes, ShowStats, TelegramSendOnly)
            VALUES ('agent1', 'agent1', 'dev', 'model-x', 'fleet-agent1', 1024, 1, 15, 0, 0, 1, 0)
            """);
        // Through AddAgentGitHubRouting and every later migration: the current model reads them all.
        await MigrateAsync();
        await using (var db = NewContext())
        {
            var agent = await db.Agents.SingleAsync();
            Assert.Null(agent.GitHubGrantHash);
            agent.GitHubGrantHash = Fleet.Shared.SecretPlaceholders.Hash(Fleet.Shared.SecretPlaceholders.Create());
            await db.SaveChangesAsync();
        }
        await MigrateAsync(Target);
        Assert.Equal("agent1", await ScalarAsync<string>("SELECT Name FROM agents"));
    }

    [Fact]
    public async Task UnassignThenLinkDuringRefreshNeverPublishesAccessOnMySql()
    {
        await MigrateAsync(); // the current model and state writer read every later migration too
        await Services.GitHubSnapshotTests.VerifyRefreshAsync(_connectionString);
    }

    private OrchestratorDbContext NewContext() =>
        new(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseMySql(_connectionString, new MySqlServerVersion(new Version(8, 0, 0)))
            .Options);

    /// <summary>To <paramref name="target"/>, or to the latest migration when it is null.</summary>
    private async Task MigrateAsync(string? target = null)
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
