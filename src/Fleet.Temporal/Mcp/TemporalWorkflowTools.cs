using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Engine;
using ModelContextProtocol.Server;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Fleet.Shared;
using Fleet.Shared.Mcp;

namespace Fleet.Temporal.Mcp;

[McpServerToolType]
public sealed class TemporalWorkflowTools(
    ITemporalClientFactory clientFactory,
    WorkflowTypeRegistry registry,
    CtoAgentConfigService ctoAgentConfig,
    IWorkflowGateStateReader gateStateReader,
    IHttpContextAccessor httpContextAccessor,
    ILogger<TemporalWorkflowTools> logger,
    IScheduleManagerLookup scheduleManagers)
{
    private const string DefaultNamespace = "fleet";
    internal const int MaxStartDelaySeconds = 31_536_000; // 365 days
    private const string MergeApprovalSignal = GateSignal.MergeApproval;
    private const string DesignApprovalSignal = GateSignal.DesignApproval;
    private const string DocReviewSignal = GateSignal.DocReview;
    private const string ChangesRequestedDecision = "changes_requested";
    private const string RejectedDecision = "rejected";

    private static readonly string[] CtoNonApprovalDecisions = [ChangesRequestedDecision, RejectedDecision];

    /// <summary>
    /// CEO-only gates on which the configured CTO agent may send non-approval decisions
    /// (<c>changes_requested</c> or <c>rejected</c>) with a nonblank Comment.
    ///
    /// Deliberately private to this MCP tool and NOT a member of <see cref="CeoGateSignals"/>:
    /// definitions are agent-authored, so any engine path to a reserved signal would let an agent
    /// approve its own work (#280).
    /// </summary>
    private static readonly string[] FeedbackEligibleGates = [MergeApprovalSignal, DesignApprovalSignal, DocReviewSignal];

    /// <summary>
    /// Signals that are exclusively for CEO approval, apart from the narrow CTO changes-requested exception.
    /// All other uses of these gates must go through the fleet dashboard (orchestrator REST API), which is auth-gated.
    ///
    /// The names live in <see cref="CeoGateSignals"/> because the workflow engine enforces the same
    /// list against <c>signal_workflow</c> steps — two copies of a security list is a list that
    /// drifts, and the drift would be silent until someone approved their own work through the
    /// half that was not updated (#280).
    /// </summary>
    private static bool IsCeoOnlySignal(string signalName) => CeoGateSignals.IsReserved(signalName);

    /// <summary>
    /// The workflow types an agent may put on a schedule (#670): the seeded self-delegation types,
    /// whose only delegation target is <c>input.TargetAgent</c>. Every other type stays operator-only.
    /// </summary>
    private static readonly string[] AgentSchedulableWorkflowTypes = ["FireAndForgetTaskWorkflow", "TaskDelegationWorkflow"];

    /// <summary>
    /// Schedule memo key holding the agent that created the schedule (#670). Written only by
    /// <see cref="CreateScheduleAsync"/>, from the verified caller and never from a tool argument.
    /// </summary>
    internal const string ScheduleOwnerMemo = AgentSchedules.OwnerMemo;

    [McpServerTool(Name = "temporal_start_workflow")]
    [Description("Start a new Temporal workflow execution. Returns workflowId and runId. IMPORTANT: use 'input' (not 'args') to pass workflow arguments — 'args' is for temporal_signal_workflow only. Optional id_reuse_policy: allow_duplicate (default) or reject_duplicate. Optional start_delay_seconds delays execution once without creating a schedule.")]
    public async Task<string> StartWorkflowAsync(
        [Description("Registered workflow type name (e.g. ConsensusReviewWorkflow, AuthTokenRefreshWorkflow)")] string workflow_type,
        [Description("Optional custom workflow ID. Auto-generated as '{type}-{timestamp}' if omitted.")] string? workflow_id = null,
        [Description("Workflow-specific input as a JSON object string. Schema depends on workflow type — use temporal_list_workflow_types to check. NOTE: this parameter is called 'input', not 'args'.")] string? input = null,
        [Description("Task queue name. Defaults to namespace name if omitted.")] string? task_queue = null,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace,
        [Description("Workflow ID reuse: allow_duplicate (default) or reject_duplicate.")] string id_reuse_policy = "allow_duplicate",
        [Description("Optional delay in seconds before the workflow starts executing (0 or omitted starts immediately; max 31536000 / 365 days). Runs once with no schedule to clean up.")] int? start_delay_seconds = null,
        [Description("Optional dashboard title (up to 120 characters). Do not include secrets.")] string? title = null)
    {
        if (id_reuse_policy is not ("allow_duplicate" or "reject_duplicate"))
            return "Error: unknown id_reuse_policy. Use allow_duplicate or reject_duplicate.";
        if (start_delay_seconds is < 0 or > MaxStartDelaySeconds)
            return $"Error: start_delay_seconds must be between 0 and {MaxStartDelaySeconds} (365 days).";
        var startDelay = start_delay_seconds is > 0 ? TimeSpan.FromSeconds(start_delay_seconds.Value) : (TimeSpan?)null;
        task_queue ??= @namespace;
        var id = workflow_id ?? $"{workflow_type}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        object? inputObj = null;
        if (!string.IsNullOrWhiteSpace(input))
        {
            try
            {
                inputObj = JsonSerializer.Deserialize<JsonElement>(input);
            }
            catch (JsonException ex)
            {
                return $"Error: invalid JSON in input — {ex.Message}";
            }
        }

        // Validate: if this workflow type is registered and has required fields, reject empty input early.
        if (inputObj is null)
        {
            var allTypes = await registry.GetAllAsync();
            var knownType = allTypes.FirstOrDefault(t =>
                string.Equals(t.Name, workflow_type, StringComparison.OrdinalIgnoreCase));
            if (knownType is not null)
            {
                var requiredFields = GetRequiredFields(knownType.InputSchema);
                if (requiredFields.Count > 0)
                {
                    return $"Error: workflow '{workflow_type}' requires input but none was provided. " +
                           $"Required fields: {string.Join(", ", requiredFields)}. " +
                           $"Pass workflow arguments via the 'input' parameter (not 'args' — that is for temporal_signal_workflow). " +
                           $"Use temporal_list_workflow_types to see the full input schema.";
                }
            }
        }

        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var humanInputRequest = HumanInputRequestContract.IsWorkflowType(workflow_type);
            var displayTitle = title is null && inputObj is JsonElement inputElement
                ? WorkflowTitle.FromInput(inputElement) : WorkflowTitle.Normalize(title);
            Dictionary<string, object>? memo = displayTitle is null ? null : new() { [WorkflowTitle.MemoKey] = displayTitle };
            string? requester = null;
            if (humanInputRequest)
            {
                workflow_type = HumanInputRequestContract.WorkflowType;
                requester = AgentCallerHttp.AgentNameOf(httpContextAccessor);
                inputObj = HumanInputRequestContract.Enrich(inputObj is JsonElement element ? element : default,
                    requester, workflow_id, @namespace, task_queue, client.Options.DataConverter.PayloadConverter);
                (memo ??= new())[HumanInputRequestContract.OriginMemo] = ((JsonElement)inputObj).GetProperty("Origin");
                id_reuse_policy = "reject_duplicate";
            }
            var handle = await client.StartWorkflowAsync(
                workflow_type,
                inputObj is null ? [] : [inputObj],
                new WorkflowOptions(id: id, taskQueue: task_queue)
                {
                    IdReusePolicy = id_reuse_policy == "reject_duplicate" ? WorkflowIdReusePolicy.RejectDuplicate : WorkflowIdReusePolicy.AllowDuplicate,
                    StartDelay = startDelay,
                    Memo = memo
                });

            var response = new Dictionary<string, object?>
            {
                ["workflowId"] = handle.Id,
                ["runId"] = handle.ResultRunId,
                ["workflowType"] = workflow_type,
                ["namespace"] = @namespace,
                ["status"] = "started"
            };
            if (startDelay is not null)
                response["startDelaySeconds"] = start_delay_seconds!.Value;
            if (humanInputRequest)
                response["instruction"] = "End this initiating turn now; the exact-run decision will be reported separately. Do not execute from callback prose.";
            return JsonSerializer.Serialize(response);
        }
        catch (Exception ex)
        {
            return $"Error starting workflow: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_get_workflow_status")]
    [Description("Get current status and metadata of a workflow execution.")]
    public async Task<string> GetWorkflowStatusAsync(
        [Description("Workflow ID to query")] string workflow_id,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = client.GetWorkflowHandle(workflow_id);
            var desc = await handle.DescribeAsync();

            return JsonSerializer.Serialize(new
            {
                workflowId = desc.Id,
                runId = desc.RunId,
                workflowType = desc.WorkflowType,
                status = desc.Status.ToString(),
                startTime = desc.StartTime,
                closeTime = desc.CloseTime,
                historyLength = desc.HistoryLength
            });
        }
        catch (Exception ex)
        {
            return $"Error getting workflow status: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_list_workflows")]
    [Description("List workflow executions with optional filtering by status or Temporal visibility query.")]
    public async Task<string> ListWorkflowsAsync(
        [Description("Optional Temporal visibility query (e.g. WorkflowType=\"UwePrImplementationWorkflow\")")] string? query = null,
        [Description("Filter by status: running, completed, failed, cancelled, terminated")] string? status = null,
        [Description("Maximum number of results to return. Default: 20")] int limit = 20,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var visibilityQuery = BuildVisibilityQuery(query, status);

            var results = new List<object>();
            await foreach (var wf in client.ListWorkflowsAsync(visibilityQuery))
            {
                results.Add(new
                {
                    workflowId = wf.Id,
                    runId = wf.RunId,
                    workflowType = wf.WorkflowType,
                    status = wf.Status.ToString(),
                    startTime = wf.StartTime
                });

                if (results.Count >= limit)
                    break;
            }

            return JsonSerializer.Serialize(results);
        }
        catch (Exception ex)
        {
            return $"Error listing workflows: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_signal_workflow")]
    [Description(
        "Send a signal to a running workflow. " +
        "Operational signals (agents may send directly): " +
        "(1) 'human-review' — {\"Decision\":\"approved|changes_requested|rejected\",\"Comment\":\"...\"}. " +
        "(2) 'escalation-decision' — {\"Decision\":\"retry|skip|continue\",\"UpdatedInstruction\":\"...\"}. " +
        "(3) 'go-autonomous' (configured CTO only) — switches a running delivery workflow and its children to autonomous mode so delivery gates resolve automatically without waiting on a human. " +
        "CEO approval gates ('merge-approval', 'doc-review', 'design-approval', 'advisory-review', 'acceptance-decision', 'request-approval', 'request-input'): " +
        "Approvals on these gates are CEO-only via the fleet dashboard. " +
        "Exception for the configured CTO agent: on 'merge-approval', 'design-approval', and 'doc-review', the CTO may directly send Decision 'changes_requested' or 'rejected' with a nonblank Comment. " +
        "'design-approval' feedback requires the workflow to be Running at Phase 'design-approval'.")]
    public async Task<string> SignalWorkflowAsync(
        [Description("Workflow ID to signal")] string workflow_id,
        [Description("Signal name (e.g. human-review, go-autonomous, design-approval, merge-approval)")] string signal_name,
        [Description("Signal payload as a JSON object string. For CTO non-approval feedback on design-approval/merge-approval/doc-review: {\"Decision\":\"changes_requested|rejected\",\"Comment\":\"required feedback\"}. For 'go-autonomous': optional {\"Comment\":\"reason\"} or empty.")] string? args = null,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        // Matched case-insensitively and untrimmed, so a padded name falls through
        // to the reserved-list refusal below instead of reaching the exception.
        var feedbackGate = Array.Find(
            FeedbackEligibleGates,
            gate => string.Equals(signal_name, gate, StringComparison.OrdinalIgnoreCase));

        if (feedbackGate is not null)
        {
            var caller = AgentCallerHttp.AgentNameOf(httpContextAccessor);
            var configuredCto = ctoAgentConfig.GetCtoAgent();
            JsonElement? argsElement = null;

            if (!string.IsNullOrWhiteSpace(args))
            {
                try
                {
                    argsElement = JsonSerializer.Deserialize<JsonElement>(args);
                }
                catch (JsonException ex)
                {
                    LogBlockedFeedback(feedbackGate, workflow_id, signal_name, "unavailable", caller);
                    return $"Error: invalid JSON in args — {ex.Message}";
                }
            }

            var decision = GetStringProperty(argsElement, "Decision");
            string? blockReason = null;

            if (string.IsNullOrWhiteSpace(configuredCto))
                blockReason = "the configured CTO agent is not configured";
            else if (string.IsNullOrWhiteSpace(caller))
                blockReason = "the caller identity is unresolved";
            else if (!string.Equals(caller, configuredCto, StringComparison.OrdinalIgnoreCase))
                blockReason = "the caller is not the configured CTO agent";
            else if (argsElement is not { ValueKind: JsonValueKind.Object })
                blockReason = "the payload must be a JSON object";
            // This comparison is deliberately case-sensitive. Widening it would expand the CEO-only exception.
            else if (!CtoNonApprovalDecisions.Contains(decision, StringComparer.Ordinal))
                blockReason = $"Decision must be '{ChangesRequestedDecision}' or '{RejectedDecision}'";
            else if (string.IsNullOrWhiteSpace(GetStringProperty(argsElement, "Comment")))
                blockReason = "Comment must be a nonblank string";

            if (blockReason is not null)
            {
                LogBlockedFeedback(feedbackGate, workflow_id, signal_name, decision, caller);
                return FeedbackBlockedError(feedbackGate, blockReason);
            }

            try
            {
                var client = await clientFactory.GetClientAsync(@namespace);
                var handle = client.GetWorkflowHandle(workflow_id);

                // design-approval only. merge-approval gets no describe and stays byte-identical.
                if (feedbackGate == DesignApprovalSignal)
                {
                    var gateBlockReason = await GetDesignGateBlockReasonAsync(handle);
                    if (gateBlockReason is not null)
                    {
                        LogBlockedFeedback(feedbackGate, workflow_id, signal_name, decision, caller);
                        return FeedbackBlockedError(feedbackGate, gateBlockReason);
                    }
                }

                LogAllowedFeedback(feedbackGate, workflow_id, signal_name, decision, caller);
                await handle.SignalAsync(feedbackGate, [argsElement.GetValueOrDefault()]);

                return JsonSerializer.Serialize(new
                {
                    workflowId = workflow_id,
                    signalName = feedbackGate,
                    status = "signalled"
                });
            }
            catch (Exception ex)
            {
                return $"Error signalling workflow: {ex.Message}";
            }
        }

        if (GateSignal.IsGoAutonomous(signal_name))
        {
            var caller = AgentCallerHttp.AgentNameOf(httpContextAccessor);
            var configuredCto = ctoAgentConfig.GetCtoAgent();

            if (string.IsNullOrWhiteSpace(configuredCto)
                || string.IsNullOrWhiteSpace(caller)
                || !string.Equals(caller, configuredCto, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Blocked go-autonomous signal for workflow {WorkflowId}; caller={Caller}",
                    workflow_id,
                    string.IsNullOrWhiteSpace(caller) ? "unresolved" : caller);
                return $"Error: '{GateSignal.GoAutonomous}' may only be sent by the configured CTO agent via this tool or from the fleet dashboard.";
            }

            object? autoArgs = null;
            if (!string.IsNullOrWhiteSpace(args))
            {
                try { autoArgs = JsonSerializer.Deserialize<JsonElement>(args); }
                catch (JsonException ex) { return $"Error: invalid JSON in args — {ex.Message}"; }
            }

            try
            {
                var client = await clientFactory.GetClientAsync(@namespace);
                var handle = client.GetWorkflowHandle(workflow_id);
                logger.LogInformation(
                    "Allowed go-autonomous signal for workflow {WorkflowId}; caller={Caller}",
                    workflow_id, caller);
                await handle.SignalAsync(GateSignal.GoAutonomous, autoArgs is null ? [] : [autoArgs]);
                return JsonSerializer.Serialize(new
                {
                    workflowId = workflow_id,
                    signalName = GateSignal.GoAutonomous,
                    status = "signalled"
                });
            }
            catch (Exception ex)
            {
                return $"Error signalling workflow: {ex.Message}";
            }
        }

        if (IsCeoOnlySignal(signal_name))
        {
            return $"Error: '{signal_name}' is a CEO-only gate and cannot be sent via the MCP tool. " +
                   "Use the fleet dashboard to send this signal. " +
                   $"CEO-only signals: {CeoGateSignals.Joined}.";
        }

        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = client.GetWorkflowHandle(workflow_id);

            object? argsObj = null;
            if (!string.IsNullOrWhiteSpace(args))
            {
                try
                {
                    argsObj = JsonSerializer.Deserialize<JsonElement>(args);
                }
                catch (JsonException ex)
                {
                    return $"Error: invalid JSON in args — {ex.Message}";
                }
            }

            await handle.SignalAsync(signal_name, argsObj is null ? [] : [argsObj]);

            return JsonSerializer.Serialize(new
            {
                workflowId = workflow_id,
                signalName = signal_name,
                status = "signalled"
            });
        }
        catch (Exception ex)
        {
            return $"Error signalling workflow: {ex.Message}";
        }
    }

    private static string? GetStringProperty(JsonElement? element, string propertyName)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return property.GetString();
    }

    private static string FeedbackBlockedError(string gate, string blockReason) =>
        $"Error: '{gate}' remains a CEO-only gate because {blockReason}. " +
        $"Only the configured CTO agent may send Decision '{ChangesRequestedDecision}' or '{RejectedDecision}' with a nonblank Comment via this tool.";

    /// <summary>
    /// Returns null only when the workflow is Running and reports <c>Phase == "design-approval"</c>.
    /// Any lookup failure blocks: a feedback sent while the workflow is not parked at the gate is
    /// buffered by the engine and consumed at the next gate entry, before the CEO is notified (#430).
    /// The exception message is never echoed, only its type name.
    /// </summary>
    private async Task<string?> GetDesignGateBlockReasonAsync(WorkflowHandle handle)
    {
        WorkflowExecutionStatus status;
        string? phase;
        try
        {
            (status, phase) = await gateStateReader.ReadAsync(handle);
        }
        catch (Exception ex)
        {
            return $"the workflow gate could not be verified ({ex.GetType().Name})";
        }

        if (status == WorkflowExecutionStatus.Running &&
            string.Equals(phase, DesignApprovalSignal, StringComparison.Ordinal))
        {
            return null;
        }

        return $"the workflow is not waiting at the design-approval gate " +
               $"(status={status}, phase={(string.IsNullOrEmpty(phase) ? "missing" : phase)})";
    }

    // Two literal templates per log line, selected by gate, so both the rendered text and the
    // structured template for merge-approval stay exactly as they were before #430.
    private void LogBlockedFeedback(
        string gate,
        string workflowId,
        string signalName,
        string? decision,
        string? caller)
    {
        var loggedDecision = decision ?? "unavailable";
        var loggedCaller = string.IsNullOrWhiteSpace(caller) ? "unresolved" : caller;

        if (gate == MergeApprovalSignal)
        {
            logger.LogWarning(
                "Blocked merge-approval signal for workflow {WorkflowId}; signal={Signal}; decision={Decision}; caller={Caller}",
                workflowId,
                signalName,
                loggedDecision,
                loggedCaller);
        }
        else if (gate == DocReviewSignal)
        {
            logger.LogWarning(
                "Blocked doc-review signal for workflow {WorkflowId}; signal={Signal}; decision={Decision}; caller={Caller}",
                workflowId,
                signalName,
                loggedDecision,
                loggedCaller);
        }
        else
        {
            logger.LogWarning(
                "Blocked design-approval signal for workflow {WorkflowId}; signal={Signal}; decision={Decision}; caller={Caller}",
                workflowId,
                signalName,
                loggedDecision,
                loggedCaller);
        }
    }

    private void LogAllowedFeedback(
        string gate,
        string workflowId,
        string signalName,
        string? decision,
        string? caller)
    {
        if (gate == MergeApprovalSignal)
        {
            logger.LogInformation(
                "Allowed merge-approval signal for workflow {WorkflowId}; signal={Signal}; decision={Decision}; caller={Caller}",
                workflowId,
                signalName,
                decision,
                caller);
        }
        else if (gate == DocReviewSignal)
        {
            logger.LogInformation(
                "Allowed doc-review signal for workflow {WorkflowId}; signal={Signal}; decision={Decision}; caller={Caller}",
                workflowId,
                signalName,
                decision,
                caller);
        }
        else
        {
            logger.LogInformation(
                "Allowed design-approval signal for workflow {WorkflowId}; signal={Signal}; decision={Decision}; caller={Caller}",
                workflowId,
                signalName,
                decision,
                caller);
        }
    }

    [McpServerTool(Name = "temporal_cancel_workflow")]
    [Description("Request graceful cancellation of a running workflow.")]
    public async Task<string> CancelWorkflowAsync(
        [Description("Workflow ID to cancel")] string workflow_id,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = client.GetWorkflowHandle(workflow_id);
            await handle.CancelAsync();

            return JsonSerializer.Serialize(new
            {
                workflowId = workflow_id,
                status = "cancel_requested"
            });
        }
        catch (Exception ex)
        {
            return $"Error cancelling workflow: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_terminate_workflow")]
    [Description("Forcefully terminate a workflow execution. Unlike cancel, this is immediate and does not allow cleanup.")]
    public async Task<string> TerminateWorkflowAsync(
        [Description("Workflow ID to terminate")] string workflow_id,
        [Description("Reason for termination (optional)")] string? reason = null,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = client.GetWorkflowHandle(workflow_id);
            await handle.TerminateAsync(reason ?? "Terminated via MCP tool");

            return JsonSerializer.Serialize(new
            {
                workflowId = workflow_id,
                status = "terminated"
            });
        }
        catch (Exception ex)
        {
            return $"Error terminating workflow: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_get_workflow_result")]
    [Description("Get a completed workflow result. Optional run_id reads only that exact run, never follows continued runs, and returns a workflowId/runId/result wrapper. Without run_id, latest-run output is unchanged. A Running run waits for completion; failed or continued runs return error text.")]
    public async Task<string> GetWorkflowResultAsync(
        [Description("Workflow ID to get result from")] string workflow_id,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace,
        [Description("Optional exact run ID. Empty/absent keeps latest-run behavior.")] string? run_id = null)
    {
        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            if (!string.IsNullOrEmpty(run_id))
            {
                // SDK 1.11.1 GetWorkflowHandle sets RunId but omits ResultRunId; GetResultAsync
                // uses ResultRunId (sdk-dotnet/1.11.1, TemporalClient.Workflow.cs:55-57).
                var bound = client.GetWorkflowHandle(workflow_id, runId: run_id) with { ResultRunId = run_id };
                var boundResult = await bound.GetResultAsync<JsonElement>(followRuns: false);
                return JsonSerializer.Serialize(new { workflowId = workflow_id, runId = run_id, result = boundResult });
            }
            var handle = client.GetWorkflowHandle(workflow_id);
            var result = await handle.GetResultAsync<JsonElement>();
            return JsonSerializer.Serialize(result);
        }
        catch (Exception ex)
        {
            return $"Error getting workflow result: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_list_workflow_types")]
    [Description("List all registered workflow types with descriptions, input schemas, and namespaces.")]
    public async Task<string> ListWorkflowTypesAsync()
    {
        var allTypes = await registry.GetAllAsync();
        var sb = new StringBuilder();
        sb.AppendLine($"Registered workflow types ({allTypes.Count} total):");
        sb.AppendLine();

        foreach (var t in allTypes)
        {
            sb.AppendLine($"## {t.Name}");
            sb.AppendLine($"Namespace: {t.Namespace}");
            sb.AppendLine(t.Description);
            sb.AppendLine();
            sb.AppendLine("Input schema:");
            sb.AppendLine(t.InputSchema);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "temporal_create_schedule")]
    [Description("Create a cron schedule that starts a workflow on the given cadence. " +
                 "An agent may schedule only FireAndForgetTaskWorkflow or TaskDelegationWorkflow with input TargetAgent equal to itself, " +
                 "unless the operator set manageAllSchedules for it. An agent's schedule is created as 'agent:<agent>:<schedule_id>' " +
                 "(the returned scheduleId) and recorded as owned by it; ids starting with 'agent:' are reserved for that.")]
    public async Task<string> CreateScheduleAsync(
        [Description("Unique schedule identifier (e.g. health-check-6h)")] string schedule_id,
        [Description("Registered workflow type name")] string workflow_type,
        [Description("Standard cron expression (e.g. '0 */6 * * *'). Supports CRON_TZ= prefix for timezone.")] string cron_expression,
        [Description("Workflow input as a JSON string (optional)")] string? input = null,
        [Description("Task queue name. Defaults to namespace name if omitted.")] string? task_queue = null,
        [Description("Human-readable description of the schedule (optional)")] string? note = null,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        task_queue ??= @namespace;
        object? inputObj = null;
        if (!string.IsNullOrWhiteSpace(input))
        {
            try
            {
                inputObj = JsonSerializer.Deserialize<JsonElement>(input);
            }
            catch (JsonException ex)
            {
                return $"Error: invalid JSON in input — {ex.Message}";
            }
        }

        var caller = AgentCallerHttp.Of(httpContextAccessor);
        Temporalio.Client.Schedules.ScheduleOptions? options = null;
        if (caller.Kind == AgentCallerKind.Agent)
        {
            if (string.IsNullOrWhiteSpace(schedule_id))
                return "Error: schedule not created because schedule_id is required.";
            var refusal = AgentScheduleRefusal(caller.Name, workflow_type, inputObj as JsonElement?);
            if (refusal is not null && !await scheduleManagers.ManagesAllSchedulesAsync(caller.Name))
            {
                logger.LogWarning(
                    "Blocked schedule create {ScheduleId}; caller={Caller}; reason={Reason}",
                    schedule_id, caller.Name, refusal);
                return $"Error: schedule not created because {refusal}. " +
                       $"An agent may schedule only {string.Join(" or ", AgentSchedulableWorkflowTypes)} with input TargetAgent equal to itself.";
            }

            // Every agent schedule lives in its owner's id space, which no other create path may use.
            schedule_id = AgentSchedules.IdFor(caller.Name, schedule_id);
            options = new Temporalio.Client.Schedules.ScheduleOptions
            {
                Memo = new Dictionary<string, object> { [ScheduleOwnerMemo] = caller.Name }
            };
        }
        else if (caller.Kind != AgentCallerKind.Service)
        {
            return "Error: schedule not created because the caller identity is unresolved.";
        }
        else if (AgentSchedules.IsReserved(schedule_id))
        {
            return $"Error: schedule not created because ids starting with '{AgentSchedules.IdPrefix}' are reserved for agent-managed schedules.";
        }

        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = await client.CreateScheduleAsync(
                schedule_id,
                new Temporalio.Client.Schedules.Schedule(
                    Action: Temporalio.Client.Schedules.ScheduleActionStartWorkflow.Create(
                        workflow_type,
                        inputObj is null ? [] : [inputObj],
                        new WorkflowOptions(id: $"{workflow_type}-{schedule_id}", taskQueue: task_queue)),
                    Spec: new Temporalio.Client.Schedules.ScheduleSpec
                    {
                        CronExpressions = [cron_expression]
                    })
                {
                    State = new Temporalio.Client.Schedules.ScheduleState { Note = note ?? string.Empty }
                },
                options);

            return JsonSerializer.Serialize(new
            {
                scheduleId = handle.Id,
                workflowType = workflow_type,
                cronExpression = cron_expression,
                @namespace,
                status = "created"
            });
        }
        catch (Exception ex)
        {
            return $"Error creating schedule: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_schedule_once")]
    [Description("Start one workflow once after a delay, with no schedule to delete afterwards. " +
                 "Same rules as temporal_create_schedule: an agent may start only FireAndForgetTaskWorkflow or TaskDelegationWorkflow " +
                 "with input TargetAgent equal to itself, unless the operator set manageAllSchedules for it. An agent's run gets the " +
                 "workflow id 'agent:<agent>:<schedule_id>' and is recorded as owned by it; ids starting with 'agent:' are reserved for that.")]
    public async Task<string> ScheduleOnceAsync(
        [Description("Identifier for this one-time run (e.g. remind-pr-42)")] string schedule_id,
        [Description("Registered workflow type name")] string workflow_type,
        [Description("Delay in seconds before the workflow starts: 1 to 31536000 (365 days)")] int start_delay_seconds,
        [Description("Workflow input as a JSON string (optional)")] string? input = null,
        [Description("Task queue name. Defaults to namespace name if omitted.")] string? task_queue = null,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        if (string.IsNullOrWhiteSpace(schedule_id))
            return "Error: workflow not scheduled because schedule_id is required.";
        if (start_delay_seconds is < 1 or > MaxStartDelaySeconds)
            return $"Error: workflow not scheduled because start_delay_seconds must be between 1 and {MaxStartDelaySeconds} (365 days).";
        if (HumanInputRequestContract.IsWorkflowType(workflow_type))
            return $"Error: workflow not scheduled because {HumanInputRequestContract.WorkflowType} is started only with temporal_start_workflow.";

        task_queue ??= @namespace;
        object? inputObj = null;
        if (!string.IsNullOrWhiteSpace(input))
        {
            try
            {
                inputObj = JsonSerializer.Deserialize<JsonElement>(input);
            }
            catch (JsonException ex)
            {
                return $"Error: invalid JSON in input — {ex.Message}";
            }
        }

        // The caller rules of CreateScheduleAsync, for a run that happens once.
        var caller = AgentCallerHttp.Of(httpContextAccessor);
        var workflowId = schedule_id;
        Dictionary<string, object>? memo = null;
        if (caller.Kind == AgentCallerKind.Agent)
        {
            var refusal = AgentScheduleRefusal(caller.Name, workflow_type, inputObj as JsonElement?);
            if (refusal is not null && !await scheduleManagers.ManagesAllSchedulesAsync(caller.Name))
            {
                logger.LogWarning(
                    "Blocked one-time schedule {ScheduleId}; caller={Caller}; reason={Reason}",
                    schedule_id, caller.Name, refusal);
                return $"Error: workflow not scheduled because {refusal}. " +
                       $"An agent may schedule only {string.Join(" or ", AgentSchedulableWorkflowTypes)} with input TargetAgent equal to itself.";
            }

            workflowId = AgentSchedules.IdFor(caller.Name, schedule_id);
            memo = new Dictionary<string, object> { [ScheduleOwnerMemo] = caller.Name };
        }
        else if (caller.Kind != AgentCallerKind.Service)
        {
            return "Error: workflow not scheduled because the caller identity is unresolved.";
        }
        else if (AgentSchedules.IsReserved(schedule_id))
        {
            return $"Error: workflow not scheduled because ids starting with '{AgentSchedules.IdPrefix}' are reserved for agent-managed schedules.";
        }

        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = await client.StartWorkflowAsync(
                workflow_type,
                inputObj is null ? [] : [inputObj],
                new WorkflowOptions(id: workflowId, taskQueue: task_queue)
                {
                    StartDelay = TimeSpan.FromSeconds(start_delay_seconds),
                    Memo = memo,
                });

            return JsonSerializer.Serialize(new
            {
                workflowId = handle.Id,
                runId = handle.ResultRunId,
                workflowType = workflow_type,
                @namespace,
                status = "started",
                startDelaySeconds = start_delay_seconds,
            });
        }
        catch (Exception ex)
        {
            return $"Error scheduling workflow: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_list_schedules")]
    [Description("List all active Temporal schedules.")]
    public async Task<string> ListSchedulesAsync(
        [Description("Maximum number of results. Default: 20")] int limit = 20,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var results = new List<object>();
            await foreach (var s in client.ListSchedulesAsync())
            {
                var spec = s.Schedule?.Spec;
                var action = s.Schedule?.Action as Temporalio.Client.Schedules.ScheduleListActionStartWorkflow;
                results.Add(new
                {
                    scheduleId = s.Id,
                    workflowType = action?.Workflow,
                    cronExpression = spec?.CronExpressions.FirstOrDefault(),
                    paused = s.Schedule?.State?.Paused ?? false,
                    note = s.Schedule?.State?.Note
                });

                if (results.Count >= limit)
                    break;
            }

            return JsonSerializer.Serialize(results);
        }
        catch (Exception ex)
        {
            return $"Error listing schedules: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_describe_schedule")]
    [Description("Get details of a specific schedule including next run times and recent runs.")]
    public async Task<string> DescribeScheduleAsync(
        [Description("Schedule ID to describe")] string schedule_id,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = client.GetScheduleHandle(schedule_id);
            var desc = await handle.DescribeAsync();

            var action = desc.Schedule.Action as Temporalio.Client.Schedules.ScheduleActionStartWorkflow;
            var spec = desc.Schedule.Spec;

            return JsonSerializer.Serialize(new
            {
                scheduleId = desc.Id,
                workflowType = action?.Workflow,
                cronExpression = spec?.CronExpressions.FirstOrDefault(),
                paused = desc.Schedule.State?.Paused ?? false,
                note = desc.Schedule.State?.Note,
                nextActionTimes = desc.Info?.NextActionTimes,
                recentActions = desc.Info?.RecentActions?.Select(a => new
                {
                    scheduledAt = a.ScheduledAt,
                    startedAt = a.StartedAt,
                    workflowId = (a.Action as Temporalio.Client.Schedules.ScheduleActionExecutionStartWorkflow)?.WorkflowId
                })
            });
        }
        catch (Exception ex)
        {
            return $"Error describing schedule: {ex.Message}";
        }
    }

    [McpServerTool(Name = "temporal_delete_schedule")]
    [Description("Delete a schedule. Does not affect already-running workflow executions. " +
                 "An agent may delete only its own schedules (id 'agent:<agent>:…' recorded as owned by it), " +
                 "unless the operator set manageAllSchedules for it; other schedules are operator-managed.")]
    public async Task<string> DeleteScheduleAsync(
        [Description("Schedule ID to delete")] string schedule_id,
        [Description("Temporal namespace. Default: fleet.")] string @namespace = DefaultNamespace)
    {
        var caller = AgentCallerHttp.Of(httpContextAccessor);
        if (caller.Kind is not (AgentCallerKind.Agent or AgentCallerKind.Service))
            return "Error: schedule not deleted because the caller identity is unresolved.";

        try
        {
            var client = await clientFactory.GetClientAsync(@namespace);
            var handle = client.GetScheduleHandle(schedule_id);

            if (caller.Kind == AgentCallerKind.Agent)
            {
                // Both are required: the id space no one else can create in (so the checked id cannot
                // be replaced by another caller before the delete) and the owner Temporal recorded.
                var inScope = AgentSchedules.IsInScope(schedule_id, caller.Name);
                var owner = inScope ? await ReadScheduleOwnerAsync(await handle.DescribeAsync()) : null;
                if (!string.Equals(owner, caller.Name, StringComparison.Ordinal)
                    && !await scheduleManagers.ManagesAllSchedulesAsync(caller.Name))
                {
                    logger.LogWarning(
                        "Blocked schedule delete {ScheduleId}; caller={Caller}; owner={Owner}",
                        schedule_id, caller.Name, owner ?? "none");
                    return $"Error: schedule '{schedule_id}' not deleted because it is not the calling agent's own schedule " +
                           $"(id '{AgentSchedules.ScopeOf(caller.Name)}…' recorded as owned by it). Other schedules are operator-managed.";
                }
            }

            await handle.DeleteAsync();

            return JsonSerializer.Serialize(new
            {
                scheduleId = schedule_id,
                status = "deleted"
            });
        }
        catch (Exception ex)
        {
            return $"Error deleting schedule: {ex.Message}";
        }
    }

    [McpServerTool(Name = "request_memory_store")]
    [Description(
        "Submit a memory store request for review. " +
        "Starts a MemoryStoreRequestWorkflow (namespace: fleet, task queue: fleet) and returns the workflow ID. " +
        "Use this to persist learnings, decisions, task results, or reference information. " +
        "A reviewer will approve, reject, or edit the request before it is written to memory.")]
    public async Task<string> RequestMemoryStoreAsync(
        [Description("Memory type. Use: 'learning' for discovered knowledge, 'decision' for architectural/product decisions, 'task_result' for task outcomes, 'reference' for external resources, 'conversation_summary' for session digests.")] string type,
        [Description("Short descriptive title (5-10 words). Used for retrieval — be specific.")] string title,
        [Description("Full memory content. Include: what was learned/decided, why it matters, and how to apply it.")] string content,
        [Description("Project this memory relates to (e.g. 'my-project').")] string project,
        [Description("Your agent name (e.g. 'my-agent'). Ignored when the call is made as an agent: the requester is then the caller.")] string agent,
        [Description("Optional comma-separated tags for categorization (e.g. 'testing,ci,dotnet').")] string tags = "",
        [Description("Optional source context (e.g. workflow ID, PR number, issue number).")] string source = "")
    {
        var workflowId = $"MemoryStoreRequestWorkflow-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var input = new
        {
            Type = type,
            Title = title,
            Content = content,
            Project = project,
            // The requester is who called, not what the model typed: the workflow sends a revision
            // request to this name, so a typed one could point it at any agent.
            Agent = AgentCallerHttp.AgentNameOr(httpContextAccessor, agent),
            Tags = tags,
            Source = source
        };

        try
        {
            var client = await clientFactory.GetClientAsync("fleet");
            var inputJson = JsonSerializer.SerializeToElement(input);
            var handle = await client.StartWorkflowAsync(
                "MemoryStoreRequestWorkflow",
                [inputJson],
                new WorkflowOptions(id: workflowId, taskQueue: "fleet"));

            return JsonSerializer.Serialize(new
            {
                workflowId = handle.Id,
                status = "submitted",
                message = "Memory request submitted. The CTO agent will review and approve/reject. You do not need to wait for the result."
            });
        }
        catch (Exception ex)
        {
            return $"Error submitting memory request: {ex.Message}";
        }
    }

    /// <summary>
    /// Why an agent may not create this schedule, or null when it may: the type must be a
    /// self-delegation type and the input must name exactly one <c>TargetAgent</c> (matched without
    /// case, as the engine resolves it), equal to the caller.
    /// </summary>
    private static string? AgentScheduleRefusal(string caller, string workflowType, JsonElement? input)
    {
        if (!AgentSchedulableWorkflowTypes.Contains(workflowType, StringComparer.Ordinal))
            return $"workflow type '{workflowType}' is not a self-delegation type";
        if (input is not { ValueKind: JsonValueKind.Object } value)
            return "input must be a JSON object";

        var targets = value.EnumerateObject()
            .Where(p => string.Equals(p.Name, "TargetAgent", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (targets.Count != 1 || targets[0].Value.ValueKind != JsonValueKind.String)
            return "input must carry exactly one string TargetAgent";
        if (!string.Equals(targets[0].Value.GetString(), caller, StringComparison.Ordinal))
            return "TargetAgent is not the calling agent";
        return null;
    }

    /// <summary>The recorded owner, or null when the memo is missing or not a nonblank string.</summary>
    private static async Task<string?> ReadScheduleOwnerAsync(Temporalio.Client.Schedules.ScheduleDescription description)
    {
        if (description.Memo is null || !description.Memo.TryGetValue(ScheduleOwnerMemo, out var raw))
            return null;
        try
        {
            var owner = await raw.ToValueAsync<string>();
            return string.IsNullOrWhiteSpace(owner) ? null : owner;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string BuildVisibilityQuery(string? query, string? status)
    {
        if (!string.IsNullOrWhiteSpace(query))
            return query;

        if (!string.IsNullOrWhiteSpace(status))
        {
            var temporalStatus = status.ToLowerInvariant() switch
            {
                "running" => "Running",
                "completed" => "Completed",
                "failed" => "Failed",
                "cancelled" => "Cancelled",
                "terminated" => "Terminated",
                _ => status
            };
            return $"ExecutionStatus=\"{temporalStatus}\"";
        }

        return string.Empty;
    }

    private static List<string> GetRequiredFields(string inputSchema)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<JsonElement>(inputSchema);
            if (doc.TryGetProperty("required", out var required) &&
                required.ValueKind == JsonValueKind.Array)
            {
                return required.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToList();
            }
        }
        catch (JsonException)
        {
            // Unparseable schema — skip validation
        }
        return [];
    }
}
