using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Fleet.Agent.Services.Credentials;
using Fleet.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;

namespace Fleet.Agent.Tests;

/// <summary>#817: a named credential profile receives and applies only its own tokens.</summary>
public sealed class CredentialProfileTokenTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("credential-profile-");

    // ── which tokens are applied ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_profile_agent_applies_its_own_profile_and_drops_the_default_and_other_profiles()
    {
        var (receiver, path, executor) = Receiver("work");

        await receiver.ApplyAsync(Token("default-token", 7, profile: null));
        await receiver.ApplyAsync(Token("team-token", 8, profile: "team-a"));
        Assert.False(File.Exists(path));

        await receiver.ApplyAsync(Token("work-token", 1, profile: "work"));
        Assert.Equal("work-token", AccessToken(path));
        await executor.Received(1).TryStopProcessAsync();
    }

    [Fact]
    public async Task A_default_agent_drops_named_profile_tokens()
    {
        var (receiver, path, _) = Receiver(profile: null);

        await receiver.ApplyAsync(Token("work-token", 1, profile: "work"));
        Assert.False(File.Exists(path));

        await receiver.ApplyAsync(Token("default-token", 1, profile: null));
        Assert.Equal("default-token", AccessToken(path));
    }

    [Fact]
    public async Task Generations_are_counted_per_profile_so_a_switch_either_way_is_accepted()
    {
        var path = Path.Combine(_dir.FullName, "credentials.json");

        await Receiver(null, path).Updater.ApplyAsync(Token("default-50", 50, profile: null));
        // Switched to `work`, whose own sequence starts at 1.
        await Receiver("work", path).Updater.ApplyAsync(Token("work-1", 1, profile: "work"));
        Assert.Equal("work-1", AccessToken(path));

        // Switched back: the default's marker still says 50, so an older default token is fenced
        // (a same-generation redelivery is re-applied by design, to finish an interrupted write).
        var back = Receiver(null, path).Updater;
        await back.ApplyAsync(Token("default-49", 49, profile: null));
        Assert.Equal("work-1", AccessToken(path));
        await back.ApplyAsync(Token("default-51", 51, profile: null));
        Assert.Equal("default-51", AccessToken(path));

        Assert.True(File.Exists(path + ".generation"));
        Assert.True(File.Exists(path + ".work.generation"));
    }

    // ── where tokens arrive ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_profile_agent_takes_its_tokens_on_an_exclusive_connection_queue_and_leaves_fleet_relay()
    {
        var consume = await StartRelayAsync("work");

        // The durable agent queue is unbound from the default fanout and never bound to profiles.
        await consume.Received(1).QueueUnbindAsync(
            "fleet.agent.agent1", "fleet.relay", "", Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>());
        await consume.DidNotReceive().QueueBindAsync(
            "fleet.agent.agent1", "fleet.relay", Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await consume.DidNotReceive().QueueBindAsync(
            "fleet.agent.agent1", "fleet.relay.profiles", Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // Its tokens come on a server-named, exclusive, auto-delete queue under its own key.
        await consume.Received(1).ExchangeDeclareAsync(
            "fleet.relay.profiles", "direct", Arg.Is(true), Arg.Is(false), Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await consume.Received(1).QueueDeclareAsync(
            "", Arg.Is(false), Arg.Is(true), Arg.Is(true), Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await consume.Received(1).QueueBindAsync(
            "amq.gen-profile", "fleet.relay.profiles", "codex.work", Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await consume.Received(1).BasicConsumeAsync(
            "amq.gen-profile", true, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<IDictionary<string, object?>>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_default_agent_never_touches_the_profile_exchange()
    {
        var consume = await StartRelayAsync(profile: null);

        await consume.Received(1).QueueBindAsync(
            "fleet.agent.agent1", "fleet.relay", "", Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await consume.DidNotReceive().ExchangeDeclareAsync(
            "fleet.relay.profiles", Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await consume.DidNotReceive().QueueDeclareAsync(
            "", Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<IDictionary<string, object?>>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    // ── fixtures ─────────────────────────────────────────────────────────────────────────────────

    private (ProviderTokenUpdater Updater, string Path, IAgentExecutor Executor) Receiver(string? profile, string? path = null)
    {
        var executor = Substitute.For<IAgentExecutor>();
        executor.TryStopProcessAsync().Returns(true);
        path ??= Path.Combine(_dir.FullName, "credentials.json");
        var options = new AgentOptions
        {
            Name = "agent1", Role = "developer", Provider = "claude", WorkDir = _dir.FullName, CredentialProfile = profile,
        };
        return (new ProviderTokenUpdater(options, executor, NullLogger.Instance) { ClaudeCredentialsPath = path }, path, executor);
    }

    private static string Token(string accessToken, long generation, string? profile) => JsonSerializer.Serialize(
        new TokenUpdatePayload("claude", accessToken, "sample-refresh", 2_000_000_000_000, null, null, null, null, null,
            generation, profile));

    private static string AccessToken(string path) =>
        JsonNode.Parse(File.ReadAllText(path))!["claudeAiOauth"]!["accessToken"]!.GetValue<string>();

    private static async Task<IChannel> StartRelayAsync(string? profile)
    {
        var connection = Substitute.For<IConnection>();
        var publish = Substitute.For<IChannel>();
        var consume = Substitute.For<IChannel>();
        var unbind = Substitute.For<IChannel>();
        connection.CreateChannelAsync(default, default).ReturnsForAnyArgs(publish, consume, unbind);
        consume.QueueDeclareAsync(Arg.Is(""), Arg.Is(false), Arg.Is(true), Arg.Is(true), Arg.Any<IDictionary<string, object?>>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new QueueDeclareOk("amq.gen-profile", 0, 0));
        consume.BasicConsumeAsync(default!, default, default!, default, default, default, default!, default)
            .ReturnsForAnyArgs("tag");
        // The unbind runs on its own short-lived channel; record it on the consume substitute's terms.
        unbind.QueueUnbindAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(call => consume.QueueUnbindAsync(call.ArgAt<string>(0), call.ArgAt<string>(1),
                call.ArgAt<string>(2), call.ArgAt<IDictionary<string, object?>>(3), call.ArgAt<CancellationToken>(4)));

        var relay = new GroupRelayService(
            Options.Create(new AgentOptions
            {
                Name = "fleet-agent1", ShortName = "agent1", Role = "test", WorkDir = "/tmp", Provider = "codex",
                CredentialProfile = profile,
            }),
            Options.Create(new RabbitMqOptions { Host = "broker" }),
            NullLogger<GroupRelayService>.Instance)
        {
            Connect = (_, _) => Task.FromResult(connection),
            RetryDelay = _ => TimeSpan.Zero,
        };
        await relay.InitializeAsync(CancellationToken.None).WaitAsync(Wait);
        using var cts = new CancellationTokenSource(Wait);
        while (relay.State != GroupRelayService.States.Connected)
            await Task.Delay(10, cts.Token);
        await relay.DisposeAsync();
        return consume;
    }

    public void Dispose() => _dir.Delete(recursive: true);
}
