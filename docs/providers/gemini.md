# Antigravity provider (`gemini`)

`gemini` agents run Google's Antigravity CLI (`agy`, pinned to `1.5.28` in `Dockerfile` and
`Dockerfile.temporal`) as a persistent Agent Client Protocol process
(`agy acp --dangerously-skip-permissions`) backed by Google AI subscription OAuth — using the same
central credential-seeding and refresh pattern as Claude and Codex.

## Authentication and token refresh

1. Sign in once with `agy login --no-browser` on a headless host (or copy
   `~/.gemini/antigravity-cli/antigravity-oauth-token`) into `./fleet/.gemini-credentials.json`
   (`chmod 600`). `./setup.sh` copies this automatically when `gemini` is selected.
2. `fleet-orchestrator` mounts:
   - `./workspaces/<container>/gemini:/root/.gemini` (persistent CLI home so ACP sessions survive
     reprovision), and
   - `./.gemini-credentials.json:/root/.gemini-host/antigravity-oauth-token:ro`.
3. On container startup, `entrypoint.sh` copies the host token into
   `/root/.gemini/antigravity-cli/antigravity-oauth-token` (`0600`) and runs
   `dotnet Fleet.Agent.dll prepare config`, which writes:
   - `/root/.gemini/config/mcp_config.json` (`0600`, HTTP + stdio MCP servers with signed identity
     headers),
   - `/root/.gemini/config/config.json` (`userSettings.useAiCredits = false`), and
   - `/root/.gemini/antigravity-cli/settings.json` (`useG1Credits = false`).
4. `AuthTokenRefreshWorkflow` (`auth-token-refresh-gemini-30m`) runs every 30 minutes inside
   `fleet-temporal-bridge`. When the token is within 15 minutes of expiry (or `ForceRefresh: true`),
   `RefreshAuthTokenActivity` invokes the pinned `agy usage --json` against an isolated temp home
   to refresh the OAuth access token natively (no extracted OAuth client ID/secret required), writes
   the refreshed token back over the host-mounted `.gemini-credentials.json`, and broadcasts the
   updated token on `fleet.relay`.
5. Running `gemini` agents receive the broadcast in `ProviderTokenUpdater`, update
   `/root/.gemini/antigravity-cli/antigravity-oauth-token`, and restart their `agy acp` process
   (immediately when idle, or after the active turn).

## Execution, instructions, sessions and billing safeguards

- **No API-key fallback:** `GeminiExecutor` strips `GEMINI_API_KEY` and `GOOGLE_API_KEY` from the
  `agy acp` child environment so turns never silently fall back to metered API-key billing.
- **AI credits off:** `EntrypointPrepare` forces `userSettings.useAiCredits = false` and
  `useG1Credits = false` on every startup so agents stay on included subscription quota.
- **System instructions:** Sent via ACP `session/new` `_meta.antigravity.systemPrompt.append` and
  bound by SHA-256 hash in `.fleet/session.json`.
- **Session resume:** Across process restarts (including token refresh) and container reprovisions,
  `GeminiExecutor` resumes via ACP `session/load` when the instruction hash matches, discarding
  replayed history notifications before the next turn. `/reset` and `/stop` remove `.fleet/session.json`.
- **Models and usage:** Configured model slugs (such as `gemini-4-neon-high`, `gemini-4-hydrogen-low`)
  are applied via `session/set_config_option` (`configId: "model"`). Per-turn token counts from the
  ACP `session/prompt` result and context window from `usage_update` feed both `ExecutionStats` and
  the Usage feed.
