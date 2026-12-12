using System.Text;
using System.Text.Json;
using Temporalio.Client.Schedules;
using Temporalio.Converters;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// What the schedule API returns for a Temporal schedule (#681). The server keeps a cron string as
/// calendar ranges plus a time zone, so the cadence is read back from those; the workflow input is
/// decoded through its data converter, never returned as an encoded payload.
/// </summary>
internal static class ScheduleView
{
    private const int NextRunTimes = 5;

    /// <summary>The list entry, from the list call alone (no describe per schedule).</summary>
    public static async Task<object> SummaryAsync(string @namespace, ScheduleListDescription s)
    {
        var (crons, intervals, timeZone) = Cadence(s.Schedule?.Spec);
        return new
        {
            scheduleId      = s.Id,
            @namespace,
            workflowType    = (s.Schedule?.Action as ScheduleListActionStartWorkflow)?.Workflow,
            cronExpression  = crons.FirstOrDefault(),
            cronExpressions = crons,
            intervals,
            timeZone,
            paused          = s.Schedule?.State?.Paused ?? false,
            memo            = s.Schedule?.State?.Note,
            owner           = await OwnerAsync(s.Id, s.Memo),
            nextRunTime     = s.Info?.NextActionTimes.Select(t => (DateTime?)t).FirstOrDefault(),
            lastRunTime     = s.Info?.RecentActions.LastOrDefault()?.ScheduledAt,
        };
    }

    /// <summary>The full description of one schedule.</summary>
    public static async Task<object> DetailAsync(string @namespace, ScheduleDescription d)
    {
        var action = d.Schedule.Action as ScheduleActionStartWorkflow;
        var state = d.Schedule.State;
        var (crons, intervals, timeZone) = Cadence(d.Schedule.Spec);
        var recent = d.Info?.RecentActions.Reverse().ToList() ?? [];
        var (input, inputError) = await DecodeInputAsync(action?.Args.FirstOrDefault());
        return new
        {
            scheduleId        = d.Id,
            @namespace,
            workflowType      = action?.Workflow,
            cronExpression    = crons.FirstOrDefault(),
            cronExpressions   = crons,
            intervals,
            timeZone,
            paused            = state.Paused,
            memo              = state.Note,
            owner             = await OwnerAsync(d.Id, d.Memo),
            taskQueue         = action?.Options.TaskQueue,
            recurring         = crons.Count + intervals.Count > 0 && !state.LimitedActions,
            limitedActions    = state.LimitedActions,
            remainingActions  = state.LimitedActions ? state.RemainingActions : (long?)null,
            overlapPolicy     = d.Schedule.Policy.Overlap.ToString(),
            numActions        = d.Info?.NumActions ?? 0,
            createdAt         = d.Info?.CreatedAt,
            lastUpdatedAt     = d.Info?.LastUpdatedAt,
            nextRunTime       = d.Info?.NextActionTimes.Select(t => (DateTime?)t).FirstOrDefault(),
            nextRunTimes      = d.Info?.NextActionTimes.Take(NextRunTimes).ToList() ?? [],
            lastRunTime       = recent.FirstOrDefault()?.ScheduledAt,
            lastRunWorkflowId = WorkflowIdOf(recent.FirstOrDefault()),
            recentActions     = recent.Select(a => new { scheduledAt = a.ScheduledAt, startedAt = a.StartedAt, workflowId = WorkflowIdOf(a) }).ToList(),
            input,
            inputError,
        };
    }

    /// <summary>The spec's cron strings and calendars as cron strings, its intervals, and its time zone (UTC when unset).</summary>
    internal static (List<string> Crons, List<string> Intervals, string TimeZone) Cadence(ScheduleSpec? spec)
    {
        if (spec is null)
            return ([], [], "UTC");
        var crons = spec.CronExpressions.Concat(spec.Calendars.Select(CalendarToCron)).ToList();
        var intervals = spec.Intervals.Select(IntervalText).ToList();
        return (crons, intervals, string.IsNullOrEmpty(spec.TimeZoneName) ? "UTC" : spec.TimeZoneName);
    }

