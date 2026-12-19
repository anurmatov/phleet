using System.Net;
using System.Text;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Shared;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Models;
using Fleet.Temporal.Workflows.Fleet;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;
using Temporalio.Client;
using Temporalio.Common;
using Temporalio.Testing;
using Temporalio.Worker;
using Temporalio.Workflows;

namespace Fleet.Temporal.Tests;

/// <summary>#817: named credential profiles are refreshed beside the default, and no token enters history.</summary>
public sealed class CredentialProfileRefreshTests : IDisposable
{
    private const string AccessSentinel = "sentinel-access-817";
    private const string RefreshSentinel = "sentinel-refresh-817";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("credential-profiles-");

    [Fact]
    public async Task Only_valid_regular_profile_files_are_listed()
    {
        var activity = Refresh(out _);
        var claude = Directory.CreateDirectory(Path.Combine(_dir.FullName, "profiles", "claude"));
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "work.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "team-a.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "work.json.backup.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "Default.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "default.json"), "{}");
        File.CreateSymbolicLink(Path.Combine(claude.FullName, "linked.json"), Path.Combine(claude.FullName, "work.json"));

        Assert.Equal(["team-a", "work"], await activity.ListCredentialProfilesAsync("claude"));
        Assert.Empty(await activity.ListCredentialProfilesAsync("codex"));
    }

    [Fact]
    public async Task A_profile_refresh_replaces_its_file_and_backup_privately_and_never_writes_through_a_link()
    {
        if (!OperatingSystem.IsLinux()) return;
        var refresh = Refresh(out _);
        var profile = Path.Combine(_dir.FullName, "profiles", "claude", "work.json");
        WriteClaudeCredential(profile);
        File.SetUnixFileMode(profile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var before = Inode(profile);

        var result = await refresh.RefreshForAsync("claude", "work", forceRefresh: true, CancellationToken.None);

        Assert.True(result.Refreshed);
        Assert.Contains(AccessSentinel, await File.ReadAllTextAsync(profile));
        Assert.NotEqual(before, Inode(profile)); // replaced, not rewritten in place
        foreach (var path in new[] { profile, profile + ".backup.json" })
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(["work.json", "work.json.backup.json"],
            Directory.GetFiles(Path.GetDirectoryName(profile)!).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // A backup that is a link is refused; its target is untouched.
        var target = Path.Combine(_dir.FullName, "elsewhere.json");
        await File.WriteAllTextAsync(target, "untouched");
        File.Delete(profile + ".backup.json");
        File.CreateSymbolicLink(profile + ".backup.json", target);
        await Assert.ThrowsAnyAsync<Exception>(() => refresh.RefreshForAsync("claude", "work", forceRefresh: true, CancellationToken.None));
        Assert.Equal("untouched", await File.ReadAllTextAsync(target));
    }

    private static long Inode(string path)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("stat", ["-c", "%i", path]) { RedirectStandardOutput = true };
        using var stat = System.Diagnostics.Process.Start(psi)!;
        var text = stat.StandardOutput.ReadToEnd();
        stat.WaitForExit();
        return long.Parse(text.Trim());
    }

    [Fact]
    public async Task A_run_refreshes_default_and_profiles_publishes_each_to_its_exchange_and_keeps_tokens_out_of_history()
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        WriteClaudeCredential(Path.Combine(_dir.FullName, "default.json"));
        WriteClaudeCredential(Path.Combine(_dir.FullName, "profiles", "claude", "work.json"));
        var refresh = Refresh(out _);
        var (broadcast, published) = Broadcast();
        var combined = new RefreshAndBroadcastTokenActivity(refresh, broadcast,
            NullLogger<RefreshAndBroadcastTokenActivity>.Instance);

        var taskQueue = $"tq-{Guid.NewGuid():N}";
        var workflowId = $"wf-{Guid.NewGuid():N}";
        using var worker = new TemporalWorker(env.Client, new TemporalWorkerOptions(taskQueue)
            .AddWorkflow<AuthTokenRefreshWorkflow>()
            .AddAllActivities(refresh)
            .AddAllActivities(broadcast)
            .AddAllActivities(combined));
        string result = "";
        var input = new AuthTokenRefreshWorkflowInput(["claude"], ForceRefresh: true);
        await worker.ExecuteAsync(async () =>
        {
            result = await env.Client.ExecuteWorkflowAsync(
                (AuthTokenRefreshWorkflow wf) => wf.RunAsync(input), new(workflowId, taskQueue));
        });

        Assert.Equal("claude:refreshed and broadcast, claude/work:refreshed and broadcast", result);
        Assert.Collection(published,
            p =>
            {
                Assert.Equal(("fleet.relay", ""), (p.Exchange, p.RoutingKey));
                Assert.Null(p.Payload.Profile);
            },
            p =>
            {
                Assert.Equal(("fleet.relay.profiles", "claude.work"), (p.Exchange, p.RoutingKey));
                Assert.Equal("work", p.Payload.Profile);
                Assert.Equal(AccessSentinel, p.Payload.AccessToken);
                Assert.Equal(1L, p.Payload.Generation);
            });

        var history = await env.Client.GetWorkflowHandle(workflowId).FetchHistoryAsync();
        Assert.False(HistoryContains(history, AccessSentinel));
        Assert.False(HistoryContains(history, RefreshSentinel));
    }

    [Fact]
    public async Task A_pre_patch_history_carried_tokens_and_still_replays_against_the_current_workflow()
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        WriteClaudeCredential(Path.Combine(_dir.FullName, "default.json"));
        var refresh = Refresh(out _);
        var (broadcast, _) = Broadcast();

        var taskQueue = $"tq-{Guid.NewGuid():N}";
        var workflowId = $"wf-{Guid.NewGuid():N}";
        using var worker = new TemporalWorker(env.Client, new TemporalWorkerOptions(taskQueue)
            .AddWorkflow<LegacyAuthTokenRefreshWorkflowDouble>()
            .AddAllActivities(refresh)
            .AddAllActivities(broadcast));
        var input = new AuthTokenRefreshWorkflowInput(["claude"], ForceRefresh: true);
        await worker.ExecuteAsync(async () =>
        {
            await env.Client.ExecuteWorkflowAsync(
                (LegacyAuthTokenRefreshWorkflowDouble wf) => wf.RunAsync(input), new(workflowId, taskQueue));
        });
        var history = await env.Client.GetWorkflowHandle(workflowId).FetchHistoryAsync();

        // The positive control for the scan above: the legacy path really did record the token.
        Assert.True(HistoryContains(history, AccessSentinel));
        await new WorkflowReplayer(new WorkflowReplayerOptions().AddWorkflow<AuthTokenRefreshWorkflow>())
            .ReplayWorkflowAsync(history);
    }

    // ── fixtures ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Every event as raw protobuf bytes: payload data is stored there undecoded.</summary>
    private static bool HistoryContains(WorkflowHistory history, string value)
    {
        var needle = Encoding.UTF8.GetBytes(value);
        return history.Events.Any(e => e.ToByteArray().AsSpan().IndexOf(needle) >= 0);
    }

    private RefreshAuthTokenActivity Refresh(out IHttpClientFactory factory)
    {
        factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new RefreshResponse()));
        return new RefreshAuthTokenActivity(factory, Options.Create(new AuthTokenRefreshOptions()),
            NullLogger<RefreshAuthTokenActivity>.Instance)
        {
            ClaudeCredentialsPath = Path.Combine(_dir.FullName, "default.json"),
            ProfilesDirectory = Path.Combine(_dir.FullName, "profiles"),
            StateDirectory = Path.Combine(_dir.FullName, "state"),
        };
    }

    private static (BroadcastTokenUpdateActivity Activity, List<(string Exchange, string RoutingKey, TokenUpdatePayload Payload)> Published) Broadcast()
    {
        var published = new List<(string, string, TokenUpdatePayload)>();
        var channel = Substitute.For<IChannel>();
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var message = JsonSerializer.Deserialize<RelayMessage>(call.ArgAt<ReadOnlyMemory<byte>>(4).Span)!;
                published.Add((call.ArgAt<string>(0), call.ArgAt<string>(1), JsonSerializer.Deserialize<TokenUpdatePayload>(message.Text)!));
                return ValueTask.CompletedTask;
            });
        var connection = Substitute.For<IConnection>();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>()).Returns(channel);
        var factory = Substitute.For<IConnectionFactory>();
        factory.CreateConnectionAsync(Arg.Any<CancellationToken>()).Returns(connection);
        return (new BroadcastTokenUpdateActivity(factory, NullLogger<BroadcastTokenUpdateActivity>.Instance), published);
    }

    private static void WriteClaudeCredential(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var expiry = DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeMilliseconds();
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            claudeAiOauth = new { accessToken = "old", refreshToken = "old-refresh", expiresAt = expiry },
        }));
    }

    private sealed class RefreshResponse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"access_token":"{{AccessSentinel}}","refresh_token":"{{RefreshSentinel}}","expires_in":3600}"""),
            });
    }

    public void Dispose() => _dir.Delete(recursive: true);
}

/// <summary>
/// The pre-#817 workflow, verbatim in the commands it issues: refresh activity, then the versioned
/// broadcast with the token passed through history. A copy, not a reuse, so it stays legacy.
/// </summary>
[Workflow("AuthTokenRefreshWorkflow")]
public sealed class LegacyAuthTokenRefreshWorkflowDouble
{
    private static readonly ActivityOptions RefreshOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromMinutes(2),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    private static readonly ActivityOptions BroadcastOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromMinutes(2),
        HeartbeatTimeout = TimeSpan.FromSeconds(60),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    [WorkflowRun]
    public async Task<string> RunAsync(AuthTokenRefreshWorkflowInput? input = null)
    {
        Workflow.Logger.LogInformation("legacy double");
        var results = new List<string>();
        var force = input?.ForceRefresh ?? false;
        foreach (var provider in input?.Providers ?? ["claude"])
        {
            var token = await Workflow.ExecuteActivityAsync(
                (RefreshAuthTokenActivity a) => a.CheckAndRefreshAsync(provider, force), RefreshOptions);
            if (token.Refreshed)
                await Workflow.ExecuteActivityAsync(
                    (BroadcastTokenUpdateActivity a) => a.BroadcastVersionedAsync(token), BroadcastOptions);
            results.Add($"{provider}:refreshed and broadcast");
        }
        return string.Join(", ", results);
    }
}
