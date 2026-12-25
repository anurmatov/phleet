using Fleet.Orchestrator.Configuration;
using Fleet.Orchestrator.Endpoints;
using Microsoft.Extensions.Options;
using Temporalio.Client;
using Temporalio.Common;
using Fleet.Orchestrator.Models;
using Temporalio.Api.History.V1;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Enums.V1;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Fleet.Shared;

namespace Fleet.Orchestrator.Services;

/// <summary>
/// Singleton that holds per-namespace Temporal clients, shared between the poller and REST handlers.
/// </summary>
public sealed class TemporalClientRegistry(
    IOptions<TemporalOptions> opts,
    ILogger<TemporalClientRegistry> logger) : IWorkflowSignalClient
{
    private readonly TemporalOptions _opts = opts.Value;

    // The namespaces connected so far. Replaced, never changed in place, so a caller that holds one
    // keeps a consistent view. Null until the first attempt.
    private volatile Dictionary<string, ITemporalClient>? _clients;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly HashSet<string> _warned = new(StringComparer.OrdinalIgnoreCase);
    private long _retryAtTicks;

    /// <summary>
    /// How long a namespace that did not connect is left alone before the next attempt, so a
    /// Temporal that is down is asked twice a minute, not once per request.
    /// </summary>
    internal static readonly TimeSpan RetryCooldown = TimeSpan.FromSeconds(30);

    /// <summary>Connects to one namespace, through <see cref="TemporalConnect"/>. Replaced in tests.</summary>
    internal Func<string, string, Task<ITemporalClient>> Connect { get; init; } = (address, ns) =>
        TemporalConnect.ConnectAsync(opts.Value, address, ns);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_opts.Address);

    /// <summary>
    /// The clients for every configured namespace that is connected. A namespace that failed to
    /// connect is not given up on: it is tried again by a later call, once
    /// <see cref="RetryCooldown"/> has passed, so the set can grow. Do not keep the result across
    /// calls that should see a namespace come back.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ITemporalClient>> GetClientsAsync(CancellationToken ct = default)
    {
        var current = _clients;
        if (current is not null && !ShouldConnect(current)) return current;

        await _initLock.WaitAsync(ct);
        try
        {
            current = _clients;
            if (current is not null && !ShouldConnect(current)) return current;

            var next = current is null
                ? new Dictionary<string, ITemporalClient>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ITemporalClient>(current, StringComparer.OrdinalIgnoreCase);
            var failed = false;
            foreach (var ns in _opts.Namespaces)
            {
                if (next.ContainsKey(ns)) continue;
                try
                {
                    next[ns] = await Connect(_opts.Address, ns);
                    if (_warned.Remove(ns))
                        logger.LogInformation("Connected to Temporal namespace '{Namespace}' after earlier failures", ns);
                    else
                        logger.LogDebug("Connected to Temporal namespace '{Namespace}'", ns);
                }
                catch (Exception ex)
                {
                    failed = true;
                    // Said once with its cause; the retries that follow would repeat it every cooldown.
                    if (_warned.Add(ns))
                        logger.LogWarning(ex,
                            "Failed to connect to Temporal namespace '{Namespace}' — retrying every {Cooldown}s while it is asked for",
                            ns, RetryCooldown.TotalSeconds);
                    else
                        logger.LogDebug("Temporal namespace '{Namespace}' still not reachable ({Error})", ns, ex.GetType().Name);
                }
            }

            if (failed)
                Volatile.Write(ref _retryAtTicks, (Time.GetUtcNow() + RetryCooldown).UtcTicks);
            _clients = next;
            return next;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>A configured namespace is not connected, and its cooldown has passed.</summary>
    private bool ShouldConnect(Dictionary<string, ITemporalClient> current) =>
        _opts.Namespaces.Any(ns => !current.ContainsKey(ns))
        && Time.GetUtcNow().UtcTicks >= Volatile.Read(ref _retryAtTicks);

    public async Task<ITemporalClient?> GetClientAsync(string @namespace, CancellationToken ct = default)
    {
        var clients = await GetClientsAsync(ct);
        return clients.TryGetValue(@namespace, out var client) ? client : null;
    }

    /// <summary>Returns the list of known namespaces (connected clients if initialized, configured list otherwise).</summary>
    public string[] GetNamespaces() =>
        _clients is not null ? [.. _clients.Keys] : [.. _opts.Namespaces];

    public async Task<bool> CancelWorkflowAsync(string @namespace, string workflowId, string? runId, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
        {
            logger.LogWarning("No client for namespace '{Namespace}' — cannot cancel workflow", @namespace);
            return false;
        }

        var handle = client.GetWorkflowHandle(workflowId, runId: runId);
        await handle.CancelAsync();
        logger.LogInformation("Cancelled workflow {WorkflowId} (run {RunId}) in namespace {Namespace}", workflowId, runId, @namespace);
        return true;
    }

    public async Task<bool> TerminateWorkflowAsync(string @namespace, string workflowId, string? runId, string reason = "Terminated via Fleet Dashboard", CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
        {
            logger.LogWarning("No client for namespace '{Namespace}' — cannot terminate workflow", @namespace);
            return false;
        }

        var handle = client.GetWorkflowHandle(workflowId, runId: runId);
        await handle.TerminateAsync(reason);
        logger.LogInformation("Terminated workflow {WorkflowId} (run {RunId}) in namespace {Namespace}", workflowId, runId, @namespace);
        return true;
    }

    /// <summary>
    /// Returns workflows that closed with Failed, Terminated, or Canceled status within the given window.
    /// Returns empty list if Temporal is not configured or the query fails.
    /// </summary>
    public async Task<List<Models.WorkflowSummary>> ListRecentFailuresAsync(TimeSpan window, CancellationToken ct = default) =>
        (await ListRecentFailuresByNamespaceAsync(window, ct)).Runs;

    /// <summary>
    /// <see cref="ListRecentFailuresAsync"/>, with the namespaces the answer covers: those that
    /// were connected and whose query completed. A namespace missing from that list was not
    /// looked at, which is not the same as having no failures.
    /// </summary>
    public async Task<(List<Models.WorkflowSummary> Runs, IReadOnlyList<string> Namespaces)> ListRecentFailuresByNamespaceAsync(
        TimeSpan window, CancellationToken ct = default)
    {
        var clients = await GetClientsAsync(ct);
        var results = new List<Models.WorkflowSummary>();
        var covered = new List<string>();
        var since = DateTimeOffset.UtcNow - window;
        var sinceStr = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var query = $"(ExecutionStatus=\"Failed\" OR ExecutionStatus=\"Terminated\" OR ExecutionStatus=\"Canceled\") AND CloseTime >= \"{sinceStr}\"";

        foreach (var (ns, client) in clients)
        {
            try
            {
                await foreach (var wf in client.ListWorkflowsAsync(query).WithCancellation(ct))
                {
                    results.Add(new Models.WorkflowSummary(
                        WorkflowId:   wf.Id,
                        RunId:        wf.RunId ?? "",
                        WorkflowType: wf.WorkflowType ?? "",
                        Namespace:    ns,
                        TaskQueue:    wf.TaskQueue,
                        Status:       wf.Status.ToString(),
                        StartTime:    wf.StartTime,
                        ParentWorkflowId: wf.ParentId,
                        ParentRunId:      wf.ParentRunId,
                        Title:            await ReadTitleAsync(wf)));
                }
                covered.Add(ns);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error querying failed workflows in namespace '{Namespace}'", ns);
            }
        }

        return (results, covered);
    }

    // A closed run's result never changes, so each is read from Temporal once. Bounded: cleared
    // when it grows past what a week of 30-minute refresh runs for three providers holds.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _refreshResults = new();
    internal async Task PublishReloginAsync(string provider, string? profile, string workflowId, CancellationToken ct)
    {
        const string workflow = "AuthTokenRefreshWorkflow";
        const string ns = "fleet";
        var scheduleId = $"auth-token-refresh-{provider}-30m";
        try
        {
            await CreateScheduleAsync(ns, scheduleId, workflow, ns, "*/30 * * * *",
                new { Providers = new[] { provider } }, "Refresh provider credentials", false, ct);
        }
        catch (Temporalio.Exceptions.ScheduleAlreadyRunningException) { }

        // #817: only the credential just saved, the default or one named profile.
        var input = System.Text.Json.JsonSerializer.Serialize(new
        {
            Providers = new[] { provider },
            ForceRefresh = true,
            Profiles = new[] { profile ?? Fleet.Shared.CredentialProfiles.Default },
        });
        await StartWorkflowAsync(workflow, workflowId, ns, ns, input, ct);
        var client = await GetClientAsync(ns, ct) ?? throw new InvalidOperationException();
        var result = await client.GetWorkflowHandle(workflowId).GetResultAsync<string>(
            followRuns: false, rpcOptions: new RpcOptions { CancellationToken = ct });
        if (!ReloginPublished(result, provider, profile))
            throw new InvalidOperationException("Provider update was not broadcast.");
    }

    /// <summary>
    /// Whether a re-login's refresh run published the credential it saved: the default's entry reads
    /// <c>codex:…</c>, a named profile's <c>codex/work:…</c> (#817).
    /// </summary>
    internal static bool ReloginPublished(string? result, string provider, string? profile) =>
        string.Equals(result, $"{(profile is null ? provider : $"{provider}/{profile}")}:refreshed and broadcast", StringComparison.Ordinal);

    private static readonly string[] RefreshProviders = ["claude", "codex", "gemini"];

    /// <summary>
    /// Each provider's latest decisive AuthTokenRefreshWorkflow outcome among the runs completed in
    /// the window, newest first (#700). A no-op does not decide: a failure stands until a later run
    /// refreshes and broadcasts. Read from the results, where the workflow reports a provider's
    /// failed refresh; a run whose result cannot be read is skipped.
    /// </summary>
    public async Task<List<ProviderRefreshOutcome>> ListProviderRefreshOutcomesAsync(TimeSpan window, CancellationToken ct = default)
    {
        var client = await GetClientAsync("fleet", ct);
        if (client is null)
            return [];
        var since = (DateTimeOffset.UtcNow - window).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var query = $"WorkflowType = \"AuthTokenRefreshWorkflow\" AND ExecutionStatus = \"Completed\" AND CloseTime >= \"{since}\"";
        var runs = new List<Temporalio.Client.WorkflowExecution>();
        await foreach (var run in client.ListWorkflowsAsync(query, new WorkflowListOptions { Limit = 400 }).WithCancellation(ct))
            runs.Add(run);
        if (_refreshResults.Count > 2000)
            _refreshResults.Clear();

        var latest = new Dictionary<string, ProviderRefreshOutcome>(StringComparer.Ordinal);
        foreach (var run in runs.OrderByDescending(r => r.CloseTime))
        {
            if (RefreshProviders.All(latest.ContainsKey))
                break;
            if (!_refreshResults.TryGetValue(run.RunId, out var result))
            {
                try
                {
                    result = await client.GetWorkflowHandle(run.Id, run.RunId).GetResultAsync<string>(
                        followRuns: false, rpcOptions: new RpcOptions { CancellationToken = ct, Timeout = TimeSpan.FromSeconds(5) });
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    continue;
                }
                _refreshResults[run.RunId] = result;
            }
            foreach (var (provider, profile, outcome) in ProviderRefreshOutcomes.ParseCredentials(result))
            {
                // #817: each credential decides alone; the default keeps its bare provider key.
                var key = profile is null ? provider : $"{provider}/{profile}";
                if (!latest.ContainsKey(key) && ProviderRefreshOutcomes.From(provider, outcome, run.CloseTime, run.Id, profile) is { } decided)
                    latest[key] = decided;
            }
        }
        return latest.Values.OrderBy(o => o.Provider, StringComparer.Ordinal)
            .ThenBy(o => o.Profile ?? "", StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Returns all recently closed workflows (Completed, Failed, Canceled, Terminated) within the given window.
    /// Includes search attributes and CloseTime. Results are ordered by CloseTime descending, capped at 50.
    /// Returns empty list if Temporal is not configured or the query fails.
    /// </summary>
    public async Task<List<Models.WorkflowSummary>> ListRecentlyClosedAsync(TimeSpan window, CancellationToken ct = default)
    {
        var clients = await GetClientsAsync(ct);
        var results = new List<Models.WorkflowSummary>();
        var since = DateTimeOffset.UtcNow - window;
        var sinceStr = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var query = $"ExecutionStatus != \"Running\" AND CloseTime >= \"{sinceStr}\"";

        foreach (var (ns, client) in clients)
        {
            try
            {
                await foreach (var wf in client.ListWorkflowsAsync(query).WithCancellation(ct))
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

                    results.Add(new Models.WorkflowSummary(
                        WorkflowId:   wf.Id,
                        RunId:        wf.RunId ?? "",
                        WorkflowType: wf.WorkflowType ?? "",
                        Namespace:    ns,
                        TaskQueue:    wf.TaskQueue,
                        Status:       wf.Status.ToString(),
                        StartTime:    wf.StartTime,
                        CloseTime:    wf.CloseTime,
                        IssueNumber:  issueNum,
                        PrNumber:     prNum,
                        Repo:         repo,
                        DocPrs:       docPrs,
                        Phase:        phase,
                        GateRef:      gateRef,
                        ParentWorkflowId: wf.ParentId,
                        ParentRunId:      wf.ParentRunId,
                        Autonomous:       autonomous,
                        Title:            await ReadTitleAsync(wf)));
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error querying closed workflows in namespace '{Namespace}'", ns);
            }
        }

        return results
            .OrderByDescending(w => w.CloseTime)
            .Take(50)
            .ToList();
    }

    /// <summary>
    /// Every run of one namespace closed since a time, in no particular order, with what an activity card
    /// shows of it. Unlike <see cref="ListRecentlyClosedAsync"/> it has no limit, and it throws when the
    /// namespace is not connected or any page of the answer fails.
    /// </summary>
    public async Task<IReadOnlyList<Models.WorkflowSummary>> ListClosedSinceAsync(
        string @namespace, DateTimeOffset since, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct)
            ?? throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");
        var results = new List<Models.WorkflowSummary>();
        await foreach (var wf in client.ListWorkflowsAsync(
            $"ExecutionStatus != \"Running\" AND CloseTime >= \"{since.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\"").WithCancellation(ct))
        {
            string? phase = null;
            try
            {
                if (wf.TypedSearchAttributes.TryGetValue(SearchAttributeKey.CreateKeyword("Phase"), out var value)) phase = value;
            }
            catch
            {
                // Search attributes unavailable — non-fatal
            }

            results.Add(new Models.WorkflowSummary(
                WorkflowId: wf.Id, RunId: wf.RunId ?? "", WorkflowType: wf.WorkflowType ?? "", Namespace: @namespace,
                TaskQueue: wf.TaskQueue, Status: wf.Status.ToString(), StartTime: wf.StartTime, CloseTime: wf.CloseTime,
                Phase: phase, Title: await ReadTitleAsync(wf)));
        }
        return results;
    }

    /// <summary>
    /// Restarts a workflow by reading its original type, task queue, and input from history,
    /// then starting a new execution. Optionally terminates the old execution first.
    /// Returns the new workflow ID and run ID.
    /// </summary>
    public async Task<(string NewWorkflowId, string NewRunId)> RestartWorkflowAsync(
        string @namespace, string workflowId, string? runId,
        bool terminateExisting, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var handle = client.GetWorkflowHandle(workflowId, runId: runId);

        // Fetch history to extract original workflow type, task queue, and input
        var history = await handle.FetchHistoryAsync();
        var startEvent = history.Events.FirstOrDefault(e =>
            e.EventType == Temporalio.Api.Enums.V1.EventType.WorkflowExecutionStarted);

        if (startEvent?.WorkflowExecutionStartedEventAttributes is not { } attrs)
            throw new InvalidOperationException("WorkflowExecutionStarted event not found in history");

        var wfType = attrs.WorkflowType.Name;
        if (string.Equals(wfType.Trim(), "UweHumanInputWorkflow", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Human approval requests cannot be restarted or cloned. Inspect the original exact run.");
        var taskQueue = attrs.TaskQueue.Name;

        // Decode JSON payloads from the original input
        object?[] args = [];
        if (attrs.Input?.Payloads_ is { Count: > 0 } payloads)
        {
            args = payloads.Select(p =>
            {
                var encoding = p.Metadata.TryGetValue("encoding", out var enc)
                    ? System.Text.Encoding.UTF8.GetString(enc.ToByteArray())
                    : "";
                if (encoding.StartsWith("json/", StringComparison.OrdinalIgnoreCase))
                {
                    var json = p.Data.ToStringUtf8();
                    return (object?)System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
                }
                return (object?)null;
            }).ToArray();
        }

        // Optionally terminate the old execution
        if (terminateExisting)
        {
            try { await handle.TerminateAsync("Restarted via Fleet Dashboard"); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not terminate old workflow {WorkflowId} before restart — may already be closed", workflowId);
            }
        }

        // Start a fresh execution with an auto-generated ID
        var newId = $"{wfType}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var newHandle = await client.StartWorkflowAsync(
            wfType, args,
            new WorkflowOptions(id: newId, taskQueue: taskQueue));

        logger.LogInformation("Restarted workflow {OldId} as {NewId} in namespace {Namespace}", workflowId, newId, @namespace);
        return (newHandle.Id, newHandle.ResultRunId ?? "");
    }

    /// <summary>
    /// Returns a simplified event list for a workflow execution.
    /// Filters to: WorkflowStarted, WorkflowCompleted, WorkflowFailed, WorkflowCanceled,
    ///             ActivityScheduled, ActivityCompleted, ActivityFailed, SignalReceived.
    /// All other event types are skipped. Capped at 300 events.
    /// </summary>
    public async Task<List<Models.WorkflowEventSummary>> FetchWorkflowEventsAsync(
        string @namespace, string workflowId, string? runId = null, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var handle = client.GetWorkflowHandle(workflowId, runId: runId);
        var history = await handle.FetchHistoryAsync();

        var events = new List<Models.WorkflowEventSummary>();
        // Map from scheduledEventId → (ActivityType, InputSummary) for correlating Completed/Failed events
        var activityTypeMap  = new Dictionary<long, string>();
        var activityInputMap = new Dictionary<long, string?>();
        var agentMap         = new Dictionary<long, string?>();

        foreach (var e in history.Events)
        {
            if (events.Count >= 300) break;

            switch (e.EventType)
            {
                case Temporalio.Api.Enums.V1.EventType.WorkflowExecutionStarted:
                {
                    var attrs = e.WorkflowExecutionStartedEventAttributes;
                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "WorkflowStarted",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: null,
                        Agent: null,
                        InputSummary: DecodePayloads(attrs?.Input?.Payloads_),
                        OutputSummary: null,
                        SignalName: null,
                        FailureMessage: null,
                        StartDelaySeconds: StartDelaySeconds(attrs?.FirstWorkflowTaskBackoff)));
                    break;
                }
                case Temporalio.Api.Enums.V1.EventType.WorkflowExecutionCompleted:
                {
                    var attrs = e.WorkflowExecutionCompletedEventAttributes;
                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "WorkflowCompleted",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: null,
                        Agent: null,
                        InputSummary: null,
                        OutputSummary: DecodePayloads(attrs?.Result?.Payloads_),
                        SignalName: null,
                        FailureMessage: null));
                    break;
                }
                case Temporalio.Api.Enums.V1.EventType.WorkflowExecutionFailed:
                {
                    var attrs = e.WorkflowExecutionFailedEventAttributes;
                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "WorkflowFailed",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: null,
                        Agent: null,
                        InputSummary: null,
                        OutputSummary: null,
                        SignalName: null,
                        FailureMessage: attrs?.Failure?.Message));
                    break;
                }
                case Temporalio.Api.Enums.V1.EventType.WorkflowExecutionCanceled:
                {
                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "WorkflowCanceled",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: null,
                        Agent: null,
                        InputSummary: null,
                        OutputSummary: null,
                        SignalName: null,
                        FailureMessage: null));
                    break;
                }
                case Temporalio.Api.Enums.V1.EventType.ActivityTaskScheduled:
                {
                    var attrs = e.ActivityTaskScheduledEventAttributes;
                    var actType  = attrs?.ActivityType?.Name ?? "";
                    var privateInput = IsPrivateActivityValue(actType, "input");
                    var inputStr = privateInput ? null : DecodePayloads(attrs?.Input?.Payloads_);
                    activityTypeMap[e.EventId]  = actType;
                    activityInputMap[e.EventId] = privateInput ? null : inputStr ?? "";

                    // Extract agent name from DelegateToAgentActivity: first string payload
                    string? agent = null;
                    if (actType == "DelegateToAgent" && attrs?.Input?.Payloads_ is { Count: > 0 } p)
                    {
                        var firstPayload = DecodePayload(p[0]);
                        // firstPayload is a JSON string like "\"developer\"" — unquote it
                        if (firstPayload?.StartsWith("\"") == true)
                        {
                            try { agent = System.Text.Json.JsonSerializer.Deserialize<string>(firstPayload); }
                            catch { /* ignore */ }
                        }
                    }

                    if (agent != null) agentMap[e.EventId] = agent;

                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "ActivityScheduled",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: actType,
                        Agent: agent,
                        InputSummary: inputStr,
                        OutputSummary: null,
                        SignalName: null,
                        FailureMessage: null));
                    break;
                }
                case Temporalio.Api.Enums.V1.EventType.ActivityTaskCompleted:
                {
                    var attrs = e.ActivityTaskCompletedEventAttributes;
                    var scheduledId = attrs?.ScheduledEventId ?? 0;
                    activityTypeMap.TryGetValue(scheduledId, out var actType);
                    activityInputMap.TryGetValue(scheduledId, out var inputStr);

                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "ActivityCompleted",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: actType,
                        Agent: agentMap.GetValueOrDefault(scheduledId),
                        InputSummary: inputStr,
                        OutputSummary: IsPrivateActivityValue(actType, "output") ? null : DecodePayloads(attrs?.Result?.Payloads_),
                        SignalName: null,
                        FailureMessage: null));
                    break;
                }
                case Temporalio.Api.Enums.V1.EventType.ActivityTaskFailed:
                {
                    var attrs = e.ActivityTaskFailedEventAttributes;
                    var scheduledId = attrs?.ScheduledEventId ?? 0;
                    activityTypeMap.TryGetValue(scheduledId, out var actType);

                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "ActivityFailed",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: actType,
                        Agent: agentMap.GetValueOrDefault(scheduledId),
                        InputSummary: null,
                        OutputSummary: null,
                        SignalName: null,
                        FailureMessage: IsPrivateActivityValue(actType, "failure") ? null : attrs?.Failure?.Message));
                    break;
                }
                case Temporalio.Api.Enums.V1.EventType.WorkflowExecutionSignaled:
                {
                    var attrs = e.WorkflowExecutionSignaledEventAttributes;
                    events.Add(new Models.WorkflowEventSummary(
                        EventId: e.EventId,
                        EventType: "SignalReceived",
                        Timestamp: e.EventTime?.ToDateTimeOffset() ?? DateTimeOffset.MinValue,
                        ActivityType: null,
                        Agent: null,
                        InputSummary: DecodePayloads(attrs?.Input?.Payloads_),
                        OutputSummary: null,
                        SignalName: attrs?.SignalName,
                        FailureMessage: null));
                    break;
                }
            }
        }

        return events;
    }

    /// <summary>
    /// Read one exact-run field without collecting the whole history or using a lossy preview.
    /// Activity values may need a second scan for their scheduled event to identify sensitive activity types.
    /// </summary>
    public async Task<WorkflowEventValue> FetchWorkflowEventValueAsync(
        string ns, string workflowId, string runId, long eventId, string field, CancellationToken ct = default)
    {
        // The legacy registry lookup is case-insensitive; this route's identity contract is not.
        if (!_opts.Namespaces.Contains(ns, StringComparer.Ordinal)) throw new KeyNotFoundException();
        if (!IsConfigured) throw new InvalidOperationException();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10), Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        try
        {
            var clients = await GetClientsAsync(token).WaitAsync(token);
            // Do not let the legacy cache's case-insensitive key comparer select another namespace.
            var client = clients.FirstOrDefault(pair => string.Equals(pair.Key, ns, StringComparison.Ordinal)).Value
                ?? throw new InvalidOperationException();
            var handle = client.GetWorkflowHandle(workflowId, runId: runId);
            async Task<HistoryEvent?> Find(long id)
            {
                await using var events = handle.FetchHistoryEventsAsync(new WorkflowHistoryEventFetchOptions
                {
                    WaitNewEvent = false,
                    Rpc = new RpcOptions { CancellationToken = token },
                }).GetAsyncEnumerator(token);
                while (await events.MoveNextAsync())
                {
                    token.ThrowIfCancellationRequested();
                    if (events.Current.EventId == id) return events.Current;
                }
                return null;
            }

            async Task<ActivityTaskScheduledEventAttributes> FindSchedule(long id)
            {
                if (id <= 0 || id >= eventId) throw new InvalidOperationException();
                var scheduled = await Find(id);
                return scheduled?.EventType == EventType.ActivityTaskScheduled
                    ? scheduled.ActivityTaskScheduledEventAttributes ?? throw new InvalidOperationException()
                    : throw new InvalidOperationException();
            }

            var selected = await Find(eventId) ?? throw new KeyNotFoundException();
            var sourceId = eventId;
            Payloads? payloads = null;
            Temporalio.Api.Failure.V1.Failure? failure = null;
            switch (selected.EventType)
            {
                case EventType.WorkflowExecutionStarted:
                    var started = selected.WorkflowExecutionStartedEventAttributes ?? throw new InvalidOperationException();
                    if (field == "input") payloads = started.Input;
                    break;
                case EventType.ActivityTaskScheduled:
                    var scheduled = selected.ActivityTaskScheduledEventAttributes ?? throw new InvalidOperationException();
                    if (field == "input")
                    {
                        if (IsPrivateActivityValue(scheduled.ActivityType?.Name, field)) return Empty("absent", "redacted");
                        payloads = scheduled.Input;
                    }
                    break;
                case EventType.WorkflowExecutionSignaled:
                    var signaled = selected.WorkflowExecutionSignaledEventAttributes ?? throw new InvalidOperationException();
                    if (field == "input") payloads = signaled.Input;
                    break;
                case EventType.WorkflowExecutionCompleted:
                    var completed = selected.WorkflowExecutionCompletedEventAttributes ?? throw new InvalidOperationException();
                    if (field == "output") payloads = completed.Result;
                    break;
                case EventType.ActivityTaskCompleted:
                    var activity = selected.ActivityTaskCompletedEventAttributes ?? throw new InvalidOperationException();
                    if (field is "input" or "output")
                    {
                        var schedule = await FindSchedule(activity.ScheduledEventId);
                        if (IsPrivateActivityValue(schedule.ActivityType?.Name, field)) return Empty("absent", "redacted");
                        if (field == "output") payloads = activity.Result;
                        else
                        {
                            sourceId = activity.ScheduledEventId;
                            payloads = schedule.Input;
                        }
                    }
                    break;
                case EventType.WorkflowExecutionFailed:
                    var failed = selected.WorkflowExecutionFailedEventAttributes ?? throw new InvalidOperationException();
                    if (field == "failure") failure = failed.Failure;
                    break;
                case EventType.ActivityTaskFailed:
                    var activityFailed = selected.ActivityTaskFailedEventAttributes ?? throw new InvalidOperationException();
                    if (field == "failure")
                    {
                        var schedule = await FindSchedule(activityFailed.ScheduledEventId);
                        if (IsPrivateActivityValue(schedule.ActivityType?.Name, field)) return Empty("absent", "redacted");
                        failure = activityFailed.Failure;
                    }
                    break;
                case EventType.WorkflowExecutionCanceled:
                    break;
                default:
                    return Empty("unsupported", "event_type");
            }

            WorkflowEventValue Empty(string status, string reason) =>
                new(ns, workflowId, runId, eventId, field, null, status, [], reason, WorkflowEventValue.MaximumBytes);
            WorkflowEventValue Complete(IReadOnlyList<WorkflowEventText> values) =>
                new(ns, workflowId, runId, eventId, field, sourceId, "complete", values, null, WorkflowEventValue.MaximumBytes);

            var utf8 = new UTF8Encoding(false, true);
            if (failure is not null)
            {
                try
                {
                    if (utf8.GetByteCount(failure.Message) > WorkflowEventValue.MaximumBytes)
                        return Empty("too_large", "value_size");
                }
                catch (EncoderFallbackException) { return Empty("unsupported", "invalid_utf8"); }
                if (failure.EncodedAttributes is not null) return Empty("unsupported", "encoded_failure");
                return Complete([new("text/plain", failure.Message)]);
            }
            if (payloads?.Payloads_ is not { Count: > 0 } parts) return Empty("absent", "no_value");

            // Size wins over encoding/UTF-8 classification, even for a mixed payload array.
            long size = 0;
            foreach (var payload in parts)
            {
                size += payload.Data.Length;
                if (size > WorkflowEventValue.MaximumBytes) return Empty("too_large", "value_size");
            }
            var values = new List<WorkflowEventText>(parts.Count);
            foreach (var payload in parts)
            {
                if (!payload.Metadata.TryGetValue("encoding", out var encoding)) return Empty("unsupported", "encoding");
                var name = encoding.Span.SequenceEqual("json/plain"u8) ? "json/plain"
                    : encoding.Span.SequenceEqual("json/protobuf"u8) ? "json/protobuf"
                    : encoding.Span.SequenceEqual("text/plain"u8) ? "text/plain" : null;
                if (name is null) return Empty("unsupported", "encoding");
                try { values.Add(new(name, utf8.GetString(payload.Data.Span))); }
                catch (DecoderFallbackException) { return Empty("unsupported", "invalid_utf8"); }
            }
            return Complete(values);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        { throw new OperationCanceledException(ct); }
        catch (Exception) when (deadline.IsCancellationRequested)
        { throw new WorkflowEventValueTimeoutException(); }
    }

    // Legacy histories can contain OAuth payloads (including provider response bodies in refresh failures).
    private static bool IsPrivateActivityValue(string? activityType, string field) =>
        string.IsNullOrEmpty(activityType)
        || (activityType == "CheckAndRefresh" && field is "output" or "failure")
        || (activityType is "Broadcast" or "BroadcastVersioned" && field == "input");

    internal static int? StartDelaySeconds(Google.Protobuf.WellKnownTypes.Duration? backoff) =>
        backoff is { Seconds: >= 0 } && (backoff.Seconds > 0 || backoff.Nanos > 0)
            ? (int)Math.Min(int.MaxValue, Math.Ceiling(backoff.Seconds + backoff.Nanos / 1e9))
            : null;

    /// Decodes all payloads in a list, joins with newline. Returns null if empty.
    private static string? DecodePayloads(Google.Protobuf.Collections.RepeatedField<Temporalio.Api.Common.V1.Payload>? payloads)
    {
        if (payloads is null || payloads.Count == 0) return null;
        var parts = payloads.Select(DecodePayload).Where(s => s is not null).ToList();
        if (parts.Count == 0) return null;
        var joined = string.Join("\n", parts);
        return joined.Length > 2000 ? joined[..2000] + "…" : joined;
    }

    private static readonly JsonSerializerOptions PayloadSummaryJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// Decodes a single Temporal payload to string. Returns null for binary or unrecognized encodings.
    private static string? DecodePayload(Temporalio.Api.Common.V1.Payload payload)
    {
        if (!payload.Metadata.TryGetValue("encoding", out var encBytes)) return null;
        var encoding = System.Text.Encoding.UTF8.GetString(encBytes.ToByteArray());
        if (!encoding.StartsWith("json/", StringComparison.OrdinalIgnoreCase))
            return null;
        var raw = payload.Data.ToStringUtf8();
        try
        {
            using var json = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(json.RootElement, PayloadSummaryJson);
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    // ─── Schedule helpers ─────────────────────────────────────────────────────

    /// <summary>
    /// Lists all schedules in the given namespace. Returns cheap fields only (no per-schedule describe calls).
    /// </summary>
    public async Task<List<object>> ListSchedulesAsync(string @namespace, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var results = new List<object>();
        await foreach (var s in client.ListSchedulesAsync().WithCancellation(ct))
            results.Add(await ScheduleView.SummaryAsync(@namespace, s));
        return results;
    }

    /// <summary>
    /// Describes a single schedule in full detail, including run-time fields (next/last run times).
    /// </summary>
    public async Task<object> DescribeScheduleAsync(string @namespace, string scheduleId, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var desc = await client.GetScheduleHandle(scheduleId).DescribeAsync();
        return await ScheduleView.DetailAsync(@namespace, desc);
    }

    /// <summary>
    /// Creates a new schedule.
    /// </summary>
    public async Task<string> CreateScheduleAsync(
        string @namespace, string scheduleId, string workflowType, string taskQueue,
        string cronExpression, object? input, string? memo, bool paused,
        CancellationToken ct = default)
    {
        // #670: every orchestrator create path (REST, the seed file) passes here; agent ids are the bridge's.
        if (AgentSchedules.IsReserved(scheduleId))
            throw new ArgumentException(
                $"Schedule ids starting with '{AgentSchedules.IdPrefix}' are reserved for agent-managed schedules.", nameof(scheduleId));

        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var handle = await client.CreateScheduleAsync(
            scheduleId,
            new Temporalio.Client.Schedules.Schedule(
                Action: Temporalio.Client.Schedules.ScheduleActionStartWorkflow.Create(
                    workflowType,
                    input is null ? [] : [input],
                    new WorkflowOptions(id: $"{workflowType}-{scheduleId}", taskQueue: taskQueue)),
                Spec: new Temporalio.Client.Schedules.ScheduleSpec
                {
                    CronExpressions = [cronExpression]
                })
            {
                State = new Temporalio.Client.Schedules.ScheduleState
                {
                    Note   = memo ?? string.Empty,
                    Paused = paused
                }
            });

        logger.LogInformation("Created schedule {ScheduleId} in namespace {Namespace}", scheduleId, @namespace);
        return handle.Id;
    }

    /// <summary>Pauses a schedule.</summary>
    public async Task PauseScheduleAsync(string @namespace, string scheduleId, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var handle = client.GetScheduleHandle(scheduleId);
        await handle.PauseAsync();
        logger.LogInformation("Paused schedule {ScheduleId} in namespace {Namespace}", scheduleId, @namespace);
    }

    /// <summary>Unpauses a schedule.</summary>
    public async Task UnpauseScheduleAsync(string @namespace, string scheduleId, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var handle = client.GetScheduleHandle(scheduleId);
        await handle.UnpauseAsync();
        logger.LogInformation("Unpaused schedule {ScheduleId} in namespace {Namespace}", scheduleId, @namespace);
    }

    /// <summary>Triggers an immediate execution of a schedule.</summary>
    public async Task TriggerScheduleAsync(string @namespace, string scheduleId, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var handle = client.GetScheduleHandle(scheduleId);
        await handle.TriggerAsync();
        logger.LogInformation("Triggered schedule {ScheduleId} in namespace {Namespace}", scheduleId, @namespace);
    }

    /// <summary>Deletes a schedule.</summary>
    public async Task DeleteScheduleAsync(string @namespace, string scheduleId, CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        var handle = client.GetScheduleHandle(scheduleId);
        await handle.DeleteAsync();
        logger.LogInformation("Deleted schedule {ScheduleId} in namespace {Namespace}", scheduleId, @namespace);
    }

    /// <summary>
    /// Starts a new workflow execution with the given type, ID, namespace, task queue, and optional JSON input.
    /// Returns the new workflow ID.
    /// </summary>
    public async Task<string> StartWorkflowAsync(
        string workflowType, string workflowId, string @namespace, string taskQueue,
        string? inputJson, CancellationToken ct = default, string? title = null)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
            throw new InvalidOperationException($"No Temporal client for namespace '{@namespace}'");

        JsonElement input = default;
        object?[] args = [];
        if (!string.IsNullOrWhiteSpace(inputJson))
        {
            input = JsonSerializer.Deserialize<JsonElement>(inputJson);
            args = [input];
        }

        var displayTitle = title is null ? WorkflowTitle.FromInput(input) : WorkflowTitle.Normalize(title);
        var handle = await client.StartWorkflowAsync(
            workflowType, args,
            new WorkflowOptions(id: workflowId, taskQueue: taskQueue)
            {
                Memo = displayTitle is null ? null : new Dictionary<string, object> { [WorkflowTitle.MemoKey] = displayTitle },
            });

        logger.LogInformation("Started workflow {Type} as {Id} in namespace {Namespace}", workflowType, workflowId, @namespace);
        return handle.Id;
    }

    internal static async Task<string?> ReadTitleAsync(Temporalio.Client.WorkflowExecution workflow)
    {
        try
        {
            return workflow.Memo.TryGetValue(WorkflowTitle.MemoKey, out var raw)
                ? WorkflowTitle.FromValue(await raw.ToValueAsync<JsonElement>()) : null;
        }
        catch (Exception)
        {
            // Optional display metadata must not interrupt visibility polling.
            return null;
        }
    }

    public async Task<WorkflowSignalGate> DescribeSignalGateAsync(string ns,string id,string runId,CancellationToken ct)
    {
        var client=await GetClientAsync(ns,ct) ?? throw new InvalidOperationException("Temporal unavailable");
        var described=await client.GetWorkflowHandle(id,runId:runId).DescribeAsync(new WorkflowDescribeOptions
        { Rpc=new RpcOptions {CancellationToken=ct,Timeout=TimeSpan.FromSeconds(10)} });
        if(described.RunId!=runId) throw new InvalidOperationException("Run identity mismatch");
        described.TypedSearchAttributes.TryGetValue(SearchAttributeKey.CreateKeyword("Phase"),out var phase);
        described.TypedSearchAttributes.TryGetValue(SearchAttributeKey.CreateKeyword("GateRef"),out var gateRef);
        described.TypedSearchAttributes.TryGetValue(SearchAttributeKey.CreateKeyword("GateVisit"),out var visit);
        return new(described.Status.ToString(),phase,gateRef,visit,described.WorkflowType);
    }

    public async Task<bool> SignalWorkflowAsync(
        string @namespace, string workflowId, string? runId,
        string signalName, string jsonPayload,
        CancellationToken ct = default)
    {
        var client = await GetClientAsync(@namespace, ct);
        if (client is null)
        {
            logger.LogWarning("No client for namespace '{Namespace}' — cannot signal workflow", @namespace);
            return false;
        }

        var handle = client.GetWorkflowHandle(workflowId, runId: runId);
        var payload = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(jsonPayload);
        await handle.SignalAsync(signalName, new object?[] { (object?)payload });
        logger.LogInformation("Sent signal '{Signal}' to workflow {WorkflowId} in namespace {Namespace}", signalName, workflowId, @namespace);
        return true;
    }
}
