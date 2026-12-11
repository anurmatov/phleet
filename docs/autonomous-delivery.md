# Autonomous Design-to-PR-to-Delivery Flow

This document describes Phleet's redesigned delivery workflow architecture, replacing the retired
`epic_grants` machinery with simpler, deterministic autonomy primitives and event-driven
continuations.

## 1. Clear Gate Authority (Code Is the Single Source of Truth)

Policy is enforced deterministically in `Fleet.Temporal` (`TemporalWorkflowTools` and
`UniversalWorkflow`), never duplicated as stale version allowlists in agent prompts:

- **Operational routing (`human-review`, `escalation-decision`):** Agents (and CTO) resolve
  directly without paging the CEO.
- **CTO non-approval decisions (`changes_requested`, `rejected`):** The configured CTO agent may
  directly send `Decision: "changes_requested"` or `Decision: "rejected"` (with a nonblank
  `Comment`) on `design-approval`, `merge-approval`, and `doc-review` via
  `temporal_signal_workflow`. No workflow version allowlist is checked in prompts; the bridge
  verifies live gate state on `design-approval`.
- **CEO approvals (`approved`):** On human-gated runs, `approved` remains dashboard-only unless
  autonomous mode is active.

## 2. Parameterized Autonomous Mode (`Autonomous: true`) & Mid-Flight `go-autonomous`

Rather than minting SHA-pinned per-epic grant charters or duplicating workflow definitions, the
existing canonical delivery workflows (`UweDesignWorkflow`, `UweDesignToPrWorkflow`,
`UwePrImplementationWorkflow`, `UweDocMaintenanceWorkflow`) support autonomy directly:

1. **Start autonomous (`Autonomous: true` input parameter):**
   - Pass `"Autonomous": true` when starting `UweDesignWorkflow`, `UweDesignToPrWorkflow`,
     `UwePrImplementationWorkflow`, or `UweDocMaintenanceWorkflow` (exposed automatically in
     `/api/workflow-types` for both the dashboard Start modal and `temporal_list_workflow_types`).
   - Quality is still enforced by multi-agent consensus review and green CI; delivery approval
     gates auto-resolve without pausing for a human, and `Autonomous: true` automatically
     propagates to child and fire-and-forget workflows.
   - Pass optional `"DownstreamRepo"` (e.g. `"phenomenal-fleet/fleet"`) and
     `"DownstreamInstruction"` on `UweDesignToPrWorkflow` or `UwePrImplementationWorkflow` to
     automatically wake the CTO right after merge to open the downstream bump PR.
2. **Switch mid-flight (`go-autonomous` signal):**
   - Click **Go Autonomous** in the dashboard on any running delivery workflow — OR have the
     configured CTO send `temporal_signal_workflow(workflow_id, "go-autonomous")`.
   - Immediately resolves any currently parked delivery gate (`design-approval`, `merge-approval`,
     `doc-review`, `human-review`, `acceptance-decision`), propagates `go-autonomous` to active
     child workflows, and passes `Autonomous: true` to any downstream child/fire-and-forget
     workflows started afterward.
   - **Safety boundaries:** `request-input` (`UweHumanInputWorkflow`), `advisory-review`, and
     `request-approval` are **never** auto-approved. Worker agents and agent-authored
     `signal_workflow` steps are blocked from sending `go-autonomous`.

## 3. Durable Event-Driven Continuations (`ContinuationWorkflow`)

Multi-step promises (e.g., *"merge phleet #644 and bump fleet up"*) must never rely on passive
chat memory.

- `ContinuationWorkflow` is a compiled Temporal workflow that polls `WatchWorkflowId` via
  `CheckWorkflowStatusActivity` (zero LLM tokens) and sleeps durably on Temporal timers.
- The instant the watched workflow reaches a terminal status, it wakes `TargetAgent` (defaulting to
  the configured CTO) with an **"Act on it now"** continuation turn containing
  `OnCompletedInstruction` (or `OnFailedInstruction`).
- `UweDesignToPrWorkflow` automatically attaches a `ContinuationWorkflow` whenever
  `DownstreamRepo` is provided.

## 4. Compiled Deterministic GitHub/CI Activities (`github_pr` step)

To eliminate flaky LLM shell-proxy turns (`ci_probe`, `verify_merge_status`, `verify_approved_body`),
`GitHubPrActivity` provides compiled, retry-safe REST API activities exposed as the `github_pr` UWE
step:

- `action: "check_status"` — returns typed PR state, `HeadSha`, `Draft`, `CiState`
  (`success|failure|pending|none`), `CheckCount`, and `FailingChecks`.
- `action: "merge"` — atomic `ExpectedHeadSha`-pinned merge + authoritative readback verification
  (`Outcome`: `merged|head_changed|not_mergeable|failed`).
- `action: "issue_hash"` — deterministic lowercase hex SHA-256 of the GitHub issue body.

Configure `TemporalBridge:GitHubToken` (env `TEMPORALBRIDGE__GITHUBTOKEN`, or fallback
`GITHUB_TOKEN`) on `fleet-temporal-bridge`.

## 5. Slimmed-Down `co-cto` Operating Principles

Replace defensive prompt scar tissue (hardcoded workflow version allowlists, Temporal history
crawling, epic grant rituals) with four concise rules:

1. **Act directly whenever authorized:** Send `changes_requested` / `rejected` on `design-approval`,
   `merge-approval`, and `doc-review`, and resolve `human-review` / `escalation-decision`
   operationally without asking the CEO to click dashboard buttons. Trust the MCP bridge as the
   single source of truth for permissions.
2. **Choose autonomous vs human-gated per run:** Pass `"Autonomous": true` on
   `UweDesignToPrWorkflow` / `UwePrImplementationWorkflow` for routine fixes/features where
   consensus + green CI suffice; leave it off when CEO review is warranted, and send
   `go-autonomous` mid-flight if the CEO says *"ship it autonomously from here"*.
3. **Never leave a multi-step commitment in chat:** Whenever a follow-up depends on a running
   workflow (e.g., opening a `fleet` bump PR after a `phleet` PR merges), either pass
   `DownstreamRepo` or start `ContinuationWorkflow` in the same turn so Temporal wakes you
   automatically.
4. **Escalate cleanly and minimally:** Only ping the CEO for genuine product decisions, irreversible
   production deploy approvals, or hard tool refusals — always with 1–3 plain sentences and one
   concrete decision.
