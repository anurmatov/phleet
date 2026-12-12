using System.Text;
using Fleet.Shared;
using Fleet.Temporal.Activities;
using Fleet.Temporal.Configuration;
using Fleet.Temporal.Models;
using Temporalio.Workflows;

namespace Fleet.Temporal.Workflows.Fleet;

/// <summary>
/// Reusable child workflow that orchestrates a single round of multi-agent consensus review.
///
/// Flow:
///   1. Fan out: all ReviewerAgents review in parallel via Workflow.WhenAllAsync.
///      Each agent receives the base ReviewPrompt; if AgentPerspectives contains an entry
///      for the agent, that perspective instruction is appended.
///   2. Parse each response into durable detail plus compact fields.
///   3. Assemble the verbatim blocker list in code, and overflow-check it.
///   4. Fail-closed / unanimous-approval paths return without synthesis.
///   5. Otherwise the synthesizer consolidates the COMPACT reviews into a single verdict.
///   6. AttestedRef / ScrubAttested are derived from the returned output (#436).
///
/// Before step 1, a reviewer listed in ExcludedAgents (the author or the decider) fails the
/// round non-retryably with ReviewerNotIndependent, with no reviewer delegated to (#436).
///
/// This workflow is single-pass. Callers drive the revision loop — they re-invoke this
/// workflow after applying changes.
///
/// ── Why the response is parsed into separate fields ──────────────────────────────────────
///
/// One text blob used to serve three different jobs: durable reviewer evidence, the
/// synthesizer's input, and (via a downstream delegate step) the text behind an activity
/// notification. Reviewers are deliberately thorough, so that single blob sent thousands of
/// redundant words to the synthesizer and onward.
///
/// The response is now split. <c>ReviewText</c> keeps the full raw response in workflow
/// history, unmodified. Everything downstream sees only the parsed compact fields. The
/// contract is an extension of the marker-line convention already used for <c>VERDICT:</c>,
/// so it needs no changes to the agent transport (RelayMessage, DelegateToAgentActivity,
/// AgentTaskResult) — all parsing lives in this file.
///
/// ── Why blockers are assembled here rather than by the synthesizer ───────────────────────
///
/// A summarizer told to compress is, by construction, choosing what survives — including the
/// option of quietly dropping a requested change. The synthesizer is therefore never given the
/// blocker list; workflow code concatenates it verbatim. A guarantee that depends on an LLM's
/// compliance is not a guarantee.
///
/// This workflow knows nothing about GitHub. Evidence-mirroring behaviour lives entirely in
/// caller-supplied ReviewPrompt text.
/// </summary>
[Workflow]
public class ConsensusReviewWorkflow
{
    /// <summary>
    /// Patch marker gating the compact contract.
    ///
    /// This change alters activity input text and activity ordering, so deterministic string
    /// handling alone does not make an in-flight history replayable. Executions started on the
    /// old code keep the legacy branch; new executions take the compact path. Not deprecated in
    /// this change — removing the legacy branch is a later maintenance step, once no retained
    /// or running history can still need it.
    /// </summary>
    internal const string ClassifyPatchId = "consensus-review-classify-v1";

    internal const string CompactPatchId = "consensus-review-compact-v1";

    /// <summary>
    /// Patch marker gating the agent-budget contract.
    ///
    /// Separate from <see cref="CompactPatchId"/> because an execution started after the compact
    /// change but before this one has a history that already carries the compact marker. This
    /// change adds a config-loading activity BEFORE the reviewer fan-out, so the command sequence
    /// genuinely diverges and a gate is the only thing that keeps such a history replayable.
    /// </summary>
    internal const string AgentBudgetPatchId = "consensus-review-agent-budget-v1";

    /// <summary>
    /// The pre-budget StartToCloseTimeout. FROZEN: it exists only so an execution started before
    /// <see cref="AgentBudgetPatchId"/> keeps scheduling what it scheduled. It is not a default,
    /// it is not kept in step with anything, and changing it fixes nothing — new executions derive
    /// their timeout from the agent budget instead.
    /// </summary>
    private static readonly TimeSpan LegacyStartToCloseTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Heartbeat cadence expected of the delegate activity. Unchanged by the budget work.</summary>
    private static readonly TimeSpan DelegateHeartbeatTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Bound on the config read itself — a local options lookup, not agent work.</summary>
    private static readonly TimeSpan BudgetLookupTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Maximum stored Summary length, including any truncation suffix.</summary>
    internal const int SummaryMaxLength = 500;

    /// <summary>Length of the deterministic fallback slice when a reviewer omits SUMMARY:.</summary>
    internal const int AutoSummaryLength = 280;

    /// <summary>Maximum EVIDENCE: payload accepted. Anything longer is dropped, not truncated.</summary>
    internal const int EvidenceMaxLength = 1000;

    /// <summary>Final cap on ConsolidatedReasoning — the transport budget downstream.</summary>
    internal const int ConsolidatedReasoningMaxLength = 2000;

