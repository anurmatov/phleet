# Architecture

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../.github/assets/phleet-architecture-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="../.github/assets/phleet-architecture-light.svg">
    <img src="../.github/assets/phleet-architecture-light.svg" alt="Phleet architecture: clients, edge control plane, RabbitMQ message bus, multi-provider agent containers, signed MCP tools, and isolated Temporal, Qdrant, and secret-proxy networks" width="960">
  </picture>
</p>

## What runs

`phleet init` provisions the core stack plus built-in Web Chat (`comms`, enabled by default). Agents and most services share the `fleet-net` Docker network; no agent joins the Temporal or Qdrant datastore networks (`fleet-temporal-net` and `fleet-memory-net`). Agents with secret bindings also join `fleet-secrets-net` to reach the secret proxy. See [Agent Identity](agent-identity.md#networks).

**Core services (always started):**

- `rabbitmq` — message broker for all agent task dispatch and replies
- `fleet-mysql` — agent config, versioned instructions, workflow definitions, and task history
- `qdrant` — vector store for Fleet Memory (on `fleet-memory-net`, reached only by `fleet-memory`)
- `temporal-postgresql` & `temporal-server` — durable workflow engine (on `fleet-temporal-net`, reached only by the orchestrator, Temporal bridge, and optional `temporal-ui`)
- `fleet-share` (+ `fleet-share-init`, SeaweedFS) on a fresh install, or `fleet-minio` (+ `fleet-minio-init`) where MinIO already holds files — S3-compatible store for inter-agent file sharing, reached as `fleet-minio:9000` either way ([setup](setup.md#5-share-store))
- `fleet-memory` — semantic memory MCP server with local ONNX embeddings
- `fleet-orchestrator` — agent registry, config generation, auth, and container lifecycle manager
- `fleet-temporal-bridge` — Temporal workflow worker and MCP bridge
- `fleet-bridge` — RabbitMQ relay
- `fleet-dashboard` — web UI and reverse proxy at http://localhost:3700

**Default-on and optional Compose profiles (`phleet enable <profile>`):**

- `comms` *(default ON)*: `fleet-comms` + `comms-mysql` — built-in Web Chat and iOS first-party conversations ([docs/comms-deployment.md](comms-deployment.md))
- `comms-media`: `comms-seaweedfs` (or legacy MinIO) — attachment storage for journal media
- `telegram`: `fleet-telegram` — Telegram bot bridge and MCP notification tools ([docs/telegram.md](telegram.md))
- `voice`: `fleet-whisper` + `fleet-kokoro-tts` — speech-to-text and text-to-speech
- `browser`: `fleet-playwright` — browser automation MCP server
- `secrets`: `fleet-secrets` — swaps placeholders for bound secrets on outbound HTTPS/SSH/MCP calls, on its own `fleet-secrets-net` ([docs/secret-placeholders.md](secret-placeholders.md))
- `temporal-ui`: `temporal-ui` — Temporal web UI on loopback port `8080`

## Network & identity boundaries

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../.github/assets/phleet-network-isolation-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="../.github/assets/phleet-network-isolation-light.svg">
    <img src="../.github/assets/phleet-network-isolation-light.svg" alt="Phleet network and identity isolation: fleet-net for agents and services, isolated fleet-memory-net for Qdrant, fleet-temporal-net for Temporal, and fleet-secrets-net for bound secret substitution" width="960">
  </picture>
</p>

### Host access (Docker socket)

`fleet-orchestrator` mounts `/var/run/docker.sock` to provision and manage `fleet-*` containers. The credential-reload route can restart only `fleet-telegram`, `fleet-bridge`, and `fleet-temporal-bridge`. That route limit is not a Docker permission boundary: the orchestrator's socket grants control of the host Docker daemon.

Agent containers do not mount the socket by default. **Mount Docker socket** is a per-agent opt-in that grants the agent the same host Docker access. Leave it off unless the agent must manage containers. By default, agents join `fleet-net`, not the separate Qdrant and Temporal networks. Secret-bound agents also join the internal secret proxy network; tool access is controlled by signed agent identity and grants. These controls do not sandbox a container with Docker socket access.

## How a task flows

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../.github/assets/phleet-task-flow-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="../.github/assets/phleet-task-flow-light.svg">
    <img src="../.github/assets/phleet-task-flow-light.svg" alt="Sequence diagram showing how a task flows from chat through the co-CTO, RabbitMQ, Temporal, and a worker agent, then back" width="960">
  </picture>
</p>

You message the co-CTO in built-in Web Chat, Telegram, or the iOS app. It starts a Temporal workflow via `fleet-temporal-bridge`. The workflow publishes a task directive into RabbitMQ; the worker agent picks it up from its queue, does the work (reading memory, editing code, opening a PR), and publishes the result back through RabbitMQ. The workflow resumes, notifies the co-CTO, and you get a reply with the outcome. Model Context Protocol (MCP) tool calls (start workflow, read memory, manage agents) go directly from the agent to the MCP server using its signed `fa1` identity; inter-agent work flows through RabbitMQ.

## Consensus review

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../.github/assets/phleet-consensus-review-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="../.github/assets/phleet-consensus-review-light.svg">
    <img src="../.github/assets/phleet-consensus-review-light.svg" alt="Consensus review flow: multiple reviewer agents evaluate a subject in parallel; unanimous approved or any needs_human_review skips synthesis, while mixed verdicts go to a synthesizer and loop on changes_requested" width="960">
  </picture>
</p>

Used inside the design, PR-implementation, and memory-store workflows. Multiple reviewer agents — usually different models — evaluate the subject in parallel. Unanimous `approved` advances without synthesis, and any `needs_human_review` escalates directly to a human. Only mixed verdicts go to the synthesizer, whose consolidated verdict follows the same paths (`changes_requested` loops back to the author for revision and re-review).

## Visual Workflow Editor

Workflows can be authored as versioned JSON definitions through the dashboard's visual editor — no code, no redeploy. Control-flow primitives (`sequence`, `parallel`, `loop`, `branch`), agent delegation, child-workflow spawning, and signal-waiting compose into Temporal workflows that run on the same engine as compiled ones.

<p align="center">
  <img src="../.github/assets/phleet-workflow-editor.jpg" alt="Phleet workflow editor — visual editor for Temporal workflow definitions" width="900">
  <br>
  <em>Editing a workflow definition — steps, arguments, and live JSON/visual/split views.</em>
</p>
