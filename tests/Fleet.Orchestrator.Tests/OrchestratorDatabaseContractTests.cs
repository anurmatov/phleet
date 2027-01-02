using System.Text;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests;

/// <summary>
/// What the orchestrator needs from its database, whatever that database is. It is registered and
/// started through <see cref="OrchestratorDatabase"/>, as <c>Program.cs</c> does it, so a database
/// joins by deriving from this class. <see cref="SqliteOrchestratorDatabaseTests"/> runs everywhere;
/// <see cref="Migrations.MySqlOrchestratorDatabaseTests"/> runs on the database production uses.
/// </summary>
public abstract class OrchestratorDatabaseContractTests : IAsyncLifetime
{
    private const string SecretKey = "EXAMPLE_API_KEY";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"orchestrator-database-{Guid.NewGuid():N}");
    private IConfiguration _configuration = null!;
    private ServiceProvider _services = null!;

    private string StateFile => Path.Combine(_root, SecretProxyState.StateDirectory, SecretProxyState.FileName);

    /// <summary>Makes an empty database and registers it.</summary>
    protected abstract Task AddDatabaseAsync(IServiceCollection services);

    /// <summary>For a database the migrations cannot build: give it the schema before the first start.</summary>
    protected virtual Task BeforeFirstStartAsync(OrchestratorDbContext db) => Task.CompletedTask;

    protected abstract Task DropDatabaseAsync();

    public async Task InitializeAsync()
    {
        WriteFile("roles/_base/system.md", "the base instruction");
        WriteFile("roles/developer/system.md", "the developer instruction");
        WriteFile("projects/example-project/context.md", "the example project");
        WriteFile(".env", $"{SecretKey}=synthetic-value\n");
        WriteFile("seed.json", """
            {
              "agents": [{
                "name": "agent1", "displayName": "Agent 1", "containerName": "fleet-agent1", "role": "developer",
                "tools": ["Read", "Bash"], "projects": ["example-project"], "envRefs": ["EXAMPLE_ENV"],
                "mcpEndpoints": [{ "name": "example-mcp", "url": "http://mcp.example.test/mcp" }],
                "networks": ["example-net"], "telegramUsers": [1001], "telegramGroups": [-1002]
              }],
              "workflowDefinitions": [{ "name": "ExampleWorkflow", "definition": { "type": "sequence", "steps": [] } }],
              "repositories": [{ "name": "example", "fullName": "example-owner/example" }]
            }
            """);

        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:BaseDir"] = _root,
            ["Provisioning:EnvFilePath"] = Path.Combine(_root, ".env"),
            ["Provisioning:RolesDir"] = Path.Combine(_root, "roles"),
            ["Provisioning:ProjectsDir"] = Path.Combine(_root, "projects"),
            ["Provisioning:SeedFilePath"] = Path.Combine(_root, "seed.json"),
            ["SecretProxy:Enabled"] = "true",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_configuration);
        services.AddSingleton(SecretProxySettings.FromConfiguration(_configuration));
        services.AddSingleton<SecretProxyStateWriter>();
        await AddDatabaseAsync(services);
        _services = services.BuildServiceProvider();

        await WithDb(BeforeFirstStartAsync);
        Assert.Null(await StartAsync());
    }

    public async Task DisposeAsync()
    {
        if (_services is not null) await _services.DisposeAsync();
        await DropDatabaseAsync();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>A model change whose migration was forgotten or is incomplete fails here.</summary>
    [Fact]
    public Task EveryMappedColumn_IsInTheSchema() => WithDb(async db =>
    {
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        var sql = db.GetService<ISqlGenerationHelper>();
        var tables = db.Model.GetEntityTypes().GroupBy(e => e.GetTableName()!).ToList();
        Assert.NotEmpty(tables);
        foreach (var table in tables)
        {
            var store = StoreObjectIdentifier.Table(table.Key);
            // The alias matters: SQLite reads a quoted name that is no column as a string.
            var columns = table.SelectMany(e => e.GetProperties()).Select(p => p.GetColumnName(store)).Distinct()
                .Select(column => $"t.{sql.DelimitIdentifier(column!)}");
            await db.Database.ExecuteSqlRawAsync(
                $"SELECT {string.Join(", ", columns)} FROM {sql.DelimitIdentifier(table.Key)} AS t WHERE 1 = 0");
        }
    });

    [Fact]
    public async Task AnAgent_ReadsBackWithAllItHas_AndTakesItWithItWhenDeleted()
    {
        var text = string.Concat(Enumerable.Repeat("Текст — text 🚀\n", 10_000));
        await WithDb(async db =>
        {
            db.ProjectContexts.Add(new ProjectContext
            {
                Name = "long-project",
                CreatedAt = new DateTime(2026, 3, 29, 1, 30, 15, DateTimeKind.Utc),
                Versions = [new ProjectContextVersion { VersionNumber = 1, Content = text }],
            });
            db.Agents.Add(NewAgent("agent2"));
            await db.SaveChangesAsync();
        });

        await WithDb(async db =>
        {
            var context = await db.ProjectContexts.Include(p => p.Versions).SingleAsync(p => p.Name == "long-project");
            Assert.Equal(text, Assert.Single(context.Versions).Content);
            Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 15), context.CreatedAt);
            Assert.Null(context.Description);

            var agent = await db.Agents.Include(a => a.Tools).Include(a => a.McpEndpoints).SingleAsync(a => a.Name == "agent2");
            Assert.Equal(("Агент 2", 2048, false), (agent.DisplayName, agent.MemoryLimitMb, agent.IsEnabled));
            Assert.Equal(("Read", false), (Assert.Single(agent.Tools).ToolName, agent.Tools[0].IsEnabled));
            Assert.Equal("http://mcp.example.test/mcp", Assert.Single(agent.McpEndpoints).Url);
        });

        await WithDb(async db =>
        {
            db.Agents.Add(NewAgent("agent2"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        });

        await WithDb(async db =>
        {
            db.Agents.Remove(await db.Agents.SingleAsync(a => a.Name == "agent2"));
            await db.SaveChangesAsync();
            // What is left is agent1's, from the seed file.
            Assert.Equal((2, 1), (await db.AgentTools.CountAsync(), await db.AgentMcpEndpoints.CountAsync()));
        });
    }

    [Fact]
    public async Task ASecondStart_AddsNothing_AndKeepsWhatAnOperatorChanged()
    {
        await WithDb(async db =>
        {
            var agent = await db.Agents.Include(a => a.Instructions).ThenInclude(i => i.Instruction).SingleAsync();
            Assert.Equal(["base", "developer"], agent.Instructions.OrderBy(i => i.LoadOrder).Select(i => i.Instruction.Name));
            Assert.Equal("the example project", (await db.ProjectContextVersions.SingleAsync()).Content);
            Assert.Equal("ExampleWorkflow", (await db.WorkflowDefinitions.SingleAsync()).Name);
            Assert.Equal("example-owner/example", (await db.Repositories.SingleAsync()).FullName);

            agent.Model = "changed-model";
            (await db.InstructionVersions.SingleAsync(v => v.Instruction.Name == "base")).Content = "changed by an operator";
            (await db.OutputStyles.FirstAsync()).Body = "changed by an operator";
            await db.SaveChangesAsync();
        });
        var before = await CountRowsAsync();

        Assert.Null(await StartAsync());

        Assert.Equal(before, await CountRowsAsync());
        await WithDb(async db =>
        {
            Assert.Equal("changed-model", (await db.Agents.SingleAsync()).Model);
            Assert.Equal("changed by an operator", (await db.InstructionVersions.SingleAsync(v => v.Instruction.Name == "base")).Content);
            Assert.Equal(1, await db.OutputStyles.CountAsync(s => s.Body == "changed by an operator"));
        });
    }

    /// <summary>A refusal is an answer, not an exception, and comes before anything is seeded.</summary>
    [Fact]
    public async Task AStartThatIsRefused_SaysWhy_AndSeedsNothing()
    {
        await WithDb(async db =>
        {
            (await db.Agents.SingleAsync()).Provider = "pi";
            db.Repositories.RemoveRange(db.Repositories);
            await db.SaveChangesAsync();
        });

        var fault = await StartAsync();

        Assert.StartsWith("The pi provider was removed; agents still configured for pi: agent1.", fault);
        await WithDb(async db => Assert.Empty(await db.Repositories.ToListAsync()));
    }

    [Fact]
    public async Task ASavedBinding_IsInTheStateFile_WhenTheSaveReturns()
    {
        await AddBindingAsync();
        Assert.Contains(SecretKey, await File.ReadAllTextAsync(StateFile));

        // A save that changes no secret, grant or route leaves the file alone.
        File.Delete(StateFile);
        await WithDb(async db =>
        {
            (await db.OutputStyles.FirstAsync()).Body = "unrelated";
            await db.SaveChangesAsync();
        });
        Assert.False(File.Exists(StateFile));

        await WithDb(async db =>
        {
            db.SecretBindings.Remove(await db.SecretBindings.SingleAsync());
            await db.SaveChangesAsync();
        });
        Assert.DoesNotContain(SecretKey, await File.ReadAllTextAsync(StateFile));
    }

    [Fact]
    public async Task AStateFileThatCannotBeWritten_FailsTheSave_WhoseRowIsKept()
    {
        _services.GetRequiredService<SecretProxyStateWriter>().ReplaceFile = (_, _) => throw new IOException("disk full");

        await Assert.ThrowsAsync<SecretStatePublicationException>(AddBindingAsync);

        await WithDb(async db => Assert.Equal(SecretKey, (await db.SecretBindings.SingleAsync()).EnvKeyName));
    }

    private Task<string?> StartAsync() => OrchestratorDatabase.MigrateAndSeedAsync(
        _services, ProvisioningOptions.From(_configuration),
        PromptSizePolicy.FromConfiguration(_configuration, NullLogger.Instance));

    private Task AddBindingAsync() => WithDb(async db =>
    {
        db.SecretBindings.Add(new SecretBinding { EnvKeyName = SecretKey, Hosts = "api.example.test" });
        await db.SaveChangesAsync();
    });

    private async Task<string> CountRowsAsync()
    {
        var counts = new StringBuilder();
        await WithDb(async db =>
        {
            var sql = db.GetService<ISqlGenerationHelper>();
            foreach (var table in db.Model.GetEntityTypes().Select(e => e.GetTableName()!).Distinct().Order(StringComparer.Ordinal))
            {
                var rows = await db.Database
                    .SqlQueryRaw<long>($"SELECT COUNT(*) AS {sql.DelimitIdentifier("Value")} FROM {sql.DelimitIdentifier(table)}").SingleAsync();
                counts.AppendLine($"{table}: {rows}");
            }
        });
        return counts.ToString();
    }

    /// <summary>Each call is its own scope, as each request is, so nothing is answered from a tracked entity.</summary>
    private async Task WithDb(Func<OrchestratorDbContext, Task> act)
    {
        await using var scope = _services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>());
    }

    private void WriteFile(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static Agent NewAgent(string name) => new()
    {
        Name = name, DisplayName = "Агент 2", Role = "developer", Model = "model-x", ContainerName = $"fleet-{name}",
        MemoryLimitMb = 2048, IsEnabled = false,
        Tools = [new AgentTool { ToolName = "Read", IsEnabled = false }],
        McpEndpoints = [new AgentMcpEndpoint { McpName = "example-mcp", Url = "http://mcp.example.test/mcp", TransportType = "http" }],
    };
}

/// <summary>
/// The contract on the in-memory SQLite the rest of this project's tests use. The migrations are
/// MySQL's, so the schema comes from the model and is recorded as migrated; the start then runs as
/// it does on a database that is up to date.
/// </summary>
public sealed class SqliteOrchestratorDatabaseTests : OrchestratorDatabaseContractTests
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    protected override async Task AddDatabaseAsync(IServiceCollection services)
    {
        await _connection.OpenAsync();
        services.AddOrchestratorDatabase(options => options.UseSqlite(_connection)
            // The model snapshot was made for MySQL, so EF always finds it different here.
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
    }

    protected override async Task BeforeFirstStartAsync(OrchestratorDbContext db)
    {
        await db.Database.EnsureCreatedAsync();
        var history = db.GetService<IHistoryRepository>();
        await db.Database.ExecuteSqlRawAsync(history.GetCreateScript());
        foreach (var migration in db.Database.GetMigrations())
            await db.Database.ExecuteSqlRawAsync(history.GetInsertScript(new HistoryRow(migration, ProductInfo.GetVersion())));
    }

    protected override async Task DropDatabaseAsync() => await _connection.DisposeAsync();
}
