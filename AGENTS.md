# Fleet (phleet) — Repository Instructions

`anurmatov/phleet` is the **public** open-source codebase for Fleet, a multi-agent AI system built on .NET 10, RabbitMQ, Temporal, Qdrant, MySQL, and a React/TypeScript dashboard.

> **Public repository rule:** Never include private deployment details (real agent/person names, Telegram chat/group IDs, internal hostnames/IPs, bot token variable names, credentials, or user data) in code, comments, tests, docs, or PR descriptions. Use generic placeholders (`agent1`, `<agent-name>`).

## Build and Test

```bash
dotnet build                                         # build entire solution
dotnet test                                          # run all unit tests
dotnet test tests/Fleet.Agent.Tests/                 # single test project
CGO_ENABLED=0 go test ./cli/...                      # phleet CLI tests
cd src/fleet-dashboard && npm ci && npm run build    # dashboard build
python3 -m unittest discover tests/scripts           # CI & script tests
```

Docker/integration harnesses (run when touching the corresponding area):
- `bash tests/dashboard-proxy/run.sh` — dashboard nginx dynamic DNS (`resolver 127.0.0.11`; never hardcode `proxy_pass` host)
- `bash tests/memory-qdrant/run.sh` / `secured.sh` — real Qdrant index & auth tests
- `bash tests/secret-proxy/run.sh` / `mcp-headers.sh` — secret placeholder forwarder & MCP header tests
- `bash tests/antigravity-cli/run.sh` — pinned `agy` CLI config & update-disable tests
- `dotnet test tests/Fleet.Agent.Tests --filter EntrypointPrepare` — startup, refusal, and key-isolation tests
- `bash tests/entrypoint-codex/run.sh` — Codex config generation and TOML parsing (build Fleet.Agent first)

## Architecture and Core Seams

Each agent runs in a .NET 10 container that loads DB-generated config from `Fleet.Orchestrator`, receives tasks via Telegram, First-Party Chat (`Fleet.Comms`), or RabbitMQ/Temporal, drives a persistent provider CLI process, streams NDJSON/JSONL responses, and reports heartbeats.

- **Wire contracts (`src/Fleet.Contracts`)**: Zero external packages or project references. Every cross-service broker/HTTP payload (`RelayMessage`, `AgentHeartbeat`, `ConfigChangedEvent`, `TokenUpdatePayload`, gate/broker constants, `JournalTokens`) lives here alone — never redeclare them in a service. Exact wire samples live in `tests/fixtures/wire/`; services deploy one at a time, so never rename, reorder, add required fields, or change null-writing unintentionally (`FLEET_WIRE_GOLDEN_RECORD=1` updates intentionally changed samples).
- **Shared utilities (`src/Fleet.Shared`)**: Zero external packages or project references (`SharedDependencyTests`). Telegram formatters live in `Fleet.Shared.Telegram` and RabbitMQ/peer-config helpers in `Fleet.Shared.Messaging` (both keep the `Fleet.Shared` namespace).
- **Container startup (`entrypoint.sh` & `src/Fleet.Agent/Prepare/`)**: `entrypoint.sh` handles only shell-level startup (hosted-key handoff, CA trust, credential copy/removal, GitHub auth, broker wait, `exec dotnet`). It never parses `appsettings.json` or writes provider config files; `dotnet Fleet.Agent.dll prepare facts|config` owns both and fails closed (exit 1).
- **Orchestrator provisioning preflight**: With `ConnectionStrings:OrchestratorDb` set, missing/blank `Provisioning:BaseDir` (`FLEET_BASE_DIR`) or explicitly blank `Provisioning:EnvFilePath` exits 1 before migration/seeding. Unset `EnvFilePath` defaults to `/app/deploy/.env`. `seed.example.json` ships with no agents (provisioned via dashboard/API).
- **Orchestrator database (`OrchestratorDatabase`)**: MySQL by default, SQLite opt-in (`Database:Provider`). A model change needs a migration for each: `dotnet ef migrations add <Name> --context OrchestratorDbContext`, and the same with `--context SqliteOrchestratorDbContext --output-dir Migrations/Sqlite`.
- **Prompt assembly & project contexts (`PromptBuilder`, `AgentFileWriter`, `PromptSizePolicy`)**: Role instructions (`roles/<name>/system.md`) inline in `InstructionOrder` (`_base` pinned first). Project contexts (`projects/<name>/context.md`) inline when an agent has 1 project, no file-read tools (`Read`/`Bash`), or combined contexts ≤ 8 KiB; larger multi-project agents receive a compact `## Assigned Projects` index pointing to each mounted `context.md`. `AgentFileWriter` removes unassigned role/project subdirectories on provision. Advisory soft limits: `PromptSizeWarnings:InstructionBytes` (default `10000`) and `PromptSizeWarnings:ProjectContextBytes` (default `4000`).
- **Configuration priority**: Environment variables (`.env`) > orchestrator-generated per-agent `appsettings.json` > image defaults. Tracked repo root stays clean; runtime state lives under `~/.phleet/` (or legacy `./fleet/`). The standalone Go CLI (`cli/`, stdlib-only, `CGO_ENABLED=0`) owns install/init/auth/profile/upgrade lifecycle and embeds `docker-compose.example.yml`, `seed.example.json`, and `deploy/*` via `assets.go`.

## Providers and CLI Pins

