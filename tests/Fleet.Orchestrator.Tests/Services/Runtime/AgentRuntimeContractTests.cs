using Fleet.Orchestrator.Services;

namespace Fleet.Orchestrator.Tests.Services.Runtime;

/// <summary>
/// What every <see cref="IAgentRuntime"/> must do, whatever runs the agents. A runtime joins by
/// deriving from this class: <see cref="InMemoryAgentRuntimeTests"/> holds the fake the pipeline tests
/// rely on to the same rules as <see cref="DockerAgentRuntimeTests"/>.
/// </summary>
public abstract class AgentRuntimeContractTests
{
    private const string Name = "fleet-agent1";

    /// <summary>The runtime under test, with nothing running.</summary>
    protected abstract IAgentRuntime Runtime { get; }

    /// <summary>The same kind of runtime, not answering.</summary>
    protected abstract IAgentRuntime Down { get; }

    /// <summary>Makes the running agent write one line to its log.</summary>
    protected abstract Task SayAsync(string name, string line);

    protected virtual AgentLaunch Launch(string name) => new(
        name,
        new ContainerSpec(
            "example/agent:1", 512L << 20,
            ["EXAMPLE_KEY=one=two", "EXAMPLE_EMPTY="],
            [$"/srv/fleet/workspaces/{name}:/workspace", $"/srv/fleet/workspaces/{name}/.generated/appsettings.json:/app/appsettings.json:ro"],
            ["fleet-net", "extra-net"])
        {
            ExtraHosts = ["api.example.test:192.0.2.2"],
        },
        HostPort: 18081);

    private async Task<AgentInstance> ProvisionAsync(string name = Name)
    {
        var launch = Launch(name);
        foreach (var network in launch.Spec.Networks)
            Assert.True(await Runtime.EnsureNetworkAsync(network));
        var launched = await Runtime.ProvisionAsync(launch);
        Assert.Null(launched.Fault);
        var instance = await Runtime.InspectAsync(name);
        Assert.Equal(launched.Id, instance!.Id);
        return instance;
    }