    internal const string AutoSummaryPrefix = "[auto-summary, reviewer did not provide SUMMARY:] ";
    internal const string SummaryTruncationSuffix = "... [truncated, see ReviewText]";
    internal const string ProseTruncationSuffix = "... [truncated]";

    private const string SummaryMarker  = "SUMMARY:";
    private const string EvidenceMarker = "EVIDENCE:";
    private const string BlockerMarker  = "BLOCKER:";
    private const string VerdictMarker  = "VERDICT:";

    /// <summary>Failure type when a reviewer is also the author or the decider (#436).</summary>
    internal const string ReviewerNotIndependentErrorType = "ReviewerNotIndependent";

    /// <summary>The one line put in front of every reviewer instruction when ReviewRef is set (#436).</summary>
    internal const string ReviewRefLinePrefix = "Artifact under review (ReviewRef): ";

    /// <summary>Reviewer attestation line: <c>REVIEWED_REF: &lt;ref&gt;</c>, a whole trimmed line, ordinal.</summary>
    internal const string ReviewedRefMarker = "REVIEWED_REF:";

    /// <summary>Public-scrub attestation lines (#436).</summary>
    internal const string PublicScrubMarker = "PUBLIC_SCRUB:";
    internal const string PublicScrubPassLine = "PUBLIC_SCRUB: pass";
    private const string PublicScrubFailValue = "fail";

    [WorkflowRun]
    public async Task<ConsensusReviewOutput> RunAsync(ConsensusReviewInput input)
    {
        if (input.ReviewerAgents is not { Length: > 0 })
            throw new ArgumentException("ReviewerAgents is required.", nameof(input));
        if (string.IsNullOrWhiteSpace(input.Synthesizer))
            throw new ArgumentException("Synthesizer is required.", nameof(input));

        // ── Independence (#436) ──────────────────────────────────────────────────
        // Checked BEFORE any patch marker or activity, so a refused round records no command at
        // all and no reviewer is ever delegated to. An input without ExcludedAgents finds nothing
        // here and continues exactly as before, so existing histories replay unchanged.
        var notIndependent = FindNonIndependentReviewers(input.ReviewerAgents, input.ExcludedAgents);
        if (notIndependent.Length > 0)
        {
            throw new Temporalio.Exceptions.ApplicationFailureException(
                $"Reviewer(s) {string.Join(", ", notIndependent)} are listed in ExcludedAgents " +
                "(the author or the decider of the artifact) and cannot review it independently. " +
                "No reviewer was delegated to.",
                errorType: ReviewerNotIndependentErrorType,
                nonRetryable: true);
        }

        var output = await RunReviewRoundAsync(input);

        // One pure step over whichever output the round produced — compact or legacy, fast path,
        // fail-closed, overflow or synthesized — so no return path can skip the attestation rules.
        return ApplyAttestation(output, input.ReviewRef);
    }

