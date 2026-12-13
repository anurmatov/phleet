# AI providers

Phleet lets you mix cloud subscriptions and self-hosted local models inside the same fleet — for example, running a Co-CTO on Claude, a developer on Codex, a reviewer on Gemini, and a background helper on local Ollama.

## Supported providers

| Provider | Runtime process | Auth method | Auto-refresh | Deep dive |
|----------|-----------------|-------------|--------------|-----------|
| **Claude** (`claude`) | Persistent `claude -p` (`--resume`) | `phleet auth claude` (subscription OAuth) | 30 min (`AuthTokenRefreshWorkflow`) | [Harness Defaults](harness-defaults.md), [Local Models](claude-local-models.md) |
| **Codex** (`codex`) | Persistent `codex app-server` (JSON-RPC 2.0) | `phleet auth codex` (device-code OAuth) | 30 min (`AuthTokenRefreshWorkflow`) | [Harness Defaults](harness-defaults.md), [Local Models](codex-local-models.md), [GLM Hosted](codex-hosted-models.md) |
| **Gemini / Antigravity** (`gemini`) | Persistent `agy acp` (JSON-RPC 2.0) | `phleet auth gemini` (Google AI subscription OAuth) | 30 min (`AuthTokenRefreshWorkflow`) | [Antigravity Provider](gemini.md) |
| **Local models** (Ollama / LM Studio) | Claude or Codex local server mode | None (origin URL per agent) | Not needed | [Local Models Overview](local-models.md) |
| **Z.ai GLM Coding Plan** (`zai/`) | Codex + internal loopback forwarder | `ZAI_CODING_PLAN_API_KEY` Env Ref | Static key | [Codex Hosted Models](codex-hosted-models.md) |

## Zero host CLI setup (`phleet auth`)

You do not need to install `claude`, `codex`, or `agy` on your host machine. Running:

```bash
phleet auth claude    # or: codex | gemini
```

1. Launches the provider's pinned CLI inside a throwaway `phleet-agent` container for interactive/device login.
2. Validates the resulting OAuth payload and saves `~/.phleet/.<provider>-credentials.json` (`chmod 600`, preserving the file inode for active bind mounts).
3. Registers the 30-minute `auth-token-refresh-<provider>-30m` Temporal schedule automatically.
4. Triggers an immediate forced refresh broadcast so already-running agents pick up the new token without a manual reprovision.

If you already signed in on your host machine, pass `--from-host` (for example `phleet auth claude --from-host`, which also reads the macOS keychain entry for Claude).

## Browser re-login

After upgrading the orchestrator, Temporal bridge, and all agent receivers, set
`ProviderRelogin__Enabled=true` in the orchestrator's environment and recreate it. The signed-in
owner can then use **Credentials → AI Providers → Re-login**. Follow the provider's prompt to
enter a device code on its website or paste an authorization code back into the dashboard.
The dashboard reports when credentials are saved and when an update is broadcast, not when
every agent has received it. Keep `phleet auth <provider>` as a fallback; do not run it concurrently
with browser re-login.

## Token health & live sync

Open **Credentials → AI Providers** in the dashboard to inspect:

- Connected / expired status and access-token expiry timestamp for Claude, Codex, and Gemini.
- Latest scheduled refresh outcome. The dashboard and API report a diagnostic category rather than the raw OAuth response. This does not cover worker logs.
- **Check & sync** button to run `AuthTokenRefreshWorkflow` with `ForceRefresh: true` on demand.

While any configured provider's token is expired or its latest refresh failed, the **Agents** page displays a compact warning linking straight to **Credentials → AI Providers**.

## Sessions & harness options

- **Persistent sessions:** All three providers resume their conversation across container restarts and reprovisions when provider and instructions are unchanged. See [Provider Sessions](../provider-sessions.md).
- **Harness defaults & overrides:** Thinking/effort budgets, context windows, and per-agent `harnessExtra` arguments are resolved through one deterministic seam. See [Harness Defaults](harness-defaults.md).
