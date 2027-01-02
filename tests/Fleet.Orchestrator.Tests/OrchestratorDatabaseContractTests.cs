using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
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

    private ServiceProvider _services = null!;

    /// <summary>The test's own directory, deleted when it ends.</summary>
    protected string Root { get; } = Path.Combine(Path.GetTempPath(), $"orchestrator-database-{Guid.NewGuid():N}");

    protected IConfiguration Configuration { get; private set; } = null!;

    private string StateFile => Path.Combine(Root, SecretProxyState.StateDirectory, SecretProxyState.FileName);

    /// <summary>Makes an empty database, or leaves that to the first start, and returns the settings an operator gives for it.</summary>
    protected abstract Task<Dictionary<string, string?>> CreateDatabaseAsync();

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

        Configuration = new ConfigurationBuilder().AddInMemoryCollection(await CreateDatabaseAsync()).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:BaseDir"] = Root,
            ["Provisioning:EnvFilePath"] = Path.Combine(Root, ".env"),
            ["Provisioning:RolesDir"] = Path.Combine(Root, "roles"),
            ["Provisioning:ProjectsDir"] = Path.Combine(Root, "projects"),
            ["Provisioning:SeedFilePath"] = Path.Combine(Root, "seed.json"),
            ["SecretProxy:Enabled"] = "true",
        }).Build();

        Assert.Null(await StartAsync());
    }

    public async Task DisposeAsync()
    {
        if (_services is not null) await _services.DisposeAsync();
        await DropDatabaseAsync();
        Directory.Delete(Root, recursive: true);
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
        await AddBindingAsync();
        await WithDb(async db =>
        {
            db.AuthDevices.Add(new AuthDevice
            {
                DeviceId = "device-1", UserId = "user-1", Kind = "app", Name = "example", SecretHash = "synthetic-hash",
                User = new AuthUser { UserId = "user-1", DisplayName = "Example", TelegramUserId = 1001 },
            });
            await db.SaveChangesAsync();
        });
        var before = await ReadAllRowsAsync();

        Assert.Null(await StartAsync());

        Assert.Equal(before, await ReadAllRowsAsync());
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

    /// <summary>Lookups by name, and what may not be there twice, go by the database's rules.</summary>
    [Fact]
    public async Task AName_IsFound_AndTaken_WhateverItsCase()
    {
        await WithDb(async db => Assert.Equal("agent1", (await db.Agents.SingleAsync(a => a.Name == "AGENT1")).Name));

        await WithDb(async db =>
        {
            db.Agents.Add(NewAgent("Agent1"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        });
    }

    /// <summary>A start of the service: what it registers is new each time, the database is not.</summary>
    protected async Task<string?> StartAsync()
    {
        if (_services is not null) await _services.DisposeAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Configuration);
        services.AddSingleton(SecretProxySettings.FromConfiguration(Configuration));
        services.AddSingleton<SecretProxyStateWriter>();
        services.AddOrchestratorDatabase(Configuration);
        _services = services.BuildServiceProvider();

        return await OrchestratorDatabase.MigrateAndSeedAsync(
            _services, ProvisioningOptions.From(Configuration),
            PromptSizePolicy.FromConfiguration(Configuration, NullLogger.Instance));
    }

    private Task AddBindingAsync() => WithDb(async db =>
    {
        db.SecretBindings.Add(new SecretBinding { EnvKeyName = SecretKey, Hosts = "api.example.test" });
        await db.SaveChangesAsync();
    });

    private async Task<List<string>> ReadAllRowsAsync()
    {
        var rows = new List<string>();
        await WithDb(async db =>
        {
            var sql = db.GetService<ISqlGenerationHelper>();
            await db.Database.OpenConnectionAsync();
            foreach (var table in db.Model.GetEntityTypes().Select(e => e.GetTableName()!).Distinct())
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = $"SELECT * FROM {sql.DelimitIdentifier(table)}";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var values = new object[reader.FieldCount];
                    reader.GetValues(values);
                    rows.Add($"{table}: {string.Join(" | ", values)}");
                }
            }
        });
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    /// <summary>Each call is its own scope, as each request is, so nothing is answered from a tracked entity.</summary>
    protected async Task WithDb(Func<OrchestratorDbContext, Task> act)
    {
        await using var scope = _services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>());
    }

    private void WriteFile(string relative, string content)
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    protected static Agent NewAgent(string name) => new()
    {
        Name = name, DisplayName = "Агент 2", Role = "developer", Model = "model-x", ContainerName = $"fleet-{name}",
        MemoryLimitMb = 2048, IsEnabled = false,
        Tools = [new AgentTool { ToolName = "Read", IsEnabled = false }],
        McpEndpoints = [new AgentMcpEndpoint { McpName = "example-mcp", Url = "http://mcp.example.test/mcp", TransportType = "http" }],
    };
}
