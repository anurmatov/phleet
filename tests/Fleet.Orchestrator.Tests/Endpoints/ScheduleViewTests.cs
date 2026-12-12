using System.Text.Json;
using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Converters;
using Temporalio.Testing;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>#681: cadence, input and owner as the schedule API returns them, without a server.</summary>
public sealed class ScheduleViewTests
{
    private static ScheduleRange[] R(params (int Start, int End, int Step)[] ranges) =>
        ranges.Select(r => new ScheduleRange(r.Start, r.End, r.Step)).ToArray();

    /// <summary>The ranges are the ones a local Temporal server returns for these cron strings.</summary>
    public static TheoryData<ScheduleCalendarSpec, string> Calendars => new()
    {
        { Calendar(minute: R((30, 30, 1)), hour: R((9, 9, 1)), dayOfWeek: R((1, 5, 1))), "30 9 * * 1-5" },
        { Calendar(minute: R((0, 59, 15)), hour: R((0, 23, 1))), "*/15 * * * *" },
        { Calendar(hour: R((9, 9, 1), (17, 17, 1)), dayOfMonth: R((1, 1, 1))), "0 9,17 1 * *" },
        // A single value as the SDK builds it: end and step left unset.
        { Calendar(minute: R((5, 0, 0)), hour: R((6, 0, 0))), "5 6 * * *" },
        // Temporal reads six fields as minute..year, so a nonzero second always takes all seven.
        { Calendar(second: R((30, 30, 1)), hour: R((6, 6, 1))), "30 0 6 * * * *" },
        { Calendar(second: R((30, 30, 1)), hour: R((6, 6, 1)), year: R((2027, 2027, 1))), "30 0 6 * * * 2027" },
        { Calendar(hour: R((6, 6, 1)), year: R((2027, 2027, 1))), "0 6 * * * 2027" },
    };

    private static ScheduleCalendarSpec Calendar(
        ScheduleRange[]? second = null, ScheduleRange[]? minute = null, ScheduleRange[]? hour = null,
        ScheduleRange[]? dayOfMonth = null, ScheduleRange[]? dayOfWeek = null, ScheduleRange[]? year = null) => new()
    {
        Second = second ?? R((0, 0, 1)),
        Minute = minute ?? R((0, 0, 1)),
        Hour = hour ?? R((0, 0, 1)),
        DayOfMonth = dayOfMonth ?? R((1, 31, 1)),
        Month = R((1, 12, 1)),
        DayOfWeek = dayOfWeek ?? R((0, 6, 1)),
        Year = year ?? [],
    };

    [Theory]
    [MemberData(nameof(Calendars))]
    public void ACalendar_IsShownAsItsCron(ScheduleCalendarSpec calendar, string cron) =>
        Assert.Equal(cron, ScheduleView.CalendarToCron(calendar));

    [Fact]
    public void Intervals_AndTheTimeZone_AreShown()
    {
        var (crons, intervals, timeZone) = ScheduleView.Cadence(new ScheduleSpec
        {
            Intervals = [new(TimeSpan.FromHours(6), TimeSpan.FromMinutes(5)), new(TimeSpan.FromSeconds(90)), new(TimeSpan.FromDays(1))],
        });

        Assert.Empty(crons);
        Assert.Equal(["every 6h (offset 5m)", "every 1m30s", "every 1d"], intervals);
        Assert.Equal("UTC", timeZone);
        Assert.Equal("Asia/Tokyo", ScheduleView.Cadence(new ScheduleSpec { TimeZoneName = "Asia/Tokyo" }).TimeZone);
    }

    [Fact]
    public async Task AJsonInput_IsDecoded_AndAnythingElseIsNamedNotShown()
    {
        var json = JsonSerializer.Deserialize<JsonElement>("""{"TargetAgent":"agent1","TaskDescription":"Do it.\nThen report."}""");

        var (value, error) = await ScheduleView.DecodeInputAsync(Encoded(json));
        Assert.Null(error);
        Assert.Equal("Do it.\nThen report.", value?.GetProperty("TaskDescription").GetString());

        var (binary, binaryError) = await ScheduleView.DecodeInputAsync(Encoded(new byte[] { 106, 115, 111, 110 }));
        Assert.Null(binary);
        Assert.Equal("The input could not be decoded as JSON (encoding 'binary/plain').", binaryError);

        Assert.Equal((null, null), await ScheduleView.DecodeInputAsync(null));
    }

