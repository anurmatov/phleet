using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Exceptions;
using Temporalio.Testing;
using Temporalio.Worker;

namespace Fleet.Temporal.Tests.Activities;

public sealed class GitHubPrActivityTests
{
    private sealed class MockHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            return responder(request);
        }
    }

    private static (GitHubPrActivity Activity, MockHandler Handler) Build(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new MockHandler(responder);
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(GitHubPrActivity.HttpClientName).Returns(client);
        return (new GitHubPrActivity(factory, NullLogger<GitHubPrActivity>.Instance), handler);
    }

    private static HttpResponseMessage JsonResp(object payload, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    [Fact]
    public async Task CheckPrStatusAsync_GreenChecks_ReturnsMergedFalseAndCiSuccess()
    {
        var sha = "abcdef0123456789abcdef0123456789abcdef01";
        var (act, _) = Build(req => req.RequestUri!.PathAndQuery switch
        {
            "/repos/org/repo/pulls/42" => JsonResp(new
            {
                state = "open",
                merged = false,
                draft = false,
                html_url = "https://github.com/org/repo/pull/42",
                head = new { sha, @ref = "feat/x" },
                @base = new { @ref = "main" },
            }),
            var p when p.Contains("/check-runs") => JsonResp(new
            {
                check_runs = new[]
                {
                    new { name = "build", status = "completed", conclusion = "success" },
                    new { name = "test", status = "completed", conclusion = "success" },
                },
            }),
            var p when p.EndsWith("/status") => JsonResp(new { statuses = Array.Empty<object>() }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var snap = await act.CheckPrStatusAsync(new GitHubPrRef("org/repo", 42));

        Assert.Equal("OPEN", snap.State);
        Assert.False(snap.Merged);
        Assert.Equal(sha, snap.HeadSha);
        Assert.Equal("success", snap.CiState);
        Assert.Equal(2, snap.CheckCount);
        Assert.Empty(snap.FailingChecks);
    }

    [Fact]
    public async Task CheckPrStatusAsync_FailingCheckRun_ReportsFailureAndCheckName()
    {
        var sha = "1111111111111111111111111111111111111111";
        var (act, _) = Build(req => req.RequestUri!.PathAndQuery switch
        {
            "/repos/org/repo/pulls/7" => JsonResp(new
            {
                state = "open",
                merged = false,
                draft = false,
                html_url = "https://github.com/org/repo/pull/7",
                head = new { sha, @ref = "fix/y" },
                @base = new { @ref = "main" },
            }),
            var p when p.Contains("/check-runs") => JsonResp(new
            {
                check_runs = new[]
                {
                    new { name = "unit-tests", status = "completed", conclusion = (string?)"failure" },
                    new { name = "lint", status = "in_progress", conclusion = (string?)null },
                },
            }),
            var p when p.EndsWith("/status") => JsonResp(new { statuses = Array.Empty<object>() }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var snap = await act.CheckPrStatusAsync(new GitHubPrRef("org/repo", 7));

        Assert.Equal("failure", snap.CiState);
        Assert.Equal(["unit-tests"], snap.FailingChecks);
    }

    [Fact]
    public async Task MergePrAsync_HeadMoved409_ReturnsHeadChangedWithoutThrowing()
    {
        var (act, handler) = Build(req =>
            JsonResp(new { message = "Head branch was modified." }, HttpStatusCode.Conflict));

        var result = await act.MergePrAsync(new GitHubMergePrInput("org/repo", 9, "deadbeef"));

        Assert.False(result.Merged);
        Assert.Equal("head_changed", result.Outcome);
        Assert.Single(handler.Calls);
        Assert.Contains("\"sha\":\"deadbeef\"", handler.Calls[0].Body);
    }

    [Fact]
    public async Task MergePrAsync_Success_VerifiesMergedViaReadback()
    {
        var sha = "2222222222222222222222222222222222222222";
        var (act, _) = Build(req =>
        {
            if (req.Method == HttpMethod.Put && req.RequestUri!.PathAndQuery == "/repos/org/repo/pulls/15/merge")
                return JsonResp(new { sha = "9999999999999999999999999999999999999999", merged = true });
            if (req.RequestUri!.PathAndQuery == "/repos/org/repo/pulls/15")
                return JsonResp(new
                {
                    state = "closed",
                    merged = true,
                    merged_at = "2026-12-11T05:00:00Z",
                    draft = false,
                    html_url = "https://github.com/org/repo/pull/15",
                    head = new { sha, @ref = "feat/z" },
                    @base = new { @ref = "main" },
                });
            if (req.RequestUri!.PathAndQuery.Contains("/check-runs"))
                return JsonResp(new { check_runs = Array.Empty<object>() });
            if (req.RequestUri!.PathAndQuery.EndsWith("/status"))
                return JsonResp(new { statuses = Array.Empty<object>() });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await act.MergePrAsync(new GitHubMergePrInput("org/repo", 15, sha));

        Assert.True(result.Merged);
        Assert.Equal("merged", result.Outcome);
        Assert.Equal("9999999999999999999999999999999999999999", result.MergeCommitSha);
    }

    [Fact]
    public async Task GetIssueBodySha256Async_ComputesExactLowercaseHexHash()
    {
        const string body = "# Design\nExact body text.\n";
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var (act, _) = Build(_ => JsonResp(new { body }));

        var actual = await act.GetIssueBodySha256Async(new GitHubIssueRef("org/repo", 646));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Transient503_ThrowsRetryableHttpRequestException()
    {
        var (act, _) = Build(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            act.CheckPrStatusAsync(new GitHubPrRef("org/repo", 1)));
    }

    [Fact]
    public async Task Unauthorized401_ThrowsNonRetryableApplicationFailure()
    {
        var (act, _) = Build(_ => JsonResp(new { message = "Bad credentials" }, HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<ApplicationFailureException>(() =>
            act.CheckPrStatusAsync(new GitHubPrRef("org/repo", 1)));
        Assert.True(ex.NonRetryable);
    }

    private sealed class StubWorkflowActivities(WorkflowDefinitionModel def)
    {
        [Activity("LoadWorkflowDefinition")]
        public WorkflowDefinitionModel LoadDefinition(string _) => def;

        [Activity("LoadWorkflowConfig")]
        public JsonElement LoadConfig() => JsonSerializer.SerializeToElement(new { CtoAgent = "acto" });

        [Activity(GitHubPrActivity.CheckPrStatusActivityName)]
        public GitHubPrStatusSnapshot CheckStatus(GitHubPrRef input) => new(
            input.Repo, input.PrNumber, "OPEN", false, null, false,
            "abc123", "main", "feat/x", "https://github.com/org/repo/pull/5", "success", 2, []);
    }

    [Fact]
    public async Task UniversalWorkflow_ExecutesGitHubPrStep_AndExposesTypedFieldsToTemplates()
    {
        var def = new WorkflowDefinitionModel
        {
            Name = "gh-step-test",
            Namespace = "default",
            TaskQueue = "test",
            Root = new SequenceStep
            {
                Steps =
                [
                    new GitHubPrStep
                    {
                        Name = "probe_ci",
                        Action = "check_status",
                        Repo = "{{input.Repo}}",
                        PrNumber = "{{input.PrNumber}}",
                        OutputVar = "pr",
                    },
                    new SetVariableStep
                    {
                        Vars = new() { ["_result"] = "{{vars.pr.State}}|{{vars.pr.CiState}}|{{vars.pr.HeadSha}}" },
                    },
                ],
            },
        };

        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var acts = new StubWorkflowActivities(def);
        using var worker = new TemporalWorker(
            env.Client,
            new TemporalWorkerOptions("test")
                .AddAllActivities(acts)
                .AddWorkflow<UniversalWorkflow>());

        await worker.ExecuteAsync(async () =>
        {
            var input = JsonSerializer.SerializeToElement(new { Repo = "org/repo", PrNumber = 5 });
            var result = await env.Client.ExecuteWorkflowAsync<string>(
                "gh-step-test",
                [input],
                new WorkflowOptions(id: "gh-step-1", taskQueue: "test"));

            Assert.Equal("OPEN|success|abc123", result);
        });
    }
}