    /// <summary>
    /// A calendar as a Temporal cron string: five fields (minute hour day-of-month month
    /// day-of-week), six with the year when one is set, and seven (second first, year last, <c>*</c>
    /// when unrestricted) when the second is not 0. Six fields are always minute..year.
    /// </summary>
    internal static string CalendarToCron(ScheduleCalendarSpec c)
    {
        var fields = new List<string>
        {
            Field(c.Minute, 0, 59), Field(c.Hour, 0, 23), Field(c.DayOfMonth, 1, 31), Field(c.Month, 1, 12), Field(c.DayOfWeek, 0, 6),
        };
        var second = Field(c.Second, 0, 59);
        var year = c.Year.Count > 0 ? Field(c.Year, int.MinValue, int.MaxValue) : null;
        if (second != "0")
        {
            fields.Insert(0, second);
            fields.Add(year ?? "*");
        }
        else if (year is not null)
        {
            fields.Add(year);
        }
        return string.Join(' ', fields);
    }

    private static string Field(IReadOnlyCollection<ScheduleRange> ranges, int min, int max) =>
        ranges.Count == 0 ? "*" : string.Join(',', ranges.Select(r =>
        {
            var end = Math.Max(r.End, r.Start);
            var span = r.Start == min && end == max ? "*" : end == r.Start ? $"{r.Start}" : $"{r.Start}-{end}";
            return r.Step > 1 ? $"{span}/{r.Step}" : span;
        }));

    internal static string IntervalText(ScheduleIntervalSpec interval) =>
        interval.Offset is { } offset && offset > TimeSpan.Zero
            ? $"every {Duration(interval.Every)} (offset {Duration(offset)})"
            : $"every {Duration(interval.Every)}";

    private static string Duration(TimeSpan t)
    {
        var text = new StringBuilder();
        if (t.Days > 0) text.Append(t.Days).Append('d');
        if (t.Hours > 0) text.Append(t.Hours).Append('h');
        if (t.Minutes > 0) text.Append(t.Minutes).Append('m');
        if (t.Seconds > 0 || text.Length == 0) text.Append(t.Seconds).Append('s');
        return text.ToString();
    }

    /// <summary>
    /// A workflow argument as JSON, through its data converter. One that does not decode to JSON is
    /// not returned; the error names its encoding instead.
    /// </summary>
    internal static async Task<(JsonElement? Value, string? Error)> DecodeInputAsync(object? arg)
    {
        if (arg is not IEncodedRawValue raw)
            return (null, arg is null ? null : "The input could not be decoded as JSON.");
        try
        {
            return (await raw.ToValueAsync<JsonElement?>(), null);
        }
        catch (Exception)
        {
            var encoding = raw.Payload.Metadata.TryGetValue("encoding", out var e) ? e.ToStringUtf8() : "none";
            return (null, $"The input could not be decoded as JSON (encoding '{encoding}').");
        }
    }

    /// <summary>The owner recorded in the memo, else the one an <c>agent:&lt;owner&gt;:</c> id names; null for neither.</summary>
    internal static async Task<string?> OwnerAsync(string id, IReadOnlyDictionary<string, IEncodedRawValue>? memo)
    {
        if (memo is not null && memo.TryGetValue(AgentSchedules.OwnerMemo, out var raw))
        {
            try
            {
                if (await raw.ToValueAsync<string>() is { } owner && !string.IsNullOrWhiteSpace(owner))
                    return owner;
            }
            catch (Exception) { }
        }

        var prefix = AgentSchedules.IdPrefix.Length;
        var end = id.StartsWith(AgentSchedules.IdPrefix, StringComparison.Ordinal) ? id.IndexOf(':', prefix) : -1;
        return end > prefix ? id[prefix..end] : null;
    }

    private static string? WorkflowIdOf(ScheduleActionResult? result) =>
        (result?.Action as ScheduleActionExecutionStartWorkflow)?.WorkflowId;
}
