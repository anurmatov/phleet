# Workflows & visual editor

Phleet runs durable multi-agent workflows on **Temporal** via `fleet-temporal-bridge`. Workflows survive container restarts, track parent-child execution trees, coordinate parallel consensus reviews, and pause cleanly at human approval gates.

[Follow three agents planning a trip](https://phleet.org/#collaboration) to see how one agent’s result becomes the next agent’s input. For a coding example, [walk through a pull request](first-workflow.md) to review a design, request a change and approve a commit.

## Universal Workflow Engine (UWE)

Most workflows in Phleet are versioned JSON definitions stored in MySQL rather than compiled C# code — so you can edit or author workflows live in the dashboard's **Visual Workflow Editor** (with visual graph, raw JSON, and split views) with no redeploy.

UWE supports composable control-flow and agent primitives:

- **Control flow:** `sequence`, `parallel`, `loop`, `branch`
- **Agent execution:** delegate a task to a named agent over RabbitMQ, wait for structured results, or spawn fire-and-forget work
- **Sub-workflows:** invoke child workflows (`ConsensusReviewWorkflow`, `UwePrImplementationWorkflow`, etc.) with linked run trees in the dashboard
- **Signals & gates:** wait for human approvals (`design-approval`, `merge-approval`, `doc-review`), operational decisions (`human-review`, `escalation-decision`), or structured questions (`request-input`)

## Seeded workflows

Fresh installs seed 8 UWE definitions (plus compiled built-in workflows):

| Workflow | What it does |
|----------|--------------|
| `UweDesignToPrWorkflow` | End-to-end delivery: design draft → consensus review → approval gate → PR implementation → review & CI → merge |
| `UweDesignWorkflow` | Produce and consensus-review a design document before implementation |
| `UwePrImplementationWorkflow` | Implement a change on a branch, pass independent consensus review and green CI for the exact PR head, then merge |
| `UweDocMaintenanceWorkflow` | Update documentation with review and approval |
| `UweHumanInputWorkflow` | Pause and ask a human a structured question via Web Chat, Dashboard, Telegram, or iOS ([details](human-input-requests.md)) |
| `TaskDelegationWorkflow` | Delegate a single durable task to a worker agent and return its result ([details](durable-delegation.md)) |
| `FireAndForgetTaskWorkflow` | Dispatch asynchronous work to an agent without blocking the caller |
| `MemoryStoreRequestWorkflow` | Propose, review, and commit a durable entry into Fleet Memory |

Compiled built-in workflows also include `ConsensusReviewWorkflow` (parallel multi-model review + verdict synthesis), `ContinuationWorkflow` (zero-token Temporal polling that wakes an agent when another workflow finishes), and `AuthTokenRefreshWorkflow` (30-minute OAuth token refresh and broadcast).

## Consensus review

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../.github/assets/phleet-consensus-review-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="../.github/assets/phleet-consensus-review-light.svg">
    <img src="../.github/assets/phleet-consensus-review-light.svg" alt="A request for human review escalates immediately. Unanimous approval advances. Otherwise a synthesizer can approve, request changes or ask a human." width="720">
  </picture>
</p>

Delivery workflows fan out to multiple reviewer agents in parallel — typically across different models or providers — and check their verdicts before synthesis:

- **Unanimous `approved`** skips synthesis and advances to the next stage (or human gate).
- **Any `needs_human_review`** skips synthesis and escalates directly to a human.
- **All other review results** go to a synthesizer, including cases where all reviewers request changes. The synthesizer can approve, escalate to a human or request changes. The dashed arrow shows the author revising the work for another review. A synthesized approval alone cannot satisfy the independent review requirement for a PR commit.

## Human approval gates vs. autonomous mode

Every canonical delivery workflow supports both human-gated and autonomous execution without duplicating definitions:

- **Human-gated (default):** Pauses at `design-approval`, `merge-approval`, or `doc-review` in the **Workflows** dashboard (and sends push/Telegram notifications if enabled).
- **Start autonomous:** Pass `"Autonomous": true` when starting a workflow so delivery gates auto-resolve once consensus review and CI are green.
- **Switch mid-flight:** Send the `go-autonomous` signal to a running delivery workflow to approve its current delivery gate and run autonomously to completion.
- **Safety boundary:** Structured questions (`request-input` / `UweHumanInputWorkflow`), `advisory-review`, and `request-approval` are never auto-approved.

See [Autonomous Delivery](autonomous-delivery.md) for full gate authority rules and `ContinuationWorkflow` downstream triggers.

## Visual Workflow Editor

<p align="center">
  <img src="../.github/assets/phleet-workflow-editor.jpg" alt="Phleet visual workflow editor showing workflow steps, arguments, and live JSON/visual/split views" width="900">
</p>

Open **Workflow Definitions** in the dashboard to inspect seeded workflows, edit arguments or branch conditions, save new versions, or roll back to any previous version.

## Deep-dive references

- [Autonomous Delivery & Continuations](autonomous-delivery.md)
- [Durable Delegation](durable-delegation.md)
- [Human Input Requests](human-input-requests.md)
- [Workflow Event Values](workflow-event-values.md)
- [Workflow Failure Notifier](workflow-failure-notifier.md)
