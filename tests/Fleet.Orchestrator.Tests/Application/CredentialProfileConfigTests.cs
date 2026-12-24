using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Application;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Orchestrator.Tests.Application;

/// <summary>#817: saving, clearing, quota attribution, refresh outcomes and deletion of a named profile.</summary>
public sealed class CredentialProfileConfigTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _base = Directory.CreateTempSubdirectory("credential-profile-config-");
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _labels = new(StringComparer.Ordinal)
    {
        ["fleet:agent"] = new Dictionary<string, string> { ["io.phleet.credential-profiles"] = "1" },
        ["fleet:agent-old"] = new Dictionary<string, string>(),
    };
    private readonly ServiceProvider _services;

    public CredentialProfileConfigTests()
    {
        _connection.Open();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provisioning:BaseDir"] = _base.FullName,
        }).Build();
        var services = new ServiceCollection();
        services.AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IAgentImageInspector>(new Images(_labels));
        services.AddSingleton(sp => new CredentialProfileGuard(sp.GetRequiredService<IAgentImageInspector>(), config));
        services.AddSingleton(new AgentRegistry(new TaskHistoryStore(), NullLogger<AgentRegistry>.Instance));
        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        db.Database.EnsureCreated();
        db.Agents.Add(new Agent
        {
            Name = "agent1", DisplayName = "agent1", Role = "developer", Model = "claude-sonnet-4-6",
            Provider = "claude", ContainerName = "fleet-agent1", MemoryLimitMb = 512,
        });
        db.SaveChanges();
        WriteClaude(Path.Combine(_base.FullName, "provider-profiles", "claude", "work.json"));
    }

    // ── saving ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_valid_profile_is_saved_and_reported_as_a_change()
    {
        var outcome = await Save(new AgentConfigPatch { CredentialProfile = "work" });

        Assert.True(outcome.Saved, outcome.Fault?.Message);
        Assert.Contains("- credential_profile: (default) → work", outcome.Value!.Changes);
        Assert.Equal("work", await Stored());
    }

    [Theory]
    [InlineData("Work")]
    [InlineData("default")]
    [InlineData("team-a")]
    public async Task An_invalid_reserved_or_missing_profile_is_refused_and_nothing_is_saved(string profile)
    {
        var outcome = await Save(new AgentConfigPatch { CredentialProfile = profile });

        Assert.Equal(CredentialProfileGuard.Unavailable, outcome.Fault?.Code);
        Assert.Null(await Stored());
    }

    [Fact]
    public async Task A_profile_on_an_image_without_profile_support_is_refused()
    {
        var outcome = await Save(new AgentConfigPatch { Image = "fleet:agent-old", CredentialProfile = "work" });

        Assert.Equal(CredentialProfileGuard.Unavailable, outcome.Fault?.Code);
        Assert.Null(await Stored());
    }

    [Fact]
    public async Task A_profiled_agent_moved_to_a_local_model_is_refused()
    {
        Assert.True((await Save(new AgentConfigPatch { CredentialProfile = "work" })).Saved);

        var outcome = await Save(new AgentConfigPatch { LocalBaseUrl = "http://inference-host:11434", Model = "qwen3.8:27b-agent" });

        Assert.Equal(CredentialProfileGuard.Unavailable, outcome.Fault?.Code);
    }

    [Fact]
    public async Task Clearing_a_profile_needs_a_connected_default_login()
    {
        Assert.True((await Save(new AgentConfigPatch { CredentialProfile = "work" })).Saved);

        var refused = await Save(new AgentConfigPatch { CredentialProfile = "" });
        Assert.Equal(CredentialProfileGuard.Unavailable, refused.Fault?.Code);
        Assert.Equal("work", await Stored());

        WriteClaude(Path.Combine(_base.FullName, ".claude-credentials.json"));
        var cleared = await Save(new AgentConfigPatch { CredentialProfile = "" });
        Assert.True(cleared.Saved, cleared.Fault?.Message);
        Assert.Null(await Stored());
    }

    [Fact]
    public async Task An_expired_login_without_a_refresh_token_is_refused_for_a_profile_and_for_Default()
    {
        WriteExpiredClaude(Path.Combine(_base.FullName, "provider-profiles", "claude", "stale.json"));
        var stale = await Save(new AgentConfigPatch { CredentialProfile = "stale" });
        Assert.Equal(CredentialProfileGuard.Unavailable, stale.Fault?.Code);
        Assert.Contains("expired", stale.Fault!.Message);

        Assert.True((await Save(new AgentConfigPatch { CredentialProfile = "work" })).Saved);
        WriteExpiredClaude(Path.Combine(_base.FullName, ".claude-credentials.json"));
        var back = await Save(new AgentConfigPatch { CredentialProfile = "" });
        Assert.Equal(CredentialProfileGuard.Unavailable, back.Fault?.Code);
        Assert.Equal("work", await Stored());
    }

    [Theory]
    [InlineData("codex:refreshed and broadcast", "codex", null, true)]
    [InlineData("codex/work:refreshed and broadcast", "codex", "work", true)]
    [InlineData("codex/work:refreshed and broadcast", "codex", null, false)]
    [InlineData("codex:refreshed and broadcast", "codex", "work", false)]
    [InlineData("codex/work:refreshed but broadcast failed: broadcast_failed", "codex", "work", false)]
    public void A_relogin_is_published_only_by_the_entry_of_the_credential_it_saved(string result, string provider, string? profile, bool published) =>
        Assert.Equal(published, TemporalClientRegistry.ReloginPublished(result, provider, profile));

    [Fact]
    public async Task A_stopped_agent_moved_from_a_profile_to_Default_counts_toward_Default_and_frees_the_profile()
    {
        var registry = _services.GetRequiredService<AgentRegistry>();
        Assert.True((await Save(new AgentConfigPatch { CredentialProfile = "work" })).Saved);
        // No heartbeat yet: the row stands for the saved login, which is what its 24h usage counts toward.
        Assert.Equal(("work", "claude"), RegistryProfile(registry));
        using (var scope = _services.CreateScope())
            Assert.Equal(["agent1"], await CredentialProfileUsers.FindAsync(
                scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(), registry, "claude", "work", default));

        WriteClaude(Path.Combine(_base.FullName, ".claude-credentials.json"));
        Assert.True((await Save(new AgentConfigPatch { CredentialProfile = "" })).Saved);

        Assert.Equal(((string?)null, (string?)null), RegistryProfile(registry));
        using (var scope = _services.CreateScope())
            Assert.Empty(await CredentialProfileUsers.FindAsync(
                scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(), registry, "claude", "work", default));
    }

    [Fact]
    public async Task A_row_only_preloaded_from_the_database_never_counts_as_a_running_user()
    {
        var registry = new AgentRegistry(new TaskHistoryStore(), NullLogger<AgentRegistry>.Instance);
        registry.PreloadFromDbConfig(new Agent
        {
            Name = "agent-stale", DisplayName = "agent-stale", Role = "developer", Model = "claude-sonnet-4-6",
            Provider = "claude", ContainerName = "fleet-agent-stale", MemoryLimitMb = 512, CredentialProfile = "work",
        });
        using var scope = _services.CreateScope();
        Assert.Empty(await CredentialProfileUsers.FindAsync(
            scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(), registry, "claude", "work", default));
    }

    private static (string?, string?) RegistryProfile(AgentRegistry registry)
    {
        var state = registry.GetAll().Single(a => a.AgentName == "agent1");
        return (state.CredentialProfile, state.CredentialProvider);
    }

    // ── quota, refresh outcomes and who uses a profile ───────────────────────────────────────────

    [Fact]
    public void Quota_is_kept_per_running_profile_and_never_replaces_the_default()
    {
        var registry = new AgentRegistry(new TaskHistoryStore(), NullLogger<AgentRegistry>.Instance);
        var t0 = DateTimeOffset.UtcNow;
        registry.UpdateAgent(Heartbeat("agent1", null, new ProviderQuota("codex", "ok", null, [], t0)));
        registry.UpdateAgent(Heartbeat("agent2", "work", new ProviderQuota("codex", "limited", null, [], t0.AddMinutes(1)), "codex"));

        Assert.Equal("ok", Assert.Single(registry.Quotas.Snapshot()).Status);
        Assert.Equal(
            [(null, "ok"), ("work", "limited")],
            registry.Quotas.SnapshotWithProfiles().Select(e => (e.Profile, e.Quota.Status)));
        Assert.Equal("work", registry.GetAll().Single(a => a.AgentName == "agent2").CredentialProfile);
    }

    [Fact]
    public void A_profile_outcome_is_read_on_its_own_and_never_as_part_of_the_default_before_it()
    {
        var parts = ProviderRefreshOutcomes.ParseCredentials(
            "codex:no-op: token still valid, codex/work:failed: invalid_grant, claude:refreshed and broadcast");

        Assert.Equal(
            [("codex", (string?)null, "no-op: token still valid"), ("codex", "work", "failed: invalid_grant"), ("claude", null, "refreshed and broadcast")],
            parts);
        Assert.Equal([("codex", "no-op: token still valid"), ("claude", "refreshed and broadcast")],
            ProviderRefreshOutcomes.Parse("codex:no-op: token still valid, codex/work:failed: invalid_grant, claude:refreshed and broadcast"));
    }

    [Fact]
    public async Task A_profile_is_in_use_while_a_saved_config_or_a_live_agent_names_it()
    {
        var registry = new AgentRegistry(new TaskHistoryStore(), NullLogger<AgentRegistry>.Instance);
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();

        Assert.Empty(await CredentialProfileUsers.FindAsync(db, registry, "claude", "work", default));

        // The saved config moved on, but the old container still runs on `work`.
        registry.UpdateAgent(Heartbeat("agent1", "work", null, "claude"));
        Assert.Equal(["agent1"], await CredentialProfileUsers.FindAsync(db, registry, "claude", "work", default));
        Assert.Empty(await CredentialProfileUsers.FindAsync(db, registry, "codex", "work", default));

        // The saved provider is claude, but the container still runs codex/work: the running pair counts.
        registry.UpdateAgent(Heartbeat("agent1", "work", null, "codex"));
        Assert.Equal(["agent1"], await CredentialProfileUsers.FindAsync(db, registry, "codex", "work", default));
        Assert.Empty(await CredentialProfileUsers.FindAsync(db, registry, "claude", "work", default));

        registry.UpdateAgent(Heartbeat("agent1", null, null));
        Assert.True((await Save(new AgentConfigPatch { CredentialProfile = "work" })).Saved);
        Assert.Equal(["agent1"], await CredentialProfileUsers.FindAsync(db, registry, "claude", "work", default));
    }

    // ── fixtures ─────────────────────────────────────────────────────────────────────────────────

    private Task<WriteOutcome<AgentConfigUpdated>> Save(AgentConfigPatch patch) =>
        Writers.ConfigWriter(_services.GetRequiredService<IServiceScopeFactory>(), new NoAcl())
            .UpdateAsync("agent1", patch, WriteCaller.Rest);

    private async Task<string?> Stored()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        return (await db.Agents.AsNoTracking().SingleAsync(a => a.Name == "agent1")).CredentialProfile;
    }

    private static AgentHeartbeat Heartbeat(string name, string? profile, ProviderQuota? quota, string? provider = null) =>
        new(name, "idle", DateTimeOffset.UtcNow, Quota: quota, CredentialProfile: profile,
            CredentialProvider: profile is null ? null : provider ?? "claude");

    private static void WriteClaude(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var expires = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeMilliseconds();
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            claudeAiOauth = new { accessToken = "sample-access", refreshToken = "sample-refresh", expiresAt = expires },
        }));
    }

    private static void WriteExpiredClaude(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var expired = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        File.WriteAllText(path, JsonSerializer.Serialize(new { claudeAiOauth = new { accessToken = "sample-access", expiresAt = expired } }));
    }

    private sealed class Images(Dictionary<string, IReadOnlyDictionary<string, string>> labels) : IAgentImageInspector
    {
        public Task<IReadOnlyDictionary<string, string>?> GetImageLabelsAsync(string image, CancellationToken ct) =>
            Task.FromResult(labels.TryGetValue(image, out var found) ? found : null);
    }

    private sealed class NoAcl : IAclChangeNotifier
    {
        public Task PublishAclChangedAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        _base.Delete(recursive: true);
    }
}
