# Changelog

Keep operator-facing changes under **Unreleased**. Before cutting a release,
move its entries to a heading such as `## [0.1.0] - YYYY-MM-DD`. Record upgrade
actions and breaking changes here; GitHub Release notes are generated from
Conventional Commits in the tagged history.

## Unreleased

## [0.3.0] - 2026-12-17

- **Upgrade (breaking):** GitHub access now follows project membership. App credentials in `.env`, agent GitHub Env Refs, overrides, and GitHub App bindings no longer grant access, and `fleet-secrets` runs on every installation (`FLEET_SECRETS_ENABLED` is ignored). After `phleet upgrade`, connect a GitHub App in **Settings → Integrations**, import repositories and link them to projects, then reprovision all agents. See [Upgrading](docs/upgrading/README.md#github-access-through-projects).
- **Projects and GitHub:** **Fleet → Projects** manages each project's description, agents, repositories, versioned context, and memories; archiving keeps the history and removes the project from GitHub routing. The first-run wizard and **Settings → Integrations** create a GitHub App or reuse an existing one, and **Import from GitHub** verifies each repository before saving. Agents receive repository-scoped tokens, limited to the app's supported permissions, only for repositories that share an active project with them. The lead agent can manage projects from chat and send the owner a direct link when GitHub needs their approval.
- **First run:** The wizard assigns the first Co-CTO every active project, including repositories imported in the integrations step, and lists them before launch. A new, unused Telegram bot pairs your account, and optionally a group, through a bot link; existing bots keep the manual setup.
- **Widget cards:** After an accepted refresh, cards on **Widgets** and the dashboard update on their own once the agent writes the new values, for up to 90 seconds.
- **Fixes:** GitHub App creation supplies the webhook URL that GitHub's manifest requires; webhooks stay disabled.

## [0.2.0] - 2026-12-15

- **Containers and live logs:** **Fleet → Containers** discovers services by Compose labels and shows health, CPU, and memory. Owners can start, stop, or restart eligible containers; the dashboard, orchestrator, its database, and setup jobs are read only. Container and agent logs share a live viewer with search, level filters, and credential filtering.
- **Widget cards:** Agents can publish declarative `metric`, `list`, and `progress` cards. Use **Widgets** (`#widgets`) to manage cards, pin them to the dashboard, and ask an agent to refresh a card on demand. The built-in **Provider Quotas** card updates live.
- **Workflows:** Edit workflows visually and follow runs in the live execution graph. Select **Start** for the run title, Unicode-safe inputs, readable start delay, and scheduled run time. Pending steps preview the values of workflow input references. Workflows accept optional titles via Temporal memo and delayed starts with `start_delay_seconds`; agents can use `temporal_schedule_once` to schedule a run for themselves. Pending runs appear in the collapsed **Scheduled** panel.
- **Provider quotas, usage, and credentials:** **Agents** and **Credentials** show Claude, Codex, and Gemini quota rings and reset times, plus 24-hour usage by model. Gemini reads quota with `agy /usage` without spending a turn. Rate limits reported in agent heartbeats surface in the dashboard and `system_health`, without extra provider polling. The interactive **Usage** chart stays hidden when collection is off. Owners can sign in to providers again from the browser, and local model settings check the server and model tag on save.
- **Secret intake and uninstall:** One-time, pre-filled links let operators submit and bind a secret without posting it in chat. When enabled, owners without a dashboard session can confirm with a six-digit Telegram code. `phleet uninstall` removes the stack and provisioned agents; `--purge` also removes volumes and local state.
- **Reliability:** Telegram polling recovers from timeouts, and inline `[IMAGE:]` captions render as Telegram HTML. Comms journal health and metrics distinguish warnings from primary stats. The pinned Codex CLI is now `0.177.4`, and the dashboard sidebar shows the release tag.
- **Website and docs:** [phleet.org](https://phleet.org) adds interactive everyday and coding examples, responsive role maps, a trip collaboration walkthrough, and zoomable technical diagrams with Mermaid sequence SVGs generated at build time. The site adds privacy and support pages, and the docs use the Phleet CLI for setup and upgrades.

## [0.1.0] - 2026-12-12

- **Install and upgrade:** The standalone Go `phleet` CLI provides `init`, `up`, `down`, `upgrade`, `auth`, `open`, and `status`. `install.sh` verifies the release binary against its SHA-256 checksum. The CLI pulls versioned Linux amd64 and arm64 images from GHCR by default, with a local build option. To upgrade, install the target release's CLI first; it checks Qdrant compatibility and prepares images before stopping the stack.
- **First run:** `phleet init` opens the signed-in dashboard on supported hosts, and `phleet open` opens it again on demand. The three-step wizard connects a provider, offers optional Telegram setup, and launches the first Co-CTO in built-in Web Chat. Telegram can use a single bot and wire it to the Co-CTO.
- **AI providers:** Use Claude, Codex, Gemini via Antigravity ACP, local Ollama or LM Studio, or Z.ai GLM. Containerized `phleet auth` for Claude, Codex, and Gemini syncs fresh credentials to running agents immediately. **Credentials** shows token health and refresh status; the **Agents** page warns when a configured provider's token expires or its refresh fails.
- **Workflows and roles:** Fresh installs seed a smaller set of UWE workflows for human-approved or autonomous delivery and refreshed `_base`, `co-cto`, `developer`, and `reviewer` role instructions.
- **Website and branding:** The static [phleet.org](https://phleet.org) site builds `/docs/` directly from repository docs and publishes an `/llms.txt` index. The README, dashboard, and favicon share the Phleet confluence mark.
