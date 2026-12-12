# Documentation

Everything in `/docs` is built directly from `docs/` and `CHANGELOG.md` in [anurmatov/phleet](https://github.com/anurmatov/phleet) — every page links back to its source file on GitHub. Machine-readable index: [`/llms.txt`](/llms.txt).

## Start here

- [**Setup & Installation**](/docs/setup) — Install `phleet`, initialize `~/.phleet/`, auto-open the signed-in 3-step Setup Wizard, and manage optional profiles.
- [**CLI Reference (`phleet`)**](/docs/cli) — Full command, flag, profile, and state-directory reference for `init`, `open`, `auth`, `up`, `down`, `status`, `doctor`, `enable`/`disable`, and `upgrade`.
- [**Architecture**](/docs/architecture) — Core services, isolated internal networks, RabbitMQ dispatch, Temporal orchestration, and consensus review.
- [**Platform Support**](/docs/platform-support) — Supported host OSes, container architectures, and AI providers.

## Core concepts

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
- [**Upgrading**](/docs/upgrading/), [**Troubleshooting**](/docs/troubleshooting), [**Releases**](/docs/releases), and [**Changelog**](/docs/changelog).