    private static async Task<ConsensusReviewOutput> RunReviewRoundAsync(ConsensusReviewInput input)
    {
        if (input.Mode is not (null or "review" or "classify"))
            throw new Temporalio.Exceptions.ApplicationFailureException("Unknown consensus mode.", nonRetryable: true);
        var classifying = input.Mode == "classify" && Workflow.Patched(ClassifyPatchId);
        var reviewers = input.ReviewerAgents!;
        var synthesizer = input.Synthesizer!;
        var workflowId = Workflow.Info.WorkflowId;

        // Gate BEFORE the reviewer instruction is assembled or any activity is scheduled —
        // the instruction text itself differs between the two paths, so the decision has to
        // precede it.
        var compact = Workflow.Patched(CompactPatchId);

        // ── One value decides both timers ────────────────────────────────────────
        // The agent's budget and the activity's container are derived from the same number here,
        // and DelegateToAgentActivity re-checks the ordering when it starts. Before this, the
        // container was a hard-coded 15 minutes while the activity enforced a deployment config
        // of up to 90 — so Temporal killed every review that ran past a quarter of an hour, and
        // with no RetryPolicy it did so forever (issue #321).
        var budgeted = Workflow.Patched(AgentBudgetPatchId);
        var agentBudgetSeconds = budgeted ? await ResolveAgentBudgetSecondsAsync(input) : 0;

        var reviewOptions = BuildDelegateOptions(
            budgeted, agentBudgetSeconds, ActivityCancellationType.WaitCancellationCompleted);
        var synthesisOptions = BuildDelegateOptions(
            budgeted, agentBudgetSeconds, ActivityCancellationType.TryCancel);

        var instructionSuffix = compact ? BuildReviewEnvelopeInstruction() : BuildLegacyVerdictInstruction();
        if (classifying)
            instructionSuffix += "\nClassification: the first line of SUMMARY must be exactly LABEL: product_defect, LABEL: harness, or LABEL: environment. " +
                "product_defect requires changes_requested and at least one BLOCKER citing receipt, expected versus actual and code path. " +
                "harness and environment require approved with no blockers. If not provable, use needs_human_review. Labels are decided by unanimous reviewers, never the synthesizer.";

        // ── Fan out: all agents review in parallel ────────────────────────────────
        var reviewTasks = reviewers
            .Select(agent =>
            {
                var perspective = input.AgentPerspectives?.GetValueOrDefault(agent);
                var instruction = PrefixReviewRef(
                    string.IsNullOrWhiteSpace(perspective)
                        ? input.ReviewPrompt + instructionSuffix
                        : input.ReviewPrompt + "\n\n" + perspective + instructionSuffix,
                    input.ReviewRef);

                return Workflow.ExecuteActivityAsync<AgentTaskResult>(
                    DelegateToAgentActivity.ActivityName,
                    DelegateArgs(agent, instruction, $"{workflowId}/review-{agent}", agentBudgetSeconds),
                    reviewOptions);
            })
            .ToArray();

        try
        {
            await Workflow.WhenAllAsync(reviewTasks);
        }
        catch (Temporalio.Exceptions.ActivityFailureException) when (classifying)
        {
            var partial = reviewers.Zip(reviewTasks, (agent, task) => task.IsCompletedSuccessfully
                ? ParseReview(agent, task.Result.Text)
                : new AgentReview(agent, "Classification review did not complete.", ReviewVerdict.NeedsHumanReview)).ToArray();
            return ComposeOutput(partial, ReviewVerdict.NeedsHumanReview, "Classification evidence unavailable.");
        }

        if (!compact)
            return await RunLegacyAsync(input, reviewers, reviewTasks, synthesizer, workflowId, synthesisOptions, agentBudgetSeconds);

        var agentReviews = reviewers
            .Zip(reviewTasks, (agent, task) => ParseReview(agent, task.Result.Text))
            .ToArray();

        // ── Blocker assembly, before any decision about synthesis ─────────────────
        // Overflow short-circuits: there is no point paying for a synthesizer round-trip when
        // the outcome is already pinned to needs_human_review.
        var blockerBlock = RenderBlockerBlock(agentReviews);
        if (blockerBlock.Length > ConsolidatedReasoningMaxLength)
        {
            var blockerCount = agentReviews.Sum(r => r.Blockers.Count);
            var reviewerCount = agentReviews.Count(r => r.Blockers.Count > 0);
            return new ConsensusReviewOutput(
                FinalVerdict: ReviewVerdict.NeedsHumanReview,
                ConsolidatedReasoning: BuildOverflowMessage(blockerCount, reviewerCount),
                PerAgentVerdicts: agentReviews);
        }

        if (classifying) return Classify(agentReviews);

        // ── Fail closed: any reviewer needing human review skips synthesis ────────
        if (agentReviews.Any(r => r.Verdict == ReviewVerdict.NeedsHumanReview))
        {
            return ComposeOutput(
                agentReviews,
                ReviewVerdict.NeedsHumanReview,
                RenderCompactReviews(agentReviews));
        }

        // ── Fast path: unanimous approval — skip synthesis ───────────────────────
        if (agentReviews.All(r => r.Verdict == ReviewVerdict.Approved))
        {
            return ComposeOutput(
                agentReviews,
                ReviewVerdict.Approved,
                RenderCompactReviews(agentReviews));
        }

        // ── Synthesis: synthesizer consolidates the COMPACT reviews ──────────────
        var synthesisResult = await Workflow.ExecuteActivityAsync<AgentTaskResult>(
            DelegateToAgentActivity.ActivityName,
            DelegateArgs(synthesizer, BuildSynthesisInstruction(input, agentReviews), $"{workflowId}/synthesis", agentBudgetSeconds),
            synthesisOptions);

        return ComposeOutput(
            agentReviews,
            ParseSynthesizerVerdict(synthesisResult.Text),
            synthesisResult.Text);
    }

    internal static ConsensusReviewOutput Classify(AgentReview[] reviews)
    {
        string? label = null;
        foreach (var review in reviews)
        {
            var first = review.Summary.Split('\n')[0].Trim();
            var parsed = first switch
            {
                "LABEL: product_defect" => "product_defect",
                "LABEL: harness" => "harness",
                "LABEL: environment" => "environment",
                _ => null,
            };
            var expected = parsed == "product_defect" ? ReviewVerdict.ChangesRequested : ReviewVerdict.Approved;
            if (parsed is null || review.Verdict != expected || (label is not null && label != parsed))
                return ComposeOutput(reviews, ReviewVerdict.NeedsHumanReview, RenderCompactReviews(reviews));
            label = parsed;
        }
        if (label is null) return ComposeOutput(reviews, ReviewVerdict.NeedsHumanReview, "No classification evidence.");
        var output = ComposeOutput(reviews, reviews[0].Verdict, RenderCompactReviews(reviews));
        return output with { ClassificationLabel = output.FinalVerdict == ReviewVerdict.NeedsHumanReview ? null : label };
    }

    // ── Timer ordering ────────────────────────────────────────────────────────────

