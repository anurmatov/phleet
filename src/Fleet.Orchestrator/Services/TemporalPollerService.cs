using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Models;
using Microsoft.Extensions.Options;
using Temporalio.Common;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Background service that polls Temporal for running workflows across all configured namespaces
/// and stores the results in WorkflowStore, broadcasting updates via AgentRegistry WebSocket.
/// </summary>
public sealed class TemporalPollerService(
    IOptions<TemporalOptions> opts,
    WorkflowStore store,
    AgentRegistry registry,
    TemporalClientRegistry clientRegistry,
    WorkflowWaiterIndex waiters,
    ILogger<TemporalPollerService> logger,
    ActivityFeedService? activity = null) : BackgroundService
{
    private readonly TemporalOptions _opts = opts.Value;

    /// <summary>
    /// The listed execution time of a run started with a start delay, which is after its start
    /// time. Null for a run that fired on start, whose execution time equals its start time.
    /// </summary>
    internal static DateTimeOffset? DelayedExecutionTime(DateTimeOffset startTime, DateTimeOffset? executionTime) =>
        executionTime > startTime ? executionTime : null;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!clientRegistry.IsConfigured)
        {
            logger.LogInformation("Temporal address not configured — workflow poller disabled");
            return;
        }

        logger.LogInformation("TemporalPollerService starting, address={Address}, namespaces={Ns}",
            _opts.Address, string.Join(',', _opts.Namespaces));

        var waiting = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Asked for on every pass: a namespace that was down when this started, or all of
                // them, joins as soon as the registry connects it.
                var clients = await clientRegistry.GetClientsAsync(ct);

                if (clients.Count == 0)
                {
                    if (!waiting)
                        logger.LogWarning("No Temporal namespaces reachable — workflow poller waiting for one");
                    waiting = true;
                    await Task.Delay(TimeSpan.FromSeconds(_opts.PollIntervalSeconds), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    continue;
                }
                if (waiting)
                    logger.LogInformation("Temporal reachable — workflow poller resuming with namespaces={Ns}", string.Join(',', clients.Keys));
                waiting = false;

                var workflows = new List<WorkflowSummary>();
                var covered = new List<string>();

                foreach (var (ns, client) in clients)
                {
                    try
                    {
                        await foreach (var wf in client.ListWorkflowsAsync("ExecutionStatus=\"Running\"").WithCancellation(ct))
                        {
                            int? issueNum = null;
                            int? prNum = null;
                            string? repo = null;
                            string? docPrs = null;
                            string? phase = null;
                            string? gateRef = null;
                            var autonomous = false;
                            try
                            {
                                var attrs = wf.TypedSearchAttributes;
                                if (attrs.TryGetValue(SearchAttributeKey.CreateLong("IssueNumber"), out var iv))
                                    issueNum = (int)iv;
                                if (attrs.TryGetValue(SearchAttributeKey.CreateLong("PrNumber"), out var pv))
                                    prNum = (int)pv;
                                if (attrs.TryGetValue(SearchAttributeKey.CreateKeyword("Repo"), out var rv))
                                    repo = rv;
                                if (attrs.TryGetValue(SearchAttributeKey.CreateKeyword("DocPrs"), out var dv))
                                    docPrs = dv;
                                if (attrs.TryGetValue(SearchAttributeKey.CreateKeyword("Phase"), out var phv))
                                    phase = phv;
                                if (attrs.TryGetValue(SearchAttributeKey.CreateKeyword("GateRef"), out var grv))
                                    gateRef = grv;
                                if (attrs.TryGetValue(SearchAttributeKey.CreateKeyword("Autonomous"), out var av))
                                    autonomous = string.Equals(av, "true", StringComparison.OrdinalIgnoreCase);
                            }
                            catch
                            {
                                // Search attributes unavailable — non-fatal
                            }

                            workflows.Add(new WorkflowSummary(
                                WorkflowId:   wf.Id,
                                RunId:        wf.RunId ?? "",
                                WorkflowType: wf.WorkflowType ?? "",
                                Namespace:    ns,
                                TaskQueue:    wf.TaskQueue,
                                Status:       "Running",
                                StartTime:    wf.StartTime,
                                IssueNumber:  issueNum,
                                PrNumber:     prNum,
                                Repo:         repo,
                                DocPrs:       docPrs,
                                Phase:        phase,
                                GateRef:      gateRef,
                                ParentWorkflowId: wf.ParentId,
                                ParentRunId:      wf.ParentRunId,
                                Autonomous:       autonomous,
                                ExecutionTime:    DelayedExecutionTime(wf.StartTime, wf.ExecutionTime),
                                Title:            await TemporalClientRegistry.ReadTitleAsync(wf)));
                        }
                        covered.Add(ns);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Error querying Temporal namespace '{Namespace}'", ns);
                    }
                }

                // History is optional metadata: one budget for the complete snapshot, and every
                // listed run is published even when that budget expires.
                await waiters.EnrichAsync(clients, workflows, ct);
                var changed = store.Update(workflows, covered);
                if (changed)
                {
                    logger.LogDebug("Workflow snapshot updated: {Count} running workflows", workflows.Count);
                    registry.BroadcastWorkflows(workflows);
                }
                activity?.RunsPolled();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Unexpected error in TemporalPollerService");
            }

            await Task.Delay(TimeSpan.FromSeconds(_opts.PollIntervalSeconds), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
