# Changelog

Keep operator-facing changes under **Unreleased**. Before cutting a release,
move its entries to a heading such as `## [0.1.0] - YYYY-MM-DD`. Record upgrade
actions and breaking changes here; GitHub Release notes are generated from
Conventional Commits in the tagged history.

## Unreleased

- **Gemini quota and Agents provider cards:** Gemini agents read their 5-hour and weekly quota with `agy /usage`, which runs no turn and spends no quota. **Agents** replaces the provider and 24-hour usage pill rows with three provider cards. Each card shows what is left of every quota window, with a ring and the time to refresh, plus that provider's 24-hour usage by model. **Credentials** uses the same rows.

- **Provider rate limits:** Agents report the subscription rate limits their Claude, Codex, and Gemini CLIs show during turns, with no extra polling. **Credentials** shows each limit window, its reset, and how old the reading is; the **Agents** provider strip flags a provider that is near or at its limit, and the Co-CTO sees the same in `system_health`.

## [0.1.0] - 2026-12-12

- **Install and upgrade:** The standalone Go `phleet` CLI provides `init`, `up`, `down`, `upgrade`, `auth`, `open`, and `status`. `install.sh` verifies the release binary against its SHA-256 checksum. The CLI pulls versioned Linux amd64 and arm64 images from GHCR by default, with a local build option. To upgrade, install the target release's CLI first; it checks Qdrant compatibility and prepares images before stopping the stack.
- **First run:** `phleet init` opens the signed-in dashboard on supported hosts, and `phleet open` opens it again on demand. The three-step wizard connects a provider, offers optional Telegram setup, and launches the first Co-CTO in built-in Web Chat. Telegram can use a single bot and wire it to the Co-CTO.
- **AI providers:** Use Claude, Codex, Gemini via Antigravity ACP, local Ollama or LM Studio, or Z.ai GLM. Containerized `phleet auth` for Claude, Codex, and Gemini syncs fresh credentials to running agents immediately. **Credentials** shows token health and refresh status; the **Agents** page warns when a configured provider's token expires or its refresh fails.
- **Workflows and roles:** Fresh installs seed a smaller set of UWE workflows for human-approved or autonomous delivery and refreshed `_base`, `co-cto`, `developer`, and `reviewer` role instructions.
- **Website and branding:** The static [phleet.org](https://phleet.org) site builds `/docs/` directly from repository docs and publishes an `/llms.txt` index. The README, dashboard, and favicon share the Phleet confluence mark.
