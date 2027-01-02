using Fleet.Orchestrator.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Orchestrator.Tests;

/// <summary>
/// The contract on a SQLite file, which the first start makes together with its directory, and what
/// is SQLite's alone.
/// </summary>
public sealed class SqliteOrchestratorDatabaseTests : OrchestratorDatabaseContractTests
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode ReadableByAll = OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private string DatabaseFile => Path.Combine(Root, "not-there-yet", "data", "orchestrator.db");
    private string ConnectionString => $"Data Source={DatabaseFile}";

    protected override Task<Dictionary<string, string?>> CreateDatabaseAsync() => Task.FromResult(new Dictionary<string, string?>
    {
        ["Database:Provider"] = "sqlite",
        ["ConnectionStrings:OrchestratorDb"] = ConnectionString,
    });

    protected override Task DropDatabaseAsync()
    {
        using var connection = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(connection);
        return Task.CompletedTask;
    }

    [Fact]
    public Task TheFile_IsInWalMode_AndOnlyItsOwnerCanReadIt() => WithDb(async db =>
    {
        Assert.Equal("wal", await PragmaAsync(db, "journal_mode"));
        if (OperatingSystem.IsWindows()) return;

        Assert.Equal(OwnerOnly | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(DatabaseFile)!));
        Assert.Equal((OwnerOnly, OwnerOnly), (File.GetUnixFileMode(DatabaseFile), File.GetUnixFileMode(DatabaseFile + "-wal")));
    });

    /// <summary>
    /// The file and those SQLite keeps beside it, as an earlier process or an operator can have left
    /// them. Beside a link to the file there are none.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileOthersCanRead_IsClosedToThem_WithThoseBesideIt(bool throughALink)
    {
        if (OperatingSystem.IsWindows()) return;
        string[] files = [DatabaseFile, DatabaseFile + "-wal", DatabaseFile + "-shm"];
        foreach (var file in files) File.SetUnixFileMode(file, ReadableByAll);
        if (throughALink)
        {
            var link = Path.Combine(Root, "link.db");
            File.CreateSymbolicLink(link, DatabaseFile);
            Configuration["ConnectionStrings:OrchestratorDb"] = $"Data Source={link};Pooling=False";
        }

        Assert.Null(await StartAsync());

        foreach (var file in files) Assert.Equal(OwnerOnly, File.GetUnixFileMode(file));
    }

    /// <summary>An operator can make the file first. What SQLite then puts beside it has the file's mode.</summary>
    [Fact]
    public async Task AnEmptyFileOthersCanRead_IsClosedToThem_BeforeAnythingIsWritten()
    {
        if (OperatingSystem.IsWindows()) return;
        await ReplaceFileAsync("");
        File.SetUnixFileMode(DatabaseFile, ReadableByAll);

        Assert.Null(await StartAsync());

        foreach (var file in new[] { DatabaseFile, DatabaseFile + "-wal", DatabaseFile + "-shm" })
            Assert.Equal(OwnerOnly, File.GetUnixFileMode(file));
    }

    /// <summary>The settings are a connection's own, so they have to be there on new ones and on those from the pool.</summary>
    [Fact]
    public async Task EveryConnection_EnforcesForeignKeys_AndWaitsForAWriter()
    {
        // Each one nested in the last, so each has a connection of its own. Then again, from the pool.
        for (var round = 0; round < 2; round++)
            await InNestedScopesAsync(3, async db =>
            {
                Assert.Equal(("1", "5000", "1"),
                    (await PragmaAsync(db, "foreign_keys"), await PragmaAsync(db, "busy_timeout"), await PragmaAsync(db, "synchronous")));
                // What the next user of this connection must not be left with.
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF; PRAGMA busy_timeout = 0; PRAGMA synchronous = FULL");
            });

        await WithDb(async db =>
        {
            db.AgentTools.Add(new AgentTool { AgentId = 4711, ToolName = "Read" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        });
    }

    [Fact]
    public async Task AReader_DoesNotWaitForAWriter_AndSeesItsWorkWhenItIsCommitted()
    {
        await WithDb(async writer =>
        {
            await using var transaction = await writer.Database.BeginTransactionAsync();
            writer.Agents.Add(NewAgent("agent2"));
            await writer.SaveChangesAsync();
            await WithDb(async reader => Assert.Equal("agent1", (await reader.Agents.SingleAsync()).Name));
            await transaction.CommitAsync();
        });

        await WithDb(async reader => Assert.Equal(2, await reader.Agents.CountAsync()));
    }

    [Fact]
    public async Task ManyAtOnce_AllGetTheirWritesIn()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                await WithDb(async db =>
                {
                    db.Agents.Add(NewAgent($"agent-{writer}-{i}"));
                    await db.SaveChangesAsync();
                });
                // An agent is never there without its tool: both are one save.
                await WithDb(async db => Assert.False(await db.Agents.AnyAsync(a => a.Name.StartsWith("agent-") && a.Tools.Count != 1)));
            }
        })));

        await WithDb(async db => Assert.Equal(1 + 8 * 10, await db.Agents.CountAsync()));
    }

    [Fact]
    public async Task AFileOfANewerRelease_IsRefused()
    {
        await ExecuteAsync("INSERT INTO __EFMigrationsHistory VALUES ('99990101000000_Example', '9.0.3')");

        Assert.StartsWith("The SQLite database was last used by a newer release.", await StartAsync());
    }

    /// <summary>The recorded migrations are all there, so nothing would make the table again.</summary>
    [Fact]
    public async Task AFileThatLostATable_IsRefused_BeforeAnythingIsSeeded()
    {
        await ExecuteAsync("DELETE FROM repositories; DROP TABLE auth_devices");

        Assert.Equal("The SQLite database lacks tables its migrations made: auth_devices. Restore a backup.", await StartAsync());

        await WithDb(async db =>
        {
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Empty(await db.Repositories.ToListAsync());
        });
    }

    [Fact]
    public async Task AFileWithTablesOfUnknownOrigin_IsRefused_AndItsTablesAreLeftAlone()
    {
        await ReplaceFileAsync("CREATE TABLE notes (text TEXT)");

        Assert.StartsWith("The SQLite file already has tables, and no record that this service made them.", await StartAsync());

        await WithDb(async db =>
        {
            Assert.Equal(["notes"], await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master").ToListAsync());
            Assert.Equal("delete", await PragmaAsync(db, "journal_mode"));
        });
        // Closed to others before it was opened, and so before it was known whose it is.
        if (!OperatingSystem.IsWindows()) Assert.Equal(OwnerOnly, File.GetUnixFileMode(DatabaseFile));
    }

    /// <summary>In memory, as on some network file systems, there is no WAL mode.</summary>
    [Fact]
    public async Task ADatabaseWithoutWalMode_IsRefused()
    {
        Configuration["ConnectionStrings:OrchestratorDb"] = $"{ConnectionString};Mode=Memory";

        Assert.StartsWith("The SQLite database cannot use WAL mode.", await StartAsync());
    }

    /// <summary>A process killed during its first migrations leaves EF's own tables, with the lock row EF waits for without end.</summary>
    [Fact]
    public async Task AStartThatWasKilledWhileItMigrated_DoesNotBlockTheNext()
    {
        await ReplaceFileAsync("""
            CREATE TABLE "__EFMigrationsHistory" ("MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY, "ProductVersion" TEXT NOT NULL);
            CREATE TABLE "__EFMigrationsLock" ("Id" INTEGER NOT NULL CONSTRAINT "PK___EFMigrationsLock" PRIMARY KEY, "Timestamp" TEXT NOT NULL);
            INSERT INTO "__EFMigrationsLock" VALUES (1, '2026-01-01 00:00:00');
            """);

        Assert.Null(await StartAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        await WithDb(async db => Assert.Equal("agent1", (await db.Agents.SingleAsync()).Name));
    }

    private async Task ReplaceFileAsync(string sql)
    {
        await DropDatabaseAsync(); // Lets go of the file.
        File.Delete(DatabaseFile);
        await ExecuteAsync(sql);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private Task InNestedScopesAsync(int depth, Func<OrchestratorDbContext, Task> act) => depth == 0 ? Task.CompletedTask : WithDb(async db =>
    {
        await db.Database.OpenConnectionAsync();
        await InNestedScopesAsync(depth - 1, act);
        await act(db);
    });

    private static async Task<string?> PragmaAsync(OrchestratorDbContext db, string name) =>
        (await db.Database.SqlQueryRaw<string>($"SELECT CAST((SELECT * FROM pragma_{name}) AS TEXT) AS Value").ToListAsync()).Single();
}
