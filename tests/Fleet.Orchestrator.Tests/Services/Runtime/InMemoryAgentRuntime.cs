using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Fleet.Orchestrator.Services;
using Fleet.Shared;

namespace Fleet.Orchestrator.Tests.Services.Runtime;

/// <summary>
/// Agents that are only records: no Docker, no process. For tests. They share one loopback, as agents
/// that are plain processes do: each has its own ports, and a token for every run.
/// </summary>
internal sealed class InMemoryAgentRuntime : IAgentRuntime
{
    private sealed class Entry(string id, AgentLaunch launch)
    {
        public string Id => id;
        public AgentLaunch Launch => launch;
        public string Status { get; set; } = "created";
        public DateTimeOffset? StartedAt { get; set; }
        public string? Token { get; set; }
        public List<string> Log { get; } = [];
        public List<Channel<string>> Followers { get; } = [];
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _byName = new(StringComparer.Ordinal);

    /// <summary>Nothing answers, as when the runtime is not running.</summary>
    public bool Down { get; init; }

    /// <summary>What every launch ends in from now on.</summary>
    public AgentLaunchFault? LaunchFault { get; set; }

    /// <summary>What an inspection answers in place of what is there, or does before it answers.</summary>
    public Func<AgentInstance, AgentInstance> Reports { get; set; } = instance => instance;

    /// <summary>Publishes the tokens: before the instance that got one runs, and once one is taken back.</summary>
    public Func<Task> TokensChanged { get; set; } = () => Task.CompletedTask;

    /// <summary>What the named instance would send.</summary>
    public string? TokenOf(string name) { lock (_gate) return Find(name)?.Token; }

    private Entry? Find(string nameOrId) =>
        Down ? null : _byName.GetValueOrDefault(nameOrId) ?? _byName.Values.FirstOrDefault(e => e.Id == nameOrId);

    private Task<bool> Act(string nameOrId, Action<Entry> action)
    {
        lock (_gate)
        {
            if (Find(nameOrId) is not { } entry) return Task.FromResult(false);
            action(entry);
            return Task.FromResult(true);
        }
    }

    private async Task<bool> RunAsync(string nameOrId, bool again)
    {
        if (!await Act(nameOrId, e => { if (again || e.Status != "running") (e.Status, e.Token) = ("created", SecretPlaceholders.Create()); }))
            return false;
        await TokensChanged();
        return await Act(nameOrId, e => { if (e.Status != "running") (e.Status, e.StartedAt) = ("running", DateTimeOffset.UtcNow); });
    }

    public Task<AgentInstance?> InspectAsync(string nameOrId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Find(nameOrId) is not { } entry) return Task.FromResult<AgentInstance?>(null);
            var spec = entry.Launch.Spec;
            return Task.FromResult<AgentInstance?>(Reports(new AgentInstance(
                entry.Id, entry.Launch.Name, entry.Status, entry.Status == "running", entry.StartedAt, spec.Env,
                spec.Binds.Select(b => b.Split(':')).Select(b => new AgentMount("bind", b[0], b[1], b.Length == 3)).ToArray(),
                new Dictionary<string, string?>(), spec)));
        }
    }

    public async Task<string?> GetStatusAsync(string nameOrId, CancellationToken ct = default) =>
        (await InspectAsync(nameOrId, ct))?.Status;

    public async Task<DateTimeOffset?> GetStartedAtAsync(string nameOrId) => (await InspectAsync(nameOrId))?.StartedAt;

    public async Task<AgentLaunchResult> ProvisionAsync(AgentLaunch launch, CancellationToken ct = default)
    {
        Entry entry;
        lock (_gate)
        {
            if (Down || _byName.ContainsKey(launch.Name) || LaunchFault == AgentLaunchFault.NotCreated)
                return new AgentLaunchResult(null, AgentLaunchFault.NotCreated);

            entry = new Entry(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), launch);
            if (LaunchFault != AgentLaunchFault.SecretNetworkUnavailable) _byName[launch.Name] = entry;
        }
        if (LaunchFault is null) await RunAsync(entry.Id, again: false);
        return new AgentLaunchResult(entry.Id, LaunchFault);
    }

    public Task<bool> StartAsync(string nameOrId) => RunAsync(nameOrId, again: false);

    public async Task<bool> StopAsync(string nameOrId)
    {
        var found = await Act(nameOrId, e => (e.Status, e.Token) = ("exited", null));
        await TokensChanged();
        return found;
    }

    public Task<bool> RestartAsync(string nameOrId) => RunAsync(nameOrId, again: true);

    public async Task<bool> RemoveAsync(string nameOrId, CancellationToken ct = default)
    {
        await Act(nameOrId, e => _byName.Remove(e.Launch.Name));
        await TokensChanged();
        return !Down;
    }

    public void Say(string name, string line) => Act(name, e =>
    {
        e.Log.Add(line);
        foreach (var follower in e.Followers) follower.Writer.TryWrite(line);
    });

    public Task<string?> ReadLogsAsync(string nameOrId, int tail)
    {
        lock (_gate) return Task.FromResult(Find(nameOrId) is { } e ? string.Join('\n', e.Log.TakeLast(tail)) : null);
    }

    public async IAsyncEnumerable<string> FollowLogsAsync(
        string nameOrId, int tail, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var lines = Channel.CreateUnbounded<string>();
        if (!await Act(nameOrId, e =>
            {
                foreach (var line in e.Log.TakeLast(tail)) lines.Writer.TryWrite(line);
                e.Followers.Add(lines);
            }))
            yield break;

        using var stopped = ct.Register(() => lines.Writer.TryComplete());
        await foreach (var line in lines.Reader.ReadAllAsync(CancellationToken.None)) yield return line;
    }

    public Task<IReadOnlySet<string>?> ListRunningAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlySet<string>?>(
                Down ? null : _byName.Values.Where(e => e.Status == "running").Select(e => e.Launch.Name).ToHashSet());
    }

    /// <summary>It has no networks, so there is never one missing.</summary>
    public Task<bool> EnsureNetworkAsync(string name, CancellationToken ct = default) => Task.FromResult(!Down);

    public string GetControlBaseUrl(string name, int hostPort) => $"http://127.0.0.1:{hostPort}";

    public int GetJournalFilesPort(int hostPort) => hostPort + 1000;

    public IReadOnlyDictionary<string, string>? AuthTokenHashes
    {
        get
        {
            lock (_gate)
                return _byName.Values.Where(e => e.Token is not null)
                    .ToDictionary(e => e.Launch.Name, e => SecretPlaceholders.Hash(e.Token!), StringComparer.Ordinal);
        }
    }
}

public sealed class InMemoryAgentRuntimeTests : AgentRuntimeContractTests
{
    private readonly InMemoryAgentRuntime _runtime = new();

    protected override IAgentRuntime Runtime => _runtime;
    protected override IAgentRuntime Down { get; } = new InMemoryAgentRuntime { Down = true };

    protected override Task SayAsync(string name, string line)
    {
        _runtime.Say(name, line);
        return Task.CompletedTask;
    }

    [Fact]
    public void An_agent_is_reached_on_its_own_loopback_ports()
    {
        Assert.Equal("http://127.0.0.1:18081", _runtime.GetControlBaseUrl("fleet-agent1", 18081));
        Assert.NotEqual(_runtime.GetJournalFilesPort(18081), _runtime.GetJournalFilesPort(18082));
    }
}
