# Phleet

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset=".github/assets/phleet-logo-dark.svg">
    <img src=".github/assets/phleet-logo-light.svg" alt="phleet" width="360">
  </picture>
</p>

**A self-hosted team of AI agents that you run by talking to one of them.**

Phleet runs Claude, Codex, Gemini, and local-model agents as Docker containers on your own machine. You message one agent, the co-CTO, in built-in Web Chat or Telegram. It creates the other agents, hands them work, and runs workflows that design, implement and review changes, stopping for your approval at the gates you choose.

- **Yours.** Your provider credentials, your GitHub App, your host. Runtime state, workflow history and memory stay on your machine; outbound traffic goes only to the providers you configure.
- **Reviewed.** Work passes a consensus review by several agents, usually on different models, before it reaches you.
- **Changed while running.** Agents, their instructions and workflow definitions are versioned records you change from chat or the dashboard, with no redeploy.
- **Shared memory.** Every agent can search and store a common semantic memory.

<p align="center">
  <img src=".github/assets/phleet-dashboard.png" alt="Phleet dashboard: the agents and what each is doing, and the running workflows with the ones waiting for a decision" width="900">
  <br>
  <em>The dashboard: every agent and what it is doing, and the workflows waiting for you.</em>
</p>

## What you do with it

After setup one agent is running: the co-CTO. It is the only agent with the full agent-lifecycle and workflow-authoring toolset. You grow and run the fleet by talking to it in Telegram, in plain English.

| You say | What happens |
|---------|--------------|
| *"Create a new developer agent on sonnet, call it `alice`, give it Read/Edit/Bash and fleet-memory."* | The co-CTO calls `create_agent` → `manage_agent_*` → `provision_agent`. Container is up within a minute. |
| *"We don't need the research agent anymore, stop it and clean up the workspace."* | `stop_agent` / `deprovision_agent`. Container gone, workspace archived on request. |
| *"Update the developer role to always run `dotnet test` before committing."* | `create_instruction` with a new version, `manage_agent_instructions` to swap it in. Old version kept for rollback. No redeploy. |
| *"Draft a workflow that spawns a design review, waits for my approval, then runs implementation."* | `create_workflow_definition` produces a versioned JSON definition you can run immediately — or open in the visual editor and tweak. |
| *"Start a PR implementation workflow on issue #123 using agent `alice`."* | `temporal_start_workflow`. The co-CTO pings you at the human-review gate; you reply *approved* / *changes_requested* / *rejected*. |
| *"Memorize that we use Conventional Commits in this repo."* | Stored in fleet-memory (Qdrant + embeddings), searchable by every agent from any future session. |
| *"Keep an eye on the fleet while I'm away."* | The co-CTO maintains an active task-tracker memory, reviews production-risk changes proposed by worker agents before they run, and facilitates the shared Telegram coordination group. |

<p align="center">
  <a href="https://youtu.be/DIx7Y3GfmGc">
    <img src="https://img.youtube.com/vi/DIx7Y3GfmGc/maxresdefault.jpg" alt="I Have an AI Co-CTO. Here's Us Shipping a PR Together" width="720">
  </a>
  <br>
  <em>Watch a one-line request go from idea to merged PR — multi-agent design, consensus review, and prod deploy in ~5 minutes.</em>
</p>

## Quickstart

You need:

- **Docker 24+ with Compose**, ~4–8 GB RAM and 20 GB free disk.
- **An AI provider subscription or local model server**: Claude, Codex, Gemini (Antigravity), or a local Ollama / LM Studio server. No host CLI installs are required — `phleet auth` runs headless login inside the pinned agent image.
- **Telegram & GitHub App are optional** — built-in Web Chat works out of the box, and you can connect Telegram or GitHub during the browser wizard or anytime later.

```bash
curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash
phleet init
```

`install.sh` downloads and SHA-256 verifies the standalone `phleet` binary (macOS & Linux; Windows binaries are attached to GitHub Releases). `phleet init` generates secrets, initializes `~/.phleet/` (or detects an existing `./fleet/.env`), pulls pinned GHCR images, starts the core stack with built-in Web Chat, and automatically opens the dashboard signed in via a one-time local link (pass `--no-open` to skip). Use `phleet init --build` inside a source checkout to build locally.

