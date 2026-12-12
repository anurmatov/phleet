#!/usr/bin/env bash
# Fleet — Upgrade script
# Stages a release, prepares its Docker images, and restarts the existing install.
# Unlike setup.sh, this skips all prompts, credential copying, and first-time setup.
#
# Usage: ./upgrade.sh [--version vX.Y.Z] [--build] [--no-cache] [--skip-restart]
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
FLEET_BASE_DIR="$SCRIPT_DIR/fleet"
# The verified target script runs from a staged tree; state stays at the installed path.
APPLY_TAG=""
SOURCE_REF=..
if [[ "${1:-}" == --apply-release ]]; then
  APPLY_TAG="$2"
  FLEET_BASE_DIR="$3"
  release_dir="${SCRIPT_DIR%/source}"
  SOURCE_REF="./releases/${release_dir##*/}/source"
  shift 3
fi
ENV_FILE="$FLEET_BASE_DIR/.env"

# Compose lets a value exported in the invoking shell win over the same name in
# `--env-file`, so a stale `export FLEET_COMMS_BIND=...` from an earlier session
# would silently override the choice saved in .env — and the operator would see
# a service on an address they did not configure, with .env saying otherwise.
# Unset them here: .env is the record of the decision.
unset FLEET_COMMS_ENABLED FLEET_COMMS_BIND FLEET_COMMS_TRUST_PROXY
# Likewise the host address of the ports that take no credential: a stale export of 0.0.0.0 would
# publish Temporal, fleet-memory and fleet-bridge to the network with .env saying loopback.
unset FLEET_INTERNAL_BIND_ADDRESS
# And the Qdrant release. An operator stepping up one minor at a time saves the intermediate release
# in .env; an exported FLEET_QDRANT_VERSION left over from an earlier step would start a different
# one, and Qdrant storage does not survive a skipped minor.
unset FLEET_QDRANT_VERSION
# And the optional credentials Fleet's services present to Qdrant and Temporal, with the address
# fleet-memory reaches Qdrant at: an exported one must never stand in for what .env says.
unset FLEET_QDRANT_URL FLEET_QDRANT_API_KEY FLEET_TEMPORAL_BEARER_TOKEN
# Epic grants (#436): .env is the record of the decision, never a stale shell export.
unset FLEET_WORKFLOW_FAILURE_NOTIFIER_ENABLED FLEET_DURABLE_DELEGATION_ENABLED
# Agent identity: the key in .env signs every agent's token, so an exported one must never stand in.
unset FLEET_AGENT_IDENTITY_KEY FLEET_AGENT_IDENTITY_ENFORCE
# Push notifications: likewise. A key exported in a shell must never stand in for the one in .env.
unset FLEET_PUSH_ENABLED FLEET_PUSH_APNS_KEY_BASE64 FLEET_PUSH_APNS_KEY_ID FLEET_PUSH_APNS_TEAM_ID FLEET_PUSH_APNS_TOPIC
# Secret placeholders (fleet-secrets): likewise, .env decides.
unset FLEET_SECRETS_ENABLED FLEET_SECRETS_SUBNET FLEET_SECRETS_ADDRESS
# The journal decision in .env is preserved as it is: upgrade never asks and never flips it. The key
# is generated only for a host with conversations on, which needs it for chat whether or not the
# journal is on (#530). `conversations migrate` below applies 0004 either way; it is additive.
unset FLEET_COMMS_JOURNAL_ENABLED FLEET_COMMS_JOURNAL_BIND FLEET_COMMS_JOURNAL_KEY \
      FLEET_COMMS_JOURNAL_EXCLUDED_CHAT_IDS FLEET_COMMS_JOURNAL_RETENTION \
      FLEET_COMMS_JOURNAL_READ_ALL_SUBJECTS
