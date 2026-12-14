using System.Text.Json;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>#750: a run started with a start delay carries when it fires; any other run carries nothing.</summary>
public sealed class WorkflowExecutionTimeTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ADelayedRun_KeepsItsExecutionTime()
    {
        var fires = Start.AddDays(27);
        Assert.Equal(fires, TemporalPollerService.DelayedExecutionTime(Start, fires));
    }

    [Fact]
    public void ARunThatFiredOnStart_HasNoExecutionTime()
    {
        Assert.Null(TemporalPollerService.DelayedExecutionTime(Start, Start));
        Assert.Null(TemporalPollerService.DelayedExecutionTime(Start, null));
        Assert.Null(TemporalPollerService.DelayedExecutionTime(Start, Start.AddSeconds(-1)));
    }

    [Fact]
    public void ExecutionTime_IsOptional_AndSerializesAsCamelCase()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var run = new WorkflowSummary("wf-1", "run-1", "TaskDelegationWorkflow", "fleet", "fleet", "Running", Start);
        Assert.Null(run.ExecutionTime);

        using (var normal = JsonDocument.Parse(JsonSerializer.Serialize(run, opts)))
            Assert.Equal(JsonValueKind.Null, normal.RootElement.GetProperty("executionTime").ValueKind);

        var delayed = run with { ExecutionTime = Start.AddHours(4) };
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(delayed, opts)))
            Assert.Equal(Start.AddHours(4), doc.RootElement.GetProperty("executionTime").GetDateTimeOffset());

        // A payload from an orchestrator without the field still reads.
        var older = JsonSerializer.Deserialize<WorkflowSummary>(
            """{"workflowId":"wf-1","runId":"run-1","workflowType":"T","namespace":"fleet","taskQueue":null,"status":"Running","startTime":"2026-12-14T10:00:00+00:00"}""",
            opts)!;
        Assert.Null(older.ExecutionTime);
    }
}
