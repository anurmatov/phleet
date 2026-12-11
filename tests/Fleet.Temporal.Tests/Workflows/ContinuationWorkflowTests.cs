using System.Collections.Concurrent;
using System.Text.Json;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Models;
using Fleet.Temporal.Workflows.Fleet;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Testing;
using Temporalio.Worker;

namespace Fleet.Temporal.Tests.Workflows;

public sealed class ContinuationWorkflowTests
{
    private sealed class StubContinuationActivities
    {
        public ConcurrentQueue<WorkflowStatusSnapshot> Statuses { get; } = new();
        public List<(string Target, string Instruction, string TaskId)> Delegations { get; } = [];
        public string CtoAgent { get; set; } = "acto";

        [Activity("LoadWorkflowConfig")]
        public JsonElement LoadConfig() =>
            JsonSerializer.SerializeToElement(new { CtoAgent });

        [Activity(CheckWorkflowStatusActivity.ActivityName)]
        public WorkflowStatusSnapshot CheckStatus(string workflowId, string? @namespace) =>
            Statuses.TryDequeue(out var next)
                ? next
                : new WorkflowStatusSnapshot("Completed", true, "UwePrImplementationWorkflow", "run-1");

        [Activity(DelegateToAgentActivity.ActivityName)]
        public AgentTaskResult Delegate(
            string target, string instruction, string taskId, bool retryOnIncomplete, int maxRetries, int budget)
        {
            Delegations.Add((target, instruction, taskId));
            return new AgentTaskResult("opened fleet bump PR #1380", "completed");
        }
    }

    [Fact]
    public async Task RunAsync_PollsUntilCompleted_ThenWakesDefaultCtoWithInstruction()
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var acts = new StubContinuationActivities();
        acts.Statuses.Enqueue(new WorkflowStatusSnapshot("Running", false, "UwePrImplementationWorkflow", "run-1"));
        acts.Statuses.Enqueue(new WorkflowStatusSnapshot("Running", false, "UwePrImplementationWorkflow", "run-1"));
        acts.Statuses.Enqueue(new WorkflowStatusSnapshot("Completed", true, "UwePrImplementationWorkflow", "run-1"));

        using var worker = new TemporalWorker(
            env.Client,
            new TemporalWorkerOptions("test")
                .AddAllActivities(acts)
                .AddWorkflow<ContinuationWorkflow>());

        await worker.ExecuteAsync(async () =>
        {
            var input = new ContinuationWorkflowInput(
                WatchWorkflowId: "pr-impl-644",
                OnCompletedInstruction: "Open the fleet submodule bump PR for phleet #644.",
                PollIntervalSeconds: 15);
            var result = await env.Client.ExecuteWorkflowAsync(
                (ContinuationWorkflow wf) => wf.RunAsync(input),
                new WorkflowOptions(id: "cont-644", taskQueue: "test"));

            Assert.Equal("pr-impl-644", result.WatchWorkflowId);
            Assert.Equal("Completed", result.WatchedStatus);
            Assert.Equal("acto", result.TargetAgent);
            Assert.True(result.ContinuationDispatched);
            Assert.Equal("completed", result.ContinuationStatus);

            var call = Assert.Single(acts.Delegations);
            Assert.Equal("acto", call.Target);
            Assert.Contains("Act on it now", call.Instruction);
            Assert.Contains("Open the fleet submodule bump PR for phleet #644.", call.Instruction);
            Assert.Equal("cont-644/continue", call.TaskId);
        });
    }

    [Fact]
    public async Task RunAsync_WhenWatchedWorkflowFails_WakesTargetWithFailureInstruction()
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var acts = new StubContinuationActivities();
        acts.Statuses.Enqueue(new WorkflowStatusSnapshot("Failed", true, "UwePrImplementationWorkflow", "run-2"));

        using var worker = new TemporalWorker(
            env.Client,
            new TemporalWorkerOptions("test")
                .AddAllActivities(acts)
                .AddWorkflow<ContinuationWorkflow>());

        await worker.ExecuteAsync(async () =>
        {
            var input = new ContinuationWorkflowInput(
                WatchWorkflowId: "pr-impl-645",
                OnCompletedInstruction: "Bump fleet.",
                OnFailedInstruction: "Inspect why #645 failed and restart review.",
                TargetAgent: "aops");
            var result = await env.Client.ExecuteWorkflowAsync(
                (ContinuationWorkflow wf) => wf.RunAsync(input),
                new WorkflowOptions(id: "cont-645", taskQueue: "test"));

            Assert.Equal("Failed", result.WatchedStatus);
            Assert.Equal("aops", result.TargetAgent);

            var call = Assert.Single(acts.Delegations);
            Assert.Equal("aops", call.Target);
            Assert.Contains("Inspect why #645 failed and restart review.", call.Instruction);
            Assert.DoesNotContain("Bump fleet.", call.Instruction);
        });
    }
}
