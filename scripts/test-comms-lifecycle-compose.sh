#!/usr/bin/env bash
# Real scripts and Compose parsing; Docker lifecycle/builds are simulated.
# Not host upgrade acceptance.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
DIR=$(mktemp -d)
trap 'rm -rf "$DIR"' EXIT
mkdir -p "$DIR/repo/scripts/lib" "$DIR/repo/fleet" "$DIR/bin"
cp "$ROOT/setup.sh" "$ROOT/upgrade.sh" "$ROOT/docker-compose.example.yml" "$DIR/repo/"
cp "$ROOT"/scripts/lib/*.sh "$DIR/repo/scripts/lib/"
mkdir -p "$DIR/repo/models/fleet-memory"
printf stub > "$DIR/repo/models/fleet-memory/all-MiniLM-L6-v2.onnx"
printf stub > "$DIR/repo/models/fleet-memory/all-MiniLM-L6-v2-vocab.txt"
cp "$ROOT/scripts/mint-identity-token.sh" "$DIR/repo/scripts/"
REAL_DOCKER=$(command -v docker)
export REAL_DOCKER CALLS="$DIR/calls" CONFIG="$DIR/config.json"
cat > "$DIR/bin/docker" <<'WRAPPER'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$CALLS"
case "$1" in
  info|build) exit 0 ;;
  image) [[ "$2" == inspect ]] || exit 99 ;;
  compose)
    # Validate the exact project's service env_file with real Compose before
    # simulating any lifecycle call; a missing repo-root .env must fail here.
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
        # comms-seaweedfs and fleet-share (#399) both run the one pinned image.
        python3 - "$CONFIG" "${@: -1}" <<'PYCODE'
import json, sys
with open(sys.argv[1]) as stream:
    config = json.load(stream)
assert config["services"][sys.argv[2]]["image"] == "chrislusf/seaweedfs:4.48@sha256:4e61d15fd35994cb1e43e1e553dff106794841fd9a99ade2fc8c8bfce4d7872d"
PYCODE
        [[ "${FAIL_PULL:-false}" != true ]]
        ;;
      rm)
        python3 - "$CONFIG" "${@:3}" <<'PYCODE'
import json, sys
with open(sys.argv[1]) as stream:
    services = json.load(stream)["services"]
assert all(service in services for service in sys.argv[2:]), sys.argv[2:]
PYCODE
        ;;
      down) ;;
      config) "$REAL_DOCKER" "${args[@]}" "$@" ;;
      *) exit 99 ;;
    esac
    ;;
  *) exit 99 ;;
esac
WRAPPER
chmod +x "$DIR/bin/docker"
export PATH="$DIR/bin:$PATH"

for mode in disabled seaweedfs; do
  cp "$ROOT/.env.example" "$DIR/repo/fleet/.env"
  cat >> "$DIR/repo/fleet/.env" <<ENV
FLEET_BASE_DIR=$DIR/repo/fleet
FLEET_COMMS_ENABLED=$([[ "$mode" == disabled ]] && echo false || echo true)
FLEET_COMMS_MEDIA_ENDPOINT=http://comms-seaweedfs:8333
FLEET_COMMS_MEDIA_STORE=seaweedfs
FLEET_AGENT_IDENTITY_KEY=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
FLEET_SHARE_STORE=seaweedfs
FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=0000000000000000000000000000000000000000000000000000000000000000
ENV
  cp "$DIR/repo/fleet/.env" "$DIR/before"
  # Old generated definitions must not determine the new pin/services.
  printf 'services:\n  old-service:\n    image: busybox\n' > "$DIR/repo/fleet/docker-compose.yml"
  : > "$CALLS"
  bash "$DIR/repo/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1 || { cat "$DIR/output" >&2; exit 1; }
  [[ ! -e "$DIR/repo/.env" ]]
  cmp "$DIR/before" "$DIR/repo/fleet/.env"
  grep -q 'Fleet upgrade complete' "$DIR/output"
  grep -q ' down$' "$CALLS"
  grep -q ' --profile share-seaweedfs pull fleet-share$' "$CALLS"
  if [[ "$mode" == disabled ]]; then
    grep -q ' rm -sf fleet-comms ' "$CALLS"
    ! grep -q ' pull comms' "$CALLS"
  else
    grep -q ' pull comms-seaweedfs$' "$CALLS"
    ! grep -q ' rm -sf ' "$CALLS"
  fi
  [[ -z "$(find "$DIR/repo/fleet" -name '.compose-next.*' -print)" ]]
  echo "PASS actual upgrade script and real Compose config without repository .env ($mode); lifecycle simulated"
done

# Older generated installs used the template default relative to fleet/docker-compose.yml.
# Keep the same resolved source on upgrade.
for backup_dir in fleet/media-backup media-backup; do
  sed "s|:-./fleet/media-backup}|:-./${backup_dir}}|" "$ROOT/docker-compose.example.yml" > "$DIR/repo/fleet/docker-compose.yml"
  backup="$DIR/repo/fleet/$backup_dir"
  mkdir -p "$backup"
  printf 'synthetic backup\n' > "$backup/existing-backup"
  bash "$DIR/repo/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1 || { cat "$DIR/output" >&2; exit 1; }
  (cd "$DIR/repo/fleet" && "$REAL_DOCKER" compose -p fleet -f docker-compose.yml --env-file .env \
    --profile comms-ops --profile comms-media-seaweedfs config --format json > "$CONFIG")
  python3 - "$CONFIG" "$backup" <<'PYCODE'
import json, sys
from pathlib import Path
with open(sys.argv[1]) as stream:
    service = json.load(stream)["services"]["fleet-comms-ops"]
mount = next(v for v in service["volumes"] if v["target"] == "/var/backups/fleet-media")
assert mount["type"] == "bind"
assert mount["source"] == sys.argv[2], mount
assert (Path(mount["source"]) / "existing-backup").read_text() == "synthetic backup\n"
PYCODE
  echo "PASS upgrade keeps the existing media backup bind ($backup_dir); lifecycle simulated"
done

# A failed preflight pull must keep the old generated definition and runtime.
printf 'services:\n  old-service:\n    image: busybox\n' > "$DIR/repo/fleet/docker-compose.yml"
cp "$DIR/repo/fleet/docker-compose.yml" "$DIR/old-compose"
: > "$CALLS"
rc=0
FAIL_PULL=true bash "$DIR/repo/upgrade.sh" --build --skip-restart > "$DIR/output" 2>&1 || rc=$?
[[ "$rc" == 1 ]]
cmp "$DIR/old-compose" "$DIR/repo/fleet/docker-compose.yml"
! grep -Eq ' down$| rm |^build ' "$CALLS"
[[ -z "$(find "$DIR/repo/fleet" -name '.compose-next.*' -print)" ]]
echo 'PASS failed preflight pull preserves old Compose before lifecycle; preview removed'

# Execute setup's actual pull statement against its generated runtime Compose.
sed -E -e 's|^(      context: )\.$|\1..|' -e 's|\./deploy/comms-seaweedfs:|../deploy/comms-seaweedfs:|' "$ROOT/docker-compose.example.yml" > "$DIR/repo/fleet/docker-compose.yml"
line=$(sed -n '/docker compose .* pull comms-seaweedfs/ { s/ *\\$//; p; }' "$ROOT/setup.sh")
[[ -n "$line" ]]
SCRIPT_DIR="$DIR/repo" FLEET_BASE_DIR="$DIR/repo/fleet" \
  COMPOSE_PROJECT=fleet COMPOSE_EXAMPLE="$DIR/repo/docker-compose.example.yml" \
  COMPOSE_FILE="$DIR/repo/fleet/docker-compose.yml" ENV_FILE="$DIR/repo/fleet/.env" \
  bash -eu -c "$line"
[[ ! -e "$DIR/repo/.env" ]]
echo 'PASS actual setup pull statement resolves runtime service env_file; pull simulated'