    /// <summary>
    /// The agent budget for this execution: the caller's explicit value when given, otherwise the
    /// deployment's <c>TemporalBridge:AgentTimeoutSeconds</c>, read through an activity because
    /// workflow code cannot see <c>IOptions</c> and a replay must reuse the value recorded in
    /// history rather than whatever the host is configured with today.
    /// </summary>
    private static async Task<int> ResolveAgentBudgetSecondsAsync(ConsensusReviewInput input)
    {
        if (input.AgentBudgetSeconds is > 0) return input.AgentBudgetSeconds.Value;

        return await Workflow.ExecuteActivityAsync(
            (LoadAgentBudgetActivity a) => a.Load(),
            new ActivityOptions
            {
                StartToCloseTimeout = BudgetLookupTimeout,
                RetryPolicy = new() { MaximumAttempts = 3 },
            });
    }

    /// <summary>
    /// The activity input for every delegate in this workflow, spelled out: exactly the six
    /// arguments the former expression-tree calls scheduled. An expression-tree call has the
    /// compiler append every optional parameter's default, so the activity's trailing
    /// <c>repo</c> (#347) would otherwise have changed this workflow's input without it ever
    /// asking for a repo.
    /// </summary>
    private static object?[] DelegateArgs(string agent, string instruction, string taskId, int agentBudgetSeconds) =>
        [agent, instruction, taskId, true, 3, agentBudgetSeconds];

    /// <summary>
    /// Options for every delegate in this workflow.
    ///
    /// <para><c>MaximumAttempts = 1</c> matches every other delegate site in the codebase
    /// (<c>UniversalWorkflow</c>, <c>NotifyCtoWorkflow</c>). This workflow previously had no
    /// RetryPolicy at all, so a killed attempt retried without bound — which is what turned one
    /// bad kill into a review that could never finish.</para>
    ///
    /// <para>The unbudgeted branch exists solely for executions started before
    /// <see cref="AgentBudgetPatchId"/>; it keeps the frozen 15-minute container so their
    /// histories stay replayable.</para>
    /// </summary>
    private static ActivityOptions BuildDelegateOptions(
        bool budgeted, int agentBudgetSeconds, ActivityCancellationType cancellationType) => new()
        {
            StartToCloseTimeout = budgeted
                ? AgentDelegationBudget.StartToCloseFor(TimeSpan.FromSeconds(agentBudgetSeconds))
                : LegacyStartToCloseTimeout,
            HeartbeatTimeout = DelegateHeartbeatTimeout,
            CancellationType = cancellationType,
            RetryPolicy = new() { MaximumAttempts = 1 },
        };

    // ── Legacy path ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The pre-patch behaviour, preserving the instruction text and the activity ordering so an
    /// in-flight history started on the old code replays without a nondeterminism error.
    ///
    /// The new additive AgentReview fields are populated with compatibility values only —
    /// nothing here parses markers.
    ///
    /// Activity OPTIONS are not frozen: Temporal's replay check compares the command sequence and
    /// the activity's identity, not its timeouts or retry policy. A pre-patch execution that is
    /// still running therefore picks up <c>MaximumAttempts = 1</c> on its remaining delegates,
    /// which is the point — unbounded retry is half the defect.
    /// </summary>
    private static async Task<ConsensusReviewOutput> RunLegacyAsync(
        ConsensusReviewInput input,
        string[] reviewers,
        Task<AgentTaskResult>[] reviewTasks,
        string synthesizer,
        string workflowId,
        ActivityOptions synthesisOptions,
        int agentBudgetSeconds)
    {
        var agentReviews = reviewers
            .Zip(reviewTasks, (agent, task) =>
                new AgentReview(agent, task.Result.Text, ParseVerdict(task.Result.Text))
                {
                    Summary = task.Result.Text,
                    EvidenceUrl = null,
                    Blockers = [],
                })
            .ToArray();

        var humanFlagged = agentReviews.FirstOrDefault(r => r.Verdict == ReviewVerdict.NeedsHumanReview);
        if (humanFlagged is not null)
        {
            return new ConsensusReviewOutput(
                FinalVerdict: ReviewVerdict.NeedsHumanReview,
                ConsolidatedReasoning: $"{humanFlagged.AgentName} flagged this for human review:\n{humanFlagged.ReviewText}",
                PerAgentVerdicts: agentReviews);
        }

        if (agentReviews.All(r => r.Verdict == ReviewVerdict.Approved))
        {
            var combined = string.Join("\n\n---\n\n", agentReviews.Select(r =>
                $"## {r.AgentName}\n{r.ReviewText}"));
            return new ConsensusReviewOutput(
                FinalVerdict: ReviewVerdict.Approved,
                ConsolidatedReasoning: combined,
                PerAgentVerdicts: agentReviews);
        }

        var reviewSummaries = string.Join("\n\n---\n\n", agentReviews.Select(r =>
            $"## {r.AgentName} (verdict: {r.Verdict})\n{r.ReviewText}"));

        var synthesisInstruction =
            $"You have received {agentReviews.Length} independent reviews of: {input.Subject}\n\n" +
            $"## Independent reviews\n\n{reviewSummaries}\n\n" +
            $"Synthesize these into a single actionable verdict. " +
            $"Identify the most important issues that must be addressed. " +
            $"If all substantive concerns are minor or cosmetic, you may approve.\n" +
            $"End your response with exactly one of these verdict lines:\n" +
            $"VERDICT: {ReviewVerdict.Approved}\n" +
            $"VERDICT: {ReviewVerdict.ChangesRequested}\n" +
            $"VERDICT: {ReviewVerdict.NeedsHumanReview}";

        var synthesisResult = await Workflow.ExecuteActivityAsync<AgentTaskResult>(
            DelegateToAgentActivity.ActivityName,
            DelegateArgs(synthesizer, synthesisInstruction, $"{workflowId}/synthesis", agentBudgetSeconds),
            synthesisOptions);

        return new ConsensusReviewOutput(
            FinalVerdict: ParseVerdict(synthesisResult.Text),
            ConsolidatedReasoning: synthesisResult.Text,
            PerAgentVerdicts: agentReviews);
    }