# Media likewise: the endpoint in .env is the recorded decision, and an upgrade never turns a
# bucket on for a host that declined one. Flipping it on would start a second MinIO holding
# archived conversation media that nobody chose to keep, and flipping it off would leave the
# bucket running with no service able to reach it. `conversations migrate` applies 0005 either
# way; it is additive.
unset FLEET_COMMS_MEDIA_ENDPOINT FLEET_COMMS_MEDIA_BUCKET FLEET_COMMS_MEDIA_BACKUP_DIR \
      FLEET_COMMS_MEDIA_ACCESS_KEY FLEET_COMMS_MEDIA_SECRET_KEY \
      FLEET_COMMS_MINIO_ROOT_USER FLEET_COMMS_MINIO_ROOT_PASSWORD \
      FLEET_COMMS_MEDIA_STORE FLEET_COMMS_SEAWEEDFS_SIGNING_KEY
# The share store choice (#399) is recorded in .env too.
unset FLEET_SHARE_STORE FLEET_SHARE_SEAWEEDFS_SIGNING_KEY

source "$SCRIPT_DIR/scripts/lib/comms-profiles.sh"
source "$SCRIPT_DIR/scripts/lib/share-store.sh"
source "$SCRIPT_DIR/scripts/lib/qdrant-upgrade.sh"
source "$SCRIPT_DIR/scripts/lib/release-images.sh"

COMPOSE_EXAMPLE="$SCRIPT_DIR/docker-compose.example.yml"
COMPOSE_FILE="$FLEET_BASE_DIR/docker-compose.yml"
COMPOSE_PROJECT="fleet"

# ── Flags ────────────────────────────────────────────────────────────────────
BUILD=false
NO_CACHE=()
SKIP_RESTART=false
VERSION=""
PASSTHROUGH=()
while [[ "$#" -gt 0 ]]; do
  arg="$1"; shift
  case "$arg" in
    --version)      [[ -n "${1:-}" ]] || { echo '--version requires a tag' >&2; exit 1; }
                    VERSION="$1"; shift; continue ;;
    --build)        BUILD=true ;;
    --no-cache)     NO_CACHE=(--no-cache) ;;
    --skip-restart) SKIP_RESTART=true ;;
    *) echo "Unknown flag: $arg. Valid flags: --version, --build, --no-cache, --skip-restart" >&2; exit 1 ;;
  esac
  PASSTHROUGH+=("$arg")
done
if [[ "${#NO_CACHE[@]}" -gt 0 ]] && ! $BUILD; then
  echo '--no-cache requires --build' >&2; exit 1
fi

# ── Colors ───────────────────────────────────────────────────────────────────
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
RED='\033[0;31m'
BOLD='\033[1m'
NC='\033[0m'

ok()      { echo -e "${GREEN}✓${NC} $*"; }
warn()    { echo -e "${YELLOW}⚠${NC}  $*"; }
fail()    { echo -e "${RED}✗${NC} $*"; }
section() { echo -e "\n${BOLD}$*${NC}"; }

# ── Preflight checks ────────────────────────────────────────────────────────
if [[ ! -f "$ENV_FILE" ]]; then
  fail "No .env found at $ENV_FILE — run ./setup.sh first for initial setup."
  exit 1
fi

# With no version, --build is the checkout/developer path. Otherwise use tagged source,
# including for a named local build. Do not change the installed source or runtime state here.
if [[ -z "$APPLY_TAG" ]] && { [[ -n "$VERSION" ]] || ! $BUILD; }; then
  source "$SCRIPT_DIR/install.sh"
  tag=$(phleet_release_tag "$VERSION")
  mkdir -p "$FLEET_BASE_DIR/releases"
  staging=$(mktemp -d "$FLEET_BASE_DIR/releases/$tag.XXXXXX")
  if ! phleet_fetch_release "$tag" "$staging"; then
    rm -rf -- "$staging"
    fail "Could not verify release $tag; running services were not changed."
    exit 1
  fi
  rm -- "$staging/SHA256SUMS" "$staging/phleet-$tag.tar.gz"
  # Keep the verified tree: Compose init bind mounts still reference it after exit.
  exec bash "$staging/source/upgrade.sh" --apply-release "$tag" "$FLEET_BASE_DIR" "${PASSTHROUGH[@]}"
