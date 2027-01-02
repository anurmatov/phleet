using Fleet.Orchestrator.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

/// <summary>
/// The contract on real MySQL, from an empty database through every migration, with the registration
/// production uses. Missing database is a failure, never a skip.
/// </summary>
public sealed class MySqlOrchestratorDatabaseTests : OrchestratorDatabaseContractTests
{
    private readonly string _database = $"orch_mig_{Guid.NewGuid():N}"[..30];

    private static string Server => Environment.GetEnvironmentVariable(RemovedProviderColumnMigrationTests.ConnectionVariable)
        is { Length: > 0 } configured
            ? configured
            : throw new InvalidOperationException(
                $"{RemovedProviderColumnMigrationTests.ConnectionVariable} is not set, see {nameof(RemovedProviderColumnMigrationTests)}.");

    protected override async Task AddDatabaseAsync(IServiceCollection services)
    {
        await ExecuteAsync($"CREATE DATABASE `{_database}` CHARACTER SET utf8mb4");
        services.AddOrchestratorDatabase(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:OrchestratorDb"] = new MySqlConnectionStringBuilder(Server) { Database = _database }.ConnectionString,
        }).Build());
    }

    protected override Task DropDatabaseAsync() => ExecuteAsync($"DROP DATABASE IF EXISTS `{_database}`");

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new MySqlConnection(new MySqlConnectionStringBuilder(Server) { Database = "" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
