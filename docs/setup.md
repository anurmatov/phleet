# Setup in detail

The short version is in the [README](../README.md#quickstart). This page is the full walk-through.

## 1. Prerequisites

- **Docker + Docker Compose v2** (Docker 24+ recommended)
- **~4–8 GB RAM and ~20 GB free disk** for the core stack (optional `voice` and `browser` profiles need extra RAM)
- **An AI provider**:
  - Cloud subscriptions (**Claude**, **Codex**, or **Gemini / Antigravity**) — authenticated via `phleet auth <provider>` inside the pinned agent image (no host CLI install required).
  - Or a **local model server** (Ollama / LM Studio) configured directly in the browser wizard.
- **Optional integrations** (skip during first run if you want to start in built-in Web Chat):
  - **Telegram bots** via [@BotFather](https://t.me/BotFather) (one bot token) — `fleet-telegram` runs by default on new installs (`phleet enable telegram` on older ones); connect in the wizard or **Credentials**.
  - **GitHub App** ([create or reuse one](projects.md#connect-github)) so agents can clone private repos, push branches, and open PRs.

## 2. Install `phleet` and initialize the stack

```bash
curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash
phleet init
```

- `install.sh` downloads and SHA-256 verifies the `phleet` binary for your OS/architecture. Pass `-s -- --version v0.1.0` to pin a release.
- `phleet init` stores state in `~/.phleet/` by default (auto-detecting `./fleet/` when `./fleet/.env` already exists, or pass `--dir PATH` / `PHLEET_DIR`).
- To build images from a local checkout instead of pulling GHCR images:

```bash
go run ./cli/cmd/phleet init --build
```

## 3. Open the dashboard and finish onboarding

On desktop machines, `phleet init` waits for the dashboard and automatically opens **http://localhost:3700** signed in via a short-lived, single-use code (pass `--no-open` to skip, or run `phleet open` anytime to open a signed-in browser session). On headless or SSH hosts, open **http://localhost:3700** and sign in with `ORCHESTRATOR_AUTH_TOKEN` from `~/.phleet/.env` (see [`docs/sign-in.md`](sign-in.md)).

When no agents exist yet, the **3-step First-Run Setup Wizard** guides you through:
1. **AI Provider** — choose **Browser sign-in**, or run `phleet auth claude`, `phleet auth codex`, or `phleet auth gemini` in your terminal (the page detects credentials automatically and registers the 30-minute OAuth refresh schedule), or choose a local Ollama / LM Studio server. A later `phleet auth <provider>` also sends the fresh credentials to running agents at once. **Credentials → AI Providers** shows each token's state and its latest refresh, with the sign-in command and **Check & sync**; the agents page warns while a configured provider's token is expired or its refresh failed. **Named logins** add a second subscription per provider (for example a `work` Codex login): see [Named provider logins](configuration.md#named-provider-logins).
2. **Optional Integrations** — connect Telegram and/or GitHub App now so your first agent wires them on initial provision, or click **Skip for now** to use built-in Web Chat.

   For a newly created, unused Telegram bot, paste its token, confirm it is unused, then open the bot in Telegram and tap **Start**. Check the matched account before saving. For an existing bot, or if you are unsure whether it is in use, open **Advanced / manual setup** and enter your user ID without pairing.
3. **Launch First Agent** — starts your Co-CTO agent and opens built-in Web Chat with an automatic greeting.

For GitHub, install the app on the repositories you choose and import them into a project. The lead belongs to `fleet` by default. See [Projects and GitHub integrations](projects.md) for remote dashboard links and credential handling.

To connect the [iOS app](https://github.com/anurmatov/phleet-ios), open **Credentials → Devices → Connect a phone** and scan the setup code; see [`docs/phone-setup-code.md`](phone-setup-code.md).

### Servers on the internet

By default ports `3600` (orchestrator) and `3700` (dashboard) are published on every interface of the host, and firewalls such as `ufw` do not filter ports Docker publishes. Reads on port `3600` need no sign-in. On a server others can reach, publish both on loopback from the first start and put an HTTPS proxy in front of `127.0.0.1:3700`:

```bash
export FLEET_ORCHESTRATOR_BIND_ADDRESS=127.0.0.1 FLEET_DASHBOARD_BIND_ADDRESS=127.0.0.1
export PHLEET_SETUP_KEY=<at least 32 characters>
phleet init --no-open
```

Sign in at the proxy's address with the setup key. The addresses are saved in `.env` and kept by `phleet upgrade`. To change them later, edit `.env` and run `phleet up`. If the proxy reaches the host over a Docker bridge, use that bridge's address for the dashboard. Keep the orchestrator on `127.0.0.1`, where `phleet auth` and `phleet open` look for it. For a proxy example, see [Public HTTPS](phone-setup-code.md).

### Send your first message

In **Web Chat**, try a task with your lead agent. For example, ask “Host a family quiz. Ask one riddle at a time and let us guess.” Try a follow-up like “Give us a hint.” This works with one agent and no integrations.

Next, [give an agent a role](agents.md#give-an-agent-a-role) so you can return to it without explaining the job each time. If you want to build software, [walk through a pull request with a developer and reviewer](first-workflow.md).

## 4. Managing the stack and optional profiles

Core services (`fleet-secrets`, `rabbitmq`, `qdrant`, `fleet-mysql`, `temporal-postgresql`, `temporal-server`, `fleet-memory`, `fleet-consultation`, `fleet-orchestrator`, `fleet-temporal-bridge`, `fleet-dashboard`, `fleet-share` [SeaweedFS], plus `fleet-comms` + `comms-mysql` for built-in Web Chat) start by default. Heavy or optional capabilities are opt-in profiles:

| Profile | Services | Enable command |
|---|---|---|
| `comms` | `fleet-comms`, `comms-mysql` (default ON) | `phleet enable comms` |
| `comms-media` | `comms-seaweedfs` (or legacy MinIO) | `phleet enable comms-media` |
| `telegram` | `fleet-telegram` (default ON for new installs) | `phleet enable telegram` |
| `voice` | `fleet-whisper`, `fleet-kokoro-tts` | `phleet enable voice` |
| `browser` | `fleet-playwright` | `phleet enable browser` |
| `temporal-ui` | `temporal-ui` | `phleet enable temporal-ui` |

Use [Fleet → Containers](containers.md) to check resource usage, read logs and restart individual services.

After enabling or disabling a profile, run `phleet up` to apply. Use `phleet status` and `phleet doctor` to inspect running containers, provider tokens, and Qdrant version compatibility.

## 5. Share store

Agents share files, and `send_message` reads them, through an S3-compatible store at `fleet-minio:9000` (buckets `share` and `telegram-media`, keys `MINIO_ACCESS_KEY` / `MINIO_SECRET_KEY`). `phleet init` / `phleet upgrade` records which store runs in `FLEET_SHARE_STORE` once (#399):

| Value | When | Service |
|---|---|---|
| `seaweedfs` | no `fleet_minio_data` volume (a fresh install) | `fleet-share`: pinned SeaweedFS, volume `share_seaweedfs_data`, signing key `FLEET_SHARE_SEAWEEDFS_SIGNING_KEY` |
| `minio` | the `fleet_minio_data` volume exists | `fleet-minio`: unchanged; its images are no longer published, so they must still be on the host |

- A recorded value is never changed by `phleet`, and nothing is copied between the two stores.
- If Docker cannot list volumes, `phleet` stops without recording a value or stopping anything.
- On `seaweedfs`, an object can be read without a key (GET only); uploading, deleting, and listing require the keys. `telegram-media` objects expire after 7 days. The port is published on `127.0.0.1` only.

## 6. Upgrade Phleet

```bash
phleet upgrade                     # deploy the installed CLI version
phleet upgrade v0.1.1              # requires the v0.1.1 CLI
phleet upgrade --build             # rebuild from a local source checkout
```

Install the CLI for your target release before upgrading. This keeps the embedded Compose and deploy scripts matched to the image tags. `phleet down` stops the stack without removing its containers or volumes, so Qdrant's version remains verifiable on the next start.

`phleet upgrade` enforces Qdrant's one-minor-at-a-time rule and pulls/builds all required images **before** stopping the running stack, rolling back `docker-compose.yml` if any preflight or image pull fails. Existing agent containers are not recreated automatically; reprovision an agent in the dashboard to move it to the new agent image.

Check the [upgrade notes](upgrading/README.md) before upgrading an existing installation. See the [release checklist](releases.md) for publication.

## Uninstall

`phleet down` stops Compose services but preserves containers and volumes.

To remove the Compose stack and this installation's provisioned agent containers while **keeping** Docker volumes and `~/.phleet` state:

```bash
phleet uninstall
```

> Default `phleet uninstall` removes the `qdrant` container while keeping `<project>_qdrant_data`. If you later run `phleet up` instead of purging, drop the vector index (`docker volume rm <project>_qdrant_data`, rebuilt by `fleet-memory` from `memories/`) or see [Qdrant recovery](upgrading/internal-ports-loopback.md#pinned-images).

To permanently delete containers, networks, Phleet Docker volumes, and the state directory (`~/.phleet`, including credentials and workspaces), pass `--purge` (back up anything you want to keep first):

```bash
phleet uninstall --purge            # prompts for confirmation
phleet uninstall --purge --yes      # skip confirmation in scripts (-y)
```

Pass `--dir PATH` if you initialized Phleet in a custom state directory. `phleet uninstall` only removes resources created by this installation and leaves unrelated Docker containers, volumes, and networks untouched.

To also remove the `phleet` CLI binary itself, locate it with `command -v phleet` and delete only the file you installed (`rm -- "$HOME/.local/bin/phleet"` or `rm -- /usr/local/bin/phleet`; on Windows, use `Get-Command phleet.exe` and remove that executable).

### Manual removal (if the CLI is unavailable)

1. While the dashboard is running, delete this installation's agents from **Agents**. The orchestrator creates these containers outside Compose. If the dashboard is unavailable or a container remains, use `docker ps -a` to identify it, then `docker stop <agent-container>` and `docker rm <agent-container>` for each confirmed agent container. Do not select containers by a broad name prefix.
2. Confirm the listed Compose containers belong to this installation (`COMPOSE_PROJECT_NAME`, default `fleet`), then remove the stack and its volumes:

   ```bash
   state_dir="$HOME/.phleet"
   project=fleet
   cd "$state_dir" || exit 1
   docker compose -p "$project" -f docker-compose.yml \
     --env-file .env --profile '*' ps -a
   docker compose -p "$project" -f docker-compose.yml \
     --env-file .env --profile '*' down --volumes
   ```

3. Only after teardown succeeds, remove the verified state directory:

   ```bash
   cd "$HOME" && rm -r -- "$HOME/.phleet"
   ```

### Consultation from a local MCP client

In **Credentials → Consultation tokens**, choose the agents the client may contact. Copy the token
or MCP snippet before closing the one-time reveal. Connect to `http://localhost:3300/mcp` with
the bearer; for a remote host, use an SSH tunnel or a TLS-protected endpoint. Do not commit the
client secret. Use `consult_agent` for a reply or `report_to_agent` for a broker-confirmed update.
Pass a registered agent name as `target` when the token covers more than one agent.
Telegram mirroring is off unless the token explicitly opts in and names a destination.
Revoke the token from Credentials when access is no longer needed.
