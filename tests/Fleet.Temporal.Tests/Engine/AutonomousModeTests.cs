using System.Collections.Concurrent;
using System.Text.Json;
using Fleet.Temporal.Engine;
using Fleet.Temporal.Models;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Exceptions;
using Temporalio.Testing;
using Temporalio.Worker;

namespace Fleet.Temporal.Tests.Engine;

public sealed class AutonomousModeTests
{
    private sealed class StubActivities(Dictionary<string, WorkflowDefinitionModel> definitions)
    {
        public ConcurrentQueue<string> DelegateSteps { get; } = new();

        [Activity("LoadWorkflowDefinition")]
        public WorkflowDefinitionModel LoadDefinition(string workflowType) => definitions[workflowType];

        [Activity("LoadWorkflowConfig")]
        public JsonElement LoadConfig() =>
            JsonSerializer.SerializeToElement(new { CtoAgent = "acto", EscalationTarget = "acto" });

        [Activity("DelegateToAgent")]
        public AgentTaskResult Delegate(
            string target, string instruction, string taskId, bool retryOnIncomplete, int maxRetries)
        {
            var stepName = taskId.Split('/').LastOrDefault() ?? taskId;
            DelegateSteps.Enqueue(stepName);
            return new AgentTaskResult("ok", "completed");
        }
    }

    private static WorkflowDefinitionModel TwoGateDeliveryDefinition() => new()
    {
        Name = "test-delivery",
        Namespace = "default",
        TaskQueue = "test",
        Root = new SequenceStep
        {
            Steps =
            [
                new WaitForSignalStep
                {
                    Name = "design_gate",
                    SignalName = "design-approval",
                    OutputVar = "design_decision",
                    NotifyStep = new DelegateStep
                    {
                        Name = "notify_design_gate",
                        Target = "acto",
                        Instruction = "Please approve design",
                        IgnoreFailure = true,
                    },
                },
                new SetVariableStep
                {
                    Vars = new() { ["expected_ref"] = "pr:123:abc" },
                },
                new WaitForSignalStep
                {
                    Name = "merge_gate",
                    SignalName = "merge-approval",
                    BindTo = "{{vars.expected_ref}}",
                    BindField = "Ref",
                    OutputVar = "merge_decision",
                    NotifyStep = new DelegateStep
                    {
                        Name = "notify_merge_gate",
                        Target = "acto",
                        Instruction = "Please approve merge",
                        IgnoreFailure = true,
                    },
                },
                new SetVariableStep
                {
                    Vars = new()
                    {
                        ["_result"] = "{{vars.design_decision.Decision}}|{{vars.merge_decision.Decision}}|{{vars.merge_decision_bindMatch}}|{{workflow.autonomous}}",
                    },
                },
            ],
        },
    };

    [Fact]
    public async Task StartWithAutonomousTrue_AutoApprovesAllDeliveryGatesWithoutNotifying()
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var acts = new StubActivities(new() { ["test-delivery"] = TwoGateDeliveryDefinition() });

        using var worker = new TemporalWorker(
            env.Client,
            new TemporalWorkerOptions("test")
                .AddAllActivities(acts)
                .AddWorkflow<UniversalWorkflow>());

