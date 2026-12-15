using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Application;

public sealed class ProjectMembershipTests
{
    private sealed class Notifier : IAclChangeNotifier
    {
        public int Calls;
        public Task PublishAclChangedAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.CompletedTask;
        }
    }

    // Suspend the first writer after it has read the memberships but before its commit.
    private sealed class HoldFirstSave : SaveChangesInterceptor
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Reached.TrySetResult())
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    private static async Task SeedAsync(OrchestratorDbContext db)
    {
        await db.Database.EnsureCreatedAsync();
        db.Agents.Add(new Agent
        {
            Name = "agent1", DisplayName = "agent1", Role = "developer", Model = "sonnet",
            ContainerName = "fleet-agent1", Projects = [new AgentProject { ProjectName = "a" }],
        });
        db.AgentProjectAccess.AddRange(
            new AgentProjectAccess { AgentName = "agent1", Project = "a", Source = AgentProjectAccessSource.Assignment },
            new AgentProjectAccess { AgentName = "agent1", Project = "manual", Source = AgentProjectAccessSource.Manual },
            new AgentProjectAccess { AgentName = "agent1", Project = "*", Source = AgentProjectAccessSource.Manual });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingAdditionAndRemovalCannotRestoreRevokedAccess(bool replaceList)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseSqlite(connection).Options);
        await SeedAsync(db);
        var hold = new HoldFirstSave();
        await using var provider = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(connection).AddInterceptors(hold))
            .BuildServiceProvider();
        var notifier = new Notifier();
        var writer = Writers.ConfigWriter(provider.GetRequiredService<IServiceScopeFactory>(), notifier);

        var add = writer.UpdateAsync("agent1", new AgentConfigPatch { Membership = ("b", true) }, WriteCaller.Rest);
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var remove = writer.UpdateAsync("agent1", replaceList
            ? new AgentConfigPatch { Projects = ["b"] }
            : new AgentConfigPatch { Membership = ("a", false) }, WriteCaller.Mcp);
        try { Assert.False(remove.IsCompleted); }
        finally { hold.Resume.TrySetResult(); }

        Assert.True((await add).Saved);
        Assert.True((await remove).Saved);
        Assert.Equal(["b"], await db.AgentProjects.Select(p => p.ProjectName).ToListAsync());
        var grants = await db.AgentProjectAccess.OrderBy(g => g.Project).ToListAsync();
        Assert.Equal(["*", "b", "manual"], grants.Select(g => g.Project));
        Assert.Equal(AgentProjectAccessSource.Assignment, grants[1].Source);
        Assert.Equal(AgentProjectAccessSource.Manual, grants[0].Source);
        Assert.Equal(AgentProjectAccessSource.Manual, grants[2].Source);
        Assert.Equal(2, notifier.Calls);
    }

    [Fact]
    public async Task GrantFailureRollsBackAssignmentAndNeverBroadcasts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseSqlite(connection).Options);
        await SeedAsync(db);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER refuse_grant BEFORE INSERT ON agent_project_access
            BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;
            """);
        await using var provider = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        var notifier = new Notifier();
        var writer = Writers.ConfigWriter(provider.GetRequiredService<IServiceScopeFactory>(), notifier);

        await Assert.ThrowsAsync<DbUpdateException>(() => writer.UpdateAsync("agent1",
            new AgentConfigPatch { Projects = ["b"] }, WriteCaller.Rest));
        Assert.Equal(["a"], await db.AgentProjects.Select(p => p.ProjectName).ToListAsync());
        Assert.Equal(["*", "a", "manual"], await db.AgentProjectAccess.OrderBy(g => g.Project).Select(g => g.Project).ToListAsync());
        Assert.Equal(0, notifier.Calls);
    }
}
