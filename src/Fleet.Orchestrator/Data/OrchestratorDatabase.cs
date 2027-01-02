using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Services;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Data;

/// <summary>
/// The one place that says which database the orchestrator runs on, and how it is brought up to date
/// at startup: <c>Database:Provider</c> is <c>mysql</c>, the default, or <c>sqlite</c>. Everything
/// else is given an <see cref="OrchestratorDbContext"/>.
/// </summary>
public static class OrchestratorDatabase
{
    private const string ConnectionStringName = "OrchestratorDb";
    private const string ProviderKey = "Database:Provider";
    private const string MySql = "mysql";
    private const string Sqlite = "sqlite";

    /// <summary>False when <c>ConnectionStrings:OrchestratorDb</c> is empty: the service then runs without a database.</summary>
    public static bool IsConfigured(IConfiguration configuration) =>
        !string.IsNullOrEmpty(configuration.GetConnectionString(ConnectionStringName));

    /// <summary>Compose hands an unset variable over as an empty string: that is the default too.</summary>
    private static string Provider(IConfiguration configuration) =>
        configuration[ProviderKey]?.Trim().ToLowerInvariant() is { Length: > 0 } given ? given : MySql;

    /// <summary>What makes the database settings unusable, or null. It names the setting, never its value.</summary>
    public static string? DescribeFault(IConfiguration configuration) => Provider(configuration) switch
    {
        MySql => null,
        Sqlite when !IsConfigured(configuration) => null,
        Sqlite => SqliteOrchestratorDbContext.DescribeFault(configuration.GetConnectionString(ConnectionStringName)!) is { } fault
            ? $"{ProviderKey} is {Sqlite}, and ConnectionStrings:{ConnectionStringName} {fault}."
            : null,
        _ => $"{ProviderKey} is neither {MySql} nor {Sqlite}.",
    };

    /// <summary>
    /// Registers the database, when one is configured. Nothing connects until it is used. Ask
    /// <see cref="DescribeFault"/> first: settings it finds unusable throw here.
    /// </summary>
    public static IServiceCollection AddOrchestratorDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        if (DescribeFault(configuration) is { } fault) throw new InvalidOperationException(fault);
        if (!IsConfigured(configuration)) return services;

        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (Provider(configuration) == Sqlite)
            return services.AddContext<SqliteOrchestratorDbContext>(options =>
                options.UseSqlite(connectionString).AddInterceptors(new SqliteOrchestratorDbContext.ConnectionSettings()));

        return services.AddContext<OrchestratorDbContext>(options =>
            options.UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 0)),
                mysql => mysql.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null)));
    }

    /// <summary>What is the same whatever the database is.</summary>
    private static IServiceCollection AddContext<TContext>(
        this IServiceCollection services, Action<DbContextOptionsBuilder> useProvider) where TContext : OrchestratorDbContext
    {
        services.AddSingleton<SecretStateSaveInterceptor>();
        return services.AddDbContext<OrchestratorDbContext, TContext>((sp, options) =>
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
            if (db is SqliteOrchestratorDbContext sqlite) await sqlite.PrepareFileAsync();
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