1. Follow the **3-step Setup Wizard** in the browser window that opens (or run `phleet open` anytime; on headless/SSH hosts open **http://localhost:3700** and sign in with `ORCHESTRATOR_AUTH_TOKEN` from `~/.phleet/.env`): authenticate an AI provider (`phleet auth claude|codex|gemini`, or pick Ollama / LM Studio), optionally connect Telegram or GitHub, and launch your first Co-CTO agent.
2. Start chatting immediately in built-in **Web Chat** (or Telegram if connected).

Existing installations must first follow the [mandatory identity migration](docs/agent-identity.md#existing-install-migration); upgrade requires the preserved shared signing key and verified signed callers.

Day-to-day CLI commands:

```bash
phleet open                        # open the dashboard signed in automatically
phleet up / phleet down            # start or stop the stack
phleet status / phleet doctor      # health, provider tokens, and preflight checks
phleet auth claude|codex|gemini    # headless provider login + 30m auto-refresh schedule
phleet enable telegram|voice|browser|secrets|temporal-ui
phleet upgrade [v0.1.0] [--build]  # Qdrant-safe, pull-before-down upgrade
```

The full walk-through, including optional profiles, Telegram setup, and upgrades, is in [docs/setup.md](docs/setup.md).

### Remove Phleet

`phleet down` stops Compose services but preserves containers and volumes. For permanent removal, follow the [uninstall steps](docs/setup.md#uninstall) to remove agent and Compose containers, volumes, local state, and the CLI binary.

## How it works

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset=".github/assets/phleet-architecture-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset=".github/assets/phleet-architecture-light.svg">
    <img src=".github/assets/phleet-architecture-light.svg" alt="Phleet architecture: clients, edge control plane, RabbitMQ message bus, multi-provider agent containers, signed MCP tools, and isolated Temporal, Qdrant, and secret-proxy networks" width="960">
  </picture>
</p>

1. The orchestrator seeds default roles and workflow definitions into MySQL on first start, and the 3-step Setup Wizard launches your first Co-CTO agent.
2. Each agent container starts, loads its signed identity (`fa1`) and optional GitHub App JWT, and launches a persistent AI process (`claude -p`, `codex app-server`, or `agy acp`).
3. Agents receive tasks via built-in Web Chat, Telegram, or RabbitMQ and stream responses back.
4. Temporal workflows orchestrate multi-step, multi-agent tasks.
5. Fleet Memory provides shared semantic memory across all agents (search, store, retrieve).

The services, how a task flows, consensus review and the visual workflow editor are in [docs/architecture.md](docs/architecture.md).

## Providers and platforms

| Provider | Status | Details |
|---|---|---|
| Claude | Most used | |
| Codex | Supported, less run time than Claude | |
| Antigravity (`gemini`) | Supported (Google AI subscription via ACP) | [docs/providers/gemini.md](docs/providers/gemini.md) |
| A local model through Claude or Codex (for example Ollama) | Supported | [docs/providers/local-models.md](docs/providers/local-models.md) |
| GLM on a Z.ai GLM Coding Plan, through Codex | Supported, subscriber-only | [docs/providers/codex-hosted-models.md](docs/providers/codex-hosted-models.md) |

Runs on macOS (Apple silicon) and Linux. Windows through Docker Desktop and WSL2 is unverified. The full table is in [docs/platform-support.md](docs/platform-support.md).

## Optional features

Built-in Web Chat (`comms`) is enabled by default on fresh installs. Push notifications, secret placeholders, primary-human priority, autonomous delivery, and usage reporting are opt-in:

- **Web Chat & iOS app ([phleet-ios](https://github.com/anurmatov/phleet-ios))**, one durable thread per agent: [docs/comms-deployment.md](docs/comms-deployment.md).
- **Phone connection and push notifications** for waiting gates, failed workflows and agents that went down: [docs/phone-setup-code.md](docs/phone-setup-code.md), [docs/push-notifications.md](docs/push-notifications.md).
- **Secret placeholders**, so a bound secret is never written into an agent container: [docs/secret-placeholders.md](docs/secret-placeholders.md). The same page covers **MCP endpoint headers**: an HTTP MCP endpoint sent headers whose values come from the agent's Env Refs, named but never typed. A bound Env Ref goes out as its placeholder and is never rendered; an unbound one is written as its `.env` value into the agent's owner-only MCP files.
- **Credentials for Qdrant and Temporal**, for a deployment that has put an API key in front of its Qdrant or a bearer token in front of its Temporal: [docs/datastore-client-auth.md](docs/datastore-client-auth.md).
- **Primary-human priority**, which puts your messages ahead of routine queued work: [docs/primary-human-priority.md](docs/primary-human-priority.md).
- **Autonomous delivery**, parameterized `Autonomous: true` runs, mid-flight `go-autonomous`, and durable continuations: [docs/autonomous-delivery.md](docs/autonomous-delivery.md).
- **Human input requests**, exact questions an agent can put to you: [docs/human-input-requests.md](docs/human-input-requests.md).
- **Usage feed and the Usage page**, token use and provider-reported cost per agent, model and hour: [Usage feed](#usage-feed) below.

### Usage feed

Off by default. When it is on, each agent sends one row for every provider turn that reached its own result, with metadata only and no message text. The orchestrator forwards each row to an external usage receiver, and the dashboard's **Usage** page reads the receiver's bounded summary back. The receiver contract is `POST /api/usage` (`{"rows":[row]}`) and `GET /api/usage?from=&to=&metric=` (at most 168 hours, the top 20 groups, hourly UTC buckets).

| `.env` key | default | orchestrator setting |
|---|---|---|
| `USAGE_ENABLED` | `false` | `Usage__Enabled` |
| `USAGE_RECEIVER_URL` | empty | `Usage__ReceiverUrl`: the receiver's origin only, e.g. `http://usage-receiver:3900` |
| `USAGE_AUTH_TOKEN` | empty | `Usage__AuthToken`: the receiver's bearer |

- **Turning it on:** set all three, recreate the orchestrator, then reprovision the agents. Agents get only `Usage__Enabled=true`; the receiver address and bearer stay in the orchestrator. Enabled with a URL that is not a plain origin, or with no token, it stays off, logs `usage_misconfigured` once, and the page says it is not configured.
- **What a row means:** a missing value was not reported and a `0` was reported as zero. Claude and Codex report session totals; each row carries this turn's difference plus the provider's totals (`cum_*`). A row with no comparable earlier turn (first turn, new session, process or model, or a counter that went down) is marked `delta_reset` and kept out of every sum. Delivery is best effort: a full queue, a stopped broker or a receiver error drops the row, with no retry.
- **What the page shows:** recorded turns only, as a provider-reported estimate, not a bill. A partial value is labelled a subtotal with its coverage. The page fetches on load, on a filter change and on Refresh, and never polls.
- **Rotating the bearer:** set the new token on the receiver and `USAGE_AUTH_TOKEN` together (the Credentials page masks it), then recreate the orchestrator. Until both match, rows are dropped and the page answers `usage_unavailable`. Do not print the token anywhere.
- **Turning it off:** set `USAGE_ENABLED=false`, recreate the orchestrator and reprovision the agents. The receiver, its schema and the stored rows are untouched.

## Send a photo or file to Telegram

An agent with the `mcp__fleet-telegram__send_message` grant can upload any image or file to the
internal `telegram-media` bucket of the share store (`mc cp /path/to/file fleet/telegram-media/{agent}/{file}`)
and attach it via `file_url`:

```json
{"chat_id":"123456789","file_url":"telegram-media/agent1/chart.png","text":"Latest metrics"}
```

- `file_url` accepts a store key (`telegram-media/...` or `fleet/telegram-media/...`), an internal store URL (`http://fleet-minio:9000/telegram-media/...`), or an optional `Minio:PublicUrl`. Arbitrary external URLs and redirects are rejected.
- `fleet/telegram-media` is internal to `fleet-net` (not proxied publicly) and expires objects automatically after 7 days.
- `file_type` is optional (`auto` default, `photo` up to 10 MiB, or `document` up to 50 MiB). Auto mode sends `.png`/`.jpg`/`.jpeg`/`.webp` up to 10 MiB as a photo and everything else as a document.
- `text` is attached as the caption when it fits within Telegram's 1024-character caption limit; longer text is sent as a follow-up message.

The older `send_media` tool and its `/dev/shm` outbox are removed. A leftover `mcp__local-media__send_media` grant does nothing and stale `local-media` server entries are dropped from every provider's MCP configuration.

## Telegram tool display

`Agent:ShowStats=false` hides the stats and expandable tool list below the final reply.
`Agent:SuppressToolMessages=true` independently hides separate tool messages during the turn.
Set both to hide both Telegram tool displays without turning off name-only client progress events.

## Documentation

| Topic | Where |
|---|---|
| Setup in detail, start and stop, upgrading | [docs/setup.md](docs/setup.md) |
| `phleet` CLI command & flag reference | [docs/cli.md](docs/cli.md) |
| Services, task flow, consensus review, workflow editor | [docs/architecture.md](docs/architecture.md) |
| Agents, roles, project contexts, MCP grants, schedules | [docs/agents.md](docs/agents.md) |
| Workflows, consensus review, visual editor & autonomy | [docs/workflows.md](docs/workflows.md) |
| AI providers (Claude, Codex, Gemini, Local, GLM) | [docs/providers/](docs/providers/README.md), [docs/platform-support.md](docs/platform-support.md) |
| Configuration files, size warnings, agent config fields | [docs/configuration.md](docs/configuration.md) |
| Memory search: what it finds, filters, settings | [docs/memory-search.md](docs/memory-search.md) |
| Sign-in, agent identity, secret placeholders | [docs/sign-in.md](docs/sign-in.md), [docs/agent-identity.md](docs/agent-identity.md), [docs/secret-placeholders.md](docs/secret-placeholders.md) |
| Troubleshooting | [docs/troubleshooting.md](docs/troubleshooting.md) |
| Upgrade notes for existing installations | [docs/upgrading/](docs/upgrading/README.md) |
| Building and testing from source | [docs/development.md](docs/development.md) |
| Client & wire contracts | [docs/conversation-protocol.md](docs/conversation-protocol.md), [docs/first-party-api.md](docs/first-party-api.md), [docs/workflow-event-values.md](docs/workflow-event-values.md) |

## Community

Questions? Join the public Telegram group: https://t.me/phleet. Cholpon, a community agent running on Phleet itself, answers there.

Prefer GitHub? Open an issue: https://github.com/anurmatov/phleet/issues

## Contributing and license

See [CONTRIBUTING.md](CONTRIBUTING.md). MIT — see [LICENSE](LICENSE).
