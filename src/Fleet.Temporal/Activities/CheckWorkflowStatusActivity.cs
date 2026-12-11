using Fleet.Temporal.Mcp;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace Fleet.Temporal.Activities;

/// <summary>
/// Read-only status snapshot returned by <see cref="CheckWorkflowStatusActivity"/>.
/// </summary>
public sealed record WorkflowStatusSnapshot(
    string Status,
    bool IsTerminal,
    string? WorkflowType,
    string? RunId);

/// <summary>
/// Polls a Temporal workflow's execution status via gRPC <c>DescribeAsync</c> with zero LLM cost.
/// Used by <see cref="Workflows.Fleet.ContinuationWorkflow"/> to sleep durably until a watched
/// workflow reaches a terminal state.
/// </summary>
public sealed class CheckWorkflowStatusActivity(
    ITemporalClientFactory clientFactory,
    ILogger<CheckWorkflowStatusActivity> logger)
{
    public const string ActivityName = "CheckWorkflowStatus";

    [Activity(ActivityName)]
    public async Task<WorkflowStatusSnapshot> CheckAsync(string workflowId, string? @namespace = null)
    {
        var ns = string.IsNullOrWhiteSpace(@namespace) ? "fleet" : @namespace;
        var client = await clientFactory.GetClientAsync(ns);
        var handle = client.GetWorkflowHandle(workflowId);

        try
        {
            var desc = await handle.DescribeAsync();
            var status = desc.Status;
            var isTerminal = status is not WorkflowExecutionStatus.Running
                and not WorkflowExecutionStatus.Unspecified;

            return new WorkflowStatusSnapshot(
                Status: status.ToString(),
                IsTerminal: isTerminal,
                WorkflowType: desc.WorkflowType,
                RunId: desc.RunId);
        }
        catch (RpcException ex) when (ex.Code == RpcException.StatusCode.NotFound)
        {
            logger.LogWarning(
                "CheckWorkflowStatus: workflow {WorkflowId} not found in namespace {Namespace}",
                workflowId, ns);
            return new WorkflowStatusSnapshot(
                Status: "NotFound",
                IsTerminal: true,
                WorkflowType: null,
                RunId: null);
        }
    }
}
