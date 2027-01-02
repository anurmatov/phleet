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

## Browser sign-in

New installs have this on: use **Browser sign-in** in step 1 of the setup wizard, or **Credentials →
AI Providers → Re-login** later. Only the signed-in owner can use it. To turn it on for an older
install, first upgrade the orchestrator, Temporal bridge, and all agent receivers, then set
`PROVIDERRELOGIN__ENABLED=true` in `.env` and run `phleet up`. If you already set
`ProviderRelogin__Enabled`, it still works; keep one spelling, not both. Follow the provider's prompt to
enter a device code on its website or paste an authorization code back into the dashboard.
The dashboard reports when credentials are saved and when an update is broadcast, not when
every agent has received it. Keep `phleet auth <provider>` as a fallback; do not run it concurrently
with browser sign-in.

## Token health & live sync

Open **Credentials → AI Providers** in the dashboard to inspect:

- Connected / expired status and access-token expiry timestamp for Claude, Codex, and Gemini.
- Latest scheduled refresh outcome. The dashboard and API report a diagnostic category rather than the raw OAuth response. This does not cover worker logs.
- **Check & sync** button to run `AuthTokenRefreshWorkflow` with `ForceRefresh: true` on demand.

While any configured provider's token is expired or its latest refresh failed, the **Agents** page displays a compact warning linking straight to **Credentials → AI Providers**.

## Quotas, usage & billing safeguards

- **Know what pays for a turn.** Claude, Codex, and Gemini OAuth use your signed-in subscription and its limits. An API key uses the plan or billing on its provider account (for example, the Z.ai Coding Plan key is not a pay-per-token key). A self-hosted Ollama or LM Studio backend uses your compute, not the harness provider's cloud quota.
- **Check limits before routing work.** Live quota cards in **Credentials → AI Providers** show reported subscription limits, reset times when available, and snapshot age. The `system_health` MCP tool includes these snapshots so a lead agent can route around a limited provider. The cards may be stale or empty when no agent has reported recently; they do not enforce a spending cap.
- **Track use separately.** The dashboard **Usage** view shows reported tokens by provider/model when the optional [usage feed](../configuration.md#usage-feed-optional) is enabled and its receiver configured. Token counts are not a bill.
- **Bound delegated work.** Temporal sets per-delegation time limits. Consensus review uses `AgentBudgetSeconds` or the bridge's `TemporalBridge:AgentTimeoutSeconds`, with activity timeout headroom. Time limits bound an attempt, not total spend across turns, retries, or schedules. Set provider-side limits where available.

## Sessions & harness options

- **Persistent sessions:** All three providers resume their conversation across container restarts and reprovisions when provider and instructions are unchanged. See [Provider Sessions](../provider-sessions.md).
- **Harness defaults & overrides:** Thinking/effort budgets, context windows, and per-agent `harnessExtra` arguments are resolved through one deterministic seam. See [Harness Defaults](harness-defaults.md).
