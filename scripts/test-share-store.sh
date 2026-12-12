#!/usr/bin/env bash
# #399: how setup.sh and upgrade.sh choose the share store. Real scripts and real Compose parsing;
# Docker volumes, images and lifecycle are simulated. Not host acceptance.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
DIR=$(mktemp -d)
trap 'rm -rf "$DIR"' EXIT
# `! grep` is exempt from set -e and could never fail this script: absence is asserted explicitly.
absent() { if grep "$@"; then echo "FAIL unexpected match: grep $*" >&2; exit 1; fi; }

# ── The library, with `docker` a function ─────────────────────────────────────
(
  set -euo pipefail
  source "$ROOT/scripts/lib/comms-profiles.sh"
  source "$ROOT/scripts/lib/share-store.sh"
  docker() { [[ "$*" == 'volume ls -q' ]] || exit 99; [[ "${LS_FAILS:-false}" != true ]] || return 1; printf '%s' "${VOLUMES:-}"; }
  env="$DIR/lib.env"
  printf 'FLEET_BASE_DIR=/x\n' > "$env"

  VOLUMES=$'fleet_qdrant_data\nother_minio_data\n'
  [[ "$(share_record_store "$env" fleet)" == seaweedfs ]]
  grep -qx 'FLEET_SHARE_STORE=seaweedfs' "$env"
  # Recorded: a MinIO volume appearing later changes nothing, and no lookup is made.
  VOLUMES=$'fleet_minio_data\n' LS_FAILS=true
  [[ "$(share_record_store "$env" fleet)" == seaweedfs ]]
  echo 'PASS no MinIO volume records seaweedfs, once'

  printf 'FLEET_BASE_DIR=/x\n' > "$env"
  VOLUMES=$'fleet_qdrant_data\nfleet_minio_data\n' LS_FAILS=false
  [[ "$(share_record_store "$env" fleet)" == minio ]]
  grep -qx 'FLEET_SHARE_STORE=minio' "$env"
  VOLUMES=''
  [[ "$(share_record_store "$env" fleet)" == minio ]]
  echo 'PASS the MinIO volume records minio, once'

  # A match early in a list longer than a pipe buffer: grep -q stops reading at once.
  printf 'FLEET_BASE_DIR=/x\n' > "$env"
  VOLUMES="fleet_minio_data"$'\n'"$(printf 'unrelated_volume_%05d\n' {1..20000})"
  (( ${#VOLUMES} > 65536 ))
  [[ "$(share_record_store "$env" fleet)" == minio ]]
  grep -qx 'FLEET_SHARE_STORE=minio' "$env"
  VOLUMES=''
  echo 'PASS an early match in a long volume list records minio'

  printf 'FLEET_BASE_DIR=/x\n' > "$env"; cp "$env" "$DIR/lib.before"
  rc=0; LS_FAILS=true share_record_store "$env" fleet > "$DIR/lib.out" 2> "$DIR/lib.err" || rc=$?
  [[ "$rc" == 1 && ! -s "$DIR/lib.out" ]]
  grep -q 'FLEET_SHARE_STORE was not recorded' "$DIR/lib.err"
  cmp "$env" "$DIR/lib.before"
  echo 'PASS a failed volume lookup records nothing'

  for value in '' s3 MINIO; do
    printf 'FLEET_SHARE_STORE=%s\n' "$value" > "$env"; cp "$env" "$DIR/lib.before"
    rc=0; share_record_store "$env" fleet > /dev/null 2>&1 || rc=$?
    [[ "$rc" == 1 ]]; cmp "$env" "$DIR/lib.before"
  done
  echo 'PASS an invalid recorded store is refused, not replaced'

  printf 'FLEET_SHARE_STORE=minio\n' > "$env"
  share_ensure_signing_key "$env" minio > /dev/null
  absent -q '^FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=' "$env"
  share_ensure_signing_key "$env" seaweedfs > /dev/null
  key=$(_comms_env_get "$env" FLEET_SHARE_SEAWEEDFS_SIGNING_KEY)
  [[ "$key" =~ ^[0-9a-f]{64}$ ]]
  share_ensure_signing_key "$env" seaweedfs > "$DIR/lib.out"
  [[ "$(_comms_env_get "$env" FLEET_SHARE_SEAWEEDFS_SIGNING_KEY)" == "$key" && ! -s "$DIR/lib.out" ]]
  echo 'PASS the signing key is generated once, for seaweedfs only'

  # A generator that fails, or answers nothing usable, writes no key.
  for generator in 'return 1' 'return 0' 'printf short'; do
    eval "openssl() { $generator; }"
    printf 'FLEET_SHARE_STORE=seaweedfs\n' > "$env"; cp "$env" "$DIR/lib.before"
    rc=0; share_ensure_signing_key "$env" seaweedfs > /dev/null 2> "$DIR/lib.err" || rc=$?
    [[ "$rc" == 1 ]]; cmp "$env" "$DIR/lib.before"
    grep -q 'Could not generate FLEET_SHARE_SEAWEEDFS_SIGNING_KEY' "$DIR/lib.err"
  done
  unset -f openssl
  echo 'PASS a failed key generator writes no key'

  printf 'FLEET_BASE_DIR=/x\n' > "$env"; cp "$env" "$DIR/lib.before"
  [[ "$(COMMS_DRY_RUN=true share_record_store "$env" fleet 2>/dev/null)" == seaweedfs ]]
  cmp "$env" "$DIR/lib.before"
  echo 'PASS dry run reports the store without writing it'
)

# ── upgrade.sh, the whole script ───────────────────────────────────────────────
mkdir -p "$DIR/repo/scripts/lib" "$DIR/repo/fleet" "$DIR/repo/models/fleet-memory" "$DIR/bin"
printf stub > "$DIR/repo/models/fleet-memory/all-MiniLM-L6-v2.onnx"
printf stub > "$DIR/repo/models/fleet-memory/all-MiniLM-L6-v2-vocab.txt"
cp "$ROOT/setup.sh" "$ROOT/upgrade.sh" "$ROOT/docker-compose.example.yml" "$DIR/repo/"
cp "$ROOT"/scripts/lib/*.sh "$DIR/repo/scripts/lib/"
cp "$ROOT/scripts/mint-identity-token.sh" "$DIR/repo/scripts/"
REAL_DOCKER=$(command -v docker)
export REAL_DOCKER CALLS="$DIR/calls" CONFIG="$DIR/config.json"
cat > "$DIR/bin/docker" <<'WRAPPER'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$CALLS"
case "$1" in
  info|build) exit 0 ;;
  volume)
    # Listing only: anything that could remove or create a volume fails the run.
    [[ "$*" == 'volume ls -q' ]] || exit 99
    [[ "${LS_FAILS:-false}" != true ]] || exit 1
    printf '%s' "${VOLUMES:-}" ;;
  image)
    [[ "$2" == inspect ]] || exit 99
    [[ "${MINIO_IMAGES:-present}" == present ]] ;;
  compose)
    args=(compose)
    shift
    while [[ $# -gt 0 ]]; do
      case "$1" in
        -p|-f|--env-file|--profile) args+=("$1" "$2"); shift 2 ;;
        *) break ;;
      esac
    done
    "$REAL_DOCKER" "${args[@]}" config --format json > "$CONFIG"
    case "$1" in
      ps) echo synthetic-running ;;
      pull)
        python3 - "$CONFIG" "${@: -1}" <<'PYCODE'
import json, sys
with open(sys.argv[1]) as stream:
    config = json.load(stream)
assert config["services"][sys.argv[2]]["image"] == "chrislusf/seaweedfs:4.48@sha256:4e61d15fd35994cb1e43e1e553dff106794841fd9a99ade2fc8c8bfce4d7872d"
PYCODE
        ;;
      rm|down) ;;
      config) "$REAL_DOCKER" "${args[@]}" "$@" ;;
      *) exit 99 ;;
    esac
    ;;
  *) exit 99 ;;
esac
WRAPPER
chmod +x "$DIR/bin/docker"
export PATH="$DIR/bin:$PATH"
ENV="$DIR/repo/fleet/.env"
fixture() { # [extra .env lines]
  cp "$ROOT/.env.example" "$ENV"
  printf 'FLEET_BASE_DIR=%s\nFLEET_COMMS_ENABLED=false\nFLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n%s' \
    "$DIR/repo/fleet" "${1:-}" >> "$ENV"
  printf 'services:\n  old-service:\n    image: busybox\n' > "$DIR/repo/fleet/docker-compose.yml"
  : > "$CALLS"
}
upgrade() { RC=0; bash "$DIR/repo/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1 || RC=$?; }
LIFECYCLE=' down| up | rm | pull '

# An install from before #399: its MinIO volume holds the files.
fixture
VOLUMES=$'fleet_qdrant_data\nfleet_minio_data\n' upgrade
[[ "$RC" == 0 ]] || { cat "$DIR/output" >&2; exit 1; }
grep -qx 'FLEET_SHARE_STORE=minio' "$ENV"
absent -q '^FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=' "$ENV"
grep -Eq '^compose .* --profile share-minio down$' "$CALLS"
grep -q '^image inspect minio/minio' "$CALLS"
absent -Eq 'share-seaweedfs|fleet-share| -v( |$)|^volume (rm|create|prune)' "$CALLS"
grep -q 'Share store: minio' "$DIR/output"
# Recorded: the next upgrade keeps MinIO without asking Docker again.
: > "$CALLS"
VOLUMES='' upgrade
[[ "$RC" == 0 ]]
grep -qx 'FLEET_SHARE_STORE=minio' "$ENV"
absent -q '^volume ls' "$CALLS"
echo 'PASS upgrade keeps MinIO on an existing host and never touches its volume'

# The same host without the withdrawn images: refused before anything is stopped.
fixture
VOLUMES=$'fleet_minio_data\n' MINIO_IMAGES=absent upgrade
[[ "$RC" == 1 ]]
grep -q 'MinIO share store images (minio/minio, minio/mc) are not on this host' "$DIR/output"
absent -Eq "$LIFECYCLE" "$CALLS"
echo 'PASS missing MinIO images refuse before any lifecycle change'

# Docker cannot answer: nothing recorded, nothing stopped.
fixture; cp "$ENV" "$DIR/before"
LS_FAILS=true upgrade
[[ "$RC" == 1 ]]
grep -q 'Share store not decided; nothing was stopped' "$DIR/output"
cmp "$ENV" "$DIR/before"
absent -Eq "$LIFECYCLE" "$CALLS"
echo 'PASS a failed volume lookup stops upgrade without recording a store'

# An invalid recorded value is refused, not replaced.
fixture $'FLEET_SHARE_STORE=s3\n'; cp "$ENV" "$DIR/before"
VOLUMES='' upgrade
[[ "$RC" == 1 ]]
cmp "$ENV" "$DIR/before"
grep -q 'invalid FLEET_SHARE_STORE=s3' "$DIR/output"
absent -Eq "$LIFECYCLE" "$CALLS"
echo 'PASS an invalid FLEET_SHARE_STORE stops upgrade before any change'

# The key generator fails: no key, nothing stopped.
fixture
# Only `openssl rand` fails: the identity key check before it uses openssl too.
printf '#!/usr/bin/env bash\n[[ "$1" != rand ]] || exit 1\nexec %q "$@"\n' "$(command -v openssl)" > "$DIR/bin/openssl"
chmod +x "$DIR/bin/openssl"
VOLUMES='' upgrade
rm "$DIR/bin/openssl"
[[ "$RC" == 1 ]]
grep -q 'Could not generate FLEET_SHARE_SEAWEEDFS_SIGNING_KEY' "$DIR/output"
grep -q 'No share store signing key; nothing was stopped' "$DIR/output"
absent -q '^FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=' "$ENV"
absent -Eq "$LIFECYCLE" "$CALLS"
echo 'PASS a failed key generator stops upgrade before any lifecycle change'

# No MinIO volume: SeaweedFS, its key, and its pinned image pulled before the stop.
fixture
VOLUMES=$'fleet_qdrant_data\n' upgrade
[[ "$RC" == 0 ]] || { cat "$DIR/output" >&2; exit 1; }
grep -qx 'FLEET_SHARE_STORE=seaweedfs' "$ENV"
grep -Eq '^FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=[0-9a-f]{64}$' "$ENV"
absent -q "$(sed -n 's/^FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=//p' "$ENV")" "$DIR/output"
pull=$(grep -n ' --profile share-seaweedfs pull fleet-share$' "$CALLS" | cut -d: -f1)
down=$(grep -nE '^compose .* --profile share-seaweedfs down$' "$CALLS" | cut -d: -f1)
[[ -n "$pull" && -n "$down" && "$pull" -lt "$down" ]]
absent -Eq 'share-minio|^image inspect minio/' "$CALLS"
echo 'PASS a fresh host records seaweedfs and pulls the pinned image before stopping anything'

# ── setup.sh ───────────────────────────────────────────────────────────────────
record=$(grep -n 'SHARE_STORE=$(share_record_store' "$ROOT/setup.sh" | cut -d: -f1)
start=$(grep -n 'section "\[6/7\] Starting services' "$ROOT/setup.sh" | cut -d: -f1)
[[ -n "$record" && -n "$start" && "$record" -lt "$start" ]]
source "$ROOT/scripts/lib/release-images.sh"
grep -Fq -- '- ../deploy/fleet-share:/fleet-share:ro' <<< "$(phleet_render_compose "$ROOT/docker-compose.example.yml" .. "" ./media-backup)"
# Run setup's own pull statement against the runtime Compose it generates.
fixture $'FLEET_SHARE_STORE=seaweedfs\n'
phleet_render_compose "$ROOT/docker-compose.example.yml" .. "" ./media-backup > "$DIR/repo/fleet/docker-compose.yml"
line=$(sed -n '/docker compose .* pull fleet-share/ { s/ *\\$//; p; }' "$ROOT/setup.sh")
[[ -n "$line" ]]
FLEET_BASE_DIR="$DIR/repo/fleet" COMPOSE_PROJECT=fleet COMPOSE_FILE="$DIR/repo/fleet/docker-compose.yml" \
  bash -eu -c "$line"
grep -q ' --profile share-seaweedfs pull fleet-share$' "$CALLS"
echo 'PASS setup records the store before starting services and pulls the pinned image'