| Provider | Auth | Process model | System prompt delivery | MCP transport |
|----------|------|---------------|------------------------|---------------|
| `claude` | `~/.claude/.credentials.json` | Persistent `claude -p`, resumed via `--resume` | `--append-system-prompt-file` | HTTP/SSE + stdio |
| `codex` | `~/.codex/auth.json` | Persistent `codex app-server --listen stdio://` (JSON-RPC 2.0), resumed via `thread/resume` | `thread/start` / `thread/resume` `baseInstructions` | HTTP via `~/.codex/config.toml` (`prepare config`) |
| `gemini` | `~/.gemini/antigravity-cli/antigravity-oauth-token` (refreshed via pinned `agy`) | Persistent `agy acp --dangerously-skip-permissions` (JSON-RPC 2.0), resumed via `session/load` | `session/new` `_meta.antigravity.systemPrompt.append` | HTTP + stdio via `~/.gemini/config/mcp_config.json` (`prepare config`) |

Pinned in `Dockerfile` (Codex) and in `provider-cli-pins.env` (Claude Code and `agy`). The images do not contain Claude Code or `agy`: `scripts/provider-cli.sh`, installed as `/usr/local/bin/claude` and `/usr/local/bin/agy`, downloads the pinned archive on first use and checks its SHA-256 (#800):
- `@anthropic-ai/claude-code@2.1.358`
- `@openai/codex@0.177.4` (must stay in lockstep with `protocols/codex-app-server-v2/` and CI schema check)
- `agy` `1.5.28` (per-arch SHA-256 verified release binary; `useAiCredits: false`, `useG1Credits: false`; strips `GEMINI_API_KEY`/`GOOGLE_API_KEY`)

When bumping a provider CLI: update every active install pin in the same commit, regenerate `protocols/codex-app-server-v2/` for Codex bumps, and check alias resolution (`opus`/`sonnet`/`haiku`) for Claude bumps.

## Feature Documentation Map

Read the relevant doc before modifying that subsystem — detailed contracts and `MUST NOT` invariants live there, not duplicated here:

| Area | Doc |
|------|-----|
| System architecture & service topology | [docs/architecture.md](docs/architecture.md) |
| Setup, config keys, size warnings, usage feed, provider rate limits, run links, stall timeout, agent-managed schedules | [docs/configuration.md](docs/configuration.md), [docs/setup.md](docs/setup.md) |
| Provider sessions & reprovision `session=auto\|fresh` | [docs/provider-sessions.md](docs/provider-sessions.md) |
| Harness defaults & `harnessExtra` | [docs/providers/harness-defaults.md](docs/providers/harness-defaults.md) |
| Local & hosted models (Claude local, Codex local, `zai/`, Gemini) | [docs/providers/local-models.md](docs/providers/local-models.md), [claude-local-models.md](docs/providers/claude-local-models.md), [codex-local-models.md](docs/providers/codex-local-models.md), [codex-hosted-models.md](docs/providers/codex-hosted-models.md), [gemini.md](docs/providers/gemini.md) |
| Telegram display, `send_message` files, reply metadata, images, media | [docs/telegram.md](docs/telegram.md), [docs/primary-human-priority.md](docs/primary-human-priority.md) |
| Agent identity (`fa1`), MCP auth, tool grants | [docs/agent-identity.md](docs/agent-identity.md), [docs/acl-rollout.md](docs/acl-rollout.md) |
| Secret placeholders, SSH gate, MCP endpoint headers, tool discovery | [docs/secret-placeholders.md](docs/secret-placeholders.md) |
| Qdrant & Temporal client credentials | [docs/datastore-client-auth.md](docs/datastore-client-auth.md) |
| Activity feed: turn and run cards, what is kept, owner-only routes | [docs/activity.md](docs/activity.md) |
| Memory search & Qdrant indexing | [docs/memory-search.md](docs/memory-search.md) |
| Sign-in, Comms, conversations & text journal | [docs/sign-in.md](docs/sign-in.md), [docs/comms-journal.md](docs/comms-journal.md), [docs/comms-deployment.md](docs/comms-deployment.md), [docs/conversation-protocol.md](docs/conversation-protocol.md) |
| Workflows, durable delegation, failure notifier, human input, autonomous delivery | [docs/durable-delegation.md](docs/durable-delegation.md), [docs/workflow-failure-notifier.md](docs/workflow-failure-notifier.md), [docs/human-input-requests.md](docs/human-input-requests.md), [docs/autonomous-delivery.md](docs/autonomous-delivery.md) |
| Push notifications & output styles | [docs/push-notifications.md](docs/push-notifications.md), [docs/output-styles.md](docs/output-styles.md) |
| Upgrade runbooks & troubleshooting | [docs/upgrading/README.md](docs/upgrading/README.md), [docs/troubleshooting.md](docs/troubleshooting.md) |

## Cross-Cutting Invariants

- **Keep changes minimal**: solve the actual problem directly without speculative policy layers, allowlist frameworks, or unrelated refactors.
- **Never log or return secrets**: no raw tokens, device secrets, placeholders, header values, signing keys, or Qdrant/Temporal credentials in logs, responses, or notifications.
- **Fail closed on auth and startup config**: invalid identity/grants, missing required startup config, or invalid provider config must refuse explicitly (HTTP 401/403/400 or process `Environment.Exit(1)` — note arm64 unhandled throws can spin instead of exiting).
- **Preserve backward-compatible wire formats**: never break rolling one-service-at-a-time deploys; keep `tests/fixtures/wire/` golden tests green.
- **Keep client construction on the single seam**: `QdrantConnection` for Qdrant, `TemporalConnect` for Temporal, `HarnessDefaults.Build` for harness defaults, `SecretGrantPlanner.Plan` for secret delivery, `McpToolPlan.Build` for MCP tool listing.
