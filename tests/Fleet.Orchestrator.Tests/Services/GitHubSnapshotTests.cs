using System.Data.Common;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Services;

public sealed class GitHubSnapshotTests
{
    // Commit both changes on a separate connection while the refresh is reading memberships.
    // WAL keeps the first reader open without preventing either commit.
    private sealed class ChangeDuringRead(OrchestratorDbContext other) : DbCommandInterceptor
    {
        public bool Changed { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (!Changed && command.CommandText.Contains("agent_projects", StringComparison.Ordinal))
            {
                await other.AgentProjects.ExecuteDeleteAsync(ct);
                other.ProjectRepositories.Add(new ProjectRepository
                {
                    ProjectId = await other.ProjectContexts.Select(p => p.Id).SingleAsync(ct),
                    RepositoryId = await other.Repositories.Select(r => r.Id).SingleAsync(ct),
                });
                await other.SaveChangesAsync(ct);
                Changed = true;
            }
            return result;
        }
    }

    [Fact]
    public Task UnassignThenLinkDuringRefreshNeverPublishesAccess() => VerifyRefreshAsync(null);

    internal static async Task VerifyRefreshAsync(string? mysql)
    {
        var dir = Directory.CreateTempSubdirectory("github-snapshot-");
        try
        {
            var connection = $"Data Source={Path.Combine(dir.FullName, "state.db")};Pooling=False";
            void Configure(DbContextOptionsBuilder options)
            {
                if (mysql is null) options.UseSqlite(connection);
                else options.UseMySql(mysql, new MySqlServerVersion(new Version(8, 0, 0)), o => o.EnableRetryOnFailure());
            }
            var options = new DbContextOptionsBuilder<OrchestratorDbContext>();
            Configure(options);
            await using var other = new OrchestratorDbContext(options.Options);
            if (mysql is null)
            {
                await other.Database.EnsureCreatedAsync();
                await other.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            }
            var agent = new Agent
            {
                Name = "agent1", DisplayName = "agent1", Role = "developer", Model = "test", ContainerName = "fleet-agent1",
                GitHubGrantHash = SecretPlaceholders.Hash(SecretPlaceholders.Create()),
                Projects = [new AgentProject { ProjectName = "shop" }],
            };
            other.Agents.Add(agent);
            other.ProjectContexts.Add(new ProjectContext { Name = "shop" });
            other.Repositories.Add(new Repository { Name = "web", FullName = "example/web",
                GitHubAppId = 123, GitHubInstallationId = 42, GitHubRepositoryId = 101 });
            await other.SaveChangesAsync();
            other.ChangeTracker.Clear();
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "github-apps.env"), "APP_123=synthetic\n");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = dir.FullName,
                ["Provisioning:EnvFilePath"] = Path.Combine(dir.FullName, ".env"),
            }).Build();
            var change = new ChangeDuringRead(other);
            await using var services = new ServiceCollection()
                .AddDbContext<OrchestratorDbContext>(o => { Configure(o); o.AddInterceptors(change); })
                .BuildServiceProvider();
            var writer = new SecretProxyStateWriter(services.GetRequiredService<IServiceScopeFactory>(), config,
                SecretProxySettings.ForTests(), NullLogger<SecretProxyStateWriter>.Instance);
            var published = new List<SecretProxyState>();
            writer.ReplaceFile = (path, content) => published.Add(SecretProxyState.TryParse(content, out _)!);

            Assert.Null(await writer.WriteAsync());
            Assert.True(change.Changed);
            Assert.Null(await writer.WriteAsync());
            Assert.Equal(2, published.Count);
            Assert.All(published, state =>
            {
                Assert.Equal("agent1", Assert.Single(state.Grants).Agent);
                Assert.Empty(state.GitHub!.Repositories);
                Assert.Empty(state.GitHub.Keys);
            });

            // A fresh assignment after the link must make the same repository accessible.
            other.AgentProjects.Add(new AgentProject { AgentId = agent.Id, ProjectName = "SHOP" });
            await other.SaveChangesAsync();
            Assert.Null(await writer.WriteAsync());
            Assert.Equal(["agent1"], Assert.Single(published.Last().GitHub!.Repositories).Agents);
        }
        finally { dir.Delete(recursive: true); }
    }
}
