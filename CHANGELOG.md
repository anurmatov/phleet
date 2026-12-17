# Changelog

Keep operator-facing changes under **Unreleased**. Before cutting a release,
move its entries to a heading such as `## [0.1.0] - YYYY-MM-DD`. Record upgrade
actions and breaking changes here; GitHub Release notes are generated from
Conventional Commits in the tagged history.

## Unreleased

- **Provider CLIs fetched on first use:** The published images no longer contain Claude Code or the Antigravity CLI (`agy`). The first time a container runs one, it downloads the exact release pinned in `provider-cli-pins.env` and checks its SHA-256 (Claude Code is about 172 MB): a Claude or Gemini agent at startup, `phleet auth claude|gemini` at login, the Temporal bridge on its first Gemini token refresh. Codex agents download neither. Hosts need outbound HTTPS to `registry.npmjs.org` (Claude Code) or `github.com` (`agy`) for that first use; a recreated container downloads again. See [Troubleshooting](docs/troubleshooting.md#a-claude-or-gemini-agent-stops-at-startup-provider-cli-not-fetched).
- **Third-party notices:** `THIRD-PARTY-NOTICES.md` lists the bundled open-source components with versions, licenses and source links. Every image carries it at `/usr/share/doc/phleet/`, and each GitHub Release attaches it. `gh` now comes from its pinned release, and the whisper image pins PyAV.
- **GitHub workflow files:** Agents can push branches that change `.github/workflows/` when the GitHub App grants **Workflows: Read and write**. New apps request it. For an existing app, add it in the app's settings on GitHub and accept it on each installation; until then agents keep every other permission. See [Projects and GitHub integrations](docs/projects.md#connect-github).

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