    [Fact]
    public async Task TheOwner_IsTheMemo_ElseTheAgentIdSpace()
    {
        var memo = new Dictionary<string, IEncodedRawValue> { [AgentSchedules.OwnerMemo] = Encoded("agent1") };
        Assert.Equal("agent1", await ScheduleView.OwnerAsync("agent:agent1:nightly", memo));

        Assert.Equal("agent2", await ScheduleView.OwnerAsync("agent:agent2:nightly", null));
        var notAString = new Dictionary<string, IEncodedRawValue> { [AgentSchedules.OwnerMemo] = Encoded(42) };
        Assert.Equal("agent2", await ScheduleView.OwnerAsync("agent:agent2:nightly", notAString));

        Assert.Null(await ScheduleView.OwnerAsync("operator-nightly", null));
        Assert.Null(await ScheduleView.OwnerAsync("agent:", null));
    }

    private static EncodedRawValue Encoded(object value) =>
        new(DataConverter.Default, DataConverter.Default.PayloadConverter.ToPayload(value));
}

/// <summary>#681: list and describe against a real local Temporal server, which keeps cron as calendars.</summary>
public sealed class ScheduleViewEndpointTests : IAsyncLifetime
{
    private WorkflowEnvironment _env = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _env = await WorkflowEnvironment.StartLocalAsync();
        var registry = new TemporalClientRegistry(
            Options.Create(new TemporalOptions { Address = "local.test:7233", Namespaces = [_env.Client.Options.Namespace] }),
            NullLogger<TemporalClientRegistry>.Instance)
        {
            Connect = (_, _) => Task.FromResult(_env.Client),
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(registry);
        _app = builder.Build();
        _app.MapScheduleEndpoints();
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        await _env.DisposeAsync();
    }

