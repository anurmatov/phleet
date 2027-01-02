using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Data;

/// <summary>
/// The one place that says which database the orchestrator runs on, MySQL, and how it is brought up
/// to date at startup. Everything else is given an <see cref="OrchestratorDbContext"/>.
/// </summary>
public static class OrchestratorDatabase
{
    private const string ConnectionStringName = "OrchestratorDb";

    /// <summary>False when <c>ConnectionStrings:OrchestratorDb</c> is empty: the service then runs without a database.</summary>
    public static bool IsConfigured(IConfiguration configuration) =>
        !string.IsNullOrEmpty(configuration.GetConnectionString(ConnectionStringName));

    /// <summary>Registers the database, when one is configured. Nothing connects until it is used.</summary>
    public static IServiceCollection AddOrchestratorDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        if (!IsConfigured(configuration)) return services;

        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        return services.AddOrchestratorDatabase(options =>
            options.UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 0)),
                mysql => mysql.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null)));
    }

    /// <summary>What is the same whatever the database is. Apart from the above, only the contract tests call it.</summary>
    internal static IServiceCollection AddOrchestratorDatabase(
        this IServiceCollection services, Action<DbContextOptionsBuilder> useProvider)
    {
        services.AddSingleton<SecretStateSaveInterceptor>();
        return services.AddDbContext<OrchestratorDbContext>((sp, options) =>
        {
            useProvider(options);
            // A saved binding or Env Ref change reaches the fleet-secrets state file at once.
            options.AddInterceptors(sp.GetRequiredService<SecretStateSaveInterceptor>());
        });
    }

    /// <summary>
    /// Migrates and seeds the database: <see cref="DbSeeder.SeedAsync"/>, which runs the upgrade
    /// preflights before the first migration. Call it before anything is served.
    /// </summary>
    /// <returns>
    /// Why the service must not start, or null: a blocked preflight, a migration or a seeding error.
    /// The caller ends the process. An exception would not do that reliably, see <c>Program.cs</c>.
    /// </returns>
    public static async Task<string?> MigrateAndSeedAsync(
        IServiceProvider services, ProvisioningOptions provisioning, PromptSizePolicy promptSizePolicy)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
        var temporalAddress = services.GetRequiredService<IConfiguration>()["Temporal:Address"];
        var temporal = string.IsNullOrWhiteSpace(temporalAddress)
            ? null
            : services.GetRequiredService<TemporalClientRegistry>();

        try
        {
            await DbSeeder.SeedAsync(
                db, provisioning.RolesDir, provisioning.SeedFilePath, logger, temporal, provisioning.ProjectsDir,
                projectContextLimitBytes: promptSizePolicy.ProjectContextLimitBytes);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
