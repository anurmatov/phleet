using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Fleet.Orchestrator.Data;

/// <summary>
/// The orchestrator's database in one SQLite file. The model is <see cref="OrchestratorDbContext"/>'s;
/// it is a type of its own because EF keeps migrations per context type, and MySQL's cannot build it.
/// Its own are in <c>Migrations/Sqlite</c>, and a model change needs one there too:
/// <c>dotnet ef migrations add Example --context SqliteOrchestratorDbContext --output-dir Migrations/Sqlite</c>.
/// A start on a model that has none is refused by EF.
/// </summary>
public sealed class SqliteOrchestratorDbContext(DbContextOptions<SqliteOrchestratorDbContext> options) : OrchestratorDbContext(options)
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Names are equal, and unique, whatever their case, as in MySQL's default collation. SQLite does it for ASCII only.</summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configuration) =>
        configuration.Properties<string>().UseCollation("NOCASE");

    /// <summary>Why a connection string does not name a file to keep the database in, or null. It is never quoted.</summary>
    public static string? DescribeFault(string connectionString)
    {
        try
        {
            // A relative path would be in the container's own file system, and lost with it.
            if (Path.IsPathRooted(new SqliteConnectionStringBuilder(connectionString).DataSource)) return null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            // Not a SQLite connection string at all.
        }
        return "is not \"Data Source=\" and the absolute path of a SQLite file";
    }

    /// <summary>
    /// What a start does before the migrations: makes the file when there is none, closes it to other
    /// users, and refuses one the migrations would damage or fail on half-way. Throws to refuse.
    /// </summary>
    public async Task PrepareFileAsync()
    {
        var file = Database.GetDbConnection().DataSource;
        if (!File.Exists(file)) CreatePrivateFile(file);
        CloseToOthers(file);

        var applied = (await Database.GetAppliedMigrationsAsync()).ToList();
        if (applied.Except(Database.GetMigrations()).Any())
            throw new InvalidOperationException(
                "The SQLite database was last used by a newer release. Start that release, or restore a backup from before it.");
        if (applied.Count == 0 && await ReadAsync<long>(
                "SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name NOT LIKE '\\_\\_EFMigrations%' ESCAPE '\\'") > 0)
            throw new InvalidOperationException(
                "The SQLite file already has tables, and no record that this service made them. Give this service a file of its own.");

        // Kept in the file. A reader and the writer do not wait for each other in this mode.
        if (await ReadAsync<string>("PRAGMA journal_mode = WAL") is not "wal")
            throw new InvalidOperationException("The SQLite database cannot use WAL mode. It must be a file on a local disk.");

        // EF's migration lock is a row, and a process killed while it migrates leaves it behind: every
        // later start would wait for it for ever. Only one orchestrator runs on a file.
        await Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS \"__EFMigrationsLock\"");
    }

    /// <summary>
    /// What a start does after the migrations: refuses a file that lacks a table, which the recorded
    /// migrations do not show and the first request for it would find.
    /// </summary>
    public async Task EnsureTablesAsync()
    {
        var present = await Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table'").ToListAsync();
        var missing = Model.GetEntityTypes().Select(e => e.GetTableName()!).Except(present).Order(StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"The SQLite database lacks tables its migrations made: {string.Join(", ", missing)}. Restore a backup.");
    }

    /// <summary>
    /// Sign-in records are in it, so no other user may read it. SQLite gives the files it puts beside
    /// it the mode of the file, so this comes before it is opened; those a crash left are there already.
    /// </summary>
    private static void CloseToOthers(string file)
    {
        if (OperatingSystem.IsWindows()) return;

        // SQLite puts them beside the file itself, not beside a link to it.
        file = File.ResolveLinkTarget(file, returnFinalTarget: true)?.FullName ?? file;
        foreach (var path in new[] { file, file + "-wal", file + "-shm" }.Where(File.Exists))
        {
            if ((File.GetUnixFileMode(path) & ~OwnerOnly) == 0) continue;
            File.SetUnixFileMode(path, OwnerOnly);
            // Some mounts report success and change nothing.
            if ((File.GetUnixFileMode(path) & ~OwnerOnly) != 0)
                throw new InvalidOperationException(
                    "The SQLite database can be read by other users, and its mode cannot be changed. It must be on a file system that keeps file modes.");
        }
    }

    private static void CreatePrivateFile(string file)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        }
        else
        {
            options.UnixCreateMode = OwnerOnly;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!, OwnerOnly | UnixFileMode.UserExecute);
        }
        new FileStream(file, options).Dispose();
    }

    private async Task<T?> ReadAsync<T>(string sql) =>
        (await Database.SqlQueryRaw<T>(sql).ToListAsync()).Single();

    /// <summary>
    /// SQLite keeps these per connection, not in the file, so they are set each time EF opens one,
    /// new or from the pool. NORMAL: a power cut can lose the last writes, but not damage the file.
    /// </summary>
    internal sealed class ConnectionSettings : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL;";
            command.ExecuteNonQuery();
        }

        public override Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            ConnectionOpened(connection, eventData); // SQLite's async calls are synchronous too.
            return Task.CompletedTask;
        }
    }
}

public sealed class SqliteOrchestratorDbContextFactory : IDesignTimeDbContextFactory<SqliteOrchestratorDbContext>
{
    public SqliteOrchestratorDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteOrchestratorDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
