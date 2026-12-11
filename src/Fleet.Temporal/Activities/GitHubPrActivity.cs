using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace Fleet.Temporal.Activities;

/// <summary>Input for <see cref="GitHubPrActivity.CheckPrStatusAsync"/>.</summary>
public sealed record GitHubPrRef(string Repo, int PrNumber);

/// <summary>Input for <see cref="GitHubPrActivity.MergePrAsync"/>.</summary>
public sealed record GitHubMergePrInput(
    string Repo,
    int PrNumber,
    string ExpectedHeadSha,
    string MergeMethod = "squash",
    string? CommitTitle = null);

/// <summary>Input for <see cref="GitHubPrActivity.GetIssueBodySha256Async"/>.</summary>
public sealed record GitHubIssueRef(string Repo, int IssueNumber);

/// <summary>Deterministic PR + CI status snapshot returned by <see cref="GitHubPrActivity.CheckPrStatusAsync"/>.</summary>
public sealed record GitHubPrStatusSnapshot(
    string Repo,
    int PrNumber,
    string State,
    bool Merged,
    string? MergedAt,
    bool Draft,
    string HeadSha,
    string BaseRef,
    string HeadRef,
    string HtmlUrl,
    string CiState,
    int CheckCount,
    string[] FailingChecks);

/// <summary>Deterministic result returned by <see cref="GitHubPrActivity.MergePrAsync"/>.</summary>
public sealed record GitHubMergeResult(
    bool Merged,
    string Outcome,
    string? MergeCommitSha,
    string? Message);