    private static string BuildLegacyVerdictInstruction() =>
        $"\n\nEnd your response with exactly one of these verdict lines:\n" +
        $"VERDICT: {ReviewVerdict.Approved}\n" +
        $"VERDICT: {ReviewVerdict.ChangesRequested}\n" +
        $"VERDICT: {ReviewVerdict.NeedsHumanReview}";

    // ── Reviewer contract ─────────────────────────────────────────────────────────

    /// <summary>
    /// The four-marker envelope, appended centrally so every caller — generic or
    /// GitHub-backed — receives it exactly once. Caller prompts must not repeat it.
    /// </summary>
    internal static string BuildReviewEnvelopeInstruction() =>
        "\n\nEnd your response with these marker lines (any order). Each is matched as a whole " +
        "trimmed line, case-insensitively:\n" +
        "SUMMARY: <one to three short sentences, decision-relevant only>\n" +
        "EVIDENCE: <url, or the literal word none>\n" +
        "BLOCKER: <one specific required change; repeat this line once per distinct finding, " +
        "or write BLOCKER: none>\n" +
        $"VERDICT: {ReviewVerdict.Approved} | {ReviewVerdict.ChangesRequested} | {ReviewVerdict.NeedsHumanReview}\n\n" +
        "Rules:\n" +
        "- Do not begin any other line of your detailed review with SUMMARY:, EVIDENCE:, " +
        "BLOCKER: or VERDICT: — use ordinary headings or indentation instead.\n" +
        "- One BLOCKER: line per distinct required change. A BLOCKER: payload is that single " +
        "line only; if a finding needs more explanation, point to it briefly here and leave the " +
        "detail in the body of your review.\n" +
        $"- {ReviewVerdict.ChangesRequested} with no BLOCKER: line is treated as unusable and " +
        $"escalates to {ReviewVerdict.NeedsHumanReview}, because a requested change nobody named " +
        "cannot be acted on.\n" +
        $"- {ReviewVerdict.Approved} together with a BLOCKER: line is contradictory and also " +
        $"escalates to {ReviewVerdict.NeedsHumanReview}.\n" +
        "- Your full response is retained in durable workflow history. Only the marker payloads " +
        "are forwarded onward, so put anything that must reach the implementer on a marker line.";

