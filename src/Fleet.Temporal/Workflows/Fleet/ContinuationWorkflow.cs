using System.Text.Json;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Models;
using Microsoft.Extensions.Logging;
using Temporalio.Workflows;

namespace Fleet.Temporal.Workflows.Fleet;

/// <summary>
/// Input for <see cref="ContinuationWorkflow"/>.
/// Binds a concrete follow-up action to another Temporal workflow's completion so multi-step
/// commitments (e.g., "after phleet PR #644 merges, open the fleet submodule bump PR") never get
/// dropped between agent chat turns.
/// </summary>
public sealed record ContinuationWorkflowInput(
    string WatchWorkflowId,
    string OnCompletedInstruction,
    string? OnFailedInstruction = null,
    string? TargetAgent = null,
    string? WatchNamespace = null,
    int PollIntervalSeconds = 30,
    int MaxWaitHours = 72);

/// <summary>
/// Result produced when <see cref="ContinuationWorkflow"/> finishes.
/// </summary>
public sealed record ContinuationWorkflowResult(
    string WatchWorkflowId,
    string WatchedStatus,
    string TargetAgent,
    bool ContinuationDispatched,
    string? ContinuationStatus);

/// <summary>
/// Compiled durable continuation workflow.
/// Sleeps at zero compute cost via Temporal timers while polling <c>WatchWorkflowId</c>'s status
/// via <see cref="CheckWorkflowStatusActivity"/>, then immediately wakes <c>TargetAgent</c>
/// (defaulting to the configured CTO agent) with an "Act on it now" delegation turn once the
/// watched workflow closes.
/// </summary>
[Workflow]
public class ContinuationWorkflow
{
    private static readonly ActivityOptions CheckStatusOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    private static readonly ActivityOptions LoadConfigOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(15),
        RetryPolicy = new() { MaximumAttempts = 3 },
    };

    private static readonly ActivityOptions DelegateOptions = new()
    {
        StartToCloseTimeout = TimeSpan.FromMinutes(62), // 60 min continuation turn + 2 min buffer
        HeartbeatTimeout = TimeSpan.FromMinutes(2),
        RetryPolicy = new() { MaximumAttempts = 1 },
    };

    [WorkflowRun]
    public async Task<ContinuationWorkflowResult> RunAsync(ContinuationWorkflowInput input)
    {
        if (string.IsNullOrWhiteSpace(input.WatchWorkflowId))
            throw new ArgumentException("WatchWorkflowId is required.", nameof(input));
        if (string.IsNullOrWhiteSpace(input.OnCompletedInstruction))
            throw new ArgumentException("OnCompletedInstruction is required.", nameof(input));

        var watchNs = string.IsNullOrWhiteSpace(input.WatchNamespace)
            ? Workflow.Info.Namespace
            : input.WatchNamespace;
        var pollSeconds = Math.Clamp(input.PollIntervalSeconds <= 0 ? 30 : input.PollIntervalSeconds, 10, 300);
        var maxWaitHours = Math.Clamp(input.MaxWaitHours <= 0 ? 72 : input.MaxWaitHours, 1, 336);
        var deadline = Workflow.UtcNow + TimeSpan.FromHours(maxWaitHours);

        var targetAgent = input.TargetAgent;
        if (string.IsNullOrWhiteSpace(targetAgent))
        {
            var config = await Workflow.ExecuteActivityAsync<JsonElement>(
                "LoadWorkflowConfig",
                Array.Empty<object?>(),
                LoadConfigOptions);
            targetAgent = config.TryGetProperty("CtoAgent", out var ctoProp) && ctoProp.ValueKind == JsonValueKind.String
                ? ctoProp.GetString()
                : null;
        }

        if (string.IsNullOrWhiteSpace(targetAgent))
            throw new InvalidOperationException("TargetAgent is not specified and CtoAgent is not configured.");

        WorkflowStatusSnapshot snapshot;
        while (true)
        {
            snapshot = await Workflow.ExecuteActivityAsync<WorkflowStatusSnapshot>(
                CheckWorkflowStatusActivity.ActivityName,
                new object?[] { input.WatchWorkflowId, watchNs },
                CheckStatusOptions);

            if (snapshot.IsTerminal)
                break;

            if (Workflow.UtcNow >= deadline)
            {
                snapshot = snapshot with { Status = "WaitTimedOut", IsTerminal = true };
                break;
            }

            await Workflow.DelayAsync(TimeSpan.FromSeconds(pollSeconds));
        }

        var succeeded = string.Equals(snapshot.Status, "Completed", StringComparison.OrdinalIgnoreCase);
        var instructionBody = succeeded
            ? input.OnCompletedInstruction
            : !string.IsNullOrWhiteSpace(input.OnFailedInstruction)
                ? input.OnFailedInstruction
                : $"Watched workflow '{input.WatchWorkflowId}' ({snapshot.WorkflowType ?? "unknown"}) closed with status '{snapshot.Status}' instead of Completed. Inspect the workflow outcome and decide how to proceed (retry, fix, or report to the primary human).";

        var fullInstruction =
            $"[durable continuation]\n" +
            $"Watched workflow: {input.WatchWorkflowId} (namespace={watchNs}, type={snapshot.WorkflowType ?? "unknown"}, status={snapshot.Status})\n\n" +
            $"This turn is where the scheduled follow-up continues — no other message will start it. Act on it now:\n" +
            $"{instructionBody}";

        var taskId = $"{Workflow.Info.WorkflowId}/continue";
        var result = await Workflow.ExecuteActivityAsync<AgentTaskResult>(
            DelegateToAgentActivity.ActivityName,
            new object?[]
            {
                targetAgent,
                fullInstruction,
                taskId,
                true,  // retryOnIncomplete
                3,     // maxIncompleteRetries
                0,     // agentBudgetSeconds (default)
            },
            DelegateOptions);

        Workflow.Logger.LogInformation(
            "ContinuationWorkflow {WorkflowId}: watched={Watched} status={Status} target={Target} delegateStatus={DelegateStatus}",
            Workflow.Info.WorkflowId, input.WatchWorkflowId, snapshot.Status, targetAgent, result?.Status ?? "unknown");

        return new ContinuationWorkflowResult(
            WatchWorkflowId: input.WatchWorkflowId,
            WatchedStatus: snapshot.Status,
            TargetAgent: targetAgent,
            ContinuationDispatched: true,
            ContinuationStatus: result?.Status);
    }
}