    [Fact]
    public async Task ACronSchedule_ShowsItsCadenceTimeZoneOwnerAndInstruction()
    {
        var ns = _env.Client.Options.Namespace;
        var id = AgentSchedules.IdFor("agent1", $"weekday-{Guid.NewGuid():N}");
        var input = JsonSerializer.Deserialize<JsonElement>("""{"TargetAgent":"agent1","TaskDescription":"Check the queue.\nReport anything stuck."}""");
        await _env.Client.CreateScheduleAsync(id,
            new Schedule(
                ScheduleActionStartWorkflow.Create("TaskDelegationWorkflow", [input], new WorkflowOptions(id: $"wf-{id}", taskQueue: "queue1")),
                new ScheduleSpec { CronExpressions = ["CRON_TZ=Asia/Tokyo 30 9 * * 1-5"] })
            { State = new ScheduleState { Note = "weekday check" } },
            new ScheduleOptions { Memo = new Dictionary<string, object> { [AgentSchedules.OwnerMemo] = "agent1" } });

        var (detail, raw) = await GetAsync($"/api/schedules/{ns}/{Uri.EscapeDataString(id)}");

        Assert.Equal("30 9 * * 1-5", detail.GetProperty("cronExpression").GetString());
        Assert.Equal("Asia/Tokyo", detail.GetProperty("timeZone").GetString());
        Assert.Equal("agent1", detail.GetProperty("owner").GetString());
        Assert.Equal("queue1", detail.GetProperty("taskQueue").GetString());
        Assert.True(detail.GetProperty("recurring").GetBoolean());
        Assert.False(detail.GetProperty("limitedActions").GetBoolean());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("remainingActions").ValueKind);
        Assert.Equal("Skip", detail.GetProperty("overlapPolicy").GetString());
        Assert.Equal(0, detail.GetProperty("numActions").GetInt64());
        Assert.Equal(5, detail.GetProperty("nextRunTimes").GetArrayLength());
        Assert.Equal(JsonValueKind.String, detail.GetProperty("createdAt").ValueKind);
        Assert.Equal("Check the queue.\nReport anything stuck.", detail.GetProperty("input").GetProperty("TaskDescription").GetString());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("inputError").ValueKind);
        Assert.DoesNotContain("dataConverter", raw, StringComparison.OrdinalIgnoreCase);

        var listed = await ListedAsync(id);
        Assert.Equal("30 9 * * 1-5", listed.GetProperty("cronExpression").GetString());
        Assert.Equal("Asia/Tokyo", listed.GetProperty("timeZone").GetString());
        Assert.Equal("agent1", listed.GetProperty("owner").GetString());
        Assert.Equal("weekday check", listed.GetProperty("memo").GetString());
        Assert.Equal(JsonValueKind.String, listed.GetProperty("nextRunTime").ValueKind);
    }

    [Fact]
    public async Task ADailyScheduleWithSeconds_RoundTripsAsSevenFields()
    {
        var ns = _env.Client.Options.Namespace;
        var id = $"seconds-{Guid.NewGuid():N}";
        // Daily at 06:00:30: what the server parses this as is what the API must show back.
        await _env.Client.CreateScheduleAsync(id, new Schedule(
            ScheduleActionStartWorkflow.Create("SomeWorkflow", [], new WorkflowOptions(id: $"wf-{id}", taskQueue: "queue1")),
            new ScheduleSpec { CronExpressions = ["30 0 6 * * * *"] }));

        var (detail, _) = await GetAsync($"/api/schedules/{ns}/{Uri.EscapeDataString(id)}");

        Assert.Equal("30 0 6 * * * *", detail.GetProperty("cronExpression").GetString());
        var runs = detail.GetProperty("nextRunTimes").EnumerateArray().Select(t => t.GetDateTime().ToUniversalTime()).ToList();
        Assert.All(runs, t => Assert.Equal(new TimeSpan(6, 0, 30), t.TimeOfDay));
        Assert.Equal(TimeSpan.FromDays(1), runs[1] - runs[0]);
    }

    [Fact]
    public async Task ALimitedIntervalSchedule_WithABinaryInput_IsShownWithoutTheBytes()
    {
        var ns = _env.Client.Options.Namespace;
        var id = AgentSchedules.IdFor("agent2", $"interval-{Guid.NewGuid():N}");
        await _env.Client.CreateScheduleAsync(id, new Schedule(
            ScheduleActionStartWorkflow.Create("SomeWorkflow", [new byte[] { 106, 115, 111, 110 }], new WorkflowOptions(id: $"wf-{id}", taskQueue: "queue1")),
            new ScheduleSpec { Intervals = [new(TimeSpan.FromHours(6), TimeSpan.FromMinutes(5))] })
        {
            State = new ScheduleState { LimitedActions = true, RemainingActions = 3 },
        });

        var (detail, raw) = await GetAsync($"/api/schedules/{ns}/{Uri.EscapeDataString(id)}");

        Assert.Equal(JsonValueKind.Null, detail.GetProperty("cronExpression").ValueKind);
        Assert.Equal("every 6h (offset 5m)", Assert.Single(detail.GetProperty("intervals").EnumerateArray()).GetString());
        Assert.Equal("UTC", detail.GetProperty("timeZone").GetString());
        Assert.Equal("agent2", detail.GetProperty("owner").GetString());
        Assert.False(detail.GetProperty("recurring").GetBoolean());
        Assert.True(detail.GetProperty("limitedActions").GetBoolean());
        Assert.Equal(3, detail.GetProperty("remainingActions").GetInt64());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("input").ValueKind);
        Assert.Contains("binary/plain", detail.GetProperty("inputError").GetString());
        Assert.DoesNotContain("dataConverter", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[106,115", raw);
    }

    private async Task<(JsonElement Json, string Raw)> GetAsync(string path)
    {
        var response = await _http.GetAsync(path);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, raw);
        return (JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    /// <summary>The list reads the visibility store, which takes a moment to see a new schedule.</summary>
    private async Task<JsonElement> ListedAsync(string id)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            var (list, _) = await GetAsync("/api/schedules");
            var entry = list.EnumerateArray().FirstOrDefault(s => s.GetProperty("scheduleId").GetString() == id);
            if (entry.ValueKind == JsonValueKind.Object && entry.GetProperty("cronExpression").ValueKind == JsonValueKind.String)
                return entry;
            Assert.True(DateTime.UtcNow < deadline, $"schedule {id} was not listed with its cadence");
            await Task.Delay(200);
        }
    }
}
