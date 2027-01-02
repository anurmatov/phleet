using System.Reflection;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests;

/// <summary>Which database <see cref="OrchestratorDatabase"/> registers, and when. Nothing here connects.</summary>
public sealed class OrchestratorDatabaseRegistrationTests
{
    private static IConfiguration Configuration(string? connectionString) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:OrchestratorDb"] = connectionString,
        }).Build();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithoutAConnectionString_ThereIsNoDatabase(string? connectionString)
    {
        var configuration = Configuration(connectionString);
        using var services = new ServiceCollection().AddOrchestratorDatabase(configuration).BuildServiceProvider();

        Assert.False(OrchestratorDatabase.IsConfigured(configuration));
        Assert.Null(services.GetService<OrchestratorDbContext>());
    }

    [Fact]
    public void WithOne_ItIsMySql_WithItsRetries_AndTheSecretStateInterceptor()
    {
        var configuration = Configuration("Server=db.example.test;Database=example");
        using var services = new ServiceCollection().AddOrchestratorDatabase(configuration).BuildServiceProvider();
        using var scope = services.CreateScope();

        Assert.True(OrchestratorDatabase.IsConfigured(configuration));
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal("Pomelo.EntityFrameworkCore.MySql", db.Database.ProviderName);
        Assert.Equal(("db.example.test", "example"), (db.Database.GetDbConnection().DataSource, db.Database.GetDbConnection().Database));

        var retries = Assert.IsType<MySqlRetryingExecutionStrategy>(db.Database.CreateExecutionStrategy());
        Assert.Equal((5, TimeSpan.FromSeconds(10)), (Setting(retries, "MaxRetryCount"), Setting(retries, "MaxRetryDelay")));

        var interceptors = scope.ServiceProvider.GetRequiredService<DbContextOptions<OrchestratorDbContext>>()
            .GetExtension<CoreOptionsExtension>().Interceptors;
        Assert.Same(services.GetRequiredService<SecretStateSaveInterceptor>(), Assert.Single(interceptors!));
    }

    private static object? Setting(ExecutionStrategy strategy, string name) =>
        typeof(ExecutionStrategy).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(strategy);
}
