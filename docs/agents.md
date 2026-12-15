# Agents, roles & project contexts

Each agent in Phleet runs as an isolated Docker container supervised by `fleet-orchestrator`. You manage agents from the dashboard, the 3-step Setup Wizard, or by talking to your Co-CTO agent.

## Give an agent a role

A role tells an agent what to do and how to talk to you. For example, a budget helper might stick to the numbers while a quiz host keeps your friends guessing. These are examples of roles you can create.

1. After [setup](setup.md), describe the agent you want to your Co-CTO in Web Chat. You can also create role instructions under **Instructions** and assign them under **Agents → New agent**.
2. Choose a model and the tools the agent needs. Both examples below can work from the text you send, without repository or bank access.
3. Launch the agent and try a short conversation. Refine its instructions under **Instructions** and reprovision it when you change its configuration.

### Budget helper

> Create a budget helper called agent1. Compare the spending totals I paste into chat. Show the difference for each category and the overall change. Ask about missing numbers instead of guessing.

Try it with sample figures. “In May I spent $260 on groceries, $90 on dining out and $40 on transit. In June those amounts were $285, $60 and $55. What changed?” Check for a $10 increase overall, even though dining out fell by $30.

### Group chat host

> Create a quiz host called agent2. Be playful and brief. Ask one riddle at a time. Wait for a guess, give a hint when asked and let someone else choose the next topic.

Test it in Web Chat first. To bring the agent into a group, [enable Telegram](setup.md), configure the agent’s bot, and allow the intended group and participants in its Telegram settings. Mention the bot in the group to start a round. Give a group agent only the context and tools you want it to use there.

## How an agent container works

When an agent is provisioned, `fleet-orchestrator` renders its database-backed configuration into a read-only `appsettings.json`, mounts its workspace and assigned role/project files, and launches the container:

1. `entrypoint.sh` handles shell-level startup (CA trust, credential copy, GitHub App token setup, broker readiness wait) and invokes `dotnet Fleet.Agent.dll prepare facts|config`.
2. `prepare config` writes provider-native MCP config (`~/.claude`, `~/.codex/config.toml`, or `~/.gemini/config/mcp_config.json`) with the agent's signed `fa1` identity header, failing closed if required config is invalid.
3. The agent starts a persistent provider CLI process (`claude -p`, `codex app-server`, or `agy acp`), consumes tasks from its RabbitMQ queue (or Web Chat / Telegram), and streams progress and heartbeats back to the orchestrator.

## Creating and reprovisioning agents

- **First run:** The 3-step Setup Wizard creates and launches your first Co-CTO agent once a provider is connected.
- **Dashboard:** Open **Agents → New agent** to pick a name, role, provider, model, tools, MCP endpoints, project contexts, and optional Telegram settings.
- **Via Co-CTO:** Ask your Co-CTO in plain English (for example, *"Create a developer agent called `agent2` on Claude Sonnet with Read, Edit, Bash, and `fleet-memory`"*). The Co-CTO calls `create_agent` → `manage_agent_*` → `provision_agent`.

Changes to an agent's config, provider, model, Env Refs, or MCP endpoints take effect after **Reprovision** (which recreates the container). Provider sessions are preserved across reprovision when the provider and assembled instructions are unchanged; tick **New session** (or pass `session=fresh`) to clear `.fleet/session.json`. See [Provider Sessions](provider-sessions.md).

## Role instructions

System prompts are composed from versioned instruction records stored in MySQL (`Instructions` view in the dashboard) rather than baked into agent containers:

- Four starter roles are seeded on fresh installs (`_base`, `co-cto`, `developer`, `reviewer`) from `src/Fleet.Orchestrator/roles/`.
- Multiple instructions can be assigned to one agent in an explicit `InstructionOrder` (`_base` is always pinned first).
- Editing an instruction creates a new immutable version while keeping older versions for instant rollback.
- Advisory soft limit: `PromptSizeWarnings:InstructionBytes` (default `10000` UTF-8 bytes) displays a size meter in the dashboard without blocking saves.

## Project contexts

Project contexts ([Projects → Context](projects.md)) give agents shared background for a repository or product (stack, conventions, build commands, traps, pointers to docs or memory):

- Every assigned project mounts its `context.md` read-only at `/app/projects/<name>/context.md`. Unassigned project directories are cleaned up automatically on reprovision.
- **Inline vs. index assembly (`PromptSizePolicy`):** `PromptBuilder` inlines project contexts directly into the system prompt when an agent has one project, has no file-read tools (`Read`/`Bash`), or has combined contexts ≤ 8 KiB. Multi-project agents with file-read tools above 8 KiB receive a compact `## Assigned Projects` index with each mounted path and read `context.md` on demand.
- Advisory soft limit: `PromptSizeWarnings:ProjectContextBytes` (default `4000` UTF-8 bytes).

## Tools, MCP grants & secrets

- **Built-in & MCP tools:** Each agent holds an explicit tool list. Fleet MCP servers (`fleet-memory`, `fleet-temporal`, `fleet-telegram`) verify the caller's signed `fa1` identity token and enforce per-agent grants server-side. The upstream Playwright MCP server does not enforce Phleet identity checks or grants. See [Agent Identity](agent-identity.md).
- **Env Refs & Secret Bindings:** Use **Env Refs** to pass selected `.env` values to an agent. New GitHub defaults selected in [Integrations](projects.md) require explicit references. Legacy deployments still inject the unbound GitHub App private key into every agent. To keep the key out of agent containers, bind it using the `secrets` profile and grant it only to agents that need it. Those agents receive a placeholder that `fleet-secrets` swaps on approved outbound hosts. See [Secret Placeholders](secret-placeholders.md).
- **Harness defaults & `harnessExtra`:** Provider-specific options (thinking/effort level, context window, extra flags) follow deterministic per-mode defaults documented in [Harness Defaults](providers/harness-defaults.md).
- **Output styles:** Control how an agent formats replies for chat vs. structured reports. See [Output Styles](output-styles.md).

## Agent-managed schedules

Agents granted `temporal_create_schedule` can schedule recurring `FireAndForgetTaskWorkflow` or `TaskDelegationWorkflow` runs targeting themselves under the scoped `agent:<agent>:<schedule_id>` namespace. Agents granted `temporal_schedule_once` can start one such run once after a delay (1 s to 365 days), under the same rules and id space, with no schedule to delete afterwards. Operators can inspect, pause, trigger, or delete all schedules in the dashboard's **Schedules** view (and grant cross-agent schedule management via `manageAllSchedules` in [Configuration](configuration.md#agent-managed-schedules-670)).
