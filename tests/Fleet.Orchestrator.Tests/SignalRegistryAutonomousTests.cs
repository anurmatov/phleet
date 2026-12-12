using System.Text.Json;
using Fleet.Orchestrator.Models;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Services.Push;

namespace Fleet.Orchestrator.Tests;

public sealed class SignalRegistryAutonomousTests
{
    [Fact]
    public void GoAutonomous_IsMarkedAsOptionalControlSignal_AndRealGatesAreHumanGates()
    {
        var allSignals = SignalRegistry.All.Values.SelectMany(defs => defs).ToList();

        var goAutonomousDefs = allSignals.Where(s => s.Name == GateSignal.GoAutonomous).ToList();
        Assert.NotEmpty(goAutonomousDefs);
        Assert.All(goAutonomousDefs, s => Assert.False(s.IsHumanGate));

        var gateDefs = allSignals.Where(s => s.Name != GateSignal.GoAutonomous).ToList();
        Assert.NotEmpty(gateDefs);
        Assert.All(gateDefs, s => Assert.True(s.IsHumanGate));
    }

    [Fact]
    public void PushWaitingSignals_NeverIncludesGoAutonomous()
    {
        var nonAutoRunning = new WorkflowSummary(
            WorkflowId: "wf-1",
            RunId: "run-1",
            WorkflowType: "UwePrImplementationWorkflow",
            Namespace: "fleet",
            TaskQueue: "fleet",
            Status: "Running",
            StartTime: DateTimeOffset.UtcNow,
            Phase: "implementing",
            Autonomous: false);

        Assert.Empty(PushEventDetector.WaitingSignals(nonAutoRunning));

        var mergeApproval = nonAutoRunning with { Phase = "merge-approval" };
        var waiting = PushEventDetector.WaitingSignals(mergeApproval).Select(s => s.Name).ToList();
        Assert.Equal([GateSignal.MergeApproval], waiting);
    }

    [Fact]
    public void WorkflowSummary_AutonomousDefaultsFalse_AndSerializesAsCamelCase()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var defaultRun = new WorkflowSummary(
            WorkflowId: "wf-default",
            RunId: "run-1",
            WorkflowType: "UwePrImplementationWorkflow",
            Namespace: "fleet",
            TaskQueue: "fleet",
            Status: "Running",
            StartTime: DateTimeOffset.UtcNow);
        Assert.False(defaultRun.Autonomous);

        var autoRun = defaultRun with { Autonomous = true };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(autoRun, opts));
        Assert.True(doc.RootElement.GetProperty("autonomous").GetBoolean());
    }
}
