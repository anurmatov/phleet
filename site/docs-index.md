# Phleet documentation

Phleet runs a team of AI agents in Docker. Give each one a role and a model. Chat with an agent directly, bring one into a Telegram group or have several work together.

## Start here

1. [**Choose a provider**](/docs/providers/) — Sign in with an existing subscription or connect [a local model](/docs/providers/local-models).
2. [**Install Phleet**](/docs/setup) — Launch the stack and send your first message. GitHub and Telegram are optional for chat.
3. [**Give an agent a role**](/docs/agents#give-an-agent-a-role) — Try a budget helper or a quiz host, then write instructions for your own agent.

[Try the interactive examples](/#demo) before installing. For a coding workflow, [follow a pull request](/docs/first-workflow) or [watch the demo](https://youtu.be/DIx7Y3GfmGc).

## Running Phleet

- [**CLI Reference (`phleet`)**](/docs/cli) — Full command, flag, profile, and state-directory reference for `init`, `open`, `auth`, `up`, `down`, `status`, `doctor`, `enable`/`disable`, and `upgrade`.
- [**Architecture**](/docs/architecture) — Core services, isolated internal networks, RabbitMQ dispatch, Temporal orchestration, and consensus review.
- [**Platform Support**](/docs/platform-support) — Supported host OSes, container architectures, and AI providers.

## Core concepts

- [**Projects and GitHub integrations**](/docs/projects) — Organize agents and repositories, create or reuse a GitHub App, and handle setup requests from chat.

- [**Agents, Roles & Project Contexts**](/docs/agents) — How agent containers start, versioned role instructions, inline vs. indexed project contexts, MCP grants, and schedules.
- [**Workflows & Visual Editor**](/docs/workflows) — Seeded UWE workflows, consensus review, human approval gates vs. autonomous mode, and live editing with no redeploy.
- [**Memory Search**](/docs/memory-search) — Scoped semantic memory backed by Qdrant and local ONNX embeddings.
- [**Configuration**](/docs/configuration) — State directory layout, size warnings, usage feed, stall timeouts, and agent config fields.
- [**Output Styles**](/docs/output-styles) — Formatting agent replies for chat vs. structured reports.

## AI providers

- [**Providers Overview**](/docs/providers/) — Side-by-side comparison of Claude, Codex, Gemini (Antigravity), Local Models (Ollama & LM Studio), and GLM Coding Plan, plus containerized `phleet auth` and live token health.
- [**Gemini / Antigravity**](/docs/providers/gemini), [**Local Models**](/docs/providers/local-models), [**Codex Hosted Models**](/docs/providers/codex-hosted-models), [**Harness Defaults**](/docs/providers/harness-defaults), and [**Provider Sessions**](/docs/provider-sessions).

## Chat, Telegram & apps

- [**Telegram**](/docs/telegram) & [**Primary-Human Priority**](/docs/primary-human-priority) — Bot wiring, file attachments, reactions, and interrupt priority.
- [**Web Chat & Comms**](/docs/comms-deployment) — Built-in Web Chat and first-party iOS conversations, [phone QR setup](/docs/phone-setup-code), and [push notifications](/docs/push-notifications).

## Security & operations

- [**Sign-in**](/docs/sign-in), [**Agent Identity**](/docs/agent-identity), [**Secret Placeholders**](/docs/secret-placeholders), and [**Datastore Client Auth**](/docs/datastore-client-auth).
- [**Activity**](/docs/activity) — See what every agent and workflow is doing now and did in the last 14 days.
- [**Manage Containers**](/docs/containers) — Check resource use, follow logs and restart a service.
- [**Upgrading**](/docs/upgrading/), [**Troubleshooting**](/docs/troubleshooting), [**Releases**](/docs/releases), and [**Changelog**](/docs/changelog).

These docs come from [the Phleet repository](https://github.com/anurmatov/phleet). A [machine-readable index](/llms.txt) is also available.