fi
IMAGE_TAG=""
$BUILD || IMAGE_TAG="$APPLY_TAG"
# Every image is made local before anything is stopped (below), so `up` never fetches one.
UP_PULL_ARGS=(--pull never)

# Validate before edits, pulls, builds or lifecycle changes. Never mint a replacement key here.
if ! FLEET_ENV_FILE="$ENV_FILE" bash "$SCRIPT_DIR/scripts/mint-identity-token.sh" --check-key >/dev/null 2>&1; then
  fail "agent_identity_misconfigured: first migrate callers on signed-capable 2a338668 or a later pre-hardening release, preserve its shared key, then retry. Nothing was changed."
  exit 1
fi

if ! docker info &>/dev/null; then
  fail "Docker daemon is not running."; exit 1
fi

# ── Helpers (from setup.sh) ──────────────────────────────────────────────────
read_env_var() {
  local file="$1" key="$2"
  [[ -f "$file" ]] || return 0
  grep "^${key}=" "$file" 2>/dev/null | head -1 | cut -d= -f2- || true
}

# ── Epic grant keys (#436) ───────────────────────────────────────────────────
# Added with their defaults when missing and never changed when present, so an upgrade never
# turns the feature on. Newline-safe: a hand-edited .env often lacks a trailing newline.
add_missing_env_var() {
  local key="$1" value="$2"
  grep -qE "^${key}=" "$ENV_FILE" && return 0
  [[ -s "$ENV_FILE" && -n "$(tail -c 1 "$ENV_FILE")" ]] && printf '\n' >> "$ENV_FILE"
  printf '%s=%s\n' "$key" "$value" >> "$ENV_FILE"
  ok "Added ${key}=${value} to .env"
}
# Secret placeholders: read once, the way the orchestrator reads it, and before .env is touched or
# anything is pulled, stopped or built. A value that is neither true nor false would start an
# orchestrator and a stack that disagree about whether the forwarder exists.
SECRETS_ENABLED=$(fleet_secrets_enabled "$ENV_FILE") \
  || { fail "FLEET_SECRETS_ENABLED in .env must be true or false. Nothing was changed."; exit 1; }
add_missing_env_var FLEET_WORKFLOW_FAILURE_NOTIFIER_ENABLED false
add_missing_env_var FLEET_DURABLE_DELEGATION_ENABLED false
add_missing_env_var FLEET_PUSH_ENABLED false
# Retired compatibility switch cannot restore unsigned access.
sed -i.bak '/^FLEET_AGENT_IDENTITY_ENFORCE=/d' "$ENV_FILE" && rm -f "$ENV_FILE.bak"
# Secret placeholders: added off when missing, never changed when present.
add_missing_env_var FLEET_SECRETS_ENABLED false

# ── Stop services ────────────────────────────────────────────────────────────
section "[1/3] Preparing images and checking the upgrade..."
# Resolved BEFORE any lifecycle operation. Building the flag after shutdown meant `down` ran
# without the profile, so a running fleet-comms was never stopped — and disabling the service left
# it running indefinitely. The volume is preserved either way: `down` without -v keeps it.
COMMS_ENABLED=$(read_env_var "$ENV_FILE" "FLEET_COMMS_ENABLED")
comms_backfill_store_key "$ENV_FILE"
resolved=$(comms_resolve_profiles "$ENV_FILE")
COMMS_PROFILE_ARGS=()
[[ -z "$resolved" ]] || read -r -a COMMS_PROFILE_ARGS <<< "$resolved"
# The share store (#399), recorded once: an install from before it has MinIO data in its volume and
# keeps MinIO. Same argument list, so `down` and `up` both select it.
SHARE_STORE=$(share_record_store "$ENV_FILE" "$COMPOSE_PROJECT") \
  || { fail 'Share store not decided; nothing was stopped. Fix Docker access, or set FLEET_SHARE_STORE=minio|seaweedfs in .env.'; exit 1; }
