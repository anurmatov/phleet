using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// #808: a route names the agents that opted in to workflow write, and turning the switch on or off
/// republishes the fleet-secrets state when the save returns, with no reprovision.
/// </summary>
public sealed class GitHubWorkflowWriteSnapshotTests
{
    [Fact]
    public async Task Toggling_AllowWorkflowWrite_republishes_the_route_with_only_the_opted_in_agents()
    {
        var dir = Directory.CreateTempSubdirectory("github-workflow-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "github-apps.env"), "APP_123=synthetic\n");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = dir.FullName,
                ["Provisioning:EnvFilePath"] = Path.Combine(dir.FullName, ".env"),
            }).Build();
            var connection = $"Data Source={Path.Combine(dir.FullName, "state.db")};Pooling=False";
            var published = new List<string>();
            var services = new ServiceCollection();
            services.AddSingleton(sp =>
            {
                var writer = new SecretProxyStateWriter(sp.GetRequiredService<IServiceScopeFactory>(), config,
                    SecretProxySettings.ForTests(), NullLogger<SecretProxyStateWriter>.Instance);
                writer.ReplaceFile = (_, content) => published.Add(content);
                return writer;
            });
            services.AddSingleton<SecretStateSaveInterceptor>();
            services.AddDbContext<OrchestratorDbContext>((sp, o) =>
                o.UseSqlite(connection).AddInterceptors(sp.GetRequiredService<SecretStateSaveInterceptor>()));
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.EnsureCreatedAsync();

            var project = new ProjectContext { Name = "shop" };
            var repository = new Repository { Name = "web", FullName = "example/web",
                GitHubAppId = 123, GitHubInstallationId = 42, GitHubRepositoryId = 101 };
            Agent Routed(string name) => new()
            {
                Name = name, DisplayName = name, Role = "developer", Model = "test", ContainerName = $"fleet-{name}",
                GitHubGrantHash = SecretPlaceholders.Hash(SecretPlaceholders.Create()),
                Projects = [new AgentProject { ProjectName = "shop" }],
            };
            var agent2 = Routed("agent2");
            db.AddRange(project, repository, Routed("agent1"), agent2);
            await db.SaveChangesAsync();
            db.ProjectRepositories.Add(new ProjectRepository { ProjectId = project.Id, RepositoryId = repository.Id });
            await db.SaveChangesAsync();

            GitHubRoute Route() => Assert.Single(SecretProxyState.TryParse(published.Last(), out _)!.GitHub!.Repositories);
            Assert.Equal(["agent1", "agent2"], Route().Agents);
            Assert.Null(Route().WorkflowAgents);
            Assert.DoesNotContain("workflowAgents", published.Last());

            var before = published.Count;
            agent2.AllowWorkflowWrite = true;
            await db.SaveChangesAsync();
            Assert.Equal(before + 1, published.Count);
            Assert.Equal(["agent2"], Route().WorkflowAgents);

            agent2.AllowWorkflowWrite = false;
            await db.SaveChangesAsync();
            Assert.Null(Route().WorkflowAgents);
            Assert.DoesNotContain("workflowAgents", published.Last());
        }
        finally { dir.Delete(recursive: true); }
    }
}
