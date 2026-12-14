using System.Text.Json;
using Fleet.Shared;
using Fleet.Temporal.Engine;
using Fleet.Temporal.Models;
using Temporalio.Activities;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Converters;
using Temporalio.Testing;
using Temporalio.Worker;

namespace Fleet.Temporal.Tests.Engine;

public sealed class WorkflowTitleTests
{
    [Fact]
    public void NormalizesAndBoundsTitlesWithoutSplittingSurrogates()
    {
        Assert.Equal("add CSV export", WorkflowTitle.Normalize(" \radd\u0000\nCSV\t export  "));
        Assert.Null(WorkflowTitle.Normalize("\t\u0000 "));
        Assert.Equal(new string('a', 120), WorkflowTitle.Normalize(new string('a', 121)));
        Assert.Equal(new string('a', 119), WorkflowTitle.Normalize(new string('a', 119) + "🌱"));
        Assert.Null(WorkflowTitle.FromInput(JsonSerializer.SerializeToElement(new { Title = 1 })));
    }

    [Fact]
    public async Task AwaitedAndAbandonedChildrenGetInheritedOrExplicitTitle()
    {
        await using var env = await WorkflowEnvironment.StartTimeSkippingAsync();
        var queue = $"titles-{Guid.NewGuid():N}";
        var definitions = new Definitions();
        using var worker = new TemporalWorker(env.Client, new TemporalWorkerOptions(queue)
            .AddWorkflow<UniversalWorkflow>().AddAllActivities(typeof(Definitions), definitions));
        await worker.ExecuteAsync(async () =>
        {
            var run = await env.Client.StartWorkflowAsync("title-parent", [],
                new WorkflowOptions(queue, queue) { Memo = new Dictionary<string, object> { ["Title"] = "Parent title" } });
            await run.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var history = await run.FetchHistoryAsync();
            var starts = history.Events.Where(e => e.EventType == EventType.StartChildWorkflowExecutionInitiated)
                .Select(e => e.StartChildWorkflowExecutionInitiatedEventAttributes).ToArray();
            Assert.Equal(3, starts.Length);
            Assert.Equal("Parent title", Read(starts[0].Memo.Fields["Title"]));
            Assert.Equal("Child title", Read(starts[1].Memo.Fields["Title"]));
            Assert.Equal("Parent title", Read(starts[2].Memo.Fields["Title"]));
        });
    }

    private static string Read(Temporalio.Api.Common.V1.Payload payload) =>
        DataConverter.Default.PayloadConverter.ToValue<string>(payload);

    private sealed class Definitions
    {
        [Activity("LoadWorkflowConfig")]
        public JsonElement Config() => JsonSerializer.SerializeToElement(new { });

        [Activity("LoadWorkflowDefinition")]
        public WorkflowDefinitionModel Definition(string workflowType) => new()
        {
            Name = workflowType,
            Namespace = "default",
            TaskQueue = "test",
            Root = workflowType == "title-parent"
                ? new SequenceStep { Steps = [
                    new ChildWorkflowStep { WorkflowType = "title-child" },
                    new FireAndForgetStep { WorkflowType = "title-child", Args = new() { ["Title"] = " Child\n title " } },
                    new FireAndForgetStep { WorkflowType = "title-child" },
                ] }
                : new SetVariableStep { Vars = new() { ["_result"] = "done" } },
        };
    }
}
