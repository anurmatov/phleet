using System.Data.Common;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Fleet.Orchestrator.Tests.Migrations;

public sealed class NativeHarnessConfigRaceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleOverrideOrProviderPatchDoesNotSaveOrBroadcast(bool changeProvider)
    {
        var configured = Environment.GetEnvironmentVariable(AddAgentHarnessExtraMigrationTests.ConnectionVariable)
            ?? throw new InvalidOperationException("MySQL is required for the native harness race tests.");
        var cs = new MySqlConnectionStringBuilder(configured) { Database = "" };
        await using var admin = new MySqlConnection(cs.ConnectionString);
        await admin.OpenAsync();
        cs.Database = $"orch_race_{Guid.NewGuid():N}";
        await using var create = new MySqlCommand($"CREATE DATABASE `{cs.Database}`", admin);
        await create.ExecuteNonQueryAsync();

        try
        {
            var pause = new PauseAtFirstLock();
            await using var services = new ServiceCollection()
                .AddDbContext<OrchestratorDbContext>(o => o.UseMySql(cs.ConnectionString,
                    new MySqlServerVersion(new Version(8, 0, 0)), b => b.EnableRetryOnFailure())
                    .AddInterceptors(pause))
                .BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.MigrateAsync();
            db.Agents.Add(new Agent
            {
                Name = "agent-a", ContainerName = "agent-a", DisplayName = "agent-a", ShortName = "agent-a",
                Provider = "codex", Model = "sol", Role = "test",
            });
            await db.SaveChangesAsync();

            var broadcasts = 0;
            await using var publisher = new AgentConfigPublisherService(
                Options.Create(new RabbitMqOptions()), NullLogger<AgentConfigPublisherService>.Instance)
            {
                Send = (_, _, _) => { Interlocked.Increment(ref broadcasts); return Task.CompletedTask; },
            };
            var writer = Writers.ConfigWriter(scopes, new NoopAclChangeNotifier(), publisher);
            const string winning = "# codex-native-v1\nmodel_verbosity = \"low\"";
            var stale = writer.UpdateAsync("agent-a", changeProvider
                ? new AgentConfigPatch { Provider = "claude", TelegramUsers = [101] }
                : new AgentConfigPatch { HarnessExtra = "# codex-native-v1\nmodel_verbosity = \"high\"", TelegramUsers = [101] },
                WriteCaller.Mcp);
            try
            {
                await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var newer = await writer.UpdateAsync("agent-a", new AgentConfigPatch { HarnessExtra = winning }, WriteCaller.Rest)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.True(newer.Saved, newer.Fault?.Message);
            }
            finally
            {
                pause.Release.TrySetResult();
            }

            var refused = await stale.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(WriteFaultKind.Conflict, refused.Fault?.Kind);
            Assert.Equal("agent_config_conflict", refused.Fault?.Code);
            var saved = await db.Agents.Include(a => a.TelegramUsers).AsNoTracking().SingleAsync();
            Assert.Equal("codex", saved.Provider);
            Assert.Equal(winning, saved.HarnessExtra);
            Assert.Empty(saved.TelegramUsers);
            Assert.Equal(0, broadcasts);
        }
        finally
        {
            await using var drop = new MySqlCommand($"DROP DATABASE `{cs.Database}`", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class NoopAclChangeNotifier : IAclChangeNotifier
    {
        public Task PublishAclChangedAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class PauseAtFirstLock : DbCommandInterceptor
    {
        private int _locks;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal) && Interlocked.Increment(ref _locks) == 1)
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }
}