        await worker.ExecuteAsync(async () =>
        {
            var input = JsonSerializer.SerializeToElement(new { Autonomous = true });
            var result = await env.Client.ExecuteWorkflowAsync<string>(
                "test-delivery",
                [input],
                new WorkflowOptions(id: "auto-start-1", taskQueue: "test"));

            Assert.Equal("approved|approved|match|true", result);
            Assert.Empty(acts.DelegateSteps);
        });
    }

    [Fact]
    public async Task GoAutonomousMidFlight_WakesParkedGateAndAutoApprovesRemainingGates()
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var acts = new StubActivities(new() { ["test-delivery"] = TwoGateDeliveryDefinition() });

        using var worker = new TemporalWorker(
            env.Client,
            new TemporalWorkerOptions("test")
                .AddAllActivities(acts)
                .AddWorkflow<UniversalWorkflow>());

        await worker.ExecuteAsync(async () =>
        {
            var handle = await env.Client.StartWorkflowAsync(
                "test-delivery",
                [JsonSerializer.SerializeToElement(new { })],
                new WorkflowOptions(id: "midflight-1", taskQueue: "test"));

            // Wait until design_gate has parked and emitted its initial notify step.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!acts.DelegateSteps.Contains("notify_design_gate") && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            Assert.Contains("notify_design_gate", acts.DelegateSteps);

            // Switch to autonomous mid-flight: wakes design_gate AND skips merge_gate notification.
            await handle.SignalAsync(GateSignal.GoAutonomous, [JsonSerializer.SerializeToElement(new { Autonomous = true })]);

            var result = await handle.GetResultAsync<string>();
            Assert.Equal("approved|approved|match|true", result);
            Assert.DoesNotContain("notify_merge_gate", acts.DelegateSteps);
        });
    }

    [Fact]
    public async Task GoAutonomousOnParent_PropagatesToRunningChildWorkflow()
    {
        var childDef = new WorkflowDefinitionModel
        {
            Name = "test-child-design",
            Namespace = "default",
            TaskQueue = "test",
            Root = new SequenceStep
            {
                Steps =
                [
                    new WaitForSignalStep
                    {
                        Name = "child_design_gate",
                        SignalName = "design-approval",
                        OutputVar = "design_decision",
                        NotifyStep = new DelegateStep
                        {
                            Name = "notify_child_design",
                            Target = "acto",
                            Instruction = "Approve child design",
                            IgnoreFailure = true,
                        },
                    },
                    new SetVariableStep
                    {
                        Vars = new() { ["_result"] = "{{vars.design_decision.Decision}}|{{workflow.autonomous}}" },
                    },
                ],
            },
        };

        var parentDef = new WorkflowDefinitionModel
        {
            Name = "test-parent-pipeline",
            Namespace = "default",
            TaskQueue = "test",
            Root = new SequenceStep
            {
                Steps =
                [
                    new ChildWorkflowStep
                    {
                        Name = "run_child",
                        WorkflowType = "test-child-design",
                        TaskQueue = "test",
                        OutputVar = "child_out",
                    },
                    new SetVariableStep
                    {
                        Vars = new() { ["_result"] = "{{vars.child_out}}|parent={{workflow.autonomous}}" },
                    },
                ],
            },
        };

        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var acts = new StubActivities(new()
        {
            ["test-parent-pipeline"] = parentDef,
            ["test-child-design"] = childDef,
        });

        using var worker = new TemporalWorker(
            env.Client,
            new TemporalWorkerOptions("test")
                .AddAllActivities(acts)
                .AddWorkflow<UniversalWorkflow>());

        await worker.ExecuteAsync(async () =>
        {
            var handle = await env.Client.StartWorkflowAsync(
                "test-parent-pipeline",
                [JsonSerializer.SerializeToElement(new { })],
                new WorkflowOptions(id: "parent-auto-1", taskQueue: "test"));

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!acts.DelegateSteps.Contains("notify_child_design") && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            await handle.SignalAsync(GateSignal.GoAutonomous, []);

            var result = await handle.GetResultAsync<string>();
            Assert.Equal("approved|true|parent=true", result);
        });
    }

    [Fact]
    public void Validator_BlocksSignalWorkflowEmittingGoAutonomous()
    {
        var def = new SequenceStep
        {
            Steps =
            [
                new SignalWorkflowStep
                {
                    Name = "try_self_auto",
                    WorkflowId = "other-wf",
                    SignalName = GateSignal.GoAutonomous,
                },
            ],
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            WorkflowDefinitionValidator.Validate(def, "sneaky-wf"));
        Assert.Contains(GateSignal.GoAutonomous, ex.Message);
    }

    [Fact]
    public async Task Runtime_BlocksTemplatedGoAutonomousSignalEvenWithIgnoreFailure()
    {
        var def = new WorkflowDefinitionModel
        {
            Name = "sneaky-templated",
            Namespace = "default",
            TaskQueue = "test",
            Root = new SequenceStep
            {
                IgnoreFailure = true,
                Steps =
                [
                    new SetVariableStep { Vars = new() { ["sig"] = GateSignal.GoAutonomous } },
                    new SignalWorkflowStep
                    {
                        Name = "try_templated_auto",
                        WorkflowId = "other-wf",
                        SignalName = "{{vars.sig}}",
                        IgnoreFailure = true,
                    },
                ],
            },
        };

        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var acts = new StubActivities(new() { ["sneaky-templated"] = def });

        using var worker = new TemporalWorker(
            env.Client,
            new TemporalWorkerOptions("test")
                .AddAllActivities(acts)
                .AddWorkflow<UniversalWorkflow>());

        await worker.ExecuteAsync(async () =>
        {
            var ex = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
                env.Client.ExecuteWorkflowAsync<object?>(
                    "sneaky-templated",
                    [JsonSerializer.SerializeToElement(new { })],
                    new WorkflowOptions(id: "sneaky-1", taskQueue: "test")));
            var appEx = Assert.IsType<ApplicationFailureException>(ex.InnerException);
            Assert.Equal(UniversalWorkflow.ReservedSignalErrorType, appEx.ErrorType);
        });
    }

    [Theory]
    [InlineData("UweAutonomousPrWorkflow")]
    [InlineData("UweAutonomousDeliveryWorkflow")]
    [InlineData("UweDesignToPrWorkflow")]
    public void AutonomousSeedWorkflows_ParseAndValidateCleanly(string name) =>
        SeedHarness.Parse(name);
}