/// <summary>
/// Compiled, deterministic GitHub REST API activities for PR/CI inspection, head-pinned merging,
/// and issue body hashing. Replaces repetitive LLM shell-proxy delegations (<c>ci_probe</c>,
/// <c>verify_merge_status</c>, <c>verify_approved_body</c>) with fast, typed, Temporal-retryable
/// HTTP calls that burn zero LLM tokens and never flake on prose formatting.
/// </summary>
public sealed class GitHubPrActivity(
    IHttpClientFactory httpClientFactory,
    ILogger<GitHubPrActivity> logger)
{
    public const string HttpClientName = "github";
    public const string CheckPrStatusActivityName = "GitHubCheckPrStatus";
    public const string MergePrActivityName = "GitHubMergePr";
    public const string GetIssueHashActivityName = "GitHubGetIssueBodySha256";

    private static readonly string[] FailingConclusions =
        ["failure", "timed_out", "cancelled", "action_required", "startup_failure", "stale"];

    [Activity(CheckPrStatusActivityName)]
    public async Task<GitHubPrStatusSnapshot> CheckPrStatusAsync(GitHubPrRef input)
    {
        ValidateRepo(input.Repo);
        if (input.PrNumber <= 0)
            throw NonRetryable("PrNumber must be a positive integer.");

        var client = httpClientFactory.CreateClient(HttpClientName);

        using var prDoc = await GetJsonAsync(client, $"repos/{input.Repo}/pulls/{input.PrNumber}");
        var pr = prDoc.RootElement;

        var state = GetString(pr, "state")?.ToUpperInvariant() ?? "UNKNOWN";
        var merged = pr.TryGetProperty("merged", out var mProp) && mProp.ValueKind == JsonValueKind.True;
        var mergedAt = GetString(pr, "merged_at");
        var draft = pr.TryGetProperty("draft", out var dProp) && dProp.ValueKind == JsonValueKind.True;
        var htmlUrl = GetString(pr, "html_url") ?? $"https://github.com/{input.Repo}/pull/{input.PrNumber}";
        var headSha = pr.TryGetProperty("head", out var headEl) ? GetString(headEl, "sha") ?? "" : "";
        var headRef = pr.TryGetProperty("head", out var headRefEl) ? GetString(headRefEl, "ref") ?? "" : "";
        var baseRef = pr.TryGetProperty("base", out var baseRefEl) ? GetString(baseRefEl, "ref") ?? "" : "";

        if (merged) state = "MERGED";

        var (ciState, checkCount, failingChecks) = string.IsNullOrWhiteSpace(headSha)
            ? ("none", 0, Array.Empty<string>())
            : await ReadCiStateAsync(client, input.Repo, headSha);

        logger.LogInformation(
            "GitHubCheckPrStatus {Repo}#{Pr}: state={State} head={Head} ci={Ci} checks={Checks}",
            input.Repo, input.PrNumber, state, ShortSha(headSha), ciState, checkCount);

        return new GitHubPrStatusSnapshot(
            Repo: input.Repo,
            PrNumber: input.PrNumber,
            State: state,
            Merged: merged,
            MergedAt: mergedAt,
            Draft: draft,
            HeadSha: headSha,
            BaseRef: baseRef,
            HeadRef: headRef,
            HtmlUrl: htmlUrl,
            CiState: ciState,
            CheckCount: checkCount,
            FailingChecks: failingChecks);
    }

    [Activity(MergePrActivityName)]
    public async Task<GitHubMergeResult> MergePrAsync(GitHubMergePrInput input)
    {
        ValidateRepo(input.Repo);
        if (input.PrNumber <= 0)
            throw NonRetryable("PrNumber must be a positive integer.");
        if (string.IsNullOrWhiteSpace(input.ExpectedHeadSha))
            throw NonRetryable("ExpectedHeadSha is required for head-pinned merges.");

        var method = string.IsNullOrWhiteSpace(input.MergeMethod) ? "squash" : input.MergeMethod.Trim().ToLowerInvariant();
        if (method is not ("squash" or "merge" or "rebase"))
            throw NonRetryable($"Unsupported merge method '{method}'. Expected squash, merge, or rebase.");

        var client = httpClientFactory.CreateClient(HttpClientName);

        var bodyDict = new Dictionary<string, object?>
        {
            ["sha"] = input.ExpectedHeadSha.Trim(),
            ["merge_method"] = method,
        };
        if (!string.IsNullOrWhiteSpace(input.CommitTitle))
            bodyDict["commit_title"] = input.CommitTitle;

        using var req = new HttpRequestMessage(HttpMethod.Put, $"repos/{input.Repo}/pulls/{input.PrNumber}/merge")
        {
            Content = new StringContent(JsonSerializer.Serialize(bodyDict), Encoding.UTF8, "application/json"),
        };

        using var resp = await client.SendAsync(req);
        var respBody = await resp.Content.ReadAsStringAsync();

        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            var msg = TryReadErrorMessage(respBody) ?? "Head SHA changed before merge.";
            logger.LogWarning("GitHubMergePr {Repo}#{Pr} head mismatch (409): {Message}", input.Repo, input.PrNumber, msg);
            return new GitHubMergeResult(false, "head_changed", null, msg);
        }

        if (resp.StatusCode == HttpStatusCode.MethodNotAllowed || resp.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var msg = TryReadErrorMessage(respBody) ?? $"PR is not mergeable ({(int)resp.StatusCode}).";
            logger.LogWarning("GitHubMergePr {Repo}#{Pr} refused ({Status}): {Message}", input.Repo, input.PrNumber, (int)resp.StatusCode, msg);
            return new GitHubMergeResult(false, "not_mergeable", null, msg);
        }

        if (IsRetryableStatus(resp.StatusCode))
            throw new HttpRequestException($"GitHub API returned transient HTTP {(int)resp.StatusCode} during merge.");

        if (!resp.IsSuccessStatusCode)
        {
            var msg = TryReadErrorMessage(respBody) ?? $"HTTP {(int)resp.StatusCode}";
            return new GitHubMergeResult(false, "failed", null, msg);
        }

        string? mergeSha = null;
        try
        {
            using var mergeDoc = JsonDocument.Parse(respBody);
            mergeSha = GetString(mergeDoc.RootElement, "sha");
        }
        catch (JsonException) { }

        // Authoritative readback: confirm PR is genuinely MERGED.
        var verify = await CheckPrStatusAsync(new GitHubPrRef(input.Repo, input.PrNumber));
        if (!verify.Merged)
        {
            logger.LogWarning("GitHubMergePr {Repo}#{Pr} returned 200 but readback state={State}", input.Repo, input.PrNumber, verify.State);
            return new GitHubMergeResult(false, "failed", mergeSha, $"Readback showed state={verify.State}, merged=false.");
        }

        logger.LogInformation("GitHubMergePr {Repo}#{Pr} verified merged sha={Sha}", input.Repo, input.PrNumber, ShortSha(mergeSha ?? ""));
        return new GitHubMergeResult(true, "merged", mergeSha, "Merged and verified.");
    }

    [Activity(GetIssueHashActivityName)]
    public async Task<string> GetIssueBodySha256Async(GitHubIssueRef input)
    {
        ValidateRepo(input.Repo);
        if (input.IssueNumber <= 0)
            throw NonRetryable("IssueNumber must be a positive integer.");

        var client = httpClientFactory.CreateClient(HttpClientName);
        using var doc = await GetJsonAsync(client, $"repos/{input.Repo}/issues/{input.IssueNumber}");
        var body = GetString(doc.RootElement, "body") ?? "";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(body));
        return Convert.ToHexStringLower(hash);
    }

    private static async Task<(string CiState, int CheckCount, string[] FailingChecks)> ReadCiStateAsync(
        HttpClient client, string repo, string headSha)
    {
        var failing = new List<string>();
        var pending = false;
        var total = 0;

        // 1. Check Runs API (GitHub Actions, etc.)
        using (var checksDoc = await GetJsonAsync(client, $"repos/{repo}/commits/{headSha}/check-runs?per_page=100"))
        {
            if (checksDoc.RootElement.TryGetProperty("check_runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
            {
                foreach (var run in runs.EnumerateArray())
                {
                    total++;
                    var name = GetString(run, "name") ?? "check";
                    var status = GetString(run, "status") ?? "";
                    var conclusion = GetString(run, "conclusion") ?? "";

                    if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        pending = true;
                    }
                    else if (FailingConclusions.Contains(conclusion, StringComparer.OrdinalIgnoreCase))
                    {
                        failing.Add(name);
                    }
                }
            }
        }

        // 2. Combined Commit Status API (legacy statuses / external CI)
        using (var statusDoc = await GetJsonAsync(client, $"repos/{repo}/commits/{headSha}/status"))
        {
            if (statusDoc.RootElement.TryGetProperty("statuses", out var statuses) && statuses.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in statuses.EnumerateArray())
                {
                    total++;
                    var ctx = GetString(st, "context") ?? "status";
                    var stState = GetString(st, "state") ?? "";
                    if (string.Equals(stState, "pending", StringComparison.OrdinalIgnoreCase))
                        pending = true;
                    else if (string.Equals(stState, "failure", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(stState, "error", StringComparison.OrdinalIgnoreCase))
                        failing.Add(ctx);
                }
            }
        }

        if (total == 0) return ("none", 0, []);
        if (failing.Count > 0) return ("failure", total, failing.ToArray());
        if (pending) return ("pending", total, []);
        return ("success", total, []);
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string relativeUrl)
    {
        using var resp = await client.GetAsync(relativeUrl);
        var body = await resp.Content.ReadAsStringAsync();

        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // Rate limits (403 with X-RateLimit-Remaining: 0) are retryable; bad auth is not.
            if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) && rem.Contains("0"))
                throw new HttpRequestException("GitHub API rate limit reached (403).");
            throw NonRetryable($"GitHub API authentication/authorization error ({(int)resp.StatusCode}): {TryReadErrorMessage(body) ?? "check GitHubToken"}.");
        }

        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw NonRetryable($"GitHub resource not found: {relativeUrl}");

        if (IsRetryableStatus(resp.StatusCode))
            throw new HttpRequestException($"GitHub API returned transient HTTP {(int)resp.StatusCode} for {relativeUrl}.");

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub API returned HTTP {(int)resp.StatusCode} for {relativeUrl}: {TryReadErrorMessage(body) ?? body}");

        return JsonDocument.Parse(body);
    }

    private static bool IsRetryableStatus(HttpStatusCode code) =>
        code == HttpStatusCode.TooManyRequests || (int)code >= 500;

    private static void ValidateRepo(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/') || repo.Split('/').Length != 2)
            throw NonRetryable($"Invalid GitHub repo '{repo}'. Expected 'owner/name'.");
    }

    private static ApplicationFailureException NonRetryable(string message) =>
        new(message, errorType: "GitHubPrActivityError", nonRetryable: true);

    private static string? GetString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? TryReadErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return GetString(doc.RootElement, "message");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ShortSha(string sha) => sha.Length <= 8 ? sha : sha[..8];

    /// <summary>Configures the named <see cref="HttpClient"/> for GitHub REST API calls.</summary>
    public static void ConfigureHttpClient(HttpClient client, string? configuredToken)
    {
        client.BaseAddress = new Uri("https://api.github.com/");
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("phleet-temporal-bridge/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        var token = !string.IsNullOrWhiteSpace(configuredToken)
            ? configuredToken.Trim()
            : Environment.GetEnvironmentVariable("GITHUB_TOKEN")?.Trim();

        if (!string.IsNullOrWhiteSpace(token))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }
}