    // ── Parsing ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Splits one raw reviewer response into durable text plus the compact fields.
    ///
    /// Deterministic and pure: no clock, no randomness, no I/O — safe under Temporal replay.
    /// </summary>
    internal static AgentReview ParseReview(string agentName, string reviewText)
    {
        var text = reviewText ?? "";
        var lines = text.Split('\n');

        // A marker line is recognised by its prefix alone, regardless of whether its payload
        // later validates. That keeps marker boundaries deterministic: a blank or malformed
        // SUMMARY: still terminates the preceding capture rather than being absorbed into it.
        static bool IsMarkerLine(string trimmed) =>
            trimmed.StartsWith(SummaryMarker, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(EvidenceMarker, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(BlockerMarker, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(VerdictMarker, StringComparison.OrdinalIgnoreCase);

        string? summaryPayload = null;   // last SUMMARY: wins
        string? evidencePayload = null;  // last EVIDENCE: wins
        var blockers = new List<string>();
        var verdictValues = new List<string>();
        var sawVerdictMarker = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();

            if (trimmed.StartsWith(SummaryMarker, StringComparison.OrdinalIgnoreCase))
            {
                // SUMMARY: captures through to the next marker line or end of text, so a
                // reviewer may wrap it across several lines.
                var sb = new StringBuilder(trimmed[SummaryMarker.Length..].Trim());
                for (var j = i + 1; j < lines.Length; j++)
                {
                    if (IsMarkerLine(lines[j].Trim())) break;
                    sb.Append('\n').Append(lines[j]);
                }
                summaryPayload = sb.ToString().Trim();
            }
            else if (trimmed.StartsWith(EvidenceMarker, StringComparison.OrdinalIgnoreCase))
            {
                evidencePayload = trimmed[EvidenceMarker.Length..].Trim();
            }
            else if (trimmed.StartsWith(BlockerMarker, StringComparison.OrdinalIgnoreCase))
            {
                // Deliberately single-line, unlike SUMMARY:. A wrapped explanation must not be
                // absorbed into one enormous blocker, and must not swallow the marker line
                // that follows it.
                var payload = trimmed[BlockerMarker.Length..].Trim();
                if (payload.Length > 0 && !payload.Equals("none", StringComparison.OrdinalIgnoreCase))
                    blockers.Add(payload);
            }
            else if (trimmed.StartsWith(VerdictMarker, StringComparison.OrdinalIgnoreCase))
            {
                sawVerdictMarker = true;
                var value = trimmed[VerdictMarker.Length..].Trim().ToLowerInvariant().Replace(' ', '_');
                if (value is ReviewVerdict.Approved
                          or ReviewVerdict.ChangesRequested
                          or ReviewVerdict.NeedsHumanReview)
                {
                    verdictValues.Add(value);
                }
            }
        }

        var distinctVerdicts = verdictValues.Distinct().ToArray();

        // Unparseable: no valid verdict at all, or two that disagree. Never defaults to
        // approved — a review we could not read is not an approval.
        if (distinctVerdicts.Length != 1)
        {
            _ = sawVerdictMarker;   // recognised the marker but could not use it; same outcome
            return new AgentReview(agentName, text, ReviewVerdict.NeedsHumanReview)
            {
                Summary = $"[unparseable verdict from {agentName}; see ReviewText]",
                EvidenceUrl = null,
                Blockers = blockers,
            };
        }

        var verdict = distinctVerdicts[0];

        // changes_requested with nothing named is not actionable.
        if (verdict == ReviewVerdict.ChangesRequested && blockers.Count == 0)
            verdict = ReviewVerdict.NeedsHumanReview;

        // approved while still naming a required change is a contradiction, not a nuance.
        // The blocker is still preserved and still reaches the output.
        if (verdict == ReviewVerdict.Approved && blockers.Count > 0)
            verdict = ReviewVerdict.NeedsHumanReview;

        return new AgentReview(agentName, text, verdict)
        {
            Summary = BuildSummary(summaryPayload, text),
            EvidenceUrl = NormalizeEvidence(evidencePayload),
            Blockers = blockers,
        };
    }

    /// <summary>
    /// Summary with the documented fallback and truncation. Pure string work.
    /// </summary>
    internal static string BuildSummary(string? payload, string reviewText)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            // Deterministic fallback rather than escalating: most prompts in the wild do not
            // ask for SUMMARY: yet, and escalating every one during rollout would make this
            // un-shippable incrementally.
            var slice = reviewText[..TextTruncation.SafeCutIndex(reviewText, AutoSummaryLength)];
            return AutoSummaryPrefix + slice;
        }

        if (payload.Length <= SummaryMaxLength) return payload;

        // Oversized-but-present is a formatting violation, not evidence of a broken review —
        // truncate, do not escalate.
        var budget = SummaryMaxLength - SummaryTruncationSuffix.Length;
        return payload[..TextTruncation.SafeCutIndex(payload, budget)] + SummaryTruncationSuffix;
    }

    /// <summary>
    /// Absent, blank, <c>none</c> and oversized payloads all map to null. Oversized is dropped
    /// rather than cut, because half a URL is worse than no URL — it looks usable and isn't.
    /// </summary>
    internal static string? NormalizeEvidence(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;

        var trimmed = payload.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        if (trimmed.Length > EvidenceMaxLength) return null;

        return trimmed;
    }

    /// <summary>
    /// Synthesizer verdict: same fail-closed rule, but the synthesizer emits no other markers.
    /// </summary>
    internal static string ParseSynthesizerVerdict(string text)
    {
        var values = new List<string>();
        foreach (var line in (text ?? "").Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(VerdictMarker, StringComparison.OrdinalIgnoreCase)) continue;

            var value = trimmed[VerdictMarker.Length..].Trim().ToLowerInvariant().Replace(' ', '_');
            if (value is ReviewVerdict.Approved
                      or ReviewVerdict.ChangesRequested
                      or ReviewVerdict.NeedsHumanReview)
            {
                values.Add(value);
            }
        }

