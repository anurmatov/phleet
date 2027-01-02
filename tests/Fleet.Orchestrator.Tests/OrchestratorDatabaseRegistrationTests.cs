using System.Reflection;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.LocalEndpoint;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests;

/// <summary>Which database <see cref="OrchestratorDatabase"/> registers, and when. Nothing here connects.</summary>
public sealed class OrchestratorDatabaseRegistrationTests
{
    private static IConfiguration Configuration(string? connectionString, string? provider = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:OrchestratorDb"] = connectionString,
            ["Database:Provider"] = provider,
        }).Build();

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("", "sqlite")]
    public void WithoutAConnectionString_ThereIsNoDatabase(string? connectionString, string? provider)
    {
        var configuration = Configuration(connectionString, provider);
        using var services = new ServiceCollection().AddOrchestratorDatabase(configuration).BuildServiceProvider();

        Assert.False(OrchestratorDatabase.IsConfigured(configuration));
        Assert.Null(services.GetService<OrchestratorDbContext>());
    }

    /// <summary>Compose hands an unset variable over as an empty string.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" MySQL ")]
    public void WithOne_ItIsMySql_WithItsRetries_AndTheSecretStateInterceptor(string? provider)
    {
        var configuration = Configuration("Server=db.example.test;Database=example", provider);
        using var services = new ServiceCollection().AddOrchestratorDatabase(configuration).BuildServiceProvider();
        using var scope = services.CreateScope();

        Assert.True(OrchestratorDatabase.IsConfigured(configuration));
        Assert.Null(OrchestratorDatabase.DescribeFault(configuration));
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal("Pomelo.EntityFrameworkCore.MySql", db.Database.ProviderName);
        Assert.Equal(("db.example.test", "example"), (db.Database.GetDbConnection().DataSource, db.Database.GetDbConnection().Database));

        var retries = Assert.IsType<MySqlRetryingExecutionStrategy>(db.Database.CreateExecutionStrategy());
        Assert.Equal((5, TimeSpan.FromSeconds(10)), (Setting(retries, "MaxRetryCount"), Setting(retries, "MaxRetryDelay")));

        var interceptors = scope.ServiceProvider.GetRequiredService<DbContextOptions<OrchestratorDbContext>>()
            .GetExtension<CoreOptionsExtension>().Interceptors;
        Assert.Same(services.GetRequiredService<SecretStateSaveInterceptor>(), Assert.Single(interceptors!));
    }

    [Fact]
    public void SqliteIsUsed_WhenItIsAskedFor_WithTheSecretStateInterceptorToo()
    {
        var configuration = Configuration("Data Source=/data/orchestrator.db", " SQLite ");
        using var services = new ServiceCollection().AddOrchestratorDatabase(configuration).BuildServiceProvider();
        using var scope = services.CreateScope();

        Assert.Null(OrchestratorDatabase.DescribeFault(configuration));
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal("Microsoft.EntityFrameworkCore.Sqlite", db.Database.ProviderName);
        Assert.Equal("/data/orchestrator.db", db.Database.GetDbConnection().DataSource);

        var interceptors = scope.ServiceProvider.GetRequiredService<DbContextOptions<SqliteOrchestratorDbContext>>()
            .GetExtension<CoreOptionsExtension>().Interceptors;
        Assert.Contains(services.GetRequiredService<SecretStateSaveInterceptor>(), interceptors!);
    }

    [Theory]
    [InlineData("postgres", "Server=db.example.test;Password=synthetic-password", "Database:Provider is neither mysql nor sqlite.")]
    [InlineData("postgres", "", "Database:Provider is neither mysql nor sqlite.")]
    [InlineData("sqlite", "Server=db.example.test;Password=synthetic-password", SqliteFault)]
    [InlineData("sqlite", "Data Source=synthetic-password.db", SqliteFault)]
    [InlineData("sqlite", "Data Source=:memory:", SqliteFault)]
    [InlineData("sqlite", "Data Source=/data/orchestrator.db;Pooling=synthetic-password", SqliteFault)]
    [InlineData("sqlite", "Password=synthetic-password", SqliteFault)]
    [InlineData("sqlite", "synthetic-password", SqliteFault)]
    public void SettingsThatCannotBeUsed_AreRefused_WithoutSayingWhatTheyAre(string provider, string connectionString, string fault)
    {
        var configuration = Configuration(connectionString, provider);

        Assert.Equal(fault, OrchestratorDatabase.DescribeFault(configuration));
        Assert.Equal(fault, Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddOrchestratorDatabase(configuration)).Message);
    }

    private const string SqliteFault =
        "Database:Provider is sqlite, and ConnectionStrings:OrchestratorDb is not \"Data Source=\" and the absolute path of a SQLite file.";

    [Fact]
    public async Task TheService_ExitsWithCode1_OnAnUnknownProvider()
    {
        var run = await ServiceProcess.RunAsync("Fleet.Orchestrator.dll", new Dictionary<string, string>
        {
            ["Database__Provider"] = "postgres",
            ["ConnectionStrings__OrchestratorDb"] = "Server=db.example.test;Password=synthetic-password",
        }, TimeSpan.FromSeconds(60));

        Assert.Equal(1, run.ExitCode);
        Assert.Equal("Fleet.Orchestrator startup aborted, exiting 1: Database:Provider is neither mysql nor sqlite.", run.Errors.Trim());
        Assert.DoesNotContain("synthetic-password", run.Output);
    }

    private static object? Setting(ExecutionStrategy strategy, string name) =>
        typeof(ExecutionStrategy).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(strategy);
}
