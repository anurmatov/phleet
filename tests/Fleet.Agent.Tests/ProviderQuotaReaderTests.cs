using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Configuration;
using Fleet.Agent.Services;
using Fleet.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

/// <summary>
/// #726: rate-limit snapshots read from what each provider CLI already reports, never fetched.
/// Every field is optional; a changed or partial payload gives a smaller snapshot, never a throw.
/// </summary>
public sealed class ProviderQuotaReaderTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T12:00:00Z");

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // ── Codex (typed: protocols/codex-app-server-v2 RateLimitSnapshot) ──────────

    [Theory]
    [InlineData(10, null, "ok")]
    [InlineData(80, null, "warning")]
    [InlineData(100, null, "limited")]
    [InlineData(10, "rate_limit_reached", "limited")]
    public void Codex_StatusFollowsTheWindowsAndAReachedLimit(int used, string? reached, string status)
    {
        var snapshot = new JsonObject
        {
            ["primary"] = new JsonObject { ["usedPercent"] = used, ["windowDurationMins"] = 45 },
            ["rateLimitReachedType"] = reached,
        };

        var quota = ProviderQuotaReader.FromCodex(snapshot, Now)!;

        Assert.Equal(status, quota.Status);
        Assert.Equal("primary", Assert.Single(quota.Windows).Kind);
        Assert.Null(quota.Plan);
        Assert.Equal(Now, quota.ObservedAt);
    }

    [Fact]
    public void Codex_AnotherBucket_OrNothingToShow_GivesNoSnapshot()
    {
        Assert.Null(ProviderQuotaReader.FromCodex(new JsonObject
        {
            ["limitId"] = "other_model",
            ["primary"] = new JsonObject { ["usedPercent"] = 5 },
        }, Now));
        Assert.Null(ProviderQuotaReader.FromCodex(new JsonObject { ["planType"] = "plus" }, Now));
        Assert.Null(ProviderQuotaReader.FromCodex(null, Now));
        // A window without usedPercent (the one required field) is skipped, not guessed.
        Assert.Null(ProviderQuotaReader.FromCodex(new JsonObject { ["primary"] = new JsonObject { ["resetsAt"] = 1 } }, Now));
    }

    [Fact]
    public void CodexRead_FallsBackToTheSingleBucketView_AndDropsAnUnknownPlan()
    {
        var quota = ProviderQuotaReader.FromCodex(ProviderQuotaReader.CodexReadBucket(new JsonObject
        {
            ["rateLimits"] = new JsonObject
            {
                ["planType"] = "unknown",
                ["secondary"] = new JsonObject { ["usedPercent"] = 30, ["windowDurationMins"] = 10080, ["resetsAt"] = 1_900_000_000L },
            },
        })!, Now)!;

        Assert.Null(quota.Plan);
        var window = Assert.Single(quota.Windows);
        Assert.Equal(("seven_day", 30.0), (window.Kind, window.UsedPercent!.Value));
    }

    [Fact]
    public void CodexMerge_APrimaryOnlyUpdate_KeepsTheWeeklyWindowAtItsLimit_AndThePlan()
    {
        var full = new JsonObject
        {
            ["planType"] = "plus",
            ["primary"] = new JsonObject { ["usedPercent"] = 60, ["windowDurationMins"] = 300, ["resetsAt"] = 1_900_000_000L },
            ["secondary"] = new JsonObject { ["usedPercent"] = 100, ["windowDurationMins"] = 10080, ["resetsAt"] = 1_900_500_000L },
            ["rateLimitReachedType"] = "rate_limit_reached",
        };
        // Sparse: primary's share only, no window length, no plan, no reached limit.
        var update = new JsonObject { ["primary"] = new JsonObject { ["usedPercent"] = 5, ["windowDurationMins"] = null } };

        var quota = ProviderQuotaReader.FromCodex(ProviderQuotaReader.MergeCodex(full, update), Now)!;

        Assert.Equal(("limited", "plus"), (quota.Status, quota.Plan));
        Assert.Equal([("five_hour", 5.0), ("seven_day", 100.0)], quota.Windows.Select(w => (w.Kind, w.UsedPercent!.Value)));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000L), quota.Windows[0].ResetsAt);
        // The input is not changed.
        Assert.Equal(60, (int)full["primary"]!["usedPercent"]!);
    }

    [Fact]
    public void CodexMerge_AReachedLimitIsTheUpdatesAlone_SoItCanClear()
    {
        var reached = new JsonObject
        {
            ["primary"] = new JsonObject { ["usedPercent"] = 40, ["windowDurationMins"] = 300 },
            ["rateLimitReachedType"] = "workspace_member_usage_limit_reached",
        };
        var recovered = new JsonObject { ["primary"] = new JsonObject { ["usedPercent"] = 41 } };

        Assert.Equal("limited", ProviderQuotaReader.FromCodex(reached, Now)!.Status);
        Assert.Equal("ok", ProviderQuotaReader.FromCodex(ProviderQuotaReader.MergeCodex(reached, recovered), Now)!.Status);
    }

    // ── Codex usage-based accounts: individualLimit / spendControlReached (#820) ─

    private static JsonObject UsageBased(string limit, int remaining, string? unit = "credit", bool? spendReached = false) => new()
    {
        ["planType"] = "enterprise_cbp_usage_based",
        ["primary"] = null,
        ["secondary"] = null,
        ["individualLimit"] = new JsonObject
        {
            ["limit"] = limit, ["remainingPercent"] = remaining, ["used"] = "1250.5",
            ["resetsAt"] = 1_900_000_000L, ["unit"] = unit,
        },
        ["spendControlReached"] = spendReached,
    };

    [Theory]
    [InlineData(70, "ok")]
    [InlineData(15, "warning")]
    [InlineData(0, "limited")]
    public void Codex_ANumericSpendLimit_IsAWindowWithItsAmounts(int remaining, string status)
    {
        var quota = ProviderQuotaReader.FromCodex(UsageBased("5000", remaining), Now)!;

        Assert.Equal((status, "enterprise_cbp_usage_based"), (quota.Status, quota.Plan));
        var window = Assert.Single(quota.Windows);
        Assert.Equal(("individual_limit", 100.0 - remaining), (window.Kind, window.UsedPercent!.Value));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000L), window.ResetsAt);
        Assert.Equal((1250.5, 5000.0, "credit"), (window.Used!.Value, window.Limit!.Value, window.Unit));
    }

    [Fact]
    public void Codex_ASpendLimitInUsd_KeepsItsUnit_AndAMissingUnitIsCredits()
    {
        Assert.Equal("usd", Assert.Single(ProviderQuotaReader.FromCodex(UsageBased("100.00", 50, "usd"), Now)!.Windows).Unit);
        Assert.Equal("credit", Assert.Single(ProviderQuotaReader.FromCodex(UsageBased("100", 50, unit: null), Now)!.Windows).Unit);
    }

    [Fact]
    public void Codex_AnUnlimitedSpendLimit_IsNotShown_NorWarnedOn()
    {
        // remainingPercent is 100 for an unlimited cap only for compatibility: no window, never a warning.
        foreach (var remaining in new[] { 100, 0 })
        {
            var quota = ProviderQuotaReader.FromCodex(UsageBased("unlimited", remaining), Now)!;
            Assert.Equal("ok", quota.Status);
            Assert.Empty(quota.Windows);
        }
        // With spend control unavailable (null) there is nothing to say at all.
        Assert.Null(ProviderQuotaReader.FromCodex(UsageBased("unlimited", 0, spendReached: null), Now));
    }

    [Fact]
    public void Codex_SpendControlReached_IsLimited_EvenWithNoWindow()
    {
        Assert.Equal("limited", ProviderQuotaReader.FromCodex(UsageBased("5000", 60, spendReached: true), Now)!.Status);
        var unlimited = ProviderQuotaReader.FromCodex(UsageBased("unlimited", 100, spendReached: true), Now)!;
        Assert.Equal("limited", unlimited.Status);
        Assert.Empty(unlimited.Windows);
    }

    [Fact]
    public void CodexMerge_ASparseUpdate_KeepsTheSpendLimitAndItsReachedState()
    {
        var read = UsageBased("5000", 0, spendReached: true);
        // A turn notification: no spend limit, and spendControlReached unavailable (null).
        var update = new JsonObject
        {
            ["primary"] = null, ["secondary"] = null, ["individualLimit"] = null, ["spendControlReached"] = null,
        };

        var quota = ProviderQuotaReader.FromCodex(ProviderQuotaReader.MergeCodex(read, update), Now)!;

        Assert.Equal("limited", quota.Status);
        var window = Assert.Single(quota.Windows);
        Assert.Equal(("individual_limit", 5000.0), (window.Kind, window.Limit!.Value));

        // An update that does say spendControlReached is false clears it.
        var cleared = ProviderQuotaReader.FromCodex(ProviderQuotaReader.MergeCodex(read, new JsonObject
        {
            ["individualLimit"] = new JsonObject { ["limit"] = "5000", ["remainingPercent"] = 40, ["used"] = "3000", ["resetsAt"] = 1_900_000_000L },
            ["spendControlReached"] = false,
        }), Now)!;
        Assert.Equal("ok", cleared.Status);
    }

    [Fact]
    public void A_spend_limit_window_writes_its_amounts_and_other_windows_stay_as_before()
    {
        var spend = JsonSerializer.Serialize(new ProviderQuotaWindow("individual_limit", 30, null, 1500, 5000, "credit"));
        Assert.Contains("\"used\":1500", spend);
        Assert.Contains("\"unit\":\"credit\"", spend);
        Assert.Equal("""{"kind":"five_hour","usedPercent":10,"resetsAt":null}""",
            JsonSerializer.Serialize(new ProviderQuotaWindow("five_hour", 10, null)));
    }

    // ── Claude (undocumented stream-json rate_limit_event) ─────────────────────

    [Fact]
    public void Claude_UnifiedWindows_GiveOneWindowEach_WithUtilizationAsAPercentage()
    {
        var quota = ProviderQuotaReader.FromClaude(Json("""
            {"status":"allowed_warning","resetsAt":1900000000,"rateLimitType":"five_hour","utilization":0.91,
             "unifiedWindows":{"five_hour":{"utilization":0.91,"resetsAt":1900000000,"status":"allowed_warning"},
                               "seven_day":{"utilization":0.4,"resetsAt":1900500000}},
             "isUsingOverage":false,"someFutureField":{"x":1}}
            """), Now)!;

        Assert.Equal(("claude", "warning"), (quota.Provider, quota.Status));
        Assert.Equal(["five_hour", "seven_day"], quota.Windows.Select(w => w.Kind));
        Assert.Equal(91, quota.Windows[0].UsedPercent!.Value, precision: 6);
        Assert.Equal(40, quota.Windows[1].UsedPercent!.Value, precision: 6);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_900_500_000L), quota.Windows[1].ResetsAt);
    }

    [Fact]
    public void Claude_WithoutUnifiedWindows_UsesRateLimitType_AndToleratesMissingFields()
    {
        var rejected = ProviderQuotaReader.FromClaude(Json("""{"status":"rejected","rateLimitType":"seven_day_opus","resetsAt":1900000000}"""), Now)!;
        Assert.Equal("limited", rejected.Status);
        var window = Assert.Single(rejected.Windows);
        Assert.Equal(("seven_day_opus", (double?)null), (window.Kind, window.UsedPercent));

        // Only a status: an ok snapshot with no windows.
        var allowed = ProviderQuotaReader.FromClaude(Json("""{"status":"allowed"}"""), Now)!;
        Assert.Equal(("ok", 0), (allowed.Status, allowed.Windows.Length));

        // Wrong types and unknown values are ignored, not thrown on.
        var odd = ProviderQuotaReader.FromClaude(Json("""{"status":"allowed","utilization":"high","resetsAt":"soon","unifiedWindows":[]}"""), Now)!;
        Assert.Equal("ok", odd.Status);
        Assert.Equal(("limit", (double?)null, (DateTimeOffset?)null),
            (odd.Windows[0].Kind, odd.Windows[0].UsedPercent, odd.Windows[0].ResetsAt));

        // A value above 1 is already a percentage.
        Assert.Equal(55, ProviderQuotaReader.FromClaude(Json("""{"status":"allowed","utilization":55}"""), Now)!.Windows[0].UsedPercent);
        Assert.Null(ProviderQuotaReader.FromClaude(Json("null"), Now));
    }

    [Theory]
    [InlineData("""{"rateLimitType":"five_hour","utilization":0.2}""")]
    [InlineData("""{"status":"","resetsAt":1900000000}""")]
    [InlineData("""{"status":"paused"}""")]
    [InlineData("""{"status":7}""")]
    public void Claude_AMissingOrUnknownStatus_GivesNoSnapshot(string info) =>
        Assert.Null(ProviderQuotaReader.FromClaude(Json(info), Now));

    [Fact]
    public async Task Claude_OnlyARecognisedStatusClearsALimit()
    {
        var executor = ClaudeExecutor(baseUrl: null);
        await ReadAsync(executor, Event("""{"status":"rejected","rateLimitType":"seven_day"}"""));
        await ReadAsync(executor, Event("""{"rateLimitType":"seven_day","utilization":0.5}"""));
        await ReadAsync(executor, Event("""{"status":"paused"}"""));
        Assert.Equal("limited", executor.Quota!.Status);

        await ReadAsync(executor, Event("""{"status":"allowed"}"""));
        Assert.Equal("ok", executor.Quota!.Status);
    }

    private static string Event(string info) =>
        $$"""{"type":"rate_limit_event","rate_limit_info":{{info}},"session_id":"s1"}""";

    [Fact]
    public async Task Claude_ARateLimitEventOnStdout_BecomesTheQuota_EvenBetweenTurns()
    {
        var executor = ClaudeExecutor(baseUrl: null);
        await ReadAsync(executor, """{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","rateLimitType":"five_hour","resetsAt":1900000000},"uuid":"u1","session_id":"s1"}""");

        var quota = Assert.IsType<ProviderQuota>(executor.Quota);
        Assert.Equal(("claude", "limited", "five_hour"), (quota.Provider, quota.Status, quota.Windows[0].Kind));
    }

    [Fact]
    public async Task Claude_InLocalModelMode_KeepsNoQuota()
    {
        var executor = ClaudeExecutor(baseUrl: "http://localhost:1234");
        await ReadAsync(executor, """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed"},"session_id":"s1"}""");

        Assert.Null(executor.Quota);
    }

    private static ClaudeExecutor ClaudeExecutor(string? baseUrl)
    {
        var options = Options.Create(new AgentOptions
        {
            Name = "agent1", Role = "developer", WorkDir = Path.GetTempPath(), Provider = "claude",
            Model = "claude-model-x", AnthropicBaseUrl = baseUrl,
        });
        return new ClaudeExecutor(options, NullLogger<ClaudeExecutor>.Instance,
            new PromptBuilder(options, NullLogger<PromptBuilder>.Instance),
            new AgentHarness(options.Value, _ => null, NullLogger.Instance));
    }

    private static async Task ReadAsync(ClaudeExecutor executor, string line)
    {
        using var stdout = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(line + "\n")));
        await executor.RunStdoutReaderForTests(stdout).WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ── Gemini (ACP reports no quota figures; only a failed turn's error) ──────

    [Theory]
    [InlineData("429 Too Many Requests")]
    [InlineData("RESOURCE_EXHAUSTED")]
    [InlineData("You have exhausted your quota on this model.")]
    public void Gemini_AQuotaError_IsLimited(string error)
    {
        var quota = ProviderQuotaReader.FromGeminiError(error, Now)!;

        Assert.Equal(("gemini", "limited"), (quota.Provider, quota.Status));
        Assert.Empty(quota.Windows);
    }

    [Theory]
    [InlineData("You have exhausted your quota on this model. Your quota will reset after 2h5m30s.", 2 * 3600 + 5 * 60 + 30)]
    [InlineData("429: rate limited, please retry in 42.5s", 42.5)]
    [InlineData("RESOURCE_EXHAUSTED: resets in 15m", 15 * 60)]
    public void Gemini_AGivenDelay_BecomesTheResetTime(string error, double seconds)
    {
        var quota = ProviderQuotaReader.FromGeminiError(error, Now)!;

        Assert.Equal(Now.AddSeconds(seconds), Assert.Single(quota.Windows).ResetsAt);
    }

    // ── Gemini `agy -p "/usage" --output-format json` (#728) ───────────────────

    private static string Usage(string geminiBuckets) => """
        {"type":"result","num_turns":0,"command":{"name":"usage","data":{"groups":[
          {"name":"Claude and GPT models","buckets":[{"window":"5h","remaining_fraction":0}]},
          {"name":"Gemini Models","buckets":[BUCKETS]}]}}}
        """.Replace("BUCKETS", geminiBuckets);

    [Fact]
    public void GeminiUsage_MapsTheFiveHourAndWeeklyBuckets_OfTheGeminiGroupOnly()
    {
        var quota = ProviderQuotaReader.FromGeminiUsage(Usage("""
            {"window":"5h","remaining_fraction":0.6234,"reset_time":"2026-12-13T17:30:00Z"},
            {"window":"weekly","remaining_fraction":0.9}
            """), Now)!;

        Assert.Equal(("gemini", "ok", Now), (quota.Provider, quota.Status, quota.ObservedAt));
        Assert.Equal([("five_hour", 37.66), ("seven_day", 10.0)], quota.Windows.Select(w => (w.Kind, w.UsedPercent!.Value)));
        Assert.Equal(DateTimeOffset.Parse("2026-12-13T17:30:00Z"), quota.Windows[0].ResetsAt);
        Assert.Null(quota.Windows[1].ResetsAt);
    }

    [Theory]
    [InlineData("""{"window":"5h","remaining_fraction":0},{"window":"weekly","remaining_fraction":0.5}""", "limited")]
    [InlineData("""{"window":"5h","remaining_fraction":0.15},{"window":"weekly","remaining_fraction":0.5}""", "warning")]
    [InlineData("""{"window":"5h","remaining_fraction":0.16}""", "ok")]
    // agy omits a zero remaining_fraction (omitempty): nothing left.
    [InlineData("""{"window":"weekly","reset_time":"2026-12-20T00:00:00Z"}""", "limited")]
    public void GeminiUsage_StatusFollowsTheLowestRemainingFraction(string buckets, string status) =>
        Assert.Equal(status, ProviderQuotaReader.FromGeminiUsage(Usage(buckets), Now)!.Status);

    [Fact]
    public void GeminiUsage_ARemainingFractionThatIsNotANumber_IsSkipped_NotReadAsNoneLeft()
    {
        Assert.Null(ProviderQuotaReader.FromGeminiUsage(Usage("""{"window":"5h","remaining_fraction":"unavailable"}"""), Now));

        var quota = ProviderQuotaReader.FromGeminiUsage(Usage("""
            {"window":"5h","remaining_fraction":"unavailable"},
            {"window":"weekly","remaining_fraction":null},
            {"window":"weekly","remaining_fraction":0.5}
            """), Now)!;
        Assert.Equal("ok", quota.Status);
        Assert.Equal([("seven_day", 50.0)], quota.Windows.Select(w => (w.Kind, w.UsedPercent!.Value)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("""{"command":{"data":{"groups":[{"name":"Claude and GPT models","buckets":[{"window":"5h","remaining_fraction":0.5}]}]}}}""")]
    [InlineData("""{"command":{"data":{"groups":[{"name":"Gemini Models","buckets":[{"remaining_fraction":0.5}]}]}}}""")]
    [InlineData("""{"command":{"data":{"groups":"none"}}}""")]
    [InlineData("""[1,2]""")]
    public void GeminiUsage_WithoutAGeminiWindow_GivesNoSnapshot(string json) =>
        Assert.Null(ProviderQuotaReader.FromGeminiUsage(json, Now));

    [Theory]
    [InlineData("session not found")]
    [InlineData("Gemini ACP process exited unexpectedly")]
    [InlineData("")]
    [InlineData(null)]
    public void Gemini_AnyOtherError_IsNotAQuotaSnapshot(string? error) =>
        Assert.Null(ProviderQuotaReader.FromGeminiError(error, Now));
}