share_ensure_signing_key "$ENV_FILE" "$SHARE_STORE" \
  || { fail 'No share store signing key; nothing was stopped.'; exit 1; }
COMMS_PROFILE_ARGS+=(--profile "share-$SHARE_STORE")
echo "Share store: $SHARE_STORE"
# fleet-secrets is an opt-in profile too. It rides in the same argument list so every lifecycle
# command below selects it; with the default (false) nothing here changes.
[[ "$SECRETS_ENABLED" != true ]] || COMMS_PROFILE_ARGS+=(--profile secrets)
MEDIA_ENDPOINT=$(read_env_var "$ENV_FILE" FLEET_COMMS_MEDIA_ENDPOINT)
MEDIA_STORE=off
if [[ "$COMMS_ENABLED" == true && -n "$MEDIA_ENDPOINT" ]]; then
  MEDIA_STORE=$(read_env_var "$ENV_FILE" FLEET_COMMS_MEDIA_STORE)
fi
echo "Media store: $MEDIA_STORE"
# Prepare the current definition beside the runtime .env before pulling, but
# retain the old generated file for shutdown until preflight succeeds.
[[ -f "$COMPOSE_EXAMPLE" ]] || { fail 'docker-compose.example.yml not found'; exit 1; }
COMPOSE_NEXT=$(mktemp "$FLEET_BASE_DIR/.compose-next.XXXXXX")
trap 'rm -f "$COMPOSE_NEXT"' EXIT
# Older generated installs used this default relative to the installed compose file.
# Keep it on upgrade; the .env override still wins in Compose.
media_backup_default=./media-backup
if [[ -f "$COMPOSE_FILE" ]] && grep -Fq '${FLEET_COMMS_MEDIA_BACKUP_DIR:-./fleet/media-backup}:/var/backups/fleet-media' "$COMPOSE_FILE"; then
  media_backup_default=./fleet/media-backup
fi
phleet_render_compose "$COMPOSE_EXAMPLE" "$SOURCE_REF" "$IMAGE_TAG" "$media_backup_default" > "$COMPOSE_NEXT"
case "$MEDIA_STORE" in
  seaweedfs)
    (cd "$FLEET_BASE_DIR" && docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_NEXT" --env-file .env --profile comms-media-seaweedfs pull comms-seaweedfs) \
      || { fail 'Could not pull the pinned comms-seaweedfs image from docker-compose.example.yml'; exit 1; }
    ;;
  minio)
    if ! docker image inspect minio/minio >/dev/null 2>&1 || ! docker image inspect minio/mc:RELEASE.2025-08-13T08-35-41Z >/dev/null 2>&1; then
      fail 'legacy MinIO media images are not on this host and are no longer published; set FLEET_COMMS_MEDIA_ENDPOINT= to run without media, or restore the images'; exit 1
    fi
    ;;
esac

# Qdrant, like the MinIO check above: before anything is stopped, while the old container can still
# be read. The compose file pins a release and FLEET_QDRANT_VERSION in .env may name another; either
# way the release the next start WOULD run is checked against the one this host runs now. Setting
# the variable is not a way past this. The target is Compose's own answer for the definition, env
# file and profiles the `up` below uses ($COMPOSE_NEXT becomes $COMPOSE_FILE in the same directory),
# never a second reading of .env.
QDRANT_TARGET=$(qdrant_target_version "$FLEET_BASE_DIR" "$COMPOSE_PROJECT" "$COMPOSE_NEXT" "${COMMS_PROFILE_ARGS[@]}")
QDRANT_SEEN=$(qdrant_observe "$COMPOSE_PROJECT")
if ! QDRANT_DECISION=$(qdrant_upgrade_decision "$QDRANT_SEEN" "$QDRANT_TARGET"); then
  fail "Qdrant: this upgrade is refused ($QDRANT_DECISION). Compose target: ${QDRANT_TARGET:-unknown}"
  qdrant_refusal_message "$QDRANT_DECISION" "$QDRANT_SEEN" "$QDRANT_TARGET" "$COMPOSE_PROJECT"
  exit 1