    [Fact]
    public async Task A_provisioned_instance_runs_with_what_it_was_given()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);

        var instance = await ProvisionAsync();

        // The chat and start checks refuse any other shape.
        Assert.Matches("^[0-9a-f]{64}$", instance.Id!);
        Assert.Equal((Name, "running", true), (instance.Name, instance.Status, instance.Running));
        Assert.Empty(instance.Labels!);
        Assert.InRange(instance.StartedAt!.Value, before, DateTimeOffset.UtcNow.AddSeconds(5));

        var launch = Launch(Name);
        Assert.Subset(instance.Env!.ToHashSet(), launch.Spec.Env.ToHashSet<string?>());
        foreach (var bind in launch.Spec.Binds.Select(b => b.Split(':')))
            Assert.Contains(new AgentMount("bind", bind[0], bind[1], ReadOnly: bind.Length == 3), instance.Mounts!);

        Assert.Equal(instance.Status, await Runtime.GetStatusAsync(Name));
        Assert.Equal(instance.StartedAt, await Runtime.GetStartedAtAsync(Name));
    }

    [Fact]
    public async Task An_instance_is_found_by_name_and_by_id_and_nothing_else_is()
    {
        var instance = await ProvisionAsync();

        var byId = (await Runtime.InspectAsync(instance.Id!))!;
        Assert.Equal((instance.Id, Name), (byId.Id, byId.Name));
        Assert.Equal("running", await Runtime.GetStatusAsync(instance.Id!));

        const string other = "fleet-agent2";
        Assert.Null(await Runtime.InspectAsync(other));
        Assert.Null(await Runtime.GetStatusAsync(other));
        Assert.Null(await Runtime.GetStartedAtAsync(other));
        Assert.Null(await Runtime.ReadLogsAsync(other, 10));
        Assert.False(await Runtime.StartAsync(other));
        Assert.False(await Runtime.StopAsync(other));
        Assert.False(await Runtime.RestartAsync(other));
    }

    [Fact]
    public async Task The_applied_spec_differs_from_a_wanted_one_only_where_they_differ()
    {
        var applied = (await ProvisionAsync()).Spec!;
        var wanted = Launch(Name).Spec;

        Assert.Empty(ContainerSpecDiff.ComputeDiff(wanted, applied));
        Assert.Equal(wanted.ExtraHosts, applied.ExtraHosts);
        Assert.Equal(
            [
                $"image: desired 'example/agent:2' vs actual '{wanted.Image}'",
                "network missing: 'new-net'",
                "mount missing (container path): '/new'",
            ],
            ContainerSpecDiff.ComputeDiff(
                wanted with
                {
                    Image = "example/agent:2",
                    Binds = [.. wanted.Binds, "/srv/new:/new"],
                    Networks = [.. wanted.Networks, "new-net"],
                },
                applied));
    }

    [Fact]
    public async Task A_taken_name_is_refused_and_its_holder_is_left_as_it_was()
    {
        var holder = await ProvisionAsync();

        var second = await Runtime.ProvisionAsync(Launch(Name));

        Assert.Equal(new AgentLaunchResult(null, AgentLaunchFault.NotCreated), second);
        var now = await Runtime.InspectAsync(Name);
        Assert.Equal((holder.Id, true, holder.StartedAt), (now!.Id, now.Running, now.StartedAt));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopped_instance_is_kept_and_the_same_one_starts_again(bool byId)
    {
        var instance = await ProvisionAsync();
        var target = byId ? instance.Id! : Name;

        Assert.True(await Runtime.StopAsync(target));
        Assert.True(await Runtime.StopAsync(target));

        var stopped = (await Runtime.InspectAsync(Name))!;
        Assert.Equal((instance.Id, "exited", false), (stopped.Id, stopped.Status, stopped.Running));
        Assert.Empty(ContainerSpecDiff.ComputeDiff(Launch(Name).Spec, stopped.Spec!));

        Assert.True(await Runtime.StartAsync(target));
        Assert.True(await Runtime.StartAsync(target));

        var started = (await Runtime.InspectAsync(Name))!;
        Assert.Equal((instance.Id, true), (started.Id, started.Running));
        Assert.True(started.StartedAt > instance.StartedAt);
    }

    [Fact]
    public async Task A_restart_runs_the_same_instance_anew()
    {
        var instance = await ProvisionAsync();

        Assert.True(await Runtime.RestartAsync(instance.Id!));

        var restarted = (await Runtime.InspectAsync(Name))!;
        Assert.Equal((instance.Id, true), (restarted.Id, restarted.Running));
        Assert.True(restarted.StartedAt > instance.StartedAt);
    }

    /// <summary>Why a start or stop that was decided on one instance is sent to its id and not to its name.</summary>
    [Fact]
    public async Task The_id_of_a_removed_instance_never_reaches_the_one_that_took_its_name()
    {
        var old = await ProvisionAsync();
        Assert.True(await Runtime.RemoveAsync(Name));
        var current = await ProvisionAsync();

        Assert.NotEqual(old.Id, current.Id);
        Assert.Null(await Runtime.InspectAsync(old.Id!));
        Assert.False(await Runtime.StopAsync(old.Id!));
        Assert.False(await Runtime.RestartAsync(old.Id!));
        Assert.False(await Runtime.StartAsync(old.Id!));
        Assert.True(await Runtime.RemoveAsync(old.Id!));

        var now = (await Runtime.InspectAsync(Name))!;
        Assert.Equal((current.Id, true, current.StartedAt), (now.Id, now.Running, now.StartedAt));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removed_instance_is_gone_and_removing_it_again_is_a_success(bool running)
    {
        await ProvisionAsync();
        if (!running) Assert.True(await Runtime.StopAsync(Name));

        Assert.True(await Runtime.RemoveAsync(Name));

        Assert.Null(await Runtime.InspectAsync(Name));
        Assert.DoesNotContain(Name, (await Runtime.ListRunningAsync())!);
        Assert.True(await Runtime.RemoveAsync(Name));
    }

    [Fact]
    public async Task Only_running_instances_are_listed()
    {
        await ProvisionAsync();
        await ProvisionAsync("fleet-agent2");
        Assert.True(await Runtime.StopAsync("fleet-agent2"));

        var running = (await Runtime.ListRunningAsync())!;

        Assert.Contains(Name, running);
        Assert.DoesNotContain("fleet-agent2", running);
    }

    [Fact]
    public async Task Logs_are_the_last_lines_in_order()
    {
        var instance = await ProvisionAsync();
        foreach (var line in new[] { "one", "two", "three" }) await SayAsync(Name, line);

        var lines = (await Runtime.ReadLogsAsync(instance.Id!, 2))!.Split('\n');

        // A runtime may put its own time in front of a line.
        Assert.Collection(lines, l => Assert.EndsWith("two", l), l => Assert.EndsWith("three", l));
    }

    [Fact]
    public async Task Following_the_log_gives_the_last_lines_then_each_new_one_until_cancelled()
    {
        await ProvisionAsync();
        foreach (var line in new[] { "one", "two" }) await SayAsync(Name, line);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await using var lines = Runtime.FollowLogsAsync(Name, 1, stop.Token).GetAsyncEnumerator(CancellationToken.None);
        Assert.True(await lines.MoveNextAsync());
        Assert.EndsWith("two", lines.Current);

        await SayAsync(Name, "three");
        Assert.True(await lines.MoveNextAsync());
        Assert.EndsWith("three", lines.Current);

        stop.CancelAfter(TimeSpan.Zero);
        Assert.False(await lines.MoveNextAsync());
    }

    [Fact]
    public async Task A_network_that_exists_is_as_good_as_a_new_one()
    {
        Assert.True(await Runtime.EnsureNetworkAsync("fleet-net"));
        Assert.True(await Runtime.EnsureNetworkAsync("fleet-net"));
    }

    /// <summary>
    /// What <c>fleet-secrets</c> tells agents apart by. A runtime that gives each its own address there
    /// has no tokens at all, and then none of this applies to it.
    /// </summary>
    [Fact]
    public async Task Each_run_has_a_token_of_its_own_and_only_while_it_lasts()
    {
        await ProvisionAsync();
        await ProvisionAsync("fleet-agent2");
        if (Runtime.AuthTokenHashes is not { } first) return;

        Assert.Equal([Name, "fleet-agent2"], first.Keys.Order(StringComparer.Ordinal));
        Assert.All(first.Values, hash => Assert.Matches("^[0-9a-f]{64}$", hash));
        Assert.NotEqual(first[Name], first["fleet-agent2"]);

        Assert.True(await Runtime.StopAsync(Name));
        Assert.Equal(["fleet-agent2"], Runtime.AuthTokenHashes!.Keys);
        Assert.True(await Runtime.StartAsync(Name));
        var second = Runtime.AuthTokenHashes![Name];
        Assert.NotEqual(first[Name], second);
        Assert.True(await Runtime.RestartAsync(Name));
        Assert.DoesNotContain(Runtime.AuthTokenHashes![Name], new[] { first[Name], second });

        Assert.True(await Runtime.RemoveAsync(Name));
        Assert.Equal(first["fleet-agent2"], Assert.Single(Runtime.AuthTokenHashes!).Value);
    }

    [Fact]
    public async Task A_runtime_that_does_not_answer_says_no_and_never_throws()
    {
        Assert.Null(await Down.InspectAsync(Name));
        Assert.Null(await Down.GetStatusAsync(Name));
        Assert.Null(await Down.GetStartedAtAsync(Name));
        // Null, not an empty list: a bulk reprovision must not read "nothing runs" into it.
        Assert.Null(await Down.ListRunningAsync());
        Assert.Null(await Down.ReadLogsAsync(Name, 10));
        Assert.Equal(new AgentLaunchResult(null, AgentLaunchFault.NotCreated), await Down.ProvisionAsync(Launch(Name)));
        Assert.False(await Down.StartAsync(Name));
        Assert.False(await Down.StopAsync(Name));
        Assert.False(await Down.RestartAsync(Name));
        Assert.False(await Down.RemoveAsync(Name));
        Assert.False(await Down.EnsureNetworkAsync("fleet-net"));
        await foreach (var line in Down.FollowLogsAsync(Name, 10)) Assert.Fail(line);
    }
}
