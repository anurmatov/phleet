# Documentation

Everything in `/docs` is built directly from the `docs/` directory and `CHANGELOG.md` in [anurmatov/phleet](https://github.com/anurmatov/phleet). Every page links straight to its source file on GitHub.

## Start here

- [**Setup & CLI**](/docs/setup) — Install `phleet`, initialize `~/.phleet/`, enable optional profiles, and upgrade safely.
- [**Architecture**](/docs/architecture) — Service topology, isolated internal networks, RabbitMQ relay, Temporal workflows, and consensus review.
- [**Configuration**](/docs/configuration) — Environment variables, dashboard config keys, prompt size limits, schedules, and run links.
- [**Platform Support**](/docs/platform-support) — Supported host OSes, architectures, and container runtimes.

## AI Providers

- [**Harness Defaults**](/docs/providers/harness-defaults) — Per-provider runtime defaults and `harnessExtra` overrides.
- [**Provider Sessions**](/docs/provider-sessions) — Persistent CLI sessions and `session=auto|fresh` reprovisioning.
- [**Gemini / Antigravity**](/docs/providers/gemini) — Google AI subscription integration over ACP.
- [**Local Models**](/docs/providers/local-models) — Running agents against Ollama or LM Studio ([Claude local](/docs/providers/claude-local-models), [Codex local](/docs/providers/codex-local-models)).
- [**Codex Hosted Models**](/docs/providers/codex-hosted-models) — Z.ai GLM Coding Plan through Codex.

## Security & Identity

- [**Sign-in**](/docs/sign-in) — Unified browser cookies, one-time CLI handoff links, and iOS device tokens.
- [**Agent Identity**](/docs/agent-identity) — Signed per-agent `fa1` tokens, MCP authorization, and network boundaries.
- [**Secret Placeholders**](/docs/secret-placeholders) — Injecting credentials, MCP headers, and SSH keys without exposing secrets to agents.
- [**Datastore Client Auth**](/docs/datastore-client-auth) — Securing Qdrant and Temporal client connections.

## Chat, Telegram & Workflows

- [**Telegram**](/docs/telegram) & [**Primary-Human Priority**](/docs/primary-human-priority) — Bot setup, file attachments, reactions, and interrupt priority.
- [**Built-in Web Chat & Comms**](/docs/comms-deployment) — Durable first-party conversations, journal, [phone setup QR codes](/docs/phone-setup-code), and [push notifications](/docs/push-notifications).
- [**Memory Search**](/docs/memory-search) — Scoped semantic memory backed by Qdrant and local ONNX embeddings.
- [**Durable Delegation**](/docs/durable-delegation), [**Human Input Requests**](/docs/human-input-requests), and [**Autonomous Delivery**](/docs/autonomous-delivery) — Multi-agent Temporal workflows with human gates or end-to-end autonomy.

## Operations

- [**Upgrading**](/docs/upgrading/) — Release upgrade runbooks and Qdrant minor-version safety checks.
- [**Troubleshooting**](/docs/troubleshooting) — Diagnosing container startup, auth, and provider issues.
- [**Releases**](/docs/releases) & [**Changelog**](/docs/changelog) — Release process and operator-facing changes.