fi
ok "Qdrant release check passed ($QDRANT_DECISION). Compose target: ${QDRANT_TARGET:-unknown}"

# The share store's image, still before anything is stopped.
case "$SHARE_STORE" in
  seaweedfs)
    (cd "$FLEET_BASE_DIR" && docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_NEXT" --env-file .env --profile share-seaweedfs pull fleet-share) \
      || { fail 'Could not pull the pinned fleet-share image from docker-compose.example.yml'; exit 1; }
    ;;
  minio)
    share_minio_images_present \
      || { fail 'The MinIO share store images (minio/minio, minio/mc) are not on this host and are no longer published. Restore them; nothing was stopped and the minio_data volume is untouched.'; exit 1; }
    ;;
esac

if $BUILD; then
  phleet_build_images "$SCRIPT_DIR" "$COMMS_ENABLED" "$SECRETS_ENABLED" "${NO_CACHE[@]}"
fi
# Every image the next start uses, third-party ones included (Qdrant, MySQL, ...), is local before
# `down`: a failed pull leaves the running stack as it was. Built images are found, not pulled.
phleet_pull_images "$FLEET_BASE_DIR" "$COMPOSE_PROJECT" "$COMPOSE_NEXT" "$IMAGE_TAG" "${COMMS_PROFILE_ARGS[@]}" \
  || { fail "Could not make every image local${IMAGE_TAG:+ for release $IMAGE_TAG}; running services were not changed."; exit 1; }

if docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" ps --quiet 2>/dev/null | head -1 | grep -q .; then
  # `--profile comms` on down too, so an enabled service is actually stopped. When disabling, the
  # explicit stop below catches a service the profile no longer selects.
  (cd "$FLEET_BASE_DIR" && docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" "${COMMS_PROFILE_ARGS[@]}" down)
  ok "Services stopped"
else
  ok "No running services"
fi

# ── Regenerate docker-compose.yml ────────────────────────────────────────────
section "[2/3] Regenerating docker-compose.yml..."
mv "$COMPOSE_NEXT" "$COMPOSE_FILE"
ok "Generated $COMPOSE_FILE"

# The regenerated definition includes SeaweedFS even on a legacy installation.
remove_comms_services=()
if [[ "$COMMS_ENABLED" != true ]]; then
  remove_comms_services=(fleet-comms fleet-comms-ops comms-mysql comms-minio comms-minio-init comms-seaweedfs comms-seaweedfs-init)
elif [[ -z "$MEDIA_ENDPOINT" ]]; then
  remove_comms_services=(comms-minio comms-minio-init comms-seaweedfs comms-seaweedfs-init)
fi
if [[ ${#remove_comms_services[@]} -gt 0 ]]; then
  (cd "$FLEET_BASE_DIR" && docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" --env-file .env \
    --profile comms --profile comms-ops --profile comms-media --profile comms-media-seaweedfs \
    rm -sf "${remove_comms_services[@]}")
fi

# ── Restart services ─────────────────────────────────────────────────────────
section "[3/3] Starting services..."

if $SKIP_RESTART; then
  warn "Skipping restart (--skip-restart)"
else
  # `docker compose down` above removes containers, NOT named volumes. Never add -v.
  if [[ "$COMMS_ENABLED" == "true" ]]; then
    # Newline-safe and idempotent. A bare `>>` appends to whatever the last line is, and .env files
    # written by hand routinely lack a trailing newline — so the key would have been glued onto the
    # end of the previous value, corrupting that setting and never taking effect itself.
    write_comms_env_var() {
      local key="$1" value="$2"
      if grep -qE "^${key}=" "$ENV_FILE"; then
        # Replace in place, so repeated upgrades do not accumulate duplicate keys.
        sed -i.bak -E "s|^${key}=.*|${key}=${value}|" "$ENV_FILE" && rm -f "$ENV_FILE.bak"
      else
        [[ -s "$ENV_FILE" && -n "$(tail -c 1 "$ENV_FILE")" ]] && printf '\n' >> "$ENV_FILE"
        printf '%s=%s\n' "$key" "$value" >> "$ENV_FILE"
      fi
    }

    # Sign-in moved to the orchestrator and chat reaches any chat-enabled agent (#530). The names
    # that configured Comms's own credential store and its one agent are gone; leaving them would
    # only suggest they still do something.
    for _removed in FLEET_COMMS_AGENT_NAME FLEET_COMMS_AGENT_LABEL FLEET_COMMS_SOUTH_TOKEN \
                    FLEET_COMMS_STORE_PROVISIONED; do
      if grep -qE "^${_removed}=" "$ENV_FILE"; then
        sed -i.bak -E "/^${_removed}=/d" "$ENV_FILE" && rm -f "$ENV_FILE.bak"
        warn "Removed ${_removed} from .env: it no longer configures anything (#530)."
      fi
    done

    # The shared key, required whenever conversations are on (#530): it signs Comms's sign-in
    # questions to the orchestrator and each chat-enabled agent's token. Generated once and never
    # replaced — every token minted with it would stop verifying.
    if [[ -n "$(read_env_var "$ENV_FILE" "FLEET_COMMS_CONVERSATION_DB")" \
          && -z "$(read_env_var "$ENV_FILE" "FLEET_COMMS_JOURNAL_KEY")" ]]; then
      write_comms_env_var "FLEET_COMMS_JOURNAL_KEY" "$(openssl rand 48 | base64 | tr '+/' '-_' | tr -d '=')"
      ok "Generated FLEET_COMMS_JOURNAL_KEY: chat needs it (#530)"
    fi

    # The conversation schema, on every enabled upgrade: the documented enable-on-an-existing-install
    # path is an .env edit followed by ./upgrade.sh, and a service started against an unmigrated
    # schema refuses every conversation route and reports unhealthy until somebody runs this by hand.
    #
    # Idempotent — a second run applies nothing and reports the version — so running it always costs
    # one short-lived container. It uses the DDL credential; the runtime account has no DDL grants
    # and would be refused by the database, which is the intended outcome rather than a
    # misconfiguration to work around.
    if [[ -n "$(read_env_var "$ENV_FILE" "FLEET_COMMS_CONVERSATION_MIGRATION_DB")" ]]; then
      (cd "$FLEET_BASE_DIR" && docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" --env-file .env \
        up -d comms-mysql) \
        || { fail "Could not start the conversation database — see docs/comms-deployment.md"; exit 1; }

      (cd "$FLEET_BASE_DIR" && docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" --env-file .env \
        run --rm fleet-comms-ops conversations migrate) \
        || { fail "Could not apply the conversation migrations — see docs/comms-deployment.md"; exit 1; }
    fi
  fi

  # Chat is a per-agent switch now (#530), applied by provisioning, and Comms keeps no devices.
  if [[ "$COMMS_ENABLED" == "true" && -n "$(read_env_var "$ENV_FILE" "FLEET_COMMS_CONVERSATION_DB")" ]]; then
    warn "Chat is on for every agent by default: reprovision the agents to give them chat, and turn"
    warn "  it off per agent in the dashboard where you do not want it. Remove any hand-attached"
    warn "  Conversations__* Env Refs."
    warn "  Connect the phone again from Credentials → Devices: old Comms registrations do not carry over."
  fi

  # The agent-side flag is DERIVED at provisioning time, so a reprovision is what turns an agent's
  # uploader on — restarting the container does not. Say so rather than let an operator conclude the
  # upgrade enabled it.
  if [[ -n "$MEDIA_ENDPOINT" ]]; then
    warn "Media is enabled: reprovision the agents that journal media to pick up Journal:MediaEnabled."
    warn "  POST /api/agents/<name>/reprovision, or the dashboard's Reprovision action."
  fi

  if [[ "$SECRETS_ENABLED" == "true" ]]; then
    # Owner-only: the state directory holds the bound secret values, the CA directory its key.
    mkdir -p "$FLEET_BASE_DIR/secret-proxy/state" "$FLEET_BASE_DIR/secret-proxy/ca" "$FLEET_BASE_DIR/secret-proxy/ssh"
    chmod 700 "$FLEET_BASE_DIR/secret-proxy" "$FLEET_BASE_DIR/secret-proxy/state" "$FLEET_BASE_DIR/secret-proxy/ca" 2>/dev/null || true
  fi

  (cd "$FLEET_BASE_DIR" && docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" --env-file .env "${COMMS_PROFILE_ARGS[@]}" up -d "${UP_PULL_ARGS[@]}")
  ok "Services started"

  if [[ "$SECRETS_ENABLED" == "true" ]]; then
    # An agent that holds a bound secret cannot be provisioned until the forwarder has created its CA.
    echo -n "  Waiting for the fleet-secrets CA ... "
    for _ in $(seq 1 20); do
      [[ -s "$FLEET_BASE_DIR/secret-proxy/ca/ca.crt" ]] && break
      sleep 3
    done
    if [[ -s "$FLEET_BASE_DIR/secret-proxy/ca/ca.crt" ]]; then
      ok "ready"
    else
      echo; fail "fleet-secrets did not create its CA — check: docker logs fleet-secrets"; exit 1
    fi
    warn "Secret placeholders are on: reprovision each agent that references a bound secret."
  fi

  # Bounded wait for readiness. "Upgrade completed" while the auth boundary is 503-ing every
  # request is a success message about a broken service.
  if [[ "$COMMS_ENABLED" == "true" ]]; then
    echo -n "  Waiting for fleet-comms ... "
    for _ in $(seq 1 40); do
      state=$(docker inspect -f '{{.State.Health.Status}}' fleet-comms 2>/dev/null || echo starting)
      [[ "$state" == "healthy" ]] && { ok "healthy"; break; }
      [[ "$state" == "unhealthy" ]] && { echo; fail "fleet-comms is unhealthy — check: docker logs fleet-comms"; exit 1; }
      sleep 3
    done
    # Fatal, not a warning. "Upgrade completed" over an auth boundary that is 503-ing every
    # request is a success message about a broken service, and the exit code is what a script or a
    # human in a hurry actually reads.
    [[ "$state" == "healthy" ]] || {
      fail "fleet-comms did not become healthy — check /ready, the store mount, and docker logs fleet-comms"
      exit 1
    }
  fi
fi

# Said once per upgrade until the operator records a choice: these four used to be reachable from
# other machines.
# Any assignment Compose would read counts as a choice (a leading blank, `export`, a repeat), so this
# never says "loopback" over a line that opens the ports. It states the default, not this host's state.
if ! grep -qE '^[[:space:]]*(export[[:space:]]+)?FLEET_INTERNAL_BIND_ADDRESS[[:space:]]*=' "$ENV_FILE"; then
  warn "Ports 7233, 8080, 3100 and 3300 (Temporal, its UI, fleet-memory, fleet-bridge) are published on 127.0.0.1 only by default."
  warn "  From another machine use an SSH tunnel, or set FLEET_INTERNAL_BIND_ADDRESS in .env: docs/upgrading/internal-ports-loopback.md"
fi

echo
echo -e "${GREEN}✓  Fleet upgrade complete.${NC}"
echo
