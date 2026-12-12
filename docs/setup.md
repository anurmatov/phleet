# Setup in detail

The short version is in the [README](../README.md#quickstart). This page is the full walk-through.

## 1. Prerequisites

- **Docker + Docker Compose** (Docker 24+ recommended)
- **~8 GB RAM and ~20 GB free disk** for the full stack (MySQL, Qdrant, Temporal Postgres, the share store, agent containers)
- **Two Telegram bots** created via [@BotFather](https://t.me/BotFather):
  - a **CTO bot** — dedicated to the co-CTO agent's DMs with you (`TELEGRAM_CTO_BOT_TOKEN`)
  - a **notifier bot** — shared by every other agent for DMs and group-chat relay (`TELEGRAM_NOTIFIER_BOT_TOKEN`)

  A single token works if you only ever run the co-CTO, but once a second agent exists you need the split — Telegram allows only one long-poller per token (see [Troubleshooting](troubleshooting.md)).
- **A Telegram group** (optional) for observing agent activity. Create a group, add both bots as members, then forward any message from the group to [@userinfobot](https://t.me/userinfobot) — it replies with the group's negative integer ID. Paste it into `.env` as `FLEET_GROUP_CHAT_ID`. Leaving it blank disables group routing.
- **A GitHub App** with repo access ([create one](https://github.com/settings/apps)). You'll need its App ID and a downloaded private key (`.pem` file) — `setup.sh` asks for the path, base64-encodes the key, and stores it as `GITHUB_APP_PEM` in `./fleet/.env`. Containers decode it to `/tmp/github-app-key.pem` at runtime; there's no persistent key file on the host outside `.env`.

## 2. Run the setup wizard

```bash
curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash
cd phleet
```

The installer needs Bash, curl, jq, and an interactive terminal. It verifies
the source archive and runs the tagged setup wizard with matching prebuilt
images. Add `-s -- --version v0.1.0` after `bash` to select a release. Add
`--build` after `--` to build locally. From a source checkout, use
`./setup.sh --build` instead.

The wizard keeps runtime state under `./fleet/`, including configuration,
workspaces, credentials, and generated Compose. If tagged setup fails after
extraction, retry from `./phleet` with `./setup.sh --version <same-tag>`
(and `--build` if selected).

## 3. Open the dashboard

Once setup finishes, the dashboard is live at:

**👉 http://localhost:3700**

Sign-in is controlled by `ORCHESTRATOR_AUTH_TOKEN` in `./fleet/.env` — `setup.sh` generates it for
you. The dashboard asks for it once per browser and then keeps a session; the token is never built
into the page. Internal services calling the orchestrator directly need it as a bearer for writes, as
before. To check a token without changing anything, `GET /api/operator-token` with the bearer answers
`{"status":"accepted"}` or `401` (`"not_required"` when no token is configured). See
[`docs/sign-in.md`](sign-in.md).
To connect the [iOS app](https://github.com/anurmatov/phleet-ios) to this dashboard, open
**Credentials → Devices → Connect a phone** and scan the setup code; see
[`docs/phone-setup-code.md`](phone-setup-code.md).

## 4. Create your co-CTO agent

`seed.example.json` ships with **no agents**. Your first agent — the co-CTO — is created interactively via the dashboard's SetupBanner. Click the **CTO template card** and follow the prompts. Once provisioning completes, you should receive a welcome DM from the CTO bot. **If you don't, send `/start` to your CTO bot first** — Telegram requires the user to initiate the conversation before a bot can DM them.

<p align="center">
  <img src="../.github/assets/phleet-welcome-dm.jpg" alt="The welcome DM from the co-CTO after provisioning" width="380">
  <br>
  <em>The co-CTO introduces itself with available tools, workflows, and what it can do.</em>
</p>

Once the co-CTO is up, DM it in Telegram and ask it to grow the rest of the fleet for you.

## Start/stop the stack later

`setup.sh` starts the services for you. To start/stop them later:

```bash
cd fleet
docker compose --profile share-seaweedfs up -d   # or share-minio: the store FLEET_SHARE_STORE names
docker compose --profile share-seaweedfs down
```

Add the same `--profile` flags `setup.sh` printed for any optional service you turned on (Comms, secrets).

All stateful services bind-mount their data under `./fleet/` — no named Docker volumes. Back up or wipe the whole installation by archiving or removing that single directory.

## Share store

Agents share files, and `send_message` reads them, through an S3-compatible store at `fleet-minio:9000`
(buckets `share` and `telegram-media`, keys `MINIO_ACCESS_KEY` / `MINIO_SECRET_KEY`). `setup.sh` or
`upgrade.sh` records which store runs in `FLEET_SHARE_STORE`, once (#399):

| Value | When | Service |
|---|---|---|
| `seaweedfs` | no `fleet_minio_data` volume (a fresh install) | `fleet-share`: pinned SeaweedFS, volume `share_seaweedfs_data`, signing key `FLEET_SHARE_SEAWEEDFS_SIGNING_KEY` |
| `minio` | the `fleet_minio_data` volume exists | `fleet-minio`: unchanged; its images are no longer published, so they must still be on the host |

- A recorded value is never changed by the scripts, and nothing is copied between the two stores. Changing it
  by hand leaves the other store's files where they are.
- If Docker cannot list volumes, the scripts stop without recording a value or stopping anything.
- On `seaweedfs`, an object can be read without a key (GET only); uploading, deleting and listing need the
  keys. `telegram-media` objects expire after 7 days. The port is published on `127.0.0.1` only.
- An existing MinIO host keeps exactly the access it had, including MinIO's anonymous upload to `share`.

## Upgrade Phleet

```bash
./upgrade.sh                       # latest published stable release
./upgrade.sh --version v0.1.0      # select a release
./upgrade.sh --version v0.1.0 --build
./upgrade.sh --build --no-cache    # rebuild the current source checkout
```

The upgrader verifies the selected release and prepares its images before
stopping services. It uses the same state directory, Compose project, and
volumes. Keep `fleet/releases/` with the installation: the active Compose
file references init scripts from the selected bundle. Existing agent containers
are not recreated; explicitly reprovision an agent to use the new default
image. Agents with an explicit image keep that override.

Check the [upgrade notes](upgrading/README.md) before upgrading an existing
installation. See the [release checklist](releases.md) for publication.