        var distinct = values.Distinct().ToArray();
        return distinct.Length == 1 ? distinct[0] : ReviewVerdict.NeedsHumanReview;
    }

    /// <summary>Legacy verdict parsing — unchanged, still used by the pre-patch branch.</summary>
    private static string ParseVerdict(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("VERDICT:", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = trimmed["VERDICT:".Length..].Trim().ToLowerInvariant().Replace(' ', '_');
            return value switch
            {
                ReviewVerdict.Approved => ReviewVerdict.Approved,
                ReviewVerdict.ChangesRequested => ReviewVerdict.ChangesRequested,
                ReviewVerdict.NeedsHumanReview => ReviewVerdict.NeedsHumanReview,
                _ => ReviewVerdict.ChangesRequested,
            };
        }

        return ReviewVerdict.ChangesRequested;
    }

    // ── Compact rendering ─────────────────────────────────────────────────────────

    /// <summary>One reviewer, compact: name, verdict, summary, and evidence URL if present.</summary>
    internal static string RenderCompactReview(AgentReview review)
    {
        var line = $"{review.AgentName} [{review.Verdict}]: {review.Summary}";
        return review.EvidenceUrl is null ? line : line + $"\nevidence: {review.EvidenceUrl}";
    }

    /// <summary>All reviewers, in reviewer order.</summary>
    internal static string RenderCompactReviews(IEnumerable<AgentReview> reviews) =>
        string.Join("\n\n", reviews.Select(RenderCompactReview));

    /// <summary>
    /// The synthesis prompt. Built from the subject, the reviewer count and the COMPACT
    /// reviews only — never ReviewText, and never the blocker list.
    /// </summary>
    internal static string BuildSynthesisInstruction(ConsensusReviewInput input, AgentReview[] reviews) =>
        $"You have received {reviews.Length} independent reviews of: {input.Subject}\n\n" +
        $"## Independent reviews (compact)\n\n{RenderCompactReviews(reviews)}\n\n" +
        "Synthesize these into a single actionable verdict. Give the decision, the smallest " +
        "actionable blocking issue(s), and the verdict — no validation-checklist replay, no " +
        "resolved findings, and no low-severity notes unless they change the decision. " +
        "If all substantive concerns are minor or cosmetic, you may approve.\n" +
        "End your response with exactly one of these verdict lines:\n" +
        $"VERDICT: {ReviewVerdict.Approved}\n" +
        $"VERDICT: {ReviewVerdict.ChangesRequested}\n" +
        $"VERDICT: {ReviewVerdict.NeedsHumanReview}";

    // ── Output assembly ───────────────────────────────────────────────────────────

    /// <summary>Every parsed blocker, in reviewer order, each reviewer's own in parsed order.</summary>
    internal static string RenderBlockerBlock(IEnumerable<AgentReview> reviews) =>
        string.Join("\n", reviews.SelectMany(r => r.Blockers.Select(b => $"- {r.AgentName}: {b}")));

    internal static string BuildOverflowMessage(int blockerCount, int reviewerCount) =>
        $"[blocker overflow: {blockerCount} blockers from {reviewerCount} reviewers exceed the " +
        $"{ConsolidatedReasoningMaxLength}-character limit; see PerAgentVerdicts[].Blockers]";

    /// <summary>
    /// Combines the candidate prose with the verbatim blocker list and applies both guarantees:
    /// the blockers are never lost, and the verdict label never contradicts them.
    ///
    /// The trigger is "any reviewer has blockers", NOT "the verdict says changes_requested".
    /// Keying on the label would make this depend on verdict aggregation the caller controls —
    /// a synthesizer that resolved a lone dissenter into an overall approval would then cause
    /// that reviewer's named blockers to never be assembled at all.
    /// </summary>
    internal static ConsensusReviewOutput ComposeOutput(
        AgentReview[] reviews, string candidateVerdict, string compactProse)
    {
        var blockerBlock = RenderBlockerBlock(reviews);
        var hasBlockers = blockerBlock.Length > 0;

        // An approval still carrying a named required change is a contradiction, not a nuance.
        var finalVerdict = hasBlockers && candidateVerdict == ReviewVerdict.Approved
            ? ReviewVerdict.ChangesRequested
            : candidateVerdict;

        string reasoning;
        if (!hasBlockers)
        {
            reasoning = Truncate(compactProse, ConsolidatedReasoningMaxLength, ProseTruncationSuffix);
        }
        else if (blockerBlock.Length > ConsolidatedReasoningMaxLength)
        {
            // Never a partial blocker list: truncation can cut a required change in half or
            // drop it silently, which is worse than surfacing the overflow.
            var blockerCount = reviews.Sum(r => r.Blockers.Count);
            var reviewerCount = reviews.Count(r => r.Blockers.Count > 0);
            return new ConsensusReviewOutput(
                FinalVerdict: ReviewVerdict.NeedsHumanReview,
                ConsolidatedReasoning: BuildOverflowMessage(blockerCount, reviewerCount),
                PerAgentVerdicts: reviews);
        }
        else
        {
            // The prose is appended only if it fits in full — the blocker list always wins the
            // available space, and a half-sentence of context is worth nothing anyway.
            var remaining = ConsolidatedReasoningMaxLength - blockerBlock.Length - 2;
            reasoning = !string.IsNullOrEmpty(compactProse) && compactProse.Length <= remaining
                ? blockerBlock + "\n\n" + compactProse
                : blockerBlock;
        }

        return new ConsensusReviewOutput(finalVerdict, reasoning, reviews);
    }

    // ── Independence and attestation (#436) ───────────────────────────────────────

    /// <summary>
    /// Reviewers that also appear in <paramref name="excluded"/>, in reviewer order, each once.
    /// Both sides are trimmed and compared case-insensitively; blank entries on either side are
    /// ignored. Empty when nothing is excluded — the pre-#436 input shape.
    /// </summary>
    internal static string[] FindNonIndependentReviewers(string[]? reviewers, string[]? excluded)
    {
        if (reviewers is not { Length: > 0 } || excluded is not { Length: > 0 }) return [];

        var excludedNames = new HashSet<string>(
            excluded.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()),
            StringComparer.OrdinalIgnoreCase);
        if (excludedNames.Count == 0) return [];

        return reviewers
            .Where(r => !string.IsNullOrWhiteSpace(r) && excludedNames.Contains(r.Trim()))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Names the artifact in front of a reviewer instruction. A blank ref returns the instruction
    /// unchanged — byte-identical to the pre-#436 text.
    /// </summary>
    internal static string PrefixReviewRef(string instruction, string? reviewRef) =>
        string.IsNullOrWhiteSpace(reviewRef)
            ? instruction
            : ReviewRefLinePrefix + reviewRef + "\n\n" + instruction;

    /// <summary>
    /// Sets <see cref="ConsensusReviewOutput.AttestedRef"/> and
    /// <see cref="ConsensusReviewOutput.ScrubAttested"/> from the round's own output. Pure and
    /// deterministic: it reads only the verdicts and the durable review texts.
    /// </summary>
    internal static ConsensusReviewOutput ApplyAttestation(ConsensusReviewOutput output, string? reviewRef)
    {
        var attestedRef = ComputeAttestedRef(output, reviewRef);
        return output with
        {
            AttestedRef = attestedRef,
            ScrubAttested = ComputeScrubAttested(output.PerAgentVerdicts),
            ScrubFailed = output.PerAgentVerdicts?.Any(review =>
                TrimmedLines(review?.ReviewText).Any(IsScrubFailLine)) == true,
            ScopeFitAttested = ComputeScopeFitAttested(output.PerAgentVerdicts, attestedRef),
        };
    }

    // Pure output derivation: no workflow commands, and old reviews without the line stay false.
    internal static bool ComputeScopeFitAttested(AgentReview[]? reviews, string? attestedRef)
    {
        if (string.IsNullOrWhiteSpace(attestedRef) || reviews is not { Length: > 0 }) return false;
        foreach (var review in reviews)
        {
            if (review is null) return false;
            var lines = TrimmedLines(review.ReviewText).ToArray();
            if (!lines.Contains("SCOPE_FIT: pass", StringComparer.Ordinal)
                || lines.Contains("SCOPE_FIT: fail", StringComparer.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>
    /// <paramref name="reviewRef"/> only when it is non-blank, the final verdict is approved,
    /// every reviewer verdict is approved (the synthesizer cannot make a split round attest), and
    /// every review text has a line that, trimmed, is ordinal-equal to
    /// <c>REVIEWED_REF: &lt;reviewRef&gt;</c>. Otherwise empty. Nothing is inferred from anything else.
    /// </summary>
    internal static string ComputeAttestedRef(ConsensusReviewOutput output, string? reviewRef)
    {
        if (string.IsNullOrWhiteSpace(reviewRef)) return "";
        if (!string.Equals(output.FinalVerdict, ReviewVerdict.Approved, StringComparison.Ordinal)) return "";
        if (output.PerAgentVerdicts is not { Length: > 0 } reviews) return "";

        var expectedLine = ReviewedRefMarker + " " + reviewRef;
        foreach (var review in reviews)
        {
            if (review is null) return "";
            if (!string.Equals(review.Verdict, ReviewVerdict.Approved, StringComparison.Ordinal)) return "";
            if (!TrimmedLines(review.ReviewText).Any(line => string.Equals(line, expectedLine, StringComparison.Ordinal)))
                return "";
        }

        return reviewRef;
    }

    /// <summary>
    /// True when at least one APPROVING review has the exact trimmed line <c>PUBLIC_SCRUB: pass</c>
    /// and no review of any verdict has a <c>PUBLIC_SCRUB:</c> line whose value is <c>fail</c>
    /// (case-insensitive, trimmed). A fail anywhere wins.
    /// </summary>
    internal static bool ComputeScrubAttested(AgentReview[]? reviews)
    {
        if (reviews is not { Length: > 0 }) return false;

        var approvedPass = false;
        foreach (var review in reviews)
        {
            if (review is null) continue;
            var approving = string.Equals(review.Verdict, ReviewVerdict.Approved, StringComparison.Ordinal);

            foreach (var line in TrimmedLines(review.ReviewText))
            {
                if (IsScrubFailLine(line)) return false;
                if (approving && string.Equals(line, PublicScrubPassLine, StringComparison.Ordinal))
                    approvedPass = true;
            }
        }

        return approvedPass;
    }

    private static bool IsScrubFailLine(string trimmedLine) =>
        trimmedLine.StartsWith(PublicScrubMarker, StringComparison.OrdinalIgnoreCase) &&
        trimmedLine[PublicScrubMarker.Length..].Trim().Equals(PublicScrubFailValue, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> TrimmedLines(string? text) =>
        (text ?? "").Split('\n').Select(line => line.Trim());

    private static string Truncate(string text, int max, string suffix)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
        var budget = max - suffix.Length;
        return text[..TextTruncation.SafeCutIndex(text, budget)] + suffix;
    }
}
