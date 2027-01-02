# CLI reference (`phleet`)

`phleet` is a standalone, zero-dependency Go binary that manages installation, state initialization, AI provider authentication, Compose profiles, health checks, and safe upgrades.

## Install

```bash
curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash
```

Pass `-s -- --version v0.1.0` to pin a specific release tag. Prebuilt binaries (with SHA-256 checksums) for macOS (`arm64`, `amd64`), Linux (`amd64`, `arm64`), and Windows (`amd64`) are published on [GitHub Releases](https://github.com/anurmatov/phleet/releases).

Inside a source checkout, you can run the CLI directly with `go run ./cli/cmd/phleet <command>`.

## State directory resolution

Commands that use deployment state resolve its directory in this order:

1. `--dir PATH` flag
2. `PHLEET_DIR` environment variable
3. `./fleet` (automatic legacy fallback when `./fleet/.env` already exists)
4. `~/.phleet` (default for fresh installs)

Tracked repositories stay clean — `.env`, `docker-compose.yml`, `seed.json`, credentials, workspaces, and memories live inside the state directory.

## Commands

| Command | Purpose |
|---------|---------|
| `phleet init` | Initialize state, generate secrets, pull/build images, start the stack, and open the dashboard signed in |
| `phleet open` | Open the dashboard in your browser signed in via a one-time link |
| `phleet auth <provider\|status>` | Authenticate Claude, Codex, or Gemini inside the pinned agent image and sync tokens to running agents |
| `phleet up` | Start active services and apply Compose profile changes |
| `phleet down` | Stop containers without deleting volumes or Qdrant version evidence |
| `phleet uninstall` | Remove the Compose stack and provisioned agent containers (pass `--purge` to also remove volumes and state) |
| `phleet status` | Show state directory, dashboard URL, active profiles, provider token status, and running containers |
| `phleet doctor` | Verify Docker/Compose v2, `.env`, profile config, Qdrant upgrade compatibility, and provider credentials |
| `phleet enable <profile>` | Enable an optional Compose profile in `.env` |
| `phleet disable <profile>` | Disable an optional Compose profile in `.env` |
| `phleet upgrade [vX.Y.Z]` | Pull images and check Qdrant compatibility before stopping the stack |
| `phleet version` | Print the installed CLI version |
| `phleet license` | Print the embedded MIT license notice |

### `phleet init`

```bash
phleet init [--dir PATH] [--version vX.Y.Z] [--build] [--source DIR] [--no-start] [--no-open]
```

- Generates missing secrets in `.env`, records the share store (`seaweedfs` on fresh installs, or `minio` when an existing `fleet_minio_data` volume is found), writes `docker-compose.yml`, `seed.json`, and deploy scripts.
- Runs `Fleet.Comms` database migrations automatically when the default `comms` profile is active.
- Waits for `fleet-orchestrator` and the dashboard listener, then opens `http://localhost:<port>` signed in via a 2-minute, single-use `#signin=` fragment (skipped automatically on SSH/headless hosts or with `--no-open`). The one-time code is never printed to terminal output.
- Flags:
  - `--no-start` — materialize state directory and `.env` without starting Docker containers.
  - `--no-open` — start the stack without launching a browser window.
  - `--build [--source DIR]` — build images from a local checkout instead of pulling GHCR release images.
  - `--version vX.Y.Z` — verify the target tag matches the installed `phleet` binary's embedded assets.
- Environment variables, for a host you set up without opening a shell on it. A value that cannot be used is refused before anything is written:
  - `PHLEET_SETUP_KEY` — the sign-in token to use instead of a generated one, saved as `ORCHESTRATOR_AUTH_TOKEN`. Fresh installs only; a later `init` never changes the token. At least 32 characters, without spaces, quotes, `$` or `#`, for example from `openssl rand -hex 32`. Set but empty is refused too; leave it unset to generate a token. It gives full owner access, so treat it like a root password.
  - `FLEET_ORCHESTRATOR_BIND_ADDRESS`, `FLEET_DASHBOARD_BIND_ADDRESS` — the host address ports `3600` and `3700` are published on, saved in `.env`. See [Servers on the internet](setup.md#servers-on-the-internet).

### `phleet open`

```bash
phleet open [--dir PATH] [--no-signin]
```

- Mints a short-lived, single-use browser sign-in code from the running orchestrator and opens the dashboard in your default browser without exposing `ORCHESTRATOR_AUTH_TOKEN`.
- Pass `--no-signin` to open the plain `http://localhost:<port>` URL without minting a code.
- On SSH or headless sessions, prints the dashboard URL and manual sign-in instructions without minting a code.

### `phleet auth`

```bash
phleet auth <claude|codex|gemini|status> [--from-host] [--dir PATH]
```

- Runs the provider's pinned CLI inside a throwaway `phleet-agent` container (`claude auth login`, `codex login --device-auth`, or `agy login --no-browser`) so no host CLI installs are required.
- Validates the resulting OAuth JSON, writes `~/.phleet/.<provider>-credentials.json` (`chmod 600`, preserving the file inode so active bind mounts see the update), ensures the 30-minute `AuthTokenRefreshWorkflow` schedule exists, and triggers a forced refresh broadcast so running agents pick up the new credentials immediately.
- Pass `--from-host` to import an existing host credential file (including the macOS keychain entry for Claude) instead of running interactive container login.
- Run `phleet auth status` to inspect connected/expired state and access-token expiry timestamps for all providers.

### `phleet enable` / `phleet disable`

```bash
phleet enable <profile> [--dir PATH]
phleet disable <profile> [--dir PATH]
phleet up
```

Available profiles:

| Profile | Services | Default |
|---------|----------|---------|
| `comms` | `fleet-comms`, `comms-mysql` (built-in Web Chat & iOS API) | **ON** |
| `comms-media` | `comms-seaweedfs` (or legacy MinIO) for journal attachments | off |
| `telegram` | `fleet-telegram` (Telegram bots & MCP send tools) | **ON** for new installs |
| `voice` | `fleet-whisper`, `fleet-kokoro-tts` (STT & TTS) | off |
| `browser` | `fleet-playwright` (browser automation MCP server) | off |
| `secrets` | `fleet-secrets` (secret placeholder & SSH forwarder) | off |
| `temporal-ui` | `temporal-ui` (Temporal web UI on `127.0.0.1:8080`) | off |

Running `phleet up` after `phleet disable <profile>` removes inactive profile containers automatically before starting the active set.

### `phleet down`

```bash
phleet down [--dir PATH]
```

Stops all containers with `docker compose --profile * stop` without deleting containers or volumes, preserving Qdrant's image-version label so the next `phleet up` or `phleet upgrade` can verify storage compatibility.

### `phleet uninstall`

```bash
phleet uninstall [--dir PATH] [--purge] [--yes|-y]
```

- **Default (`phleet uninstall`)**: stops and removes provisioned agent containers created by this installation (matched by their workspace and generated `appsettings.json` bind mounts under the state directory), stops and removes the Compose stack and its networks across all profiles, and removes any remaining unused `fleet-*` networks carrying ownership labels for this installation. Docker volumes and the state directory (`~/.phleet`) are kept intact, and the command prints what was kept.
  - Because default `phleet uninstall` removes the `qdrant` container while keeping `<project>_qdrant_data`, a later `phleet up` will refuse to start against an unverified non-empty Qdrant volume. To restart instead of purging, drop the vector index (`docker volume rm <project>_qdrant_data`, rebuilt by `fleet-memory` from `memories/`) or see [Qdrant recovery](upgrading/internal-ports-loopback.md#pinned-images).
- **`--purge`**: additionally removes this project's Compose Docker volumes and deletes the verified state directory after an explicit interactive confirmation prompt. Pass `--yes` (or `-y`) to skip the prompt in scripts. If Docker teardown fails, the state directory is kept so you can retry.
- **Safety boundaries**: verifies Phleet-specific state (`FLEET_BASE_DIR` matching the state directory, Phleet credentials in `.env`, and `fleet-orchestrator` in `docker-compose.yml`), rejects Compose project name collisions from other working directories before removing anything, verifies Compose ownership labels on existing target volumes before `--purge`, never removes unrelated containers or volumes, and preserves unlabeled or externally owned `fleet-*` networks.
- See the [uninstall steps](setup.md#uninstall) for removing the `phleet` binary itself or performing manual cleanup when the CLI is unavailable.

### `phleet upgrade`

```bash
phleet upgrade [vX.Y.Z] [--build] [--source DIR] [--dir PATH] [--skip-restart]
```

1. Verifies the target release tag matches the installed `phleet` binary (install the target release's `phleet` binary first so embedded Compose and deploy scripts stay aligned with image tags).
2. Enforces Qdrant's one-minor-at-a-time upgrade guard before stopping anything.
3. Pulls (or builds with `--build`) all required images **before** taking the stack offline. If pre-shutdown validation or image preparation fails after staging the Compose file, the CLI restores the previous `docker-compose.yml`.
4. Stops old containers, applies `Fleet.Comms` migrations when needed, and brings the upgraded stack up. If migration or startup fails after shutdown, the CLI returns an error. The operator must recover the stack; stopped services are not rolled back automatically.
5. Pass `--skip-restart` to stage images and Compose files without restarting the running stack.

Existing agent containers are not automatically recreated during `phleet upgrade` — reprovision agents from the dashboard (or **Reprovision all**) to move them onto the new `phleet-agent` image.
