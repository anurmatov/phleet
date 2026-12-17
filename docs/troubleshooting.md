# Troubleshooting

## Agents return "unauthorized" or provider tokens expired

OAuth tokens for Claude, Codex, and Gemini live in your state directory (`~/.phleet/.<provider>-credentials.json`, `chmod 600`) and are automatically refreshed every 30 minutes by `AuthTokenRefreshWorkflow` when you sign in with `phleet auth`.

You can check live token expiry and last refresh status anytime in:
- **Dashboard:** **Credentials → AI Providers** (the **Agents** page also shows a compact warning banner whenever a configured provider's token is expired or its latest refresh failed)
- **CLI:** `phleet auth status` or `phleet doctor`

To recover from an expired or revoked token (e.g. `invalid_grant`):

1. Re-authenticate with the CLI:
   ```bash
   phleet auth claude    # or: codex | gemini
   ```
   Pass `--from-host` if you already refreshed credentials in your host `~/.claude` (or macOS keychain), `~/.codex`, or `~/.gemini`.
2. `phleet auth` writes the updated credentials in place (`0600`), ensures the 30-minute `AuthTokenRefreshWorkflow` schedule exists, and immediately triggers a forced refresh broadcast so running agents pick up the new token without a manual reprovision.
3. You can also trigger a manual broadcast anytime from **Credentials → AI Providers → Sync to agents** in the dashboard.

If the stack was stopped while you ran `phleet auth`, start it with `phleet up` and click **Sync to agents** (or reprovision the affected agents).

## Dashboard sign-in link expired or refused

`phleet init` and `phleet open` mint a 2-minute, single-use `#signin=` link so you do not need to copy `ORCHESTRATOR_AUTH_TOKEN` by hand. If the tab sat open before loading or the link was reused:

- Run `phleet open` in your terminal to open a fresh signed-in tab.
- Or paste `ORCHESTRATOR_AUTH_TOKEN` from `~/.phleet/.env` (or `./fleet/.env` on legacy installs) directly into the sign-in form.

On headless or SSH hosts, `phleet open` skips launching a local browser — forward port `3700` (or open your reverse proxy URL) and sign in with `ORCHESTRATOR_AUTH_TOKEN`.

## An agent should forget its conversation

Claude, Codex, and Gemini agents keep their provider session across a reprovision when their provider and instructions are unchanged (see [Provider Sessions](provider-sessions.md)). To start a fresh session:

- In the dashboard: tick **New session** in the Reprovision dialog (also offered by **Reprovision all**).
- In chat: send `/reset` to the agent.
- From the REST API:
  ```bash
  TOKEN=$(grep '^ORCHESTRATOR_AUTH_TOKEN=' ~/.phleet/.env | cut -d= -f2)
  curl -s -X POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
    -d '{"session":"fresh"}' "http://localhost:3600/api/agents/$name/reprovision"
  ```
- From MCP: `reprovision_agent agent_name=<agent> session=fresh`.

The orchestrator removes `workspaces/<container>/.fleet/session.json` after the old container stops and before the new one starts. If it answers `session_file_not_removed`, remove that file under your state directory and reprovision again. Changed instructions start a new session automatically.

## Antigravity (`gemini`) startup or quota errors

- **Missing or expired OAuth token:** Run `phleet auth gemini` (uses `agy login --no-browser` inside the pinned agent image) and verify status in **Credentials → AI Providers**.
- **API keys ignored by design:** `GeminiExecutor` strips `GEMINI_API_KEY` and `GOOGLE_API_KEY` and sets `useAiCredits: false` / `useG1Credits: false` so turns stay on your Google AI subscription rather than metered API billing. See [Antigravity provider](providers/gemini.md).

## A Claude or Gemini agent stops at startup: provider CLI not fetched

The images do not include Claude Code or the Antigravity CLI (`agy`). The first time a container runs one, it downloads the exact release pinned in `provider-cli-pins.env` (Claude Code is about 172 MB) and checks its SHA-256. A Claude or Gemini agent does this at startup, `phleet auth claude|gemini` at login, and the Temporal bridge on its first Gemini token refresh. Codex never downloads either.

- **`ERROR: the pinned claude CLI could not be fetched or run`** (or `agy`): the container could not reach `registry.npmjs.org` (Claude Code) or `github.com` (`agy`). Allow outbound HTTPS to that host, then restart or reprovision the agent. Air-gapped hosts need this access once per container.
- **`does not match the pinned SHA-256`**: something between the host and the publisher changed the download. Nothing was kept or run. Check for an intercepting proxy.
- **`refusing the cache`**: the cache (`/var/cache/phleet-cli` for root, `~/.cache/phleet-cli` otherwise) must be a directory owned by the caller with mode `0700`. Do not mount a shared or world-writable directory there.
- A recreated container downloads again; the cache lives in the container.

## Telegram returns 409 Conflict at startup

Telegram allows only one long-poller per bot token. If two or more agents share a bot token and more than one tries to poll, Telegram rejects them all with `409`.

Fix: set `telegramSendOnly: true` on every non-CTO agent that shares a token — they still send messages through the bot but will not poll for incoming updates. Only the Co-CTO (or whichever single agent owns DMs for that token) should poll. Reprovision the affected agents after saving.

## Temporal workflow types list looks empty right after a restart

`temporal_list_workflow_types` populates lazily on first call after `fleet-temporal-bridge` starts. Immediately after a restart it may return only the built-ins and none of the seeded UWE workflow definitions. Wait a few seconds and call it again, or start any workflow once to warm the cache.

## Qdrant upgrade refused by `phleet up` or `phleet upgrade`

Qdrant storage upgrades only one minor version at a time and never downgrades. `phleet doctor` checks whether the running/stopped `qdrant` container matches the target Compose release before starting or upgrading. See [Upgrade notes](upgrading/README.md) and [Internal ports & Qdrant pin](upgrading/internal-ports-loopback.md) for the step-by-step upgrade path.
