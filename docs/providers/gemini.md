# Antigravity provider (`gemini`)

`gemini` agents run Google's Antigravity CLI (`agy`, pinned to `1.5.28` in `provider-cli-pins.env`;
the images download that release on first use rather than carrying it) as a persistent Agent Client Protocol process
(`agy acp --dangerously-skip-permissions`) backed by Google AI subscription OAuth — using the same
central credential-seeding and refresh pattern as Claude and Codex.

## Authentication and token refresh

1. Run `phleet auth gemini` (runs `agy login --no-browser` inside the pinned agent image and writes
   `.gemini-credentials.json` with `chmod 600` in your state directory; pass `--from-host` to import
   an existing `~/.gemini/antigravity-cli/antigravity-oauth-token`). `phleet auth gemini` also
   registers the 30-minute refresh schedule and syncs the fresh token to running agents.
2. `fleet-orchestrator` mounts:
   - `./workspaces/<container>/gemini:/root/.gemini` (persistent CLI home so ACP sessions survive
     reprovision), and
   - `./.gemini-credentials.json:/root/.gemini-host/antigravity-oauth-token:ro`.
3. On container startup, `entrypoint.sh` copies the host token into
   `/root/.gemini/antigravity-cli/antigravity-oauth-token` (`0600`) and runs
   `dotnet Fleet.Agent.dll prepare config`, which writes:
   - `/root/.gemini/config/mcp_config.json` (`0600`, HTTP + stdio MCP servers with signed identity
     headers and `enabledTools` allowlists from `Agent.AllowedTools`; unambiguous whole-server
     grants `mcp__<server>` / `mcp__<server>__*` omit `enabledTools`, and endpoints with zero
     matching grants are omitted),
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

## Mid-turn injection and steering (#673)

`GeminiExecutor.TryInjectMessageAsync` delivers a message into the running turn as another ACP
`session/prompt` on the same `sessionId`, through the same `MidTurnDelivery` path as Claude and Codex
(same-chat injection, human steering of a Relay/Bridge turn, at most 3 per turn).

Wire behaviour of `agy acp` 1.5.28 this relies on, from the isolated probe recorded in #673:
a second `session/prompt` while the first is in flight is accepted with the default
`settings.json`. A running tool call is not aborted. The earlier prompt resolves at once with
`stopReason: "end_turn"` and the usage so far (or none). The model reads the new prompt when the
tool finishes, then answers it and resolves it with the usage of the continuation. phleet does not
set `queuedMessages`: the probe found ACP accepts the second prompt without it.

- **One turn, every prompt:** the turn keeps reading `session/update` until the last prompt written
  resolves. Its usage is the sum of every prompt's `usage`, key by key, and its stop reason is the
  last prompt's. Text a resolved prompt left stays in the final answer.
- **Refusals:** with no open turn, once the turn has decided to finish or cancel, or with the
  process gone, injection returns `NoActiveTurn` and writes nothing. A write that times out
  (2 s) returns `Failed`, and the next turn starts a new process.
- **The finish race:** the decision to finish and an injection are made under one lock. An
  injection written just as the turn's prompt resolved on its own is followed, not left on the
  wire, and its answer is part of the turn.
- **Cancel:** closes the turn to injection, then sends `session/cancel` for whichever prompt is
  active. A turn abandoned with prompts still unresolved makes the next turn start a new process.

⚠️ Live acceptance of steering through `GeminiExecutor` against a real `agy acp` (isolated home,
`useG1Credits: false`, no API-key variables) has not been run yet. The tests use a stand-in
that follows the probe above (`GeminiAcpSteeringTests`).
